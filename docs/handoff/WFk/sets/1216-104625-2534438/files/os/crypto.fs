/// Crypto for OS code: thin wrappers over the crypto_* compiler intrinsics
/// (Crypto*.fs, x86-64 asm, constant time; see the userPrelude in Main.fs for
/// the argument lists) plus a boot self-test.
///
/// Rules (track C, approved by the coordinator):
/// - Contexts and key material live in caller-owned memory: a buf
///   (cryptoCtxNew/cryptoCtxFree) or the caller's stack. Never put keys in GC
///   heap objects: the copying collector would leave stale copies behind.
/// - cryptoCtxFree zeroes the buf before releasing it.
/// - No shared mutable state: the CPU feature mask is read with CPUID on
///   demand (cryptoFeatures ()); pass it (or 0 for the software paths) to
///   every call. No service proc: any proc may call these directly.
[<AutoOpen>]
module Crypto

let CRYPTO_SHA1 = 1
let CRYPTO_SHA224 = 2
let CRYPTO_SHA256 = 3
let CRYPTO_SHA384 = 4
let CRYPTO_SHA512 = 5
let CRYPTO_HASH_CTX = 224
let CRYPTO_HMAC_CTX = 448
let CRYPTO_AES_CTX = 1472
let CRYPTO_FEAT_AES = 1
let CRYPTO_FEAT_PCLMUL = 2
let CRYPTO_FEAT_SHA = 4
let CRYPTO_FEAT_RDRAND = 8
let CRYPTO_FEAT_RDSEED = 16

/// CPU feature mask for the crypto calls (CPUID; SIMD bits need SSSE3).
let cryptoFeatures () = cryptoCpuFeatures ()

/// New zeroed context/key buf of `bytes` (0 when out of memory).
let cryptoCtxNew (bytes: int) =
    let h = bufAlloc bytes
    if h <> 0 then bufFill h 0 (bufCap h) 0
    h

/// Zero a context/key buf and drop the caller's reference.
let cryptoCtxFree (h: int) =
    if h <> 0 then
        bufFill h 0 (bufCap h) 0
        bufRelease h

/// AES key schedule into a new context buf (keyLen 16/24/32); 0 on failure.
let cryptoAesKey (key: int) (keyLen: int) (feat: int) =
    let h = cryptoCtxNew CRYPTO_AES_CTX
    if h = 0 then 0
    elif cryptoAesInit (bufAddr h) key keyLen feat = 0 then
        cryptoCtxFree h
        0
    else h

/// Fill [out, out+len) from RDSEED (else RDRAND); 1 on success, 0 when the CPU has neither.
let cryptoRandom (out: int) (len: int) =
    let f = cryptoFeatures ()
    if f &&& CRYPTO_FEAT_RDSEED <> 0 then cryptoRandFill out len 1
    elif f &&& CRYPTO_FEAT_RDRAND <> 0 then cryptoRandFill out len 0
    else 0

// ---------------------------------------------------------------------------
// Boot self-test: standard vectors on the software paths (feat 0) and on the
// CPU's hardware paths; prints [CRYPTO] lines, panics on a mismatch.
// ---------------------------------------------------------------------------
let cryptoStFill (h: int) (off: int) (b: int[]) =
    for i in 0 .. b.Length - 1 do bufWr8 h (off + i) b.[i]

let cryptoStCheck (name: string) (feat: int) (h: int) (off: int) (exp: int[]) =
    let mutable bad = 0
    for i in 0 .. exp.Length - 1 do
        if bufRd8 h (off + i) <> exp.[i] then bad <- bad + 1
    if bad <> 0 then
        putS "[CRYPTO] FAIL "
        putS name
        putS " feat="
        putd feat
        nl ()
        1
    else 0

// Buffer layout inside one 8 KiB scratch buf
let cryptoStIn = 0
let cryptoStOut = 1024
let cryptoStKey = 2048
let cryptoStAux = 2304
let cryptoStCtx = 4096

let cryptoStRun (h: int) (feat: int) =
    let b = bufAddr h
    let mutable fails = 0
    cryptoStFill h cryptoStIn [| 97; 98; 99 |]
    cryptoHash 1 (b + cryptoStOut) (b + cryptoStIn) 3 feat |> ignore
    fails <- fails + cryptoStCheck "sha1 abc" feat h cryptoStOut [| 169; 153; 62; 54; 71; 6; 129; 106; 186; 62; 37; 113; 120; 80; 194; 108; 156; 208; 216; 157 |]
    cryptoHash 3 (b + cryptoStOut) (b + cryptoStIn) 3 feat |> ignore
    fails <- fails + cryptoStCheck "sha256 abc" feat h cryptoStOut [| 186; 120; 22; 191; 143; 1; 207; 234; 65; 65; 64; 222; 93; 174; 34; 35; 176; 3; 97; 163; 150; 23; 122; 156; 180; 16; 255; 97; 242; 0; 21; 173 |]
    cryptoHash 5 (b + cryptoStOut) (b + cryptoStIn) 3 feat |> ignore
    fails <- fails + cryptoStCheck "sha512 abc" feat h cryptoStOut [| 221; 175; 53; 161; 147; 97; 122; 186; 204; 65; 115; 73; 174; 32; 65; 49; 18; 230; 250; 78; 137; 169; 126; 162; 10; 158; 238; 230; 75; 85; 211; 154; 33; 146; 153; 42; 39; 79; 193; 168; 54; 186; 60; 35; 163; 254; 235; 189; 69; 77; 68; 35; 100; 60; 232; 14; 42; 154; 201; 79; 165; 76; 164; 159 |]
    cryptoStFill h cryptoStKey [| 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11 |]
    cryptoStFill h cryptoStIn [| 72; 105; 32; 84; 104; 101; 114; 101 |]
    cryptoHmac 3 (b + cryptoStOut) (b + cryptoStKey) 20 (b + cryptoStIn) 8 feat |> ignore
    fails <- fails + cryptoStCheck "hmac-sha256 rfc4231" feat h cryptoStOut [| 176; 52; 76; 97; 216; 219; 56; 83; 92; 168; 175; 206; 175; 11; 241; 43; 136; 29; 194; 0; 201; 131; 61; 167; 38; 233; 55; 108; 46; 50; 207; 247 |]
    cryptoStFill h cryptoStKey [| 112; 97; 115; 115; 119; 111; 114; 100 |]
    cryptoStFill h cryptoStIn [| 73; 69; 69; 69 |]
    let t0 = cpuRdtsc ()
    cryptoPbkdf2 1 (b + cryptoStOut) 32 (b + cryptoStKey) 8 (b + cryptoStIn) 4 4096 feat |> ignore
    let dt = cpuRdtsc () - t0
    fails <- fails + cryptoStCheck "pbkdf2-sha1 wpa psk" feat h cryptoStOut [| 244; 44; 111; 197; 45; 240; 235; 239; 158; 187; 75; 144; 179; 138; 95; 144; 46; 131; 254; 27; 19; 90; 112; 226; 58; 237; 118; 46; 151; 16; 161; 46 |]
    putS "[CRYPTO] pbkdf2-sha1 4096 (WPA PSK) feat="
    putd feat
    putS " tsc="
    putd dt
    if tscPerLapicX256 > 0 then
        putS " ~ms="
        putd ((dt * 256 / tscPerLapicX256) / 1000000)
    nl ()
    cryptoStFill h cryptoStKey [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15 |]
    cryptoStFill h cryptoStIn [| 0; 17; 34; 51; 68; 85; 102; 119; 136; 153; 170; 187; 204; 221; 238; 255 |]
    cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 16 feat |> ignore
    cryptoAesEcbEncrypt (b + cryptoStCtx) (b + cryptoStIn) (b + cryptoStOut) 1 feat |> ignore
    fails <- fails + cryptoStCheck "aes-128 fips197" feat h cryptoStOut [| 105; 196; 224; 216; 106; 123; 4; 48; 216; 205; 183; 128; 112; 180; 197; 90 |]
    cryptoAesEcbDecrypt (b + cryptoStCtx) (b + cryptoStOut) (b + cryptoStAux) 1 feat |> ignore
    fails <- fails + cryptoStCheck "aes-128 fips197 dec" feat h cryptoStAux [| 0; 17; 34; 51; 68; 85; 102; 119; 136; 153; 170; 187; 204; 221; 238; 255 |]
    bufFill h cryptoStKey 64 0
    bufFill h cryptoStIn 16 0
    cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 16 feat |> ignore
    cryptoAesGcmEncrypt (b + cryptoStCtx) (b + cryptoStKey + 32) 12 (b + cryptoStKey) 0 (b + cryptoStIn) (b + cryptoStOut) 16 (b + cryptoStAux) 16 feat |> ignore
    fails <- fails + cryptoStCheck "aes-gcm tc2 ct" feat h cryptoStOut [| 3; 136; 218; 206; 96; 182; 163; 146; 243; 40; 194; 185; 113; 178; 254; 120 |]
    fails <- fails + cryptoStCheck "aes-gcm tc2 tag" feat h cryptoStAux [| 171; 110; 71; 212; 44; 236; 19; 189; 245; 58; 103; 178; 18; 87; 189; 223 |]
    if cryptoAesGcmDecrypt (b + cryptoStCtx) (b + cryptoStKey + 32) 12 (b + cryptoStKey) 0 (b + cryptoStOut) (b + cryptoStIn) 16 (b + cryptoStAux) 16 feat <> 1 then fails <- fails + 1
    cryptoStFill h cryptoStKey [| 192; 193; 194; 195; 196; 197; 198; 199; 200; 201; 202; 203; 204; 205; 206; 207 |]
    cryptoStFill h (cryptoStKey + 32) [| 0; 0; 0; 3; 2; 1; 0; 160; 161; 162; 163; 164; 165 |]
    cryptoStFill h cryptoStIn [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15; 16; 17; 18; 19; 20; 21; 22; 23; 24; 25; 26; 27; 28; 29; 30 |]
    cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 16 feat |> ignore
    cryptoAesCcmEncrypt (b + cryptoStCtx) (b + cryptoStKey + 32) 13 (b + cryptoStIn) 8 (b + cryptoStIn + 8) (b + cryptoStOut) 23 (b + cryptoStAux) 8 feat |> ignore
    fails <- fails + cryptoStCheck "aes-ccm rfc3610 ct" feat h cryptoStOut [| 88; 140; 151; 154; 97; 198; 99; 210; 240; 102; 208; 194; 192; 249; 137; 128; 109; 95; 107; 97; 218; 195; 132 |]
    fails <- fails + cryptoStCheck "aes-ccm rfc3610 tag" feat h cryptoStAux [| 23; 232; 209; 44; 253; 249; 38; 224 |]
    cryptoStFill h cryptoStKey [| 43; 126; 21; 22; 40; 174; 210; 166; 171; 247; 21; 136; 9; 207; 79; 60 |]
    cryptoStFill h cryptoStIn [| 107; 193; 190; 226; 46; 64; 159; 150; 233; 61; 126; 17; 115; 147; 23; 42 |]
    cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 16 feat |> ignore
    cryptoAesCmac (b + cryptoStCtx) (b + cryptoStOut) (b + cryptoStIn) 16 feat |> ignore
    fails <- fails + cryptoStCheck "aes-cmac rfc4493" feat h cryptoStOut [| 7; 10; 22; 180; 107; 77; 65; 68; 247; 155; 221; 157; 208; 74; 40; 124 |]
    cryptoStFill h cryptoStKey [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15 |]
    cryptoStFill h cryptoStIn [| 0; 17; 34; 51; 68; 85; 102; 119; 136; 153; 170; 187; 204; 221; 238; 255 |]
    cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 16 feat |> ignore
    cryptoAesKeyWrap (b + cryptoStCtx) (b + cryptoStOut) (b + cryptoStIn) 16 feat |> ignore
    fails <- fails + cryptoStCheck "aes-kw rfc3394" feat h cryptoStOut [| 31; 166; 139; 10; 129; 18; 180; 71; 174; 243; 75; 216; 251; 90; 123; 130; 157; 62; 134; 35; 113; 210; 207; 229 |]
    if cryptoAesKeyUnwrap (b + cryptoStCtx) (b + cryptoStAux) (b + cryptoStOut) 24 feat <> 16 then fails <- fails + 1
    fails <- fails + cryptoStCheck "aes-kw rfc3394 unwrap" feat h cryptoStAux [| 0; 17; 34; 51; 68; 85; 102; 119; 136; 153; 170; 187; 204; 221; 238; 255 |]
    cryptoStFill h cryptoStKey [| 128; 129; 130; 131; 132; 133; 134; 135; 136; 137; 138; 139; 140; 141; 142; 143; 144; 145; 146; 147; 148; 149; 150; 151; 152; 153; 154; 155; 156; 157; 158; 159 |]
    cryptoStFill h (cryptoStKey + 32) [| 7; 0; 0; 0; 64; 65; 66; 67; 68; 69; 70; 71 |]
    cryptoStFill h (cryptoStKey + 64) [| 80; 81; 82; 83; 192; 193; 194; 195; 196; 197; 198; 199 |]
    cryptoStFill h cryptoStIn [| 76; 97; 100; 105; 101; 115; 32; 97; 110; 100; 32; 71; 101; 110; 116; 108; 101; 109; 101; 110; 32; 111; 102; 32; 116; 104; 101; 32; 99; 108; 97; 115; 115; 32; 111; 102; 32; 39; 57; 57; 58; 32; 73; 102; 32; 73; 32; 99; 111; 117; 108; 100; 32; 111; 102; 102; 101; 114; 32; 121; 111; 117; 32; 111; 110; 108; 121; 32; 111; 110; 101; 32; 116; 105; 112; 32; 102; 111; 114; 32; 116; 104; 101; 32; 102; 117; 116; 117; 114; 101; 44; 32; 115; 117; 110; 115; 99; 114; 101; 101; 110; 32; 119; 111; 117; 108; 100; 32; 98; 101; 32; 105; 116; 46 |]
    cryptoChacha20Poly1305Encrypt (b + cryptoStKey) (b + cryptoStKey + 32) (b + cryptoStKey + 64) 12 (b + cryptoStIn) (b + cryptoStOut) 114 (b + cryptoStAux) |> ignore
    fails <- fails + cryptoStCheck "chacha20-poly1305 rfc8439 ct" feat h cryptoStOut [| 211; 26; 141; 52; 100; 142; 96; 219; 123; 134; 175; 188; 83; 239; 126; 194; 164; 173; 237; 81; 41; 110; 8; 254; 169; 226; 181; 167; 54; 238; 98; 214; 61; 190; 164; 94; 140; 169; 103; 18; 130; 250; 251; 105; 218; 146; 114; 139; 26; 113; 222; 10; 158; 6; 11; 41; 5; 214; 165; 182; 126; 205; 59; 54; 146; 221; 189; 127; 45; 119; 139; 140; 152; 3; 174; 227; 40; 9; 27; 88; 250; 179; 36; 228; 250; 214; 117; 148; 85; 133; 128; 139; 72; 49; 215; 188; 63; 244; 222; 240; 142; 75; 122; 157; 229; 118; 210; 101; 134; 206; 198; 75; 97; 22 |]
    fails <- fails + cryptoStCheck "chacha20-poly1305 rfc8439 tag" feat h cryptoStAux [| 26; 225; 11; 89; 79; 9; 226; 106; 126; 144; 46; 203; 208; 96; 6; 145 |]
    fails

let cryptoStRunEc (h: int) (feat: int) =
    let b = bufAddr h
    let mutable fails = 0
    cryptoStFill h cryptoStKey [| 119; 7; 109; 10; 115; 24; 165; 125; 60; 22; 193; 114; 81; 178; 102; 69; 223; 76; 47; 135; 235; 192; 153; 42; 177; 119; 251; 165; 29; 185; 44; 42 |]
    if cryptoX25519Base (b + cryptoStOut) (b + cryptoStKey) <> 1 then fails <- fails + 1
    fails <- fails + cryptoStCheck "x25519 rfc7748 6.1" feat h cryptoStOut [| 133; 32; 240; 9; 137; 48; 167; 84; 116; 139; 125; 220; 180; 62; 247; 90; 13; 191; 58; 13; 38; 56; 26; 244; 235; 164; 169; 142; 170; 155; 78; 106 |]
    cryptoStFill h cryptoStKey [| 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 2 |]
    if cryptoP256BaseMul (b + cryptoStOut) (b + cryptoStKey) <> 1 then fails <- fails + 1
    fails <- fails + cryptoStCheck "p256 2G" feat h cryptoStOut [| 124; 242; 123; 24; 141; 3; 79; 126; 138; 82; 56; 3; 4; 181; 26; 195; 192; 137; 105; 226; 119; 242; 27; 53; 166; 11; 72; 252; 71; 102; 153; 120; 7; 119; 85; 16; 219; 142; 208; 64; 41; 61; 154; 198; 159; 116; 48; 219; 186; 125; 173; 230; 60; 233; 130; 41; 158; 4; 183; 157; 34; 120; 115; 209 |]
    cryptoStFill h cryptoStKey [| 76; 205; 8; 155; 40; 255; 150; 218; 157; 182; 195; 70; 236; 17; 78; 15; 91; 138; 49; 159; 53; 171; 166; 36; 218; 140; 246; 237; 79; 184; 166; 251 |]
    bufWr8 h cryptoStIn 0x72
    cryptoEd25519Sign (b + cryptoStOut) (b + cryptoStKey) (b + cryptoStIn) 1 feat |> ignore
    fails <- fails + cryptoStCheck "ed25519 rfc8032 test2" feat h cryptoStOut [| 146; 160; 9; 169; 240; 212; 202; 184; 114; 14; 130; 11; 95; 100; 37; 64; 162; 178; 123; 84; 22; 80; 63; 143; 179; 118; 34; 35; 235; 219; 105; 218; 8; 90; 193; 228; 62; 21; 153; 110; 69; 143; 54; 19; 208; 241; 29; 140; 56; 123; 46; 174; 180; 48; 42; 238; 176; 13; 41; 22; 18; 187; 12; 0 |]
    cryptoStFill h cryptoStAux [| 61; 64; 23; 195; 232; 67; 137; 90; 146; 183; 10; 167; 77; 27; 126; 188; 156; 152; 44; 207; 46; 196; 150; 140; 192; 205; 85; 241; 42; 244; 102; 12 |]
    if cryptoEd25519Verify (b + cryptoStOut) (b + cryptoStAux) (b + cryptoStIn) 1 feat <> 1 then fails <- fails + 1
    cryptoStFill h cryptoStKey [| 98; 121; 116; 101; 109; 101 |]
    cryptoStFill h (cryptoStKey + 16) [| 109; 101; 107; 109; 105; 116; 97; 115; 100; 105; 103; 111; 97; 116 |]
    cryptoStFill h (cryptoStKey + 32) [| 112; 115; 107; 52; 105; 110; 116; 101; 114; 110; 101; 116 |]
    cryptoStFill h (cryptoStKey + 48) [| 0; 9; 91; 102; 236; 30 |]
    cryptoStFill h (cryptoStKey + 56) [| 0; 11; 107; 217; 2; 70 |]
    if cryptoSaePt (b + cryptoStAux) (b + cryptoStKey) 6 (b + cryptoStKey + 16) 14 (b + cryptoStKey + 32) 12 feat <> 1 then fails <- fails + 1
    if cryptoSaePweH2e (b + cryptoStOut) (b + cryptoStAux) (b + cryptoStKey + 48) (b + cryptoStKey + 56) feat <> 1 then fails <- fails + 1
    fails <- fails + cryptoStCheck "sae h2e pwe 802.11 j.10" feat h cryptoStOut [| 201; 48; 73; 185; 230; 64; 0; 248; 72; 32; 22; 73; 233; 153; 242; 181; 194; 45; 234; 105; 181; 99; 44; 157; 244; 214; 51; 184; 170; 31; 108; 30; 115; 99; 78; 148; 181; 61; 130; 231; 56; 58; 141; 37; 129; 153; 217; 220; 26; 94; 232; 38; 157; 6; 3; 130; 204; 191; 51; 230; 20; 255; 89; 160 |]
    fails

let cryptoSelfTest () =
    let h = cryptoCtxNew 8192
    let hw = cryptoFeatures ()
    putS "[CRYPTO] features="
    putd hw
    nl ()
    let f0 = cryptoStRun h 0
    let f1 = if hw <> 0 then cryptoStRun h hw else 0
    let t0 = cpuRdtsc ()
    let f2 = cryptoStRunEc h hw
    putS "[CRYPTO] public-key vectors (x25519, p256, ed25519, sae h2e) tsc="
    putd (cpuRdtsc () - t0)
    nl ()
    cryptoCtxFree h
    if f0 + f1 + f2 = 0 then putS "[CRYPTO] self-test PASS\n"
    else
        putS "[CRYPTO] self-test FAIL\n"
        kernelPanic "crypto self-test failed (see [CRYPTO] lines)"

// ---------------------------------------------------------------------------
// Typed twins (track WF for C, per RC's int32 port rules): every address or
// buffer argument is a KPtr (os/addr.fs); lengths, algorithms, flags stay int.
// This is the only place the crypto intrinsics see a stripped KPtr; when the
// prelude flips to int64 address arguments, only these bodies change.
// ---------------------------------------------------------------------------
let cryptoCtEqK (a: KPtr) (b: KPtr) (len: int) : int = cryptoCtEq (int a) (int b) len
let cryptoRandFillK (out: KPtr) (len: int) (useSeed: int) : int = cryptoRandFill (int out) len useSeed
let cryptoHashK (alg: int) (out: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHash alg (int out) (int data) len feat
let cryptoHashInitK (ctx: KPtr) (alg: int) : int = cryptoHashInit (int ctx) alg
let cryptoHashUpdateK (ctx: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHashUpdate (int ctx) (int data) len feat
let cryptoHashFinalK (ctx: KPtr) (out: KPtr) (feat: int) : int = cryptoHashFinal (int ctx) (int out) feat
let cryptoHmacK (alg: int) (out: KPtr) (key: KPtr) (keyLen: int) (msg: KPtr) (msgLen: int) (feat: int) : int = cryptoHmac alg (int out) (int key) keyLen (int msg) msgLen feat
let cryptoHmacInitK (ctx: KPtr) (alg: int) (key: KPtr) (keyLen: int) (feat: int) : int = cryptoHmacInit (int ctx) alg (int key) keyLen feat
let cryptoHmacUpdateK (ctx: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHmacUpdate (int ctx) (int data) len feat
let cryptoHmacFinalK (ctx: KPtr) (out: KPtr) (feat: int) : int = cryptoHmacFinal (int ctx) (int out) feat
let cryptoHkdfExtractK (alg: int) (prk: KPtr) (salt: KPtr) (saltLen: int) (ikm: KPtr) (ikmLen: int) (feat: int) : int = cryptoHkdfExtract alg (int prk) (int salt) saltLen (int ikm) ikmLen feat
let cryptoHkdfExpandK (alg: int) (okm: KPtr) (okmLen: int) (prk: KPtr) (prkLen: int) (info: KPtr) (infoLen: int) (feat: int) : int = cryptoHkdfExpand alg (int okm) okmLen (int prk) prkLen (int info) infoLen feat
let cryptoPbkdf2K (alg: int) (out: KPtr) (outLen: int) (pass: KPtr) (passLen: int) (salt: KPtr) (saltLen: int) (iters: int) (feat: int) : int = cryptoPbkdf2 alg (int out) outLen (int pass) passLen (int salt) saltLen iters feat
let cryptoWlanPrfK (out: KPtr) (outLen: int) (key: KPtr) (keyLen: int) (label: KPtr) (labelLen: int) (data: KPtr) (dataLen: int) (feat: int) : int = cryptoWlanPrf (int out) outLen (int key) keyLen (int label) labelLen (int data) dataLen feat
let cryptoWlanKdfK (alg: int) (out: KPtr) (outBits: int) (key: KPtr) (keyLen: int) (label: KPtr) (labelLen: int) (context: KPtr) (contextLen: int) (feat: int) : int = cryptoWlanKdf alg (int out) outBits (int key) keyLen (int label) labelLen (int context) contextLen feat
let cryptoAesInitK (ctx: KPtr) (key: KPtr) (keyLen: int) (feat: int) : int = cryptoAesInit (int ctx) (int key) keyLen feat
let cryptoAesEcbEncryptK (ctx: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesEcbEncrypt (int ctx) (int inp) (int out) nblocks feat
let cryptoAesEcbDecryptK (ctx: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesEcbDecrypt (int ctx) (int inp) (int out) nblocks feat
let cryptoAesCtrK (ctx: KPtr) (ctr: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesCtr (int ctx) (int ctr) (int inp) (int out) len feat
let cryptoAesCbcEncryptK (ctx: KPtr) (iv: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesCbcEncrypt (int ctx) (int iv) (int inp) (int out) nblocks feat
let cryptoAesCbcDecryptK (ctx: KPtr) (iv: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesCbcDecrypt (int ctx) (int iv) (int inp) (int out) nblocks feat
let cryptoAesGcmEncryptK (ctx: KPtr) (iv: KPtr) (ivLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesGcmEncrypt (int ctx) (int iv) ivLen (int aad) aadLen (int inp) (int out) len (int tag) tagLen feat
let cryptoAesGcmDecryptK (ctx: KPtr) (iv: KPtr) (ivLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesGcmDecrypt (int ctx) (int iv) ivLen (int aad) aadLen (int inp) (int out) len (int tag) tagLen feat
let cryptoAesCcmEncryptK (ctx: KPtr) (nonce: KPtr) (nonceLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesCcmEncrypt (int ctx) (int nonce) nonceLen (int aad) aadLen (int inp) (int out) len (int tag) tagLen feat
let cryptoAesCcmDecryptK (ctx: KPtr) (nonce: KPtr) (nonceLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesCcmDecrypt (int ctx) (int nonce) nonceLen (int aad) aadLen (int inp) (int out) len (int tag) tagLen feat
let cryptoAesXtsEncryptK (ctx1: KPtr) (ctx2: KPtr) (tweak: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesXtsEncrypt (int ctx1) (int ctx2) (int tweak) (int inp) (int out) len feat
let cryptoAesXtsDecryptK (ctx1: KPtr) (ctx2: KPtr) (tweak: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesXtsDecrypt (int ctx1) (int ctx2) (int tweak) (int inp) (int out) len feat
let cryptoAesCmacK (ctx: KPtr) (out: KPtr) (msg: KPtr) (len: int) (feat: int) : int = cryptoAesCmac (int ctx) (int out) (int msg) len feat
let cryptoAesKeyWrapK (ctx: KPtr) (out: KPtr) (inp: KPtr) (inLen: int) (feat: int) : int = cryptoAesKeyWrap (int ctx) (int out) (int inp) inLen feat
let cryptoAesKeyUnwrapK (ctx: KPtr) (out: KPtr) (inp: KPtr) (inLen: int) (feat: int) : int = cryptoAesKeyUnwrap (int ctx) (int out) (int inp) inLen feat
let cryptoChacha20K (key: KPtr) (nonce: KPtr) (counter: int) (inp: KPtr) (out: KPtr) (len: int) : int = cryptoChacha20 (int key) (int nonce) counter (int inp) (int out) len
let cryptoPoly1305K (tag: KPtr) (key: KPtr) (msg: KPtr) (len: int) : int = cryptoPoly1305 (int tag) (int key) (int msg) len
let cryptoChacha20Poly1305EncryptK (key: KPtr) (nonce: KPtr) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) : int = cryptoChacha20Poly1305Encrypt (int key) (int nonce) (int aad) aadLen (int inp) (int out) len (int tag)
let cryptoChacha20Poly1305DecryptK (key: KPtr) (nonce: KPtr) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) : int = cryptoChacha20Poly1305Decrypt (int key) (int nonce) (int aad) aadLen (int inp) (int out) len (int tag)
let cryptoX25519K (out: KPtr) (scalar: KPtr) (u: KPtr) : int = cryptoX25519 (int out) (int scalar) (int u)
let cryptoX25519BaseK (out: KPtr) (scalar: KPtr) : int = cryptoX25519Base (int out) (int scalar)
let cryptoP256MulK (out: KPtr) (scalar: KPtr) (point: KPtr) : int = cryptoP256Mul (int out) (int scalar) (int point)
let cryptoP256BaseMulK (out: KPtr) (scalar: KPtr) : int = cryptoP256BaseMul (int out) (int scalar)
let cryptoP256AddK (out: KPtr) (p: KPtr) (q: KPtr) : int = cryptoP256Add (int out) (int p) (int q)
let cryptoP256NegK (out: KPtr) (p: KPtr) : int = cryptoP256Neg (int out) (int p)
let cryptoP256YFromXK (out: KPtr) (x: KPtr) (parity: int) : int = cryptoP256YFromX (int out) (int x) parity
let cryptoP256SswuK (out: KPtr) (u: KPtr) : int = cryptoP256Sswu (int out) (int u)
let cryptoP256ReduceK (out: KPtr) (inp: KPtr) (inLen: int) (which: int) : int = cryptoP256Reduce (int out) (int inp) inLen which
let cryptoP256ScalarAddK (out: KPtr) (a: KPtr) (b: KPtr) : int = cryptoP256ScalarAdd (int out) (int a) (int b)
let cryptoP256ScalarCheckK (s: KPtr) : int = cryptoP256ScalarCheck (int s)
let cryptoSaePweHnpK (out: KPtr) (pw: KPtr) (pwLen: int) (addr1: KPtr) (addr2: KPtr) (feat: int) : int = cryptoSaePweHnp (int out) (int pw) pwLen (int addr1) (int addr2) feat
let cryptoSaePtK (out: KPtr) (ssid: KPtr) (ssidLen: int) (pw: KPtr) (pwLen: int) (pwid: KPtr) (pwidLen: int) (feat: int) : int = cryptoSaePt (int out) (int ssid) ssidLen (int pw) pwLen (int pwid) pwidLen feat
let cryptoSaePweH2eK (out: KPtr) (pt: KPtr) (addr1: KPtr) (addr2: KPtr) (feat: int) : int = cryptoSaePweH2e (int out) (int pt) (int addr1) (int addr2) feat
let cryptoEd25519PubkeyK (pub: KPtr) (sk: KPtr) (feat: int) : int = cryptoEd25519Pubkey (int pub) (int sk) feat
let cryptoEd25519SignK (sigOut: KPtr) (sk: KPtr) (msg: KPtr) (len: int) (feat: int) : int = cryptoEd25519Sign (int sigOut) (int sk) (int msg) len feat
let cryptoEd25519VerifyK (sigIn: KPtr) (pub: KPtr) (msg: KPtr) (len: int) (feat: int) : int = cryptoEd25519Verify (int sigIn) (int pub) (int msg) len feat
