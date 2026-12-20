/// AES family tests.
module CryptoTest.TestsAes

open System
open System.Security.Cryptography
open CryptoTest.Native
open CryptoTest.Ref
open CryptoTest.Tests
open CryptoTest.Wycheproof
open Org.BouncyCastle.Crypto

let ctxSize = Rbt.Crypto.CodeGen.CryptoAes.AES_CTX_SIZE

// ---------------------------------------------------------------------------
// Reference helpers
// ---------------------------------------------------------------------------

let ecbRef (key: byte[]) (data: byte[]) (dec: bool) =
    use aes = Aes.Create()
    aes.Key <- key
    if dec then aes.DecryptEcb(data, PaddingMode.None) else aes.EncryptEcb(data, PaddingMode.None)

let ctrRef (key: byte[]) (ctr0: byte[]) (data: byte[]) =
    let ctr = Array.copy ctr0
    let out = Array.zeroCreate data.Length
    let mutable i = 0
    while i < data.Length do
        let ks = ecbRef key ctr false
        for j in 0 .. min 15 (data.Length - i - 1) do out.[i + j] <- data.[i + j] ^^^ ks.[j]
        let c = (uint32 ctr.[12] <<< 24) ||| (uint32 ctr.[13] <<< 16) ||| (uint32 ctr.[14] <<< 8) ||| uint32 ctr.[15]
        let c = c + 1u
        ctr.[12] <- byte (c >>> 24); ctr.[13] <- byte (c >>> 16); ctr.[14] <- byte (c >>> 8); ctr.[15] <- byte c
        i <- i + 16
    (out, ctr)

let gcmRef (key: byte[]) (iv: byte[]) (aad: byte[]) (pt: byte[]) (tagLen: int) =
    let c = Modes.GcmBlockCipher(Engines.AesEngine())
    c.Init(true, Parameters.AeadParameters(Parameters.KeyParameter(key), tagLen * 8, iv, aad))
    let out = Array.zeroCreate (c.GetOutputSize pt.Length)
    let n = c.ProcessBytes(pt, 0, pt.Length, out, 0)
    c.DoFinal(out, n) |> ignore
    (out.[0 .. pt.Length - 1], out.[pt.Length ..])

let cmacRef (key: byte[]) (msg: byte[]) =
    let c = Macs.CMac(Engines.AesEngine())
    c.Init(Parameters.KeyParameter(key))
    c.BlockUpdate(msg, 0, msg.Length)
    let o = Array.zeroCreate 16
    c.DoFinal(o, 0) |> ignore
    o

let wrapRef (key: byte[]) (data: byte[]) =
    let w = Engines.Rfc3394WrapEngine(Engines.AesEngine())
    w.Init(true, Parameters.KeyParameter(key))
    w.Wrap(data, 0, data.Length)

/// IEEE 1619 XTS from ECB (independent reference)
let xtsRef (k1: byte[]) (k2: byte[]) (tweak: byte[]) (data: byte[]) (dec: bool) =
    let mulA (t: byte[]) =
        let carry = t.[15] >>> 7
        for i in 15 .. -1 .. 1 do t.[i] <- (t.[i] <<< 1) ||| (t.[i - 1] >>> 7)
        t.[0] <- (t.[0] <<< 1) ^^^ (if carry = 1uy then 0x87uy else 0uy)
    let blk (t: byte[]) (x: byte[]) =
        let y = Array.map2 (^^^) x t
        Array.map2 (^^^) (ecbRef k1 y dec) t
    let t = ecbRef k2 tweak false
    let n = data.Length
    let out = Array.zeroCreate n
    let m = n / 16
    let r = n % 16
    let full = if r = 0 then m else m - 1
    for j in 0 .. full - 1 do
        Array.blit (blk t data.[16 * j .. 16 * j + 15]) 0 out (16 * j) 16
        mulA t
    if r <> 0 then
        let p = 16 * full
        if not dec then
            let cc = blk t data.[p .. p + 15]
            let pp = Array.append data.[p + 16 ..] cc.[r ..]
            Array.blit cc.[0 .. r - 1] 0 out (p + 16) r
            let t2 = Array.copy t
            mulA t2
            Array.blit (blk t2 pp) 0 out p 16
        else
            let t2 = Array.copy t
            mulA t2
            let pp = blk t2 data.[p .. p + 15]
            let cc = Array.append data.[p + 16 ..] pp.[r ..]
            Array.blit pp.[0 .. r - 1] 0 out (p + 16) r
            Array.blit (blk t cc) 0 out p 16
    out

// ---------------------------------------------------------------------------
// Wrappers around the routines
// ---------------------------------------------------------------------------

let withCtx (key: byte[]) feat (f: int64 -> 'a) : int64 * 'a =
    use k = buf key (rng.Next 16)
    use c = new Buf(ctxSize, rng.Next 16)
    let r = call "crypto_aes_init" [ c.Ptr; k.Ptr; int64 key.Length; feat ]
    let v = f c.Ptr
    k.Check(); c.Check()
    (r, v)

let ecb (key: byte[]) feat (data: byte[]) (dec: bool) =
    snd (withCtx key feat (fun ctx ->
        let (_, o) = withBufs [ data ] [ data.Length ] (fun i o ->
            call (if dec then "crypto_aes_ecb_decrypt" else "crypto_aes_ecb_encrypt") [ ctx; i.[0].Ptr; o.[0].Ptr; int64 (data.Length / 16); feat ])
        o.[0]))

let gcm (key: byte[]) feat (iv: byte[]) (aad: byte[]) (data: byte[]) (tag: byte[]) (tagLen: int) (dec: bool) =
    snd (withCtx key feat (fun ctx ->
        let (r, o) = withBufs [ iv; aad; data; tag ] [ data.Length; 16 ] (fun i o ->
            let tagPtr = if dec then i.[3].Ptr else o.[1].Ptr
            call (if dec then "crypto_aes_gcm_decrypt" else "crypto_aes_gcm_encrypt")
                [ ctx; i.[0].Ptr; int64 iv.Length; i.[1].Ptr; int64 aad.Length; i.[2].Ptr; o.[0].Ptr; int64 data.Length; tagPtr; int64 tagLen; feat ])
        (r, o.[0], o.[1].[0 .. tagLen - 1])))

let ccm (key: byte[]) feat (nonce: byte[]) (aad: byte[]) (data: byte[]) (tag: byte[]) (tagLen: int) (dec: bool) =
    snd (withCtx key feat (fun ctx ->
        let (r, o) = withBufs [ nonce; aad; data; tag ] [ data.Length; 16 ] (fun i o ->
            let tagPtr = if dec then i.[3].Ptr else o.[1].Ptr
            call (if dec then "crypto_aes_ccm_decrypt" else "crypto_aes_ccm_encrypt")
                [ ctx; i.[0].Ptr; int64 nonce.Length; i.[1].Ptr; int64 aad.Length; i.[2].Ptr; o.[0].Ptr; int64 data.Length; tagPtr; int64 tagLen; feat ])
        (r, o.[0], o.[1].[0 .. max 0 (tagLen - 1)])))

let xts (k1: byte[]) (k2: byte[]) feat (tweak: byte[]) (data: byte[]) (dec: bool) =
    snd (withCtx k1 feat (fun c1 ->
        snd (withCtx k2 feat (fun c2 ->
            let (r, o) = withBufs [ tweak; data ] [ data.Length ] (fun i o ->
                call (if dec then "crypto_aes_xts_decrypt" else "crypto_aes_xts_encrypt")
                    [ c1; c2; i.[0].Ptr; i.[1].Ptr; o.[0].Ptr; int64 data.Length; feat ])
            (r, o.[0])))))

let cmac (key: byte[]) feat (msg: byte[]) =
    snd (withCtx key feat (fun ctx ->
        let (_, o) = withBufs [ msg ] [ 16 ] (fun i o -> call "crypto_aes_cmac" [ ctx; o.[0].Ptr; i.[0].Ptr; int64 msg.Length; feat ])
        o.[0]))

let keywrap (key: byte[]) feat (data: byte[]) (unwrap: bool) =
    snd (withCtx key feat (fun ctx ->
        let outLen = if unwrap then max 1 (data.Length - 8) else data.Length + 8
        let (r, o) = withBufs [ data ] [ outLen ] (fun i o ->
            call (if unwrap then "crypto_aes_keyunwrap" else "crypto_aes_keywrap") [ ctx; o.[0].Ptr; i.[0].Ptr; int64 data.Length; feat ])
        (r, o.[0])))

let aesPaths () =
    [ yield ("soft", 0L)
      if hostFeat &&& 1L <> 0L then yield ("aesni", 1L)
      if hostFeat &&& 3L = 3L then yield ("aesni+clmul", 3L) ]

// ---------------------------------------------------------------------------

/// Reference S-box from the GF(2^8) inverse + affine map
let sboxRef =
    let mul (a: int) (b: int) =
        let mutable a = a
        let mutable b = b
        let mutable p = 0
        for _ in 0 .. 7 do
            if b &&& 1 <> 0 then p <- p ^^^ a
            let hi = a &&& 0x80
            a <- (a <<< 1) &&& 0xFF
            if hi <> 0 then a <- a ^^^ 0x1B
            b <- b >>> 1
        p
    Array.init 256 (fun x ->
        let inv = if x = 0 then 0 else (seq { 1 .. 255 } |> Seq.find (fun y -> mul x y = 1))
        let rotl (v: int) n = ((v <<< n) ||| (v >>> (8 - n))) &&& 0xFF
        inv ^^^ rotl inv 1 ^^^ rotl inv 2 ^^^ rotl inv 3 ^^^ rotl inv 4 ^^^ 0x63)

let testSboxCircuit () =
    // evaluate the circuit with uint64 lanes: bit i of q[k] = bit k of byte i (for 64 bytes at a time)
    let ops : Rbt.Crypto.CodeGen.CryptoAes.BitOps<uint64> = { Xor = (^^^); And = (&&&); Not = (~~~) }
    for inv in [ false; true ] do
        for blk in 0 .. 3 do
            let q = Array.init 8 (fun k -> Seq.fold (fun acc i -> acc ||| ((uint64 (((blk * 64 + i) >>> k) &&& 1)) <<< i)) 0UL [ 0 .. 63 ])
            let r = if inv then Rbt.Crypto.CodeGen.CryptoAes.invSboxCircuit ops q else Rbt.Crypto.CodeGen.CryptoAes.sboxCircuit ops q
            for i in 0 .. 63 do
                let x = blk * 64 + i
                let y = Seq.fold (fun acc k -> acc ||| (int ((r.[k] >>> i) &&& 1UL) <<< k)) 0 [ 0 .. 7 ]
                let exp = if inv then Array.findIndex ((=) x) sboxRef else sboxRef.[x]
                record (if inv then "AES inv S-box circuit" else "AES S-box circuit") "exhaustive vs GF inverse" "-" (y = exp)
                    (fun () -> sprintf "x=%02x got %02x exp %02x" x y exp)

let testAesBlock () =
    for (path, feat) in aesPaths () do
        let fips = [
            "000102030405060708090a0b0c0d0e0f", "69c4e0d86a7b0430d8cdb78070b4c55a"
            "000102030405060708090a0b0c0d0e0f1011121314151617", "dda97ca4864cdfe06eaf70a0ec0d7191"
            "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f", "8ea2b7ca516745bfeafc49904b496089" ]
        let pt = hex "00112233445566778899aabbccddeeff"
        for (k, c) in fips do
            let key = hex k
            expectBytes (sprintf "AES-%d" (key.Length * 8)) "FIPS 197 App. C" path "enc" (hex c) (ecb key feat pt false)
            expectBytes (sprintf "AES-%d" (key.Length * 8)) "FIPS 197 App. C" path "dec" pt (ecb key feat (hex c) true)
            let (r, _) = withCtx key feat (fun _ -> ())
            expectInt (sprintf "AES-%d" (key.Length * 8)) "FIPS 197 App. C" path "rounds" (int64 (key.Length / 4 + 6)) r
        let (r, _) = withCtx (Array.zeroCreate 20) feat (fun _ -> ())
        expectInt "AES" "bad key length" path "20 -> 0" 0L r
        for klen in [ 16; 24; 32 ] do
            let name = sprintf "AES-%d" (klen * 8)
            // CAVP KAT shapes: VarTxt and VarKey (every single-bit input), GFSbox-like random
            for bit in 0 .. 127 do
                let p = Array.zeroCreate 16
                p.[bit / 8] <- 0x80uy >>> (bit % 8)
                let key = Array.zeroCreate klen
                expectBytes name "CAVP KAT VarTxt (diff .NET)" path (sprintf "bit %d" bit) (ecbRef key p false) (ecb key feat p false)
            for bit in 0 .. klen * 8 - 1 do
                let key = Array.zeroCreate klen
                key.[bit / 8] <- 0x80uy >>> (bit % 8)
                let p = Array.zeroCreate 16
                let c = ecbRef key p false
                expectBytes name "CAVP KAT VarKey (diff .NET)" path (sprintf "bit %d" bit) c (ecb key feat p false)
                expectBytes name "CAVP KAT VarKey (diff .NET)" path (sprintf "dec bit %d" bit) p (ecb key feat c true)
            // CAVP Monte Carlo (ECB encrypt, AESAVS 6.4.1) computed by both implementations
            let mct (encf: byte[] -> byte[] -> byte[]) =
                let mutable key = Array.init klen byte
                let mutable p = Array.init 16 (fun i -> byte (i * 7))
                let results = Collections.Generic.List<byte[]>()
                for _ in 0 .. 9 do
                    let mutable cPrev = Array.zeroCreate 16
                    let mutable c = Array.zeroCreate 16
                    for j in 0 .. 999 do
                        let pIn = if j = 0 then p else cPrev
                        let cNew = encf key (if j = 0 then p else c)
                        cPrev <- c
                        c <- cNew
                        ignore pIn
                    results.Add c
                    let kx =
                        match klen with
                        | 16 -> c
                        | 24 -> Array.append cPrev.[8 ..] c
                        | _ -> Array.append cPrev c
                    key <- Array.map2 (^^^) key kx
                    p <- c
                results |> Seq.toList
            let mine = mct (fun k p -> ecb k feat p false)
            let refr = mct (fun k p -> ecbRef k p false)
            List.iter2 (fun (a: byte[]) b -> expectBytes name "CAVP MCT ECB (diff .NET)" path "mct" a b) refr mine
            // random multi-block ECB both directions
            for _ in 1 .. 60 do
                let key = randBytes klen
                let d = randBytes (16 * rng.Next(0, 13))
                expectBytes name "diff .NET ECB" path "enc" (ecbRef key d false) (ecb key feat d false)
                expectBytes name "diff .NET ECB" path "dec" (ecbRef key d true) (ecb key feat d true)

let testModes () =
    for (path, feat) in aesPaths () do
        for klen in [ 16; 24; 32 ] do
            let name = sprintf "AES-%d" (klen * 8)
            // CTR
            for _ in 1 .. 60 do
                let key = randBytes klen
                let ctr = randBytes 16
                if rng.Next 4 = 0 then (ctr.[12] <- 0xffuy; ctr.[13] <- 0xffuy; ctr.[14] <- 0xffuy; ctr.[15] <- byte (0xff - rng.Next 3))
                let d = randBytes (rng.Next 300)
                let (expOut, expCtr) = ctrRef key ctr d
                let (_, (out, ctrAfter)) =
                    withCtx key feat (fun ctx ->
                        let (_, o) = withBufs [ ctr; d ] [ max 1 d.Length; 16 ] (fun i o ->
                            call "crypto_aes_ctr" [ ctx; i.[0].Ptr; i.[1].Ptr; o.[0].Ptr; int64 d.Length; feat ] |> ignore
                            o.[1].Write(i.[0].Read()); 0L)
                        (o.[0].[0 .. d.Length - 1], o.[1]))
                expectBytes (name + "-CTR") "diff .NET (ECB-built)" path (sprintf "len %d" d.Length) expOut out
                expectBytes (name + "-CTR") "diff .NET (ECB-built)" path "counter" expCtr ctrAfter
            // CBC
            for _ in 1 .. 40 do
                let key = randBytes klen
                let iv = randBytes 16
                let d = randBytes (16 * rng.Next(0, 10))
                use aes = Aes.Create()
                aes.Key <- key
                let expC = aes.EncryptCbc(d, iv, PaddingMode.None)
                let (_, (c, p)) =
                    withCtx key feat (fun ctx ->
                        let (_, o) = withBufs [ iv; d ] [ max 1 d.Length; 16 ] (fun i o ->
                            call "crypto_aes_cbc_encrypt" [ ctx; i.[0].Ptr; i.[1].Ptr; o.[0].Ptr; int64 (d.Length / 16); feat ])
                        let c = o.[0].[0 .. d.Length - 1]
                        let (_, o2) = withBufs [ iv; c ] [ max 1 d.Length ] (fun i o ->
                            call "crypto_aes_cbc_decrypt" [ ctx; i.[0].Ptr; i.[1].Ptr; o.[0].Ptr; int64 (d.Length / 16); feat ])
                        (c, o2.[0].[0 .. d.Length - 1]))
                expectBytes (name + "-CBC") "diff .NET" path "enc" expC c
                expectBytes (name + "-CBC") "diff .NET" path "dec" d p

let testGcm () =
    for (path, feat) in aesPaths () do
        // McGrew-Viega / NIST GCM spec test cases 1-4 (AES-128)
        let k0 = Array.zeroCreate 16
        let (_, c1, t1) = gcm k0 feat (Array.zeroCreate 12) [||] [||] [||] 16 false
        expectBytes "AES-GCM" "NIST GCM spec TC1-4" path "TC1 tag" (hex "58e2fccefa7e3061367f1d57a4e7455a") t1
        let (_, c2, t2) = gcm k0 feat (Array.zeroCreate 12) [||] (Array.zeroCreate 16) [||] 16 false
        expectBytes "AES-GCM" "NIST GCM spec TC1-4" path "TC2 ct" (hex "0388dace60b6a392f328c2b971b2fe78") c2
        expectBytes "AES-GCM" "NIST GCM spec TC1-4" path "TC2 tag" (hex "ab6e47d42cec13bdf53a67b21257bddf") t2
        let k3 = hex "feffe9928665731c6d6a8f9467308308"
        let p3 = hex "d9313225f88406e5a55909c5aff5269a86a7a9531534f7da2e4c303d8a318a721c3c0c95956809532fcf0e2449a6b525b16aedf5aa0de657ba637b391aafd255"
        let iv3 = hex "cafebabefacedbaddecaf888"
        let (_, c3, t3) = gcm k3 feat iv3 [||] p3 [||] 16 false
        expectBytes "AES-GCM" "NIST GCM spec TC1-4" path "TC3 ct"
            (hex "42831ec2217774244b7221b784d0d49ce3aa212f2c02a4e035c17e2329aca12e21d514b25466931c7d8f6a5aac84aa051ba30b396a0aac973d58e091473f5985") c3
        expectBytes "AES-GCM" "NIST GCM spec TC1-4" path "TC3 tag" (hex "4d5c2af327cd64a62cf35abd2ba6fab4") t3
        let a4 = hex "feedfacedeadbeeffeedfacedeadbeefabaddad2"
        let (_, _, t4) = gcm k3 feat iv3 a4 p3.[0 .. 59] [||] 16 false
        expectBytes "AES-GCM" "NIST GCM spec TC1-4" path "TC4 tag" (hex "5bc94fbc3221a5db94fae95ae7121a47") t4
        // differential vs BouncyCastle (any IV length, any tag length 4..16)
        for _ in 1 .. 150 do
            let klen = [| 16; 24; 32 |].[rng.Next 3]
            let key = randBytes klen
            let iv = randBytes (if rng.Next 3 = 0 then rng.Next(1, 40) else 12)
            let aad = randBytes (rng.Next 70)
            let p = randBytes (rng.Next 300)
            let tl = if rng.Next 3 = 0 then rng.Next(4, 17) else 16
            let (ec, et) = gcmRef key iv aad p tl
            let (r, c, t) = gcm key feat iv aad p [||] tl false
            expectBytes "AES-GCM" "diff BouncyCastle" path "ct" ec c
            expectBytes "AES-GCM" "diff BouncyCastle" path "tag" et t
            let (r2, p2, _) = gcm key feat iv aad c t tl true
            expectBytes "AES-GCM" "diff BouncyCastle" path "dec" p p2
            expectInt "AES-GCM" "diff BouncyCastle" path "dec ok" 1L r2
            if p.Length > 0 then
                let bad = Array.copy t
                bad.[rng.Next tl] <- bad.[rng.Next tl] ^^^ 1uy
                let bad = if bad = t then (let b = Array.copy t in b.[0] <- b.[0] ^^^ 0x80uy; b) else bad
                let (r3, p3, _) = gcm key feat iv aad c bad tl true
                expectInt "AES-GCM" "tamper rejects" path "bad tag" 0L r3
                record "AES-GCM" "tamper rejects" path (p3 |> Array.forall ((=) 0uy)) (fun () -> "plaintext not wiped")
        // Wycheproof
        for t in load "aes_gcm_test.json" do
            let key = hexOf t.T "key"
            let iv = hexOf t.T "iv"
            let aad = hexOf t.T "aad"
            let msg = hexOf t.T "msg"
            let ct = hexOf t.T "ct"
            let tag = hexOf t.T "tag"
            let tl = intOf t.Group "tagSize" / 8
            if iv.Length = 0 then
                let (_, (r0, _)) = withCtx key feat (fun ctx ->
                                     withBufs [ [| 0uy |]; aad; ct; tag ] [ max 1 ct.Length ] (fun i o ->
                                         call "crypto_aes_gcm_decrypt" [ ctx; i.[0].Ptr; 0L; i.[1].Ptr; int64 aad.Length; i.[2].Ptr; o.[0].Ptr; int64 ct.Length; i.[3].Ptr; int64 tl; feat ]))
                expectInt "AES-GCM" "Wycheproof" path (sprintf "tc %d empty iv" t.Id) 0L r0
            else
                let (r, p, _) = gcm key feat iv aad ct tag tl true
                if t.Result = "invalid" then expectInt "AES-GCM" "Wycheproof" path (sprintf "tc %d invalid" t.Id) 0L r
                else
                    expectInt "AES-GCM" "Wycheproof" path (sprintf "tc %d" t.Id) 1L r
                    expectBytes "AES-GCM" "Wycheproof" path (sprintf "tc %d pt" t.Id) msg p
                    let (_, c, tg) = gcm key feat iv aad msg [||] tl false
                    expectBytes "AES-GCM" "Wycheproof" path (sprintf "tc %d ct" t.Id) ct c
                    expectBytes "AES-GCM" "Wycheproof" path (sprintf "tc %d tag" t.Id) tag tg

let testCcm () =
    for (path, feat) in aesPaths () do
        // RFC 3610 packet vector #1
        let key = hex "C0C1C2C3C4C5C6C7C8C9CACBCCCDCECF"
        let nonce = hex "00000003020100A0A1A2A3A4A5"
        let pkt = hex "000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E"
        let (r, c, t) = ccm key feat nonce pkt.[0 .. 7] pkt.[8 ..] [||] 8 false
        expectBytes "AES-CCM" "RFC 3610 #1" path "ct||tag" (hex "0001020304050607588C979A61C663D2F066D0C2C0F989806D5F6B61DAC38417E8D12CFDF926E0") (Array.concat [ pkt.[0 .. 7]; c; t ])
        expectInt "AES-CCM" "RFC 3610 #1" path "ret" 1L r
        // IEEE 802.11 CCMP uses 13-byte nonce, 8-byte MIC (16 for CCMP-256): covered by the differential below
        for _ in 1 .. 150 do
            let klen = [| 16; 24; 32 |].[rng.Next 3]
            let key = randBytes klen
            let nl = rng.Next(7, 14)
            let tl = 2 * rng.Next(2, 9)
            let nonce = randBytes nl
            let aad = randBytes (if rng.Next 8 = 0 then 0xFF00 + rng.Next 300 else rng.Next 60)
            let p = randBytes (rng.Next 300)
            use ref = new AesCcm(key)
            let ec = Array.zeroCreate p.Length
            let et = Array.zeroCreate tl
            ref.Encrypt(nonce, p, ec, et, aad)
            let (r, c, t) = ccm key feat nonce aad p [||] tl false
            expectBytes "AES-CCM" "diff .NET AesCcm" path "ct" ec c
            expectBytes "AES-CCM" "diff .NET AesCcm" path "tag" et t
            expectInt "AES-CCM" "diff .NET AesCcm" path "ret" 1L r
            let (r2, p2, _) = ccm key feat nonce aad c t tl true
            expectBytes "AES-CCM" "diff .NET AesCcm" path "dec" p p2
            expectInt "AES-CCM" "diff .NET AesCcm" path "dec ok" 1L r2
            let bad = Array.copy t
            bad.[0] <- bad.[0] ^^^ 4uy
            let (r3, _, _) = ccm key feat nonce aad c bad tl true
            expectInt "AES-CCM" "tamper rejects" path "bad tag" 0L r3
        for t in load "aes_ccm_test.json" do
            let key = hexOf t.T "key"
            let iv = hexOf t.T "iv"
            let aad = hexOf t.T "aad"
            let msg = hexOf t.T "msg"
            let ct = hexOf t.T "ct"
            let tag = hexOf t.T "tag"
            let tl = intOf t.Group "tagSize" / 8
            let (r, p, _) = ccm key feat iv aad ct tag tl true
            if t.Result = "invalid" then expectInt "AES-CCM" "Wycheproof" path (sprintf "tc %d invalid" t.Id) 0L r
            else
                expectInt "AES-CCM" "Wycheproof" path (sprintf "tc %d" t.Id) 1L r
                expectBytes "AES-CCM" "Wycheproof" path (sprintf "tc %d pt" t.Id) msg p
                let (_, c, tg) = ccm key feat iv aad msg [||] tl false
                expectBytes "AES-CCM" "Wycheproof" path (sprintf "tc %d ct" t.Id) ct c
                expectBytes "AES-CCM" "Wycheproof" path (sprintf "tc %d tag" t.Id) tag tg

let testXts () =
    for (path, feat) in aesPaths () do
        let le (v: int64) = Array.append (BitConverter.GetBytes v) (Array.zeroCreate 8)
        let ieee = [
            "00000000000000000000000000000000", "00000000000000000000000000000000", 0L,
              String.replicate 32 "00", "917cf69ebd68b2ec9b9fe9a3eadda692cd43d2f59598ed858c02c2652fbf922e"
            "11111111111111111111111111111111", "22222222222222222222222222222222", 0x3333333333L,
              String.replicate 32 "44", "c454185e6a16936e39334038acef838bfb186fff7480adc4289382ecd6d394f0"
            "fffefdfcfbfaf9f8f7f6f5f4f3f2f1f0", "22222222222222222222222222222222", 0x3333333333L,
              String.replicate 32 "44", "af85336b597afc1a900b2eb21ec949d292df4c047e0b21532186a5971a227a89"
            "fffefdfcfbfaf9f8f7f6f5f4f3f2f1f0", "bfbebdbcbbbab9b8b7b6b5b4b3b2b1b0", 0x123456789aL,
              "000102030405060708090a0b0c0d0e0f10", "6c1625db4671522d3d7599601de7ca09ed" ]
        for (k1, k2, sn, p, c) in ieee do
            let (r, got) = xts (hex k1) (hex k2) feat (le sn) (hex p) false
            expectBytes "AES-128-XTS" "IEEE 1619 vectors" path (sprintf "sn %x" sn) (hex c) got
            expectBytes "AES-128-XTS" "IEEE 1619 vectors" path (sprintf "sn %x dec" sn) (hex p) (snd (xts (hex k1) (hex k2) feat (le sn) (hex c) true))
            ignore r
        for _ in 1 .. 150 do
            let klen = [| 16; 32 |].[rng.Next 2]
            let k1 = randBytes klen
            let k2 = randBytes klen
            let tw = randBytes 16
            let d = randBytes (rng.Next(16, 300))
            let name = sprintf "AES-%d-XTS" (klen * 8)
            let (r, c) = xts k1 k2 feat tw d false
            expectBytes name "diff ECB-built ref" path (sprintf "len %d" d.Length) (xtsRef k1 k2 tw d false) c
            expectInt name "diff ECB-built ref" path "ret" 1L r
            expectBytes name "diff ECB-built ref" path (sprintf "dec len %d" d.Length) d (snd (xts k1 k2 feat tw c true))
        let (r, _) = xts (randBytes 16) (randBytes 16) feat (randBytes 16) (randBytes 15) false
        expectInt "AES-128-XTS" "limit" path "len 15 -> 0" 0L r
        for t in load "aes_xts_test.json" do
            let key = hexOf t.T "key"
            let iv = hexOf t.T "iv"
            let tw = Array.append iv (Array.zeroCreate (16 - iv.Length))
            let msg = hexOf t.T "msg"
            let ct = hexOf t.T "ct"
            let h = key.Length / 2
            let name = sprintf "AES-%d-XTS" (h * 8)
            let (r, c) = xts key.[0 .. h - 1] key.[h ..] feat tw msg false
            if t.Result = "invalid" then expectInt name "Wycheproof" path (sprintf "tc %d invalid" t.Id) 0L r
            else
                expectBytes name "Wycheproof" path (sprintf "tc %d" t.Id) ct c
                expectBytes name "Wycheproof" path (sprintf "tc %d dec" t.Id) msg (snd (xts key.[0 .. h - 1] key.[h ..] feat tw ct true))

let testCmac () =
    for (path, feat) in aesPaths () do
        let key = hex "2b7e151628aed2a6abf7158809cf4f3c"
        let m = hex "6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710"
        for (n, exp) in [ 0, "bb1d6929e95937287fa37d129b756746"; 16, "070a16b46b4d4144f79bdd9dd04a287c"
                          40, "dfa66747de9ae63030ca32611497c827"; 64, "51f0bebf7e3b9d92fc49741779363cfe" ] do
            expectBytes "AES-CMAC" "RFC 4493" path (sprintf "len %d" n) (hex exp) (cmac key feat m.[0 .. n - 1])
        for _ in 1 .. 200 do
            let klen = [| 16; 24; 32 |].[rng.Next 3]
            let k = randBytes klen
            let d = randBytes (rng.Next 200)
            expectBytes "AES-CMAC" "diff BouncyCastle" path (sprintf "len %d" d.Length) (cmacRef k d) (cmac k feat d)
        for t in load "aes_cmac_test.json" do
            let key = hexOf t.T "key"
            let msg = hexOf t.T "msg"
            let tag = hexOf t.T "tag"
            let tl = intOf t.Group "tagSize" / 8
            if key.Length = 16 || key.Length = 24 || key.Length = 32 then
                let got = (cmac key feat msg).[0 .. tl - 1]
                record "AES-CMAC" "Wycheproof" path ((got = tag) = (t.Result <> "invalid")) (fun () -> sprintf "tc %d %s" t.Id t.Result)
            else
                let (r, _) = withCtx key feat (fun _ -> ())
                expectInt "AES-CMAC" "Wycheproof" path (sprintf "tc %d bad key" t.Id) 0L r

let testKeyWrap () =
    for (path, feat) in aesPaths () do
        let (r, w) = keywrap (hex "000102030405060708090A0B0C0D0E0F") feat (hex "00112233445566778899AABBCCDDEEFF") false
        expectBytes "AES-KW" "RFC 3394" path "4.1" (hex "1FA68B0A8112B447AEF34BD8FB5A7B829D3E862371D2CFE5") w
        expectInt "AES-KW" "RFC 3394" path "4.1 ret" 24L r
        let (_, w6) = keywrap (hex "000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F") feat
                             (hex "00112233445566778899AABBCCDDEEFF000102030405060708090A0B0C0D0E0F") false
        expectBytes "AES-KW" "RFC 3394" path "4.6" (hex "28C9F404C4B810F4CBCCB35CFB87F8263F5786E2D80ED326CBC7F0E71A99F43BFB988B9B7A02DD21") w6
        let (ru, u) = keywrap (hex "000102030405060708090A0B0C0D0E0F") feat (hex "1FA68B0A8112B447AEF34BD8FB5A7B829D3E862371D2CFE5") true
        expectBytes "AES-KW" "RFC 3394" path "4.1 unwrap" (hex "00112233445566778899AABBCCDDEEFF") u
        expectInt "AES-KW" "RFC 3394" path "4.1 unwrap ret" 16L ru
        for _ in 1 .. 100 do
            let klen = [| 16; 24; 32 |].[rng.Next 3]
            let k = randBytes klen
            let d = randBytes (8 * rng.Next(2, 9))
            let (_, w) = keywrap k feat d false
            expectBytes "AES-KW" "diff BouncyCastle" path "wrap" (wrapRef k d) w
            let (r, u) = keywrap k feat w true
            expectBytes "AES-KW" "diff BouncyCastle" path "unwrap" d u
            expectInt "AES-KW" "diff BouncyCastle" path "unwrap ret" (int64 d.Length) r
            let bad = Array.copy w
            bad.[rng.Next bad.Length] <- bad.[rng.Next bad.Length] ^^^ 0x10uy
            if bad <> w then
                let (r2, u2) = keywrap k feat bad true
                expectInt "AES-KW" "tamper rejects" path "bad" 0L r2
                record "AES-KW" "tamper rejects" path (u2 |> Array.forall ((=) 0uy)) (fun () -> "output not wiped")
        for t in load "aes_wrap_test.json" do
            let key = hexOf t.T "key"
            let msg = hexOf t.T "msg"
            let ct = hexOf t.T "ct"
            let (r, u) = keywrap key feat ct true
            if t.Result = "acceptable" then
                record "AES-KW" "Wycheproof" path (r = 0L || (r = int64 msg.Length && u.[0 .. msg.Length - 1] = msg)) (fun () -> sprintf "tc %d acceptable" t.Id)
            elif t.Result = "invalid" then expectInt "AES-KW" "Wycheproof" path (sprintf "tc %d invalid" t.Id) 0L r
            else
                expectInt "AES-KW" "Wycheproof" path (sprintf "tc %d" t.Id) (int64 msg.Length) r
                expectBytes "AES-KW" "Wycheproof" path (sprintf "tc %d pt" t.Id) msg u.[0 .. msg.Length - 1]
                let (_, w) = keywrap key feat msg false
                expectBytes "AES-KW" "Wycheproof" path (sprintf "tc %d wrap" t.Id) ct w

// ---------------------------------------------------------------------------
// Bit-sliced model (BearSSL aes_ct64 in plain F#) for unit-testing the pieces
// ---------------------------------------------------------------------------
module Ct64 =
    let ops : Rbt.Crypto.CodeGen.CryptoAes.BitOps<uint64> = { Xor = (^^^); And = (&&&); Not = (~~~) }
    let ortho (q: uint64[]) =
        let q = Array.copy q
        let sw (cl: uint64) (ch: uint64) s i j =
            let a, b = q.[i], q.[j]
            q.[i] <- (a &&& cl) ||| ((b &&& cl) <<< s)
            q.[j] <- ((a &&& ch) >>> s) ||| (b &&& ch)
        for (i, j) in [ 0, 1; 2, 3; 4, 5; 6, 7 ] do sw 0x5555555555555555UL 0xAAAAAAAAAAAAAAAAUL 1 i j
        for (i, j) in [ 0, 2; 1, 3; 4, 6; 5, 7 ] do sw 0x3333333333333333UL 0xCCCCCCCCCCCCCCCCUL 2 i j
        for (i, j) in [ 0, 4; 1, 5; 2, 6; 3, 7 ] do sw 0x0F0F0F0F0F0F0F0FUL 0xF0F0F0F0F0F0F0F0UL 4 i j
        q
    let interleaveIn (w: uint32[]) =
        let sp (x: uint32) =
            let x = uint64 x
            let x = (x ||| (x <<< 16)) &&& 0x0000FFFF0000FFFFUL
            (x ||| (x <<< 8)) &&& 0x00FF00FF00FF00FFUL
        let x = w |> Array.map sp
        (x.[0] ||| (x.[2] <<< 8), x.[1] ||| (x.[3] <<< 8))
    let load4 (b: byte[]) =
        let q = Array.zeroCreate 8
        for i in 0 .. 3 do
            let w = Array.init 4 (fun k -> BitConverter.ToUInt32(b, 16 * i + 4 * k))
            let (a, c) = interleaveIn w
            q.[i] <- a; q.[i + 4] <- c
        ortho q
    let ror (x: uint64) n = (x >>> n) ||| (x <<< (64 - n))
    let shiftRows (x: uint64) =
        (x &&& 0x000000000000FFFFUL) ||| ((x &&& 0x00000000FFF00000UL) >>> 4) ||| ((x &&& 0x00000000000F0000UL) <<< 12)
        ||| ((x &&& 0x0000FF0000000000UL) >>> 8) ||| ((x &&& 0x000000FF00000000UL) <<< 8)
        ||| ((x &&& 0xF000000000000000UL) >>> 12) ||| ((x &&& 0x0FFF000000000000UL) <<< 4)
    let mix (q: uint64[]) =
        let r = q |> Array.map (fun x -> ror x 16)
        let rot32 x = ror x 32
        [| q.[7] ^^^ r.[7] ^^^ r.[0] ^^^ rot32 (q.[0] ^^^ r.[0])
           q.[0] ^^^ r.[0] ^^^ q.[7] ^^^ r.[7] ^^^ r.[1] ^^^ rot32 (q.[1] ^^^ r.[1])
           q.[1] ^^^ r.[1] ^^^ r.[2] ^^^ rot32 (q.[2] ^^^ r.[2])
           q.[2] ^^^ r.[2] ^^^ q.[7] ^^^ r.[7] ^^^ r.[3] ^^^ rot32 (q.[3] ^^^ r.[3])
           q.[3] ^^^ r.[3] ^^^ q.[7] ^^^ r.[7] ^^^ r.[4] ^^^ rot32 (q.[4] ^^^ r.[4])
           q.[4] ^^^ r.[4] ^^^ r.[5] ^^^ rot32 (q.[5] ^^^ r.[5])
           q.[5] ^^^ r.[5] ^^^ r.[6] ^^^ rot32 (q.[6] ^^^ r.[6])
           q.[6] ^^^ r.[6] ^^^ r.[7] ^^^ rot32 (q.[7] ^^^ r.[7]) |]

let qOf (b: byte[]) = Array.init 8 (fun i -> BitConverter.ToUInt64(b, 8 * i))
let bytesOfQ (q: uint64[]) = q |> Array.collect BitConverter.GetBytes

let testCtPieces () =
    for _ in 1 .. 20 do
        let blocks = randBytes 64
        // load4 vs model
        let (_, o) = withBufs [ blocks ] [ 64 ] (fun i o -> call "aes_ct_load4" [ o.[0].Ptr; i.[0].Ptr ])
        expectBytes "AES ct pieces" "load4 vs model" "-" "load4" (bytesOfQ (Ct64.load4 blocks)) o.[0]
        let (_, o2) = withBufs [ o.[0] ] [ 64 ] (fun i o -> call "aes_ct_store4" [ o.[0].Ptr; i.[0].Ptr ])
        expectBytes "AES ct pieces" "store4(load4)" "-" "rt" blocks o2.[0]
        // round with zero key vs model
        let q = Ct64.load4 blocks
        let model = Ct64.mix (Rbt.Crypto.CodeGen.CryptoAes.sboxCircuit Ct64.ops q |> Array.map Ct64.shiftRows)
        let (_, o3) = withBufs [ Array.zeroCreate 64 ] [ 64 ] (fun i o ->
                        o.[0].Write(bytesOfQ q)
                        call "aes_ct_round" [ o.[0].Ptr; i.[0].Ptr ])
        expectBytes "AES ct pieces" "round vs model" "-" "round" (bytesOfQ model) o3.[0]
        let sb = Rbt.Crypto.CodeGen.CryptoAes.sboxCircuit Ct64.ops q
        let (_, o4) = withBufs [] [ 64 ] (fun _ o -> o.[0].Write(bytesOfQ q); call "aes_ct_sbox" [ o.[0].Ptr ])
        expectBytes "AES ct pieces" "sbox vs model" "-" "sbox" (bytesOfQ sb) o4.[0]
