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

/// New zeroed context/key buf of `bytes` (bufH 0 when out of memory).
let cryptoCtxNew (bytes: int) : BufH =
    let h = bufH (bufAlloc bytes)
    if bufRaw h <> 0 then bufFill (bufRaw h) 0 (bufCap (bufRaw h)) 0
    h

/// Zero a context/key buf and drop the caller's reference.
let cryptoCtxFree (h: BufH) =
    if bufRaw h <> 0 then
        bufFill (bufRaw h) 0 (bufCap (bufRaw h)) 0
        bufRelease (bufRaw h)

/// AES key schedule into a new context buf (keyLen 16/24/32); bufH 0 on failure.
let cryptoAesKey (key: KPtr) (keyLen: int) (feat: int) : BufH =
    let h = cryptoCtxNew CRYPTO_AES_CTX
    if bufRaw h = 0 then h
    elif cryptoAesInit (kRaw (bufAddrK h)) (kRaw key) keyLen feat = 0 then
        cryptoCtxFree h
        bufH 0
    else h

/// Fill [out, out+len) from RDSEED (else RDRAND); 1 on success, 0 when the CPU has neither.
let cryptoRandom (out: KPtr) (len: int) =
    let f = cryptoFeatures ()
    if f &&& CRYPTO_FEAT_RDSEED <> 0 then cryptoRandFill (kRaw out) len 1
    elif f &&& CRYPTO_FEAT_RDRAND <> 0 then cryptoRandFill (kRaw out) len 0
    else 0

// ---------------------------------------------------------------------------
// Boot self-test: standard vectors on the software paths (feat 0) and on the
// CPU's hardware paths; prints [CRYPTO] lines, panics on a mismatch.
// ---------------------------------------------------------------------------
let cryptoStFill (h: BufH) (off: int<bytes>) (b: int[]) =
    let k = kAdd (bufAddrK h) off
    for i in 0 .. b.Length - 1 do kWr8 k (i * 1<bytes>) b.[i]

/// cryptoStFill at base + off (no +/- on unit-typed values: the offset goes through kAdd)
let cryptoStFillAt (h: BufH) (bas: int<bytes>) (off: int<bytes>) (b: int[]) =
    let k = kAdd (kAdd (bufAddrK h) bas) off
    for i in 0 .. b.Length - 1 do kWr8 k (i * 1<bytes>) b.[i]

let cryptoStCheck (name: string) (feat: int) (h: BufH) (off: int<bytes>) (exp: int[]) =
    let k = kAdd (bufAddrK h) off
    let mutable bad = 0
    for i in 0 .. exp.Length - 1 do
        if kRd8 k (i * 1<bytes>) <> exp.[i] then bad <- bad + 1
    if bad <> 0 then
        putS "[CRYPTO] FAIL "
        putS name
        putS " feat="
        putd feat
        nl ()
        1
    else 0

let cryptoStNote (name: string) (feat: int) =
    putS "[CRYPTO] FAIL "
    putS name
    putS " feat="
    putd feat
    nl ()
    1

// Buffer layout inside one 8 KiB scratch buf
let cryptoStIn = 0<bytes>
let cryptoStOut = 1024<bytes>
let cryptoStKey = 2048<bytes>
let cryptoStAux = 2304<bytes>
let cryptoStCtx = 4096<bytes>

let cryptoStRun (h: BufH) (feat: int) =
    let b = bufAddrK h
    let mutable fails = 0
    cryptoStFill h cryptoStIn [| 97; 98; 99 |]
    cryptoHash 1 (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStIn)) 3 feat |> ignore
    fails <- fails + cryptoStCheck "sha1 abc" feat h cryptoStOut [| 169; 153; 62; 54; 71; 6; 129; 106; 186; 62; 37; 113; 120; 80; 194; 108; 156; 208; 216; 157 |]
    cryptoHash 3 (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStIn)) 3 feat |> ignore
    fails <- fails + cryptoStCheck "sha256 abc" feat h cryptoStOut [| 186; 120; 22; 191; 143; 1; 207; 234; 65; 65; 64; 222; 93; 174; 34; 35; 176; 3; 97; 163; 150; 23; 122; 156; 180; 16; 255; 97; 242; 0; 21; 173 |]
    cryptoHash 5 (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStIn)) 3 feat |> ignore
    fails <- fails + cryptoStCheck "sha512 abc" feat h cryptoStOut [| 221; 175; 53; 161; 147; 97; 122; 186; 204; 65; 115; 73; 174; 32; 65; 49; 18; 230; 250; 78; 137; 169; 126; 162; 10; 158; 238; 230; 75; 85; 211; 154; 33; 146; 153; 42; 39; 79; 193; 168; 54; 186; 60; 35; 163; 254; 235; 189; 69; 77; 68; 35; 100; 60; 232; 14; 42; 154; 201; 79; 165; 76; 164; 159 |]
    cryptoStFill h cryptoStKey [| 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11 |]
    cryptoStFill h cryptoStIn [| 72; 105; 32; 84; 104; 101; 114; 101 |]
    cryptoHmac 3 (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStKey)) 20 (kRaw (kAdd b cryptoStIn)) 8 feat |> ignore
    fails <- fails + cryptoStCheck "hmac-sha256 rfc4231" feat h cryptoStOut [| 176; 52; 76; 97; 216; 219; 56; 83; 92; 168; 175; 206; 175; 11; 241; 43; 136; 29; 194; 0; 201; 131; 61; 167; 38; 233; 55; 108; 46; 50; 207; 247 |]
    cryptoStFill h cryptoStKey [| 112; 97; 115; 115; 119; 111; 114; 100 |]
    cryptoStFill h cryptoStIn [| 73; 69; 69; 69 |]
    let t0 = int64 (nowUs ())
    cryptoPbkdf2 1 (kRaw (kAdd b cryptoStOut)) 32 (kRaw (kAdd b cryptoStKey)) 8 (kRaw (kAdd b cryptoStIn)) 4 4096 feat |> ignore
    let dt = int64 (nowUs ()) - t0
    fails <- fails + cryptoStCheck "pbkdf2-sha1 wpa psk" feat h cryptoStOut [| 244; 44; 111; 197; 45; 240; 235; 239; 158; 187; 75; 144; 179; 138; 95; 144; 46; 131; 254; 27; 19; 90; 112; 226; 58; 237; 118; 46; 151; 16; 161; 46 |]
    putS "[CRYPTO] pbkdf2-sha1 4096 (WPA PSK) feat="
    putd feat
    putS " us="
    putd (int dt)
    nl ()
    cryptoStFill h cryptoStKey [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15 |]
    cryptoStFill h cryptoStIn [| 0; 17; 34; 51; 68; 85; 102; 119; 136; 153; 170; 187; 204; 221; 238; 255 |]
    cryptoAesInit (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStKey)) 16 feat |> ignore
    cryptoAesEcbEncrypt (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStIn)) (kRaw (kAdd b cryptoStOut)) 1 feat |> ignore
    fails <- fails + cryptoStCheck "aes-128 fips197" feat h cryptoStOut [| 105; 196; 224; 216; 106; 123; 4; 48; 216; 205; 183; 128; 112; 180; 197; 90 |]
    cryptoAesEcbDecrypt (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStAux)) 1 feat |> ignore
    fails <- fails + cryptoStCheck "aes-128 fips197 dec" feat h cryptoStAux [| 0; 17; 34; 51; 68; 85; 102; 119; 136; 153; 170; 187; 204; 221; 238; 255 |]
    kZero (kAdd (bufAddrK h) cryptoStKey) 64<bytes>
    kZero (kAdd (bufAddrK h) cryptoStIn) 16<bytes>
    cryptoAesInit (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStKey)) 16 feat |> ignore
    cryptoAesGcmEncrypt (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd (kAdd b cryptoStKey) 32<bytes>)) 12 (kRaw (kAdd b cryptoStKey)) 0 (kRaw (kAdd b cryptoStIn)) (kRaw (kAdd b cryptoStOut)) 16 (kRaw (kAdd b cryptoStAux)) 16 feat |> ignore
    fails <- fails + cryptoStCheck "aes-gcm tc2 ct" feat h cryptoStOut [| 3; 136; 218; 206; 96; 182; 163; 146; 243; 40; 194; 185; 113; 178; 254; 120 |]
    fails <- fails + cryptoStCheck "aes-gcm tc2 tag" feat h cryptoStAux [| 171; 110; 71; 212; 44; 236; 19; 189; 245; 58; 103; 178; 18; 87; 189; 223 |]
    if cryptoAesGcmDecrypt (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd (kAdd b cryptoStKey) 32<bytes>)) 12 (kRaw (kAdd b cryptoStKey)) 0 (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStIn)) 16 (kRaw (kAdd b cryptoStAux)) 16 feat <> 1 then fails <- fails + 1
    cryptoStFill h cryptoStKey [| 192; 193; 194; 195; 196; 197; 198; 199; 200; 201; 202; 203; 204; 205; 206; 207 |]
    cryptoStFillAt h cryptoStKey 32<bytes> [| 0; 0; 0; 3; 2; 1; 0; 160; 161; 162; 163; 164; 165 |]
    cryptoStFill h cryptoStIn [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15; 16; 17; 18; 19; 20; 21; 22; 23; 24; 25; 26; 27; 28; 29; 30 |]
    cryptoAesInit (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStKey)) 16 feat |> ignore
    cryptoAesCcmEncrypt (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd (kAdd b cryptoStKey) 32<bytes>)) 13 (kRaw (kAdd b cryptoStIn)) 8 (kRaw (kAdd (kAdd b cryptoStIn) 8<bytes>)) (kRaw (kAdd b cryptoStOut)) 23 (kRaw (kAdd b cryptoStAux)) 8 feat |> ignore
    fails <- fails + cryptoStCheck "aes-ccm rfc3610 ct" feat h cryptoStOut [| 88; 140; 151; 154; 97; 198; 99; 210; 240; 102; 208; 194; 192; 249; 137; 128; 109; 95; 107; 97; 218; 195; 132 |]
    fails <- fails + cryptoStCheck "aes-ccm rfc3610 tag" feat h cryptoStAux [| 23; 232; 209; 44; 253; 249; 38; 224 |]
    cryptoStFill h cryptoStKey [| 43; 126; 21; 22; 40; 174; 210; 166; 171; 247; 21; 136; 9; 207; 79; 60 |]
    cryptoStFill h cryptoStIn [| 107; 193; 190; 226; 46; 64; 159; 150; 233; 61; 126; 17; 115; 147; 23; 42 |]
    cryptoAesInit (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStKey)) 16 feat |> ignore
    cryptoAesCmac (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStIn)) 16 feat |> ignore
    fails <- fails + cryptoStCheck "aes-cmac rfc4493" feat h cryptoStOut [| 7; 10; 22; 180; 107; 77; 65; 68; 247; 155; 221; 157; 208; 74; 40; 124 |]
    cryptoStFill h cryptoStKey [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15 |]
    cryptoStFill h cryptoStIn [| 0; 17; 34; 51; 68; 85; 102; 119; 136; 153; 170; 187; 204; 221; 238; 255 |]
    cryptoAesInit (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStKey)) 16 feat |> ignore
    cryptoAesKeyWrap (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStIn)) 16 feat |> ignore
    fails <- fails + cryptoStCheck "aes-kw rfc3394" feat h cryptoStOut [| 31; 166; 139; 10; 129; 18; 180; 71; 174; 243; 75; 216; 251; 90; 123; 130; 157; 62; 134; 35; 113; 210; 207; 229 |]
    if cryptoAesKeyUnwrap (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStAux)) (kRaw (kAdd b cryptoStOut)) 24 feat <> 16 then fails <- fails + 1
    fails <- fails + cryptoStCheck "aes-kw rfc3394 unwrap" feat h cryptoStAux [| 0; 17; 34; 51; 68; 85; 102; 119; 136; 153; 170; 187; 204; 221; 238; 255 |]
    cryptoStFill h cryptoStKey [| 128; 129; 130; 131; 132; 133; 134; 135; 136; 137; 138; 139; 140; 141; 142; 143; 144; 145; 146; 147; 148; 149; 150; 151; 152; 153; 154; 155; 156; 157; 158; 159 |]
    cryptoStFillAt h cryptoStKey 32<bytes> [| 7; 0; 0; 0; 64; 65; 66; 67; 68; 69; 70; 71 |]
    cryptoStFillAt h cryptoStKey 64<bytes> [| 80; 81; 82; 83; 192; 193; 194; 195; 196; 197; 198; 199 |]
    cryptoStFill h cryptoStIn [| 76; 97; 100; 105; 101; 115; 32; 97; 110; 100; 32; 71; 101; 110; 116; 108; 101; 109; 101; 110; 32; 111; 102; 32; 116; 104; 101; 32; 99; 108; 97; 115; 115; 32; 111; 102; 32; 39; 57; 57; 58; 32; 73; 102; 32; 73; 32; 99; 111; 117; 108; 100; 32; 111; 102; 102; 101; 114; 32; 121; 111; 117; 32; 111; 110; 108; 121; 32; 111; 110; 101; 32; 116; 105; 112; 32; 102; 111; 114; 32; 116; 104; 101; 32; 102; 117; 116; 117; 114; 101; 44; 32; 115; 117; 110; 115; 99; 114; 101; 101; 110; 32; 119; 111; 117; 108; 100; 32; 98; 101; 32; 105; 116; 46 |]
    cryptoChacha20Poly1305Encrypt (kRaw (kAdd b cryptoStKey)) (kRaw (kAdd (kAdd b cryptoStKey) 32<bytes>)) (kRaw (kAdd (kAdd b cryptoStKey) 64<bytes>)) 12 (kRaw (kAdd b cryptoStIn)) (kRaw (kAdd b cryptoStOut)) 114 (kRaw (kAdd b cryptoStAux)) |> ignore
    fails <- fails + cryptoStCheck "chacha20-poly1305 rfc8439 ct" feat h cryptoStOut [| 211; 26; 141; 52; 100; 142; 96; 219; 123; 134; 175; 188; 83; 239; 126; 194; 164; 173; 237; 81; 41; 110; 8; 254; 169; 226; 181; 167; 54; 238; 98; 214; 61; 190; 164; 94; 140; 169; 103; 18; 130; 250; 251; 105; 218; 146; 114; 139; 26; 113; 222; 10; 158; 6; 11; 41; 5; 214; 165; 182; 126; 205; 59; 54; 146; 221; 189; 127; 45; 119; 139; 140; 152; 3; 174; 227; 40; 9; 27; 88; 250; 179; 36; 228; 250; 214; 117; 148; 85; 133; 128; 139; 72; 49; 215; 188; 63; 244; 222; 240; 142; 75; 122; 157; 229; 118; 210; 101; 134; 206; 198; 75; 97; 22 |]
    fails <- fails + cryptoStCheck "chacha20-poly1305 rfc8439 tag" feat h cryptoStAux [| 26; 225; 11; 89; 79; 9; 226; 106; 126; 144; 46; 203; 208; 96; 6; 145 |]
    fails

let cryptoStRunEc (h: BufH) (feat: int) =
    let b = bufAddrK h
    let mutable fails = 0
    cryptoStFill h cryptoStKey [| 119; 7; 109; 10; 115; 24; 165; 125; 60; 22; 193; 114; 81; 178; 102; 69; 223; 76; 47; 135; 235; 192; 153; 42; 177; 119; 251; 165; 29; 185; 44; 42 |]
    if cryptoX25519Base (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStKey)) <> 1 then fails <- fails + 1
    fails <- fails + cryptoStCheck "x25519 rfc7748 6.1" feat h cryptoStOut [| 133; 32; 240; 9; 137; 48; 167; 84; 116; 139; 125; 220; 180; 62; 247; 90; 13; 191; 58; 13; 38; 56; 26; 244; 235; 164; 169; 142; 170; 155; 78; 106 |]
    cryptoStFill h cryptoStKey [| 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 2 |]
    if cryptoP256BaseMul (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStKey)) <> 1 then fails <- fails + 1
    fails <- fails + cryptoStCheck "p256 2G" feat h cryptoStOut [| 124; 242; 123; 24; 141; 3; 79; 126; 138; 82; 56; 3; 4; 181; 26; 195; 192; 137; 105; 226; 119; 242; 27; 53; 166; 11; 72; 252; 71; 102; 153; 120; 7; 119; 85; 16; 219; 142; 208; 64; 41; 61; 154; 198; 159; 116; 48; 219; 186; 125; 173; 230; 60; 233; 130; 41; 158; 4; 183; 157; 34; 120; 115; 209 |]
    cryptoStFill h cryptoStKey [| 76; 205; 8; 155; 40; 255; 150; 218; 157; 182; 195; 70; 236; 17; 78; 15; 91; 138; 49; 159; 53; 171; 166; 36; 218; 140; 246; 237; 79; 184; 166; 251 |]
    kWr8 (bufAddrK h) cryptoStIn 0x72
    cryptoEd25519Sign (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStKey)) (kRaw (kAdd b cryptoStIn)) 1 feat |> ignore
    fails <- fails + cryptoStCheck "ed25519 rfc8032 test2" feat h cryptoStOut [| 146; 160; 9; 169; 240; 212; 202; 184; 114; 14; 130; 11; 95; 100; 37; 64; 162; 178; 123; 84; 22; 80; 63; 143; 179; 118; 34; 35; 235; 219; 105; 218; 8; 90; 193; 228; 62; 21; 153; 110; 69; 143; 54; 19; 208; 241; 29; 140; 56; 123; 46; 174; 180; 48; 42; 238; 176; 13; 41; 22; 18; 187; 12; 0 |]
    cryptoStFill h cryptoStAux [| 61; 64; 23; 195; 232; 67; 137; 90; 146; 183; 10; 167; 77; 27; 126; 188; 156; 152; 44; 207; 46; 196; 150; 140; 192; 205; 85; 241; 42; 244; 102; 12 |]
    if cryptoEd25519Verify (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStAux)) (kRaw (kAdd b cryptoStIn)) 1 feat <> 1 then fails <- fails + 1
    cryptoStFill h cryptoStKey [| 98; 121; 116; 101; 109; 101 |]
    cryptoStFillAt h cryptoStKey 16<bytes> [| 109; 101; 107; 109; 105; 116; 97; 115; 100; 105; 103; 111; 97; 116 |]
    cryptoStFillAt h cryptoStKey 32<bytes> [| 112; 115; 107; 52; 105; 110; 116; 101; 114; 110; 101; 116 |]
    cryptoStFillAt h cryptoStKey 48<bytes> [| 0; 9; 91; 102; 236; 30 |]
    cryptoStFillAt h cryptoStKey 56<bytes> [| 0; 11; 107; 217; 2; 70 |]
    if cryptoSaePt (kRaw (kAdd b cryptoStAux)) (kRaw (kAdd b cryptoStKey)) 6 (kRaw (kAdd (kAdd b cryptoStKey) 16<bytes>)) 14 (kRaw (kAdd (kAdd b cryptoStKey) 32<bytes>)) 12 feat <> 1 then fails <- fails + 1
    if cryptoSaePweH2e (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStAux)) (kRaw (kAdd (kAdd b cryptoStKey) 48<bytes>)) (kRaw (kAdd (kAdd b cryptoStKey) 56<bytes>)) feat <> 1 then fails <- fails + 1
    fails <- fails + cryptoStCheck "sae h2e pwe 802.11 j.10" feat h cryptoStOut [| 201; 48; 73; 185; 230; 64; 0; 248; 72; 32; 22; 73; 233; 153; 242; 181; 194; 45; 234; 105; 181; 99; 44; 157; 244; 214; 51; 184; 170; 31; 108; 30; 115; 99; 78; 148; 181; 61; 130; 231; 56; 58; 141; 37; 129; 153; 217; 220; 26; 94; 232; 38; 157; 6; 3; 130; 204; 191; 51; 230; 20; 255; 89; 160 |]
    fails

let cryptoStRunModes (h: BufH) (feat: int) =
    let b = bufAddrK h
    let mutable fails = 0
    cryptoStFill h cryptoStKey [| 43; 126; 21; 22; 40; 174; 210; 166; 171; 247; 21; 136; 9; 207; 79; 60 |]
    cryptoStFillAt h cryptoStKey 32<bytes> [| 240; 241; 242; 243; 244; 245; 246; 247; 248; 249; 250; 251; 252; 253; 254; 255 |]
    cryptoStFill h cryptoStIn [| 107; 193; 190; 226; 46; 64; 159; 150; 233; 61; 126; 17; 115; 147; 23; 42; 174; 45; 138; 87; 30; 3; 172; 156; 158; 183; 111; 172; 69; 175; 142; 81; 48; 200; 28; 70; 163; 92; 228; 17 |]
    cryptoAesInit (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStKey)) 16 feat |> ignore
    cryptoAesCtr (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd (kAdd b cryptoStKey) 32<bytes>)) (kRaw (kAdd b cryptoStIn)) (kRaw (kAdd b cryptoStOut)) 40 feat |> ignore
    fails <- fails + cryptoStCheck "aes-ctr sp800-38a f.5.1" feat h cryptoStOut [| 135; 77; 97; 145; 182; 32; 227; 38; 27; 239; 104; 100; 153; 13; 182; 206; 152; 6; 246; 107; 121; 112; 253; 255; 134; 23; 24; 123; 185; 255; 253; 255; 90; 228; 223; 62; 219; 213; 211; 94 |]
    cryptoStFillAt h cryptoStKey 32<bytes> [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15 |]
    cryptoAesCbcEncrypt (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd (kAdd b cryptoStKey) 32<bytes>)) (kRaw (kAdd b cryptoStIn)) (kRaw (kAdd b cryptoStOut)) 2 feat |> ignore
    fails <- fails + cryptoStCheck "aes-cbc sp800-38a f.2.1" feat h cryptoStOut [| 118; 73; 171; 172; 129; 25; 178; 70; 206; 233; 142; 155; 18; 233; 25; 125; 80; 134; 203; 155; 80; 114; 25; 238; 149; 219; 17; 58; 145; 118; 120; 178 |]
    cryptoStFillAt h cryptoStKey 32<bytes> [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15 |]
    cryptoAesCbcDecrypt (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd (kAdd b cryptoStKey) 32<bytes>)) (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStAux)) 2 feat |> ignore
    fails <- fails + cryptoStCheck "aes-cbc sp800-38a f.2.1 dec" feat h cryptoStAux [| 107; 193; 190; 226; 46; 64; 159; 150; 233; 61; 126; 17; 115; 147; 23; 42; 174; 45; 138; 87; 30; 3; 172; 156; 158; 183; 111; 172; 69; 175; 142; 81 |]
    cryptoStFill h cryptoStKey [| 16; 17; 18; 19; 20; 21; 22; 23; 24; 25; 26; 27; 28; 29; 30; 31; 32; 33; 34; 35; 36; 37; 38; 39; 40; 41; 42; 43; 44; 45; 46; 47 |]
    cryptoStFillAt h cryptoStKey 32<bytes> [| 64; 65; 66; 67; 68; 69; 70; 71; 72; 73; 74; 75; 76; 77; 78; 79; 80; 81; 82; 83; 84; 85; 86; 87; 88; 89; 90; 91; 92; 93; 94; 95 |]
    cryptoStFillAt h cryptoStKey 64<bytes> [| 1; 35; 69; 103; 137; 171; 205; 239; 0; 0; 0; 0; 0; 0; 0; 0 |]
    cryptoStFill h cryptoStIn [| 3; 10; 17; 24; 31; 38; 45; 52; 59; 66; 73; 80; 87; 94; 101; 108; 115; 122; 129; 136; 143; 150; 157; 164; 171; 178; 185; 192; 199; 206; 213; 220; 227; 234; 241; 248; 255 |]
    cryptoAesInit (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd b cryptoStKey)) 32 feat |> ignore
    cryptoAesInit (kRaw (kAdd (kAdd b cryptoStCtx) 1536<bytes>)) (kRaw (kAdd (kAdd b cryptoStKey) 32<bytes>)) 32 feat |> ignore
    cryptoAesXtsEncrypt (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd (kAdd b cryptoStCtx) 1536<bytes>)) (kRaw (kAdd (kAdd b cryptoStKey) 64<bytes>)) (kRaw (kAdd b cryptoStIn)) (kRaw (kAdd b cryptoStOut)) 37 feat |> ignore
    fails <- fails + cryptoStCheck "aes-256-xts cts" feat h cryptoStOut [| 7; 72; 143; 250; 103; 177; 52; 171; 81; 200; 105; 151; 76; 58; 145; 89; 144; 60; 81; 115; 27; 214; 191; 80; 69; 33; 236; 188; 57; 82; 233; 127; 221; 23; 228; 127; 7 |]
    cryptoAesXtsDecrypt (kRaw (kAdd b cryptoStCtx)) (kRaw (kAdd (kAdd b cryptoStCtx) 1536<bytes>)) (kRaw (kAdd (kAdd b cryptoStKey) 64<bytes>)) (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStAux)) 37 feat |> ignore
    fails <- fails + cryptoStCheck "aes-256-xts cts dec" feat h cryptoStAux [| 3; 10; 17; 24; 31; 38; 45; 52; 59; 66; 73; 80; 87; 94; 101; 108; 115; 122; 129; 136; 143; 150; 157; 164; 171; 178; 185; 192; 199; 206; 213; 220; 227; 234; 241; 248; 255 |]
    cryptoStFill h cryptoStKey [| 5; 16; 27; 38; 49; 60; 71; 82; 93; 104; 115; 126; 137; 148; 159; 170; 181; 192; 203; 214; 225; 236; 247; 2; 13; 24; 35; 46; 57; 68; 79; 90 |]
    cryptoStFillAt h cryptoStKey 64<bytes> [| 80; 97; 105; 114; 119; 105; 115; 101; 32; 107; 101; 121; 32; 101; 120; 112; 97; 110; 115; 105; 111; 110 |]
    cryptoStFill h cryptoStIn [| 1; 14; 27; 40; 53; 66; 79; 92; 105; 118; 131; 144; 157; 170; 183; 196; 209; 222; 235; 248; 5; 18; 31; 44; 57; 70; 83; 96; 109; 122; 135; 148; 161; 174; 187; 200; 213; 226; 239; 252; 9; 22; 35; 48; 61; 74; 87; 100; 113; 126; 139; 152; 165; 178; 191; 204; 217; 230; 243; 0; 13; 26; 39; 52; 65; 78; 91; 104; 117; 130; 143; 156; 169; 182; 195; 208 |]
    cryptoWlanPrf (kRaw (kAdd b cryptoStOut)) 48 (kRaw (kAdd b cryptoStKey)) 32 (kRaw (kAdd (kAdd b cryptoStKey) 64<bytes>)) 22 (kRaw (kAdd b cryptoStIn)) 76 feat |> ignore
    fails <- fails + cryptoStCheck "802.11 prf-384 ptk" feat h cryptoStOut [| 103; 224; 155; 241; 237; 105; 85; 43; 0; 47; 235; 167; 206; 121; 208; 246; 80; 252; 23; 11; 199; 87; 47; 84; 52; 198; 76; 254; 169; 141; 52; 212; 113; 19; 227; 19; 50; 211; 151; 9; 175; 106; 165; 94; 122; 136; 98; 38 |]
    cryptoWlanKdf 3 (kRaw (kAdd b cryptoStOut)) 384 (kRaw (kAdd b cryptoStKey)) 32 (kRaw (kAdd (kAdd b cryptoStKey) 64<bytes>)) 22 (kRaw (kAdd b cryptoStIn)) 76 feat |> ignore
    fails <- fails + cryptoStCheck "802.11 kdf-sha256-384" feat h cryptoStOut [| 90; 27; 241; 125; 81; 161; 134; 106; 7; 83; 3; 80; 215; 65; 209; 211; 61; 228; 63; 60; 3; 151; 40; 51; 230; 38; 173; 133; 181; 128; 56; 52; 201; 240; 193; 255; 105; 46; 207; 91; 30; 203; 189; 95; 214; 214; 106; 197 |]
    cryptoWlanKdf 4 (kRaw (kAdd b cryptoStOut)) 704 (kRaw (kAdd b cryptoStKey)) 32 (kRaw (kAdd (kAdd b cryptoStKey) 64<bytes>)) 22 (kRaw (kAdd b cryptoStIn)) 76 feat |> ignore
    fails <- fails + cryptoStCheck "802.11 kdf-sha384-704" feat h cryptoStOut [| 220; 234; 0; 155; 60; 29; 209; 175; 188; 202; 80; 231; 13; 183; 220; 176; 107; 69; 106; 197; 202; 126; 240; 24; 41; 78; 252; 71; 100; 106; 176; 199; 224; 215; 189; 121; 49; 167; 111; 241; 109; 181; 164; 244; 231; 74; 129; 83; 135; 223; 116; 244; 73; 50; 72; 175; 185; 194; 134; 232; 219; 56; 100; 17; 29; 6; 34; 201; 80; 89; 5; 64; 181; 187; 88; 210; 188; 206; 33; 159; 197; 243; 239; 180; 160; 93; 37; 155 |]
    fails

let cryptoStRunVerify (h: BufH) (feat: int) =
    let b = bufAddrK h
    let mutable fails = 0
    cryptoStFill h cryptoStIn [| 43; 163; 168; 190; 107; 148; 213; 236; 128; 166; 217; 209; 25; 10; 67; 110; 255; 229; 13; 133; 161; 238; 232; 89; 184; 204; 106; 249; 189; 92; 46; 24; 76; 214; 11; 133; 93; 68; 47; 91; 60; 123; 17; 235; 108; 78; 10; 231; 82; 95; 231; 16; 250; 185; 170; 124; 119; 166; 127; 121; 230; 250; 221; 118 |]
    cryptoStFill h cryptoStOut [| 41; 39; 177; 5; 18; 186; 227; 237; 220; 254; 70; 120; 40; 18; 139; 173; 41; 3; 38; 153; 25; 247; 8; 96; 105; 200; 196; 223; 108; 115; 40; 56; 199; 120; 121; 100; 234; 172; 0; 229; 146; 31; 177; 73; 138; 96; 244; 96; 103; 102; 179; 217; 104; 80; 1; 85; 141; 26; 151; 78; 115; 65; 81; 62 |]
    cryptoStFill h cryptoStKey [| 187; 90; 82; 244; 47; 156; 146; 97; 237; 67; 97; 245; 148; 34; 161; 227; 0; 54; 231; 195; 43; 39; 12; 136; 7; 164; 25; 254; 202; 96; 80; 35 |]
    if cryptoP256EcdsaVerify (kRaw (kAdd b cryptoStIn)) (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStKey)) 32 <> 1 then fails <- fails + cryptoStNote "ecdsa-p256 wycheproof" feat
    kWr8 (bufAddrK h) cryptoStKey (kRd8 (bufAddrK h) cryptoStKey ^^^ 1)
    if cryptoP256EcdsaVerify (kRaw (kAdd b cryptoStIn)) (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd b cryptoStKey)) 32 <> 0 then fails <- fails + cryptoStNote "ecdsa-p256 bad hash" feat
    cryptoStFill h cryptoStIn [| 138; 27; 34; 12; 178; 171; 65; 93; 199; 96; 235; 127; 91; 177; 3; 53; 163; 204; 162; 105; 215; 219; 191; 125; 9; 98; 186; 121; 249; 207; 123; 67; 165; 252; 9; 201; 154; 21; 132; 240; 116; 3; 71; 61; 108; 24; 154; 131; 104; 151; 165; 182; 248; 234; 159; 162; 45; 96; 30; 107; 165; 247; 65; 31; 226; 124; 99; 139; 129; 177; 162; 35; 99; 88; 58; 128; 252; 232; 199; 223; 62; 64; 251; 81; 189; 14; 96; 208; 166; 101; 63; 121; 243; 188; 183; 236; 62; 157; 193; 76; 251; 91; 49; 171; 23; 53; 188; 166; 146; 213; 10; 192; 63; 151; 157; 218; 146; 116; 124; 100; 48; 248; 4; 94; 250; 53; 19; 186; 110; 12; 227; 233; 227; 85; 112; 225; 195; 12; 142; 190; 88; 155; 68; 25; 46; 19; 68; 202; 131; 223; 165; 118; 252; 111; 220; 123; 241; 205; 124; 238; 135; 91; 0; 28; 140; 2; 206; 141; 96; 39; 105; 228; 189; 157; 36; 28; 72; 87; 24; 42; 0; 137; 168; 182; 118; 68; 231; 62; 239; 16; 92; 85; 14; 250; 71; 164; 8; 116; 40; 147; 149; 172; 12; 78; 2; 253; 75; 169; 142; 19; 10; 76; 45; 27; 149; 82; 28; 106; 244; 160; 2; 172; 59; 220; 110; 82; 18; 42; 228; 192; 140; 195; 218; 28; 137; 110; 5; 154; 203; 221; 236; 87; 74; 192; 67; 47; 97; 3; 221; 151; 39; 61; 136; 3; 193; 2 |]
    cryptoStFill h cryptoStOut [| 162; 180; 81; 160; 125; 10; 165; 249; 110; 69; 86; 113; 81; 53; 80; 81; 74; 138; 91; 70; 46; 190; 247; 23; 9; 79; 161; 254; 232; 34; 36; 230; 55; 249; 116; 109; 63; 124; 175; 211; 24; 120; 216; 3; 37; 182; 239; 90; 23; 0; 246; 89; 3; 180; 105; 66; 158; 137; 214; 234; 200; 132; 80; 151; 181; 171; 57; 49; 137; 219; 146; 81; 46; 216; 167; 113; 26; 18; 83; 250; 205; 32; 247; 156; 21; 232; 36; 127; 61; 62; 66; 228; 110; 72; 201; 142; 37; 74; 47; 233; 118; 83; 19; 160; 62; 255; 143; 23; 225; 160; 41; 57; 122; 31; 162; 106; 141; 206; 38; 244; 144; 237; 129; 41; 150; 21; 217; 129; 76; 34; 218; 97; 4; 40; 224; 156; 125; 150; 88; 89; 66; 102; 245; 192; 33; 208; 252; 236; 160; 141; 148; 90; 18; 190; 130; 222; 77; 30; 206; 107; 76; 3; 20; 91; 93; 52; 149; 212; 237; 84; 17; 235; 135; 141; 175; 5; 253; 122; 252; 62; 9; 173; 160; 241; 18; 100; 34; 245; 144; 151; 90; 25; 105; 129; 111; 72; 105; 139; 203; 186; 27; 77; 156; 174; 121; 212; 96; 216; 249; 248; 94; 121; 117; 0; 93; 155; 194; 44; 78; 90; 192; 247; 193; 164; 93; 18; 86; 154; 98; 128; 125; 59; 154; 2; 229; 165; 48; 231; 115; 6; 111; 69; 61; 31; 91; 76; 46; 156; 247; 130; 2; 131; 247; 66; 185; 213 |]
    cryptoStFill h cryptoStKey [| 222; 71; 201; 178; 126; 184; 211; 0; 219; 181; 242; 195; 83; 230; 50; 195; 147; 38; 44; 240; 99; 64; 196; 250; 127; 27; 64; 196; 203; 211; 111; 144 |]
    if cryptoRsaPkcs1Verify (kRaw (kAdd b cryptoStIn)) 256 (kRaw (kAdd b cryptoStOut)) 256 65537 (kRaw (kAdd b cryptoStKey)) 3 <> 1 then fails <- fails + cryptoStNote "rsa-2048 pkcs1 wycheproof" feat
    kWr8 (bufAddrK h) cryptoStKey (kRd8 (bufAddrK h) cryptoStKey ^^^ 1)
    if cryptoRsaPkcs1Verify (kRaw (kAdd b cryptoStIn)) 256 (kRaw (kAdd b cryptoStOut)) 256 65537 (kRaw (kAdd b cryptoStKey)) 3 <> 0 then fails <- fails + cryptoStNote "rsa-2048 pkcs1 bad hash" feat
    cryptoStFill h cryptoStIn [| 6; 88; 198; 143; 224; 137; 86; 70; 5; 109; 155; 202; 66; 42; 100; 254; 72; 129; 59; 78; 20; 240; 200; 196; 18; 46; 86; 211; 69; 182; 129; 61; 198; 40; 111; 253; 224; 20; 97; 126; 53; 28; 122; 240; 160; 210; 192; 242; 133; 222; 247; 156; 183; 52; 225; 224; 85; 162; 95; 166; 253; 220; 28; 7; 218; 23; 180; 178; 53; 198; 55; 65; 59; 24; 73; 194; 67; 17; 250; 114; 51; 31; 76; 4; 88; 195; 100; 164; 145; 109; 232; 97; 155; 136; 77; 126; 55; 40; 143; 173; 18; 146; 111; 192; 145; 244; 133; 22; 134; 160; 79; 208; 165; 4; 219; 206; 61; 179; 112; 102; 58; 110; 166; 18; 143; 234; 134; 194; 202; 148; 198; 62; 13; 52; 215; 242; 200; 69; 181; 215; 29; 154; 94; 84; 68; 81; 245; 36; 164; 81; 172; 184; 92; 73; 187; 167; 134; 78; 10; 52; 164; 134; 19; 168; 25; 202; 243; 223; 208; 213; 16; 201; 64; 241; 223; 33; 195; 55; 57; 21; 190; 31; 53; 9; 165; 87; 250; 77; 90; 78; 159; 39; 62; 133; 70; 121; 97; 19; 62; 36; 130; 192; 144; 115; 134; 69; 66; 40; 251; 2; 70; 99; 134; 22; 252; 49; 187; 182; 250; 124; 35; 97; 184; 3; 89; 148; 238; 198; 154; 146; 63; 76; 11; 176; 186; 134; 150; 223; 232; 177; 64; 12; 35; 152; 215; 179; 67; 253; 244; 152; 177; 17; 108; 141; 230; 2 |]
    cryptoStFill h cryptoStOut [| 162; 180; 81; 160; 125; 10; 165; 249; 110; 69; 86; 113; 81; 53; 80; 81; 74; 138; 91; 70; 46; 190; 247; 23; 9; 79; 161; 254; 232; 34; 36; 230; 55; 249; 116; 109; 63; 124; 175; 211; 24; 120; 216; 3; 37; 182; 239; 90; 23; 0; 246; 89; 3; 180; 105; 66; 158; 137; 214; 234; 200; 132; 80; 151; 181; 171; 57; 49; 137; 219; 146; 81; 46; 216; 167; 113; 26; 18; 83; 250; 205; 32; 247; 156; 21; 232; 36; 127; 61; 62; 66; 228; 110; 72; 201; 142; 37; 74; 47; 233; 118; 83; 19; 160; 62; 255; 143; 23; 225; 160; 41; 57; 122; 31; 162; 106; 141; 206; 38; 244; 144; 237; 129; 41; 150; 21; 217; 129; 76; 34; 218; 97; 4; 40; 224; 156; 125; 150; 88; 89; 66; 102; 245; 192; 33; 208; 252; 236; 160; 141; 148; 90; 18; 190; 130; 222; 77; 30; 206; 107; 76; 3; 20; 91; 93; 52; 149; 212; 237; 84; 17; 235; 135; 141; 175; 5; 253; 122; 252; 62; 9; 173; 160; 241; 18; 100; 34; 245; 144; 151; 90; 25; 105; 129; 111; 72; 105; 139; 203; 186; 27; 77; 156; 174; 121; 212; 96; 216; 249; 248; 94; 121; 117; 0; 93; 155; 194; 44; 78; 90; 192; 247; 193; 164; 93; 18; 86; 154; 98; 128; 125; 59; 154; 2; 229; 165; 48; 231; 115; 6; 111; 69; 61; 31; 91; 76; 46; 156; 247; 130; 2; 131; 247; 66; 185; 213 |]
    cryptoStFill h cryptoStKey [| 222; 71; 201; 178; 126; 184; 211; 0; 219; 181; 242; 195; 83; 230; 50; 195; 147; 38; 44; 240; 99; 64; 196; 250; 127; 27; 64; 196; 203; 211; 111; 144 |]
    if cryptoRsaPssVerify (kRaw (kAdd b cryptoStIn)) 256 (kRaw (kAdd b cryptoStOut)) 256 65537 (kRaw (kAdd b cryptoStKey)) 3 3 32 feat <> 1 then fails <- fails + cryptoStNote "rsa-2048 pss wycheproof" feat
    kWr8 (bufAddrK h) cryptoStKey (kRd8 (bufAddrK h) cryptoStKey ^^^ 1)
    if cryptoRsaPssVerify (kRaw (kAdd b cryptoStIn)) 256 (kRaw (kAdd b cryptoStOut)) 256 65537 (kRaw (kAdd b cryptoStKey)) 3 3 32 feat <> 0 then fails <- fails + cryptoStNote "rsa-2048 pss bad hash" feat
    fails

let cryptoStRunLe (h: BufH) (feat: int) =
    let b = bufAddrK h
    let mutable fails = 0
    cryptoStFill h cryptoStIn [| 32; 176; 3; 210; 242; 151; 190; 44; 94; 44; 131; 167; 233; 249; 165; 185; 239; 244; 145; 17; 172; 244; 253; 219; 204; 3; 1; 72; 14; 53; 157; 230; 85; 24; 139; 61; 50; 246; 187; 154; 144; 10; 252; 251; 238; 212; 231; 42; 89; 203; 154; 194; 241; 157; 124; 251; 107; 79; 221; 73; 244; 127; 197; 253; 213; 203; 132; 84; 209; 119; 115; 62; 255; 255; 178; 236; 113; 43; 174; 171; 166; 232; 231; 204; 37; 167; 95; 110; 33; 101; 131; 247; 255; 61; 196; 207; 236; 2; 52; 163; 87; 200; 173; 5; 52; 16; 16; 166; 10; 57; 125; 155; 153; 121; 107; 19; 180; 248; 102; 241; 134; 141; 52; 243; 115; 191; 166; 152; 0; 86; 18; 55; 55; 191; 206; 0; 0; 167; 19; 112; 45; 207; 193; 0; 18; 163; 52; 59; 180; 83; 187; 84; 8; 218; 66; 210; 12; 45; 15; 200; 1; 1; 2; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 236; 2; 52; 163; 87; 200; 173; 5; 52; 16; 16; 166; 10; 57; 125; 155; 112; 129; 148 |]
    let i = kAdd b cryptoStIn
    cryptoLeF4 (kRaw (kAdd b cryptoStOut)) (kRaw i) (kRaw (kAdd i 32<bytes>)) (kRaw (kAdd i 64<bytes>)) 0 feat |> ignore
    fails <- fails + cryptoStCheck "le-sc f4 d.2" feat h cryptoStOut [| 242; 201; 22; 241; 7; 169; 189; 28; 241; 237; 161; 190; 169; 116; 135; 45 |]
    cryptoLeF5 (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd i 96<bytes>)) (kRaw (kAdd i 64<bytes>)) (kRaw (kAdd i 80<bytes>)) (kRaw (kAdd i 128<bytes>)) (kRaw (kAdd i 136<bytes>)) feat |> ignore
    fails <- fails + cryptoStCheck "le-sc f5 d.3" feat h cryptoStOut [| 41; 101; 241; 118; 161; 8; 74; 2; 253; 63; 106; 32; 206; 99; 110; 32; 105; 134; 121; 17; 105; 215; 205; 35; 152; 5; 34; 181; 148; 117; 10; 56 |]
    cryptoLeF6 (kRaw (kAdd b cryptoStAux)) (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd i 64<bytes>)) (kRaw (kAdd i 80<bytes>)) (kRaw (kAdd i 144<bytes>)) (kRaw (kAdd i 160<bytes>)) (kRaw (kAdd i 128<bytes>)) (kRaw (kAdd i 136<bytes>)) feat |> ignore
    fails <- fails + cryptoStCheck "le-sc f6 d.4" feat h cryptoStAux [| 227; 196; 115; 152; 156; 208; 232; 197; 210; 108; 11; 9; 218; 149; 143; 97 |]
    if cryptoLeG2 (kRaw i) (kRaw (kAdd i 32<bytes>)) (kRaw (kAdd i 64<bytes>)) (kRaw (kAdd i 80<bytes>)) feat <> 0x2f9ed5ba then fails <- fails + cryptoStNote "le-sc g2 d.5" feat
    cryptoLeAh (kRaw (kAdd b cryptoStOut)) (kRaw (kAdd i 176<bytes>)) (kRaw (kAdd i 192<bytes>)) feat |> ignore
    fails <- fails + cryptoStCheck "le-sc ah d.7" feat h cryptoStOut [| 13; 251; 170 |]
    fails

let cryptoSelfTest () =
    if ArchHw.isArm64 then
        putS "[CRYPTO] arm64 mode (x86 SIMD self-test skipped)\n"
    else
    let h = cryptoCtxNew 8192
    let hw = cryptoFeatures ()
    putS "[CRYPTO] features="
    putd hw
    nl ()
    let f0 = cryptoStRun h 0
    let f1 = if hw <> 0 then cryptoStRun h hw else 0
    let f3 = cryptoStRunModes h 0
    let f4 = if hw <> 0 then cryptoStRunModes h hw else 0
    let t0 = int64 (nowUs ())
    let f2 = cryptoStRunEc h hw
    let f5 = cryptoStRunVerify h 0
    let f6 = if hw <> 0 then cryptoStRunVerify h hw else 0
    let f7 = cryptoStRunLe h 0
    let f8 = if hw <> 0 then cryptoStRunLe h hw else 0
    putS "[CRYPTO] public-key vectors (x25519, p256, ed25519, sae h2e, ecdsa, rsa) us="
    putd (int (int64 (nowUs ()) - t0))
    nl ()
    cryptoCtxFree h
    if f0 + f1 + f2 + f3 + f4 + f5 + f6 + f7 + f8 = 0 then putS "[CRYPTO] self-test PASS\n"
    else
        putS "[CRYPTO] self-test FAIL\n"
        kernelPanic "crypto self-test failed (see [CRYPTO] lines)"

// ---------------------------------------------------------------------------
// Typed twins (track WF for C, per RC's int32 port rules): buffer arguments are
// KPtr; WLAN-used lengths are int<bytes>, while algorithm
// identifiers, flags and the WLAN KDF output bit count remain plain int.
// Bodies strip a KPtr only via kRaw (os/addr.fs), the single place that flips
// when the intrinsics take int64 addresses.
// ---------------------------------------------------------------------------
let cryptoCtEqK (a: KPtr) (b: KPtr) (len: int<bytes>) : int = cryptoCtEq (kRaw a) (kRaw b) (int len)
let cryptoRandFillK (out: KPtr) (len: int<bytes>) (useSeed: int) : int = cryptoRandFill (kRaw out) (int len) useSeed
let cryptoHashK (alg: int) (out: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHash alg (kRaw out) (kRaw data) len feat
let cryptoHashInitK (ctx: KPtr) (alg: int) : int = cryptoHashInit (kRaw ctx) alg
let cryptoHashUpdateK (ctx: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHashUpdate (kRaw ctx) (kRaw data) len feat
let cryptoHashFinalK (ctx: KPtr) (out: KPtr) (feat: int) : int = cryptoHashFinal (kRaw ctx) (kRaw out) feat
let cryptoHmacK (alg: int) (out: KPtr) (key: KPtr) (keyLen: int<bytes>) (msg: KPtr) (msgLen: int<bytes>) (feat: int) : int = cryptoHmac alg (kRaw out) (kRaw key) (int keyLen) (kRaw msg) (int msgLen) feat
let cryptoHmacInitK (ctx: KPtr) (alg: int) (key: KPtr) (keyLen: int) (feat: int) : int = cryptoHmacInit (kRaw ctx) alg (kRaw key) keyLen feat
let cryptoHmacUpdateK (ctx: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHmacUpdate (kRaw ctx) (kRaw data) len feat
let cryptoHmacFinalK (ctx: KPtr) (out: KPtr) (feat: int) : int = cryptoHmacFinal (kRaw ctx) (kRaw out) feat
let cryptoHkdfExtractK (alg: int) (prk: KPtr) (salt: KPtr) (saltLen: int) (ikm: KPtr) (ikmLen: int) (feat: int) : int = cryptoHkdfExtract alg (kRaw prk) (kRaw salt) saltLen (kRaw ikm) ikmLen feat
let cryptoHkdfExpandK (alg: int) (okm: KPtr) (okmLen: int) (prk: KPtr) (prkLen: int) (info: KPtr) (infoLen: int) (feat: int) : int = cryptoHkdfExpand alg (kRaw okm) okmLen (kRaw prk) prkLen (kRaw info) infoLen feat
let cryptoPbkdf2K (alg: int) (out: KPtr) (outLen: int<bytes>) (pass: KPtr) (passLen: int<bytes>) (salt: KPtr) (saltLen: int<bytes>) (iters: int) (feat: int) : int = cryptoPbkdf2 alg (kRaw out) (int outLen) (kRaw pass) (int passLen) (kRaw salt) (int saltLen) iters feat
let cryptoWlanPrfK (out: KPtr) (outLen: int<bytes>) (key: KPtr) (keyLen: int<bytes>) (label: KPtr) (labelLen: int<bytes>) (data: KPtr) (dataLen: int<bytes>) (feat: int) : int = cryptoWlanPrf (kRaw out) (int outLen) (kRaw key) (int keyLen) (kRaw label) (int labelLen) (kRaw data) (int dataLen) feat
let cryptoWlanKdfK (alg: int) (out: KPtr) (outBits: int) (key: KPtr) (keyLen: int<bytes>) (label: KPtr) (labelLen: int<bytes>) (context: KPtr) (contextLen: int<bytes>) (feat: int) : int = cryptoWlanKdf alg (kRaw out) outBits (kRaw key) (int keyLen) (kRaw label) (int labelLen) (kRaw context) (int contextLen) feat
let cryptoAesInitK (ctx: KPtr) (key: KPtr) (keyLen: int<bytes>) (feat: int) : int = cryptoAesInit (kRaw ctx) (kRaw key) (int keyLen) feat
let cryptoAesEcbEncryptK (ctx: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesEcbEncrypt (kRaw ctx) (kRaw inp) (kRaw out) nblocks feat
let cryptoAesEcbDecryptK (ctx: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesEcbDecrypt (kRaw ctx) (kRaw inp) (kRaw out) nblocks feat
let cryptoAesCtrK (ctx: KPtr) (ctr: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesCtr (kRaw ctx) (kRaw ctr) (kRaw inp) (kRaw out) len feat
let cryptoAesCbcEncryptK (ctx: KPtr) (iv: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesCbcEncrypt (kRaw ctx) (kRaw iv) (kRaw inp) (kRaw out) nblocks feat
let cryptoAesCbcDecryptK (ctx: KPtr) (iv: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesCbcDecrypt (kRaw ctx) (kRaw iv) (kRaw inp) (kRaw out) nblocks feat
let cryptoAesGcmEncryptK (ctx: KPtr) (iv: KPtr) (ivLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesGcmEncrypt (kRaw ctx) (kRaw iv) ivLen (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag) tagLen feat
let cryptoAesGcmDecryptK (ctx: KPtr) (iv: KPtr) (ivLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesGcmDecrypt (kRaw ctx) (kRaw iv) ivLen (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag) tagLen feat
let cryptoAesCcmEncryptK (ctx: KPtr) (nonce: KPtr) (nonceLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesCcmEncrypt (kRaw ctx) (kRaw nonce) nonceLen (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag) tagLen feat
let cryptoAesCcmDecryptK (ctx: KPtr) (nonce: KPtr) (nonceLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesCcmDecrypt (kRaw ctx) (kRaw nonce) nonceLen (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag) tagLen feat
let cryptoAesXtsEncryptK (ctx1: KPtr) (ctx2: KPtr) (tweak: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesXtsEncrypt (kRaw ctx1) (kRaw ctx2) (kRaw tweak) (kRaw inp) (kRaw out) len feat
let cryptoAesXtsDecryptK (ctx1: KPtr) (ctx2: KPtr) (tweak: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesXtsDecrypt (kRaw ctx1) (kRaw ctx2) (kRaw tweak) (kRaw inp) (kRaw out) len feat
let cryptoAesCmacK (ctx: KPtr) (out: KPtr) (msg: KPtr) (len: int<bytes>) (feat: int) : int = cryptoAesCmac (kRaw ctx) (kRaw out) (kRaw msg) (int len) feat
let cryptoAesKeyWrapK (ctx: KPtr) (out: KPtr) (inp: KPtr) (inLen: int) (feat: int) : int = cryptoAesKeyWrap (kRaw ctx) (kRaw out) (kRaw inp) inLen feat
let cryptoAesKeyUnwrapK (ctx: KPtr) (out: KPtr) (inp: KPtr) (inLen: int<bytes>) (feat: int) : int = cryptoAesKeyUnwrap (kRaw ctx) (kRaw out) (kRaw inp) (int inLen) feat
let cryptoChacha20K (key: KPtr) (nonce: KPtr) (counter: int) (inp: KPtr) (out: KPtr) (len: int) : int = cryptoChacha20 (kRaw key) (kRaw nonce) counter (kRaw inp) (kRaw out) len
let cryptoPoly1305K (tag: KPtr) (key: KPtr) (msg: KPtr) (len: int) : int = cryptoPoly1305 (kRaw tag) (kRaw key) (kRaw msg) len
let cryptoChacha20Poly1305EncryptK (key: KPtr) (nonce: KPtr) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) : int = cryptoChacha20Poly1305Encrypt (kRaw key) (kRaw nonce) (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag)
let cryptoChacha20Poly1305DecryptK (key: KPtr) (nonce: KPtr) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) : int = cryptoChacha20Poly1305Decrypt (kRaw key) (kRaw nonce) (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag)
let cryptoX25519K (out: KPtr) (scalar: KPtr) (u: KPtr) : int = cryptoX25519 (kRaw out) (kRaw scalar) (kRaw u)
let cryptoX25519BaseK (out: KPtr) (scalar: KPtr) : int = cryptoX25519Base (kRaw out) (kRaw scalar)
let cryptoP256MulK (out: KPtr) (scalar: KPtr) (point: KPtr) : int = cryptoP256Mul (kRaw out) (kRaw scalar) (kRaw point)
let cryptoP256BaseMulK (out: KPtr) (scalar: KPtr) : int = cryptoP256BaseMul (kRaw out) (kRaw scalar)
let cryptoP256AddK (out: KPtr) (p: KPtr) (q: KPtr) : int = cryptoP256Add (kRaw out) (kRaw p) (kRaw q)
let cryptoP256NegK (out: KPtr) (p: KPtr) : int = cryptoP256Neg (kRaw out) (kRaw p)
let cryptoP256YFromXK (out: KPtr) (x: KPtr) (parity: int) : int = cryptoP256YFromX (kRaw out) (kRaw x) parity
let cryptoP256SswuK (out: KPtr) (u: KPtr) : int = cryptoP256Sswu (kRaw out) (kRaw u)
let cryptoP256ReduceK (out: KPtr) (inp: KPtr) (inLen: int<bytes>) (which: int) : int = cryptoP256Reduce (kRaw out) (kRaw inp) (int inLen) which
let cryptoP256ScalarAddK (out: KPtr) (a: KPtr) (b: KPtr) : int = cryptoP256ScalarAdd (kRaw out) (kRaw a) (kRaw b)
let cryptoP256ScalarCheckK (s: KPtr) : int = cryptoP256ScalarCheck (kRaw s)
let cryptoSaePweHnpK (out: KPtr) (pw: KPtr) (pwLen: int<bytes>) (addr1: KPtr) (addr2: KPtr) (feat: int) : int = cryptoSaePweHnp (kRaw out) (kRaw pw) (int pwLen) (kRaw addr1) (kRaw addr2) feat
let cryptoSaePtK (out: KPtr) (ssid: KPtr) (ssidLen: int<bytes>) (pw: KPtr) (pwLen: int<bytes>) (pwid: KPtr) (pwidLen: int<bytes>) (feat: int) : int = cryptoSaePt (kRaw out) (kRaw ssid) (int ssidLen) (kRaw pw) (int pwLen) (kRaw pwid) (int pwidLen) feat
let cryptoSaePweH2eK (out: KPtr) (pt: KPtr) (addr1: KPtr) (addr2: KPtr) (feat: int) : int = cryptoSaePweH2e (kRaw out) (kRaw pt) (kRaw addr1) (kRaw addr2) feat
let cryptoEd25519PubkeyK (pub: KPtr) (sk: KPtr) (feat: int) : int = cryptoEd25519Pubkey (kRaw pub) (kRaw sk) feat
let cryptoEd25519SignK (sigOut: KPtr) (sk: KPtr) (msg: KPtr) (len: int) (feat: int) : int = cryptoEd25519Sign (kRaw sigOut) (kRaw sk) (kRaw msg) len feat
let cryptoEd25519VerifyK (sigIn: KPtr) (pub: KPtr) (msg: KPtr) (len: int) (feat: int) : int = cryptoEd25519Verify (kRaw sigIn) (kRaw pub) (kRaw msg) len feat
// Signature verification (public inputs) and Bluetooth LE Secure Connections (track C)
let cryptoP256EcdsaVerifyK (sigIn: KPtr) (pub: KPtr) (hash: KPtr) (hashLen: int) : int = cryptoP256EcdsaVerify (kRaw sigIn) (kRaw pub) (kRaw hash) hashLen
let cryptoRsaPublicK (out: KPtr) (inp: KPtr) (inLen: int) (n: KPtr) (nLen: int) (e: int) : int = cryptoRsaPublic (kRaw out) (kRaw inp) inLen (kRaw n) nLen e
let cryptoRsaPkcs1VerifyK (sigIn: KPtr) (sigLen: int) (n: KPtr) (nLen: int) (e: int) (hash: KPtr) (hashAlg: int) : int = cryptoRsaPkcs1Verify (kRaw sigIn) sigLen (kRaw n) nLen e (kRaw hash) hashAlg
let cryptoRsaPssVerifyK (sigIn: KPtr) (sigLen: int) (n: KPtr) (nLen: int) (e: int) (mHash: KPtr) (hashAlg: int) (mgfAlg: int) (sLen: int) (feat: int) : int = cryptoRsaPssVerify (kRaw sigIn) sigLen (kRaw n) nLen e (kRaw mHash) hashAlg mgfAlg sLen feat
let cryptoLeF4K (out: KPtr) (u: KPtr) (v: KPtr) (x: KPtr) (z: int) (feat: int) : int = cryptoLeF4 (kRaw out) (kRaw u) (kRaw v) (kRaw x) z feat
let cryptoLeF5K (out: KPtr) (w: KPtr) (n1: KPtr) (n2: KPtr) (a1: KPtr) (a2: KPtr) (feat: int) : int = cryptoLeF5 (kRaw out) (kRaw w) (kRaw n1) (kRaw n2) (kRaw a1) (kRaw a2) feat
let cryptoLeF6K (out: KPtr) (w: KPtr) (n1: KPtr) (n2: KPtr) (r: KPtr) (iocap: KPtr) (a1: KPtr) (a2: KPtr) (feat: int) : int = cryptoLeF6 (kRaw out) (kRaw w) (kRaw n1) (kRaw n2) (kRaw r) (kRaw iocap) (kRaw a1) (kRaw a2) feat
let cryptoLeG2K (u: KPtr) (v: KPtr) (x: KPtr) (y: KPtr) (feat: int) : int = cryptoLeG2 (kRaw u) (kRaw v) (kRaw x) (kRaw y) feat
let cryptoLeAhK (out: KPtr) (irk: KPtr) (r: KPtr) (feat: int) : int = cryptoLeAh (kRaw out) (kRaw irk) (kRaw r) feat
