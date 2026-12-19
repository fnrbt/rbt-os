// Standard host vectors through the linked native crypto routines.
module CryptoTest.TestsHost

open System
open CryptoTest.Native
open CryptoTest.Ref

let private input data = buf data 0

let private checkGuards (buffers: Buf list) =
    for b in buffers do b.Check()

type private Checks(gcPressure: bool) =
    let mutable passes = 0
    let mutable fails = 0

    let fail name detail =
        fails <- fails + 1
        eprintfn "FAIL %s: %s" name detail

    member _.Call name args =
        // Collect after the managed argument list has been allocated and the
        // native addresses captured. The guarded buffers are not in the GC heap.
        if gcPressure then GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking = true, compacting = true)
        Native.call name args

    member _.Bytes(name, expected: byte[], output: Buf) =
        let got = output.Read(expected.Length)
        if got = expected then passes <- passes + 1
        else fail name (sprintf "expected %s, got %s" (toHex expected) (toHex got))

    member _.Status(name, expected: int64, got: int64) =
        if got = expected then passes <- passes + 1
        else fail name (sprintf "expected %d, got %d" expected got)

    // These return values are mandatory in addition to the 35 counted checks.
    member _.RequireStatus(name, expected: int64, got: int64) =
        if got <> expected then fail name (sprintf "expected %d, got %d" expected got)

    member _.Finish(feat: int64) =
        printfn "crypto host: feat=%d pass=%d fail=%d" feat passes fails
        if passes = 35 && fails = 0 then 0 else 1

let private testHashes (c: Checks) feat =
    use data = input (ascii "abc")
    let digest alg name expected =
        use output = new Buf(Array.length expected, 0)
        let n = c.Call "crypto_hash" [ alg; output.Ptr; data.Ptr; int64 data.Len; feat ]
        if alg = 3L then c.RequireStatus("sha256 return length", 32L, n)
        c.Bytes(name, expected, output)
        output.Check()
    digest 3L "sha256 abc" (hex "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")
    digest 1L "sha1 abc" (hex "a9993e364706816aba3e25717850c26c9cd0d89d")
    digest 5L "sha512 abc" (hex "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f")
    data.Check()

    use key = input (Array.create 20 11uy)
    use msg = input (ascii "Hi There")
    use mac = new Buf(32, 0)
    c.Call "crypto_hmac" [ 3L; mac.Ptr; key.Ptr; 20L; msg.Ptr; 8L; feat ] |> ignore
    c.Bytes("hmac-sha256 rfc4231 1", hex "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7", mac)
    checkGuards [ key; msg; mac ]

    use password = input (ascii "password")
    use salt = input (ascii "salt")
    use derived = new Buf(20, 0)
    c.Call "crypto_pbkdf2" [ 1L; derived.Ptr; 20L; password.Ptr; 8L; salt.Ptr; 4L; 4096L; feat ] |> ignore
    c.Bytes("pbkdf2-sha1 rfc6070 4096", hex "4b007901b765489abead49d926f721d065a429c1", derived)
    checkGuards [ password; salt; derived ]

let private testAes (c: Checks) feat =
    use ctx = new Buf(1472, 0)
    use key = input (hex "000102030405060708090a0b0c0d0e0f")
    let plaintext = hex "00112233445566778899aabbccddeeff"
    use plain = input plaintext
    use cipher = new Buf(16, 0)
    use decrypted = new Buf(16, 0)
    c.Call "crypto_aes_init" [ ctx.Ptr; key.Ptr; 16L; feat ] |> ignore
    c.Call "crypto_aes_ecb_encrypt" [ ctx.Ptr; plain.Ptr; cipher.Ptr; 1L; feat ] |> ignore
    c.Bytes("aes-128 fips197", hex "69c4e0d86a7b0430d8cdb78070b4c55a", cipher)
    c.Call "crypto_aes_ecb_decrypt" [ ctx.Ptr; cipher.Ptr; decrypted.Ptr; 1L; feat ] |> ignore
    c.Bytes("aes-128 fips197 dec", plaintext, decrypted)
    checkGuards [ ctx; key; plain; cipher; decrypted ]

    use zero = input (Array.zeroCreate 16)
    use iv = input (Array.zeroCreate 12)
    use tag = new Buf(16, 0)
    c.Call "crypto_aes_init" [ ctx.Ptr; zero.Ptr; 16L; feat ] |> ignore
    c.Call "crypto_aes_gcm_encrypt" [ ctx.Ptr; iv.Ptr; 12L; iv.Ptr; 0L; zero.Ptr; cipher.Ptr; 16L; tag.Ptr; 16L; feat ] |> ignore
    c.Bytes("gcm tc2 ct", hex "0388dace60b6a392f328c2b971b2fe78", cipher)
    c.Bytes("gcm tc2 tag", hex "ab6e47d42cec13bdf53a67b21257bddf", tag)
    let ok = c.Call "crypto_aes_gcm_decrypt" [ ctx.Ptr; iv.Ptr; 12L; iv.Ptr; 0L; cipher.Ptr; decrypted.Ptr; 16L; tag.Ptr; 16L; feat ]
    c.RequireStatus("gcm dec ok", 1L, ok)
    checkGuards [ ctx; zero; iv; cipher; tag; decrypted ]

let private testChacha (c: Checks) =
    use key = input (hex "808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f")
    use nonce = input (hex "070000004041424344454647")
    use aad = input (hex "50515253c0c1c2c3c4c5c6c7")
    let msg = ascii "Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it."
    use plain = input msg
    use cipher = new Buf(msg.Length, 0)
    use tag = new Buf(16, 0)
    c.Call "crypto_chacha20_poly1305_encrypt" [ key.Ptr; nonce.Ptr; aad.Ptr; 12L; plain.Ptr; cipher.Ptr; int64 msg.Length; tag.Ptr ] |> ignore
    c.Bytes("chacha20-poly1305 ct", hex "d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d6
        3dbea45e8ca9671282fafb69da92728b1a71de0a9e060b2905d6a5b67ecd3b36
        92ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc
        3ff4def08e4b7a9de576d26586cec64b6116", cipher)
    c.Bytes("chacha20-poly1305 tag", hex "1ae10b594f09e26a7e902ecbd0600691", tag)
    checkGuards [ key; nonce; aad; plain; cipher; tag ]

let private testEc (c: Checks) feat =
    use xk = input (hex "77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a")
    use xo = new Buf(32, 0)
    c.Call "crypto_x25519_base" [ xo.Ptr; xk.Ptr ] |> ignore
    c.Bytes("x25519 rfc7748 6.1", hex "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a", xo)
    checkGuards [ xk; xo ]

    use pk = input (hex "0000000000000000000000000000000000000000000000000000000000000002")
    use po = new Buf(64, 0)
    c.Call "crypto_p256_base_mul" [ po.Ptr; pk.Ptr ] |> ignore
    c.Bytes("p256 2G", hex "7cf27b188d034f7e8a52380304b51ac3c08969e277f21b35a60b48fc4766997807775510db8ed040293d9ac69f7430dbba7dade63ce982299e04b79d227873d1", po)
    checkGuards [ pk; po ]

    use ek = input (hex "4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb")
    use em = input [| 0x72uy |]
    use es = new Buf(64, 0)
    c.Call "crypto_ed25519_sign" [ es.Ptr; ek.Ptr; em.Ptr; 1L; feat ] |> ignore
    c.Bytes("ed25519 rfc8032 test2", hex "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00", es)
    checkGuards [ ek; em; es ]

let private testVerify (c: Checks) feat =
    use sigEc = input (hex "2ba3a8be6b94d5ec80a6d9d1190a436effe50d85a1eee859b8cc6af9bd5c2e184cd60b855d442f5b3c7b11eb6c4e0ae7525fe710fab9aa7c77a67f79e6fadd76")
    use pub = input (hex "2927b10512bae3eddcfe467828128bad2903269919f7086069c8c4df6c732838c7787964eaac00e5921fb1498a60f4606766b3d9685001558d1a974e7341513e")
    use hash = input (hex "bb5a52f42f9c9261ed4361f59422a1e30036e7c32b270c8807a419feca605023")
    c.Status("ecdsa-p256 verify", 1L, c.Call "crypto_p256_ecdsa_verify" [ sigEc.Ptr; pub.Ptr; hash.Ptr; 32L ])
    checkGuards [ sigEc; pub; hash ]

    use modulus = input (hex "a2b451a07d0aa5f96e455671513550514a8a5b462ebef717094fa1fee82224e6
        37f9746d3f7cafd31878d80325b6ef5a1700f65903b469429e89d6eac8845097
        b5ab393189db92512ed8a7711a1253facd20f79c15e8247f3d3e42e46e48c98e
        254a2fe9765313a03eff8f17e1a029397a1fa26a8dce26f490ed81299615d981
        4c22da610428e09c7d9658594266f5c021d0fceca08d945a12be82de4d1ece6b
        4c03145b5d3495d4ed5411eb878daf05fd7afc3e09ada0f1126422f590975a19
        69816f48698bcbba1b4d9cae79d460d8f9f85e7975005d9bc22c4e5ac0f7c1a4
        5d12569a62807d3b9a02e5a530e773066f453d1f5b4c2e9cf7820283f742b9d5")
    use pkcs1 = input (hex "8a1b220cb2ab415dc760eb7f5bb10335a3cca269d7dbbf7d0962ba79f9cf7b43
        a5fc09c99a1584f07403473d6c189a836897a5b6f8ea9fa22d601e6ba5f7411f
        e27c638b81b1a22363583a80fce8c7df3e40fb51bd0e60d0a6653f79f3bcb7ec
        3e9dc14cfb5b31ab1735bca692d50ac03f979dda92747c6430f8045efa3513ba
        6e0ce3e9e35570e1c30c8ebe589b44192e1344ca83dfa576fc6fdc7bf1cd7cee
        875b001c8c02ce8d602769e4bd9d241c4857182a0089a8b67644e73eef105c55
        0efa47a40874289395ac0c4e02fd4ba98e130a4c2d1b95521c6af4a002ac3bdc
        6e52122ae4c08cc3da1c896e059acbddec574ac0432f6103dd97273d8803c102")
    use pss = input (hex "0658c68fe0895646056d9bca422a64fe48813b4e14f0c8c4122e56d345b6813d
        c6286ffde014617e351c7af0a0d2c0f285def79cb734e1e055a25fa6fddc1c07
        da17b4b235c637413b1849c24311fa72331f4c0458c364a4916de8619b884d7e
        37288fad12926fc091f4851686a04fd0a504dbce3db370663a6ea6128fea86c2
        ca94c63e0d34d7f2c845b5d71d9a5e544451f524a451acb85c49bba7864e0a34
        a48613a819caf3dfd0d510c940f1df21c3373915be1f3509a557fa4d5a4e9f27
        3e85467961133e2482c0907386454228fb0246638616fc31bbb6fa7c2361b803
        5994eec69a923f4c0bb0ba8696dfe8b1400c2398d7b343fdf498b1116c8de602")
    let digest = hex "de47c9b27eb8d300dbb5f2c353e632c393262cf06340c4fa7f1b40c4cbd36f90"
    let verify name test =
        hash.Write digest
        c.Status(name + " verify", 1L, test ())
        hash.WriteAt(0, [| digest.[0] ^^^ 1uy |])
        c.Status(name + " bad hash", 0L, test ())
    verify "rsa-2048 pkcs1" (fun () ->
        c.Call "crypto_rsa_pkcs1_verify" [ pkcs1.Ptr; 256L; modulus.Ptr; 256L; 65537L; hash.Ptr; 3L ])
    verify "rsa-2048 pss" (fun () ->
        c.Call "crypto_rsa_pss_verify" [ pss.Ptr; 256L; modulus.Ptr; 256L; 65537L; hash.Ptr; 3L; 3L; 32L; feat ])
    checkGuards [ modulus; pkcs1; pss; hash ]

let run gcPressure =
    let c = Checks(gcPressure)
    let hw = Tests.hostFeat
    for feat in [ 0L; hw ] do
        testHashes c feat
        testAes c feat
        testChacha c
    testEc c hw
    testVerify c 0L
    testVerify c hw
    c.Finish hw
