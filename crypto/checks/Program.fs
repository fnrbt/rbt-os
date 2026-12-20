module Rbt.Crypto.Checks

open System
open System.Security.Cryptography
open Rbt.Crypto.Primitives

let hex (s: string) = Convert.FromHexString s
let check label ok = if not ok then failwith label
let equal label expected actual = check label (expected = actual)

let invalid label f =
    try
        f () |> ignore
        failwith label
    with :? ArgumentException -> ()

let digests () =
    let key = Array.init 137 byte
    for alg, name in [ 1, HashAlgorithmName.SHA1; 3, HashAlgorithmName.SHA256
                       4, HashAlgorithmName.SHA384; 5, HashAlgorithmName.SHA512 ] do
        for data in [ [||]; Array.init 283 byte ] do
            use sha = IncrementalHash.CreateHash name
            sha.AppendData data
            equal name.Name (sha.GetHashAndReset()) (hash alg data)
            use mac = IncrementalHash.CreateHMAC(name, key)
            mac.AppendData data
            equal ("HMAC-" + name.Name) (mac.GetHashAndReset()) (hmac alg key data)
    equal "SHA-224" (hex "23097d223405d8228642a477bda255b32aadbce4bda0b3f7e36c9da7") (hash 2 "abc"B)
    equal "RFC 4231 HMAC-SHA-224" (hex "896fb1128abbdf196832107cd49df33f47b4b1169912ba4f53684b22")
        (hmac 2 (Array.create 20 0x0buy) "Hi There"B)
    equal "empty HMAC key" (HMACSHA256.HashData(Array.empty<byte>, key)) (hmac 3 [||] key)
    invalid "unknown hash" (fun () -> hash 0 [||])

let records () =
    for chacha, keyLen in [ false, 16; false, 24; false, 32; true, 32 ] do
        let key = Array.init keyLen byte
        for len in [ 0; 81 ] do
            let nonce = Array.create 12 (byte len)
            let aad = if len = 0 then [||] else hex "1703030061"
            let data = Array.init len (fun i -> byte (3 * i + 1))
            let ciphertext = Array.zeroCreate<byte> len
            let tag = Array.zeroCreate<byte> 16
            if chacha then
                use cipher = new ChaCha20Poly1305(key)
                cipher.Encrypt(nonce, data, ciphertext, tag, aad)
            else
                use cipher = new AesGcm(key, tag.Length)
                cipher.Encrypt(nonce, data, ciphertext, tag, aad)
            let expected = Array.append ciphertext tag
            equal "ciphertext || tag" expected (seal chacha key nonce aad data)
            equal "open BCL record" (Some data) (openRecord chacha key nonce aad expected)
            equal "changed AAD" None (openRecord chacha key nonce [| 0uy |] expected)
            expected[len] <- expected[len] ^^^ 1uy
            equal "changed tag" None (openRecord chacha key nonce aad expected)
        let nonce = Array.zeroCreate<byte> 12
        equal "short tag" None (openRecord chacha key nonce [||] (Array.zeroCreate 15))
        invalid "short nonce" (fun () -> seal chacha key nonce[..10] [||] [||])
        invalid "short key" (fun () -> seal chacha key[..14] nonce [||] [||])

let x25519 () =
    // RFC 7748 section 6.1.
    let scalar = hex "77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a"
    let alice = hex "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a"
    let bob = hex "de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f"
    let shared = hex "4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742"
    equal "X25519 public key" (Some alice) (publicKey true scalar)
    equal "X25519 secret" (Some shared) (derive true scalar bob)
    equal "X25519 low-order peer" None (derive true scalar (Array.zeroCreate 32))
    equal "X25519 short peer" None (derive true scalar bob[..30])
    equal "X25519 short scalar" None (publicKey true scalar[..30])

let p256 () =
    let one = Array.zeroCreate<byte> 32
    one[31] <- 1uy
    let g = hex ("046b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296" +
                 "4fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5")
    equal "P-256 scalar one" (Some g) (publicKey false one)
    // RFC 6979 A.2.5, SHA-256 of "sample".
    let scalar = hex "c9afa9d845ba75166b5c215767b1d6934e50c3db36e89b127b8a622b120f6721"
    let point = hex ("0460fed4ba255a9d31c961eb74c6356d68c049b8923b61fa6ce669622e60f29fb6" +
                     "7903fe1008b8bc99a41ae9e95628bc64f2f1b20c2d7e9f5177a3c294d4462299")
    let signature = hex ("efd48b2aacb6a8fd1140dd9cd45e81d69d2c877b56aaf991c34d0ea84eaf3716" +
                         "f7cb1c942d657c41d436c7a1b6e29f65f3e900dbb9aff4064dc4ab2f843acda8")
    let digest = SHA256.HashData("sample"B)
    equal "P-256 public key" (Some point) (publicKey false scalar)
    equal "P-256 x coordinate" (Some point[1..32]) (derive false scalar g)
    check "P-256 signature" (verifyP256 point digest signature)
    check "P-256 short signature" (not (verifyP256 point digest signature[..62]))
    digest[0] <- digest[0] ^^^ 1uy
    check "P-256 changed digest" (not (verifyP256 point digest signature))
    equal "P-256 zero scalar" None (publicKey false (Array.zeroCreate 32))
    equal "P-256 oversized scalar" None (publicKey false (Array.create 32 0xffuy))
    equal "P-256 missing format byte" None (derive false scalar g[1..])
    equal "P-256 off-curve point" None (derive false scalar (Array.append [| 4uy |] (Array.zeroCreate 64)))

let rsa () =
    // Same public Wycheproof RSA-2048 signatures as os/crypto.fs, cryptoStRunVerify.
    let modulus = hex (
        "a2b451a07d0aa5f96e455671513550514a8a5b462ebef717094fa1fee82224e6" +
        "37f9746d3f7cafd31878d80325b6ef5a1700f65903b469429e89d6eac8845097" +
        "b5ab393189db92512ed8a7711a1253facd20f79c15e8247f3d3e42e46e48c98e" +
        "254a2fe9765313a03eff8f17e1a029397a1fa26a8dce26f490ed81299615d981" +
        "4c22da610428e09c7d9658594266f5c021d0fceca08d945a12be82de4d1ece6b" +
        "4c03145b5d3495d4ed5411eb878daf05fd7afc3e09ada0f1126422f590975a19" +
        "69816f48698bcbba1b4d9cae79d460d8f9f85e7975005d9bc22c4e5ac0f7c1a4" +
        "5d12569a62807d3b9a02e5a530e773066f453d1f5b4c2e9cf7820283f742b9d5")
    let pkcs = hex (
        "8a1b220cb2ab415dc760eb7f5bb10335a3cca269d7dbbf7d0962ba79f9cf7b43" +
        "a5fc09c99a1584f07403473d6c189a836897a5b6f8ea9fa22d601e6ba5f7411f" +
        "e27c638b81b1a22363583a80fce8c7df3e40fb51bd0e60d0a6653f79f3bcb7ec" +
        "3e9dc14cfb5b31ab1735bca692d50ac03f979dda92747c6430f8045efa3513ba" +
        "6e0ce3e9e35570e1c30c8ebe589b44192e1344ca83dfa576fc6fdc7bf1cd7cee" +
        "875b001c8c02ce8d602769e4bd9d241c4857182a0089a8b67644e73eef105c55" +
        "0efa47a40874289395ac0c4e02fd4ba98e130a4c2d1b95521c6af4a002ac3bdc" +
        "6e52122ae4c08cc3da1c896e059acbddec574ac0432f6103dd97273d8803c102")
    let pss = hex (
        "0658c68fe0895646056d9bca422a64fe48813b4e14f0c8c4122e56d345b6813d" +
        "c6286ffde014617e351c7af0a0d2c0f285def79cb734e1e055a25fa6fddc1c07" +
        "da17b4b235c637413b1849c24311fa72331f4c0458c364a4916de8619b884d7e" +
        "37288fad12926fc091f4851686a04fd0a504dbce3db370663a6ea6128fea86c2" +
        "ca94c63e0d34d7f2c845b5d71d9a5e544451f524a451acb85c49bba7864e0a34" +
        "a48613a819caf3dfd0d510c940f1df21c3373915be1f3509a557fa4d5a4e9f27" +
        "3e85467961133e2482c0907386454228fb0246638616fc31bbb6fa7c2361b803" +
        "5994eec69a923f4c0bb0ba8696dfe8b1400c2398d7b343fdf498b1116c8de602")
    let digest = hex "de47c9b27eb8d300dbb5f2c353e632c393262cf06340c4fa7f1b40c4cbd36f90"
    for isPss, signature in [ false, pkcs; true, pss ] do
        check "RSA signature" (verifyRsa isPss 3 modulus 65537 digest signature)
        check "RSA wrong padding" (not (verifyRsa (not isPss) 3 modulus 65537 digest signature))
        check "RSA wrong digest size" (not (verifyRsa isPss 4 modulus 65537 digest signature))
        check "RSA short signature" (not (verifyRsa isPss 3 modulus 65537 digest signature[1..]))
        signature[0] <- signature[0] ^^^ 1uy
        check "RSA changed signature" (not (verifyRsa isPss 3 modulus 65537 digest signature))

[<EntryPoint>]
let main _ =
    digests ()
    records ()
    x25519 ()
    p256 ()
    rsa ()
    printfn "Rbt.Crypto interop checks passed"
    0
