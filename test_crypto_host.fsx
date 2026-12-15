// Crypto intrinsics end to end through fsc (host run). Standard vectors:
// FIPS 180-4, RFC 4231, RFC 6070, FIPS 197, NIST GCM TC2, RFC 8439 2.8.2.
// Each case runs with feat = 0 (software paths) and feat = cryptoCpuFeatures ()
// and allocates between calls so FSC_GC_TORTURE=1 moves the buffers around.
// Buffers are int arrays; their addresses are taken right at each call (no
// allocation in between), so a moving GC can't leave a stale pointer.
let mem (n: int) : int[] = Array.zeroCreate ((n + 7) / 8 + 1)
let addr (a: int[]) = objAddr a + 16
let fill (a: int[]) (b: int[]) =
    for i in 0 .. b.Length - 1 do ptrWrite8 (addr a + i) b.[i]
let mutable fails = 0
let mutable passes = 0
let check (name: string) (a: int[]) (exp: int[]) =
    let mutable ok = true
    for i in 0 .. exp.Length - 1 do
        if ptrRead8 (addr a + i) <> exp.[i] then ok <- false
    if ok then passes <- passes + 1
    else
        fails <- fails + 1
        printfn "FAIL %s" name
let rec build (i: int) (acc: (int * int) list) = if i = 0 then acc else build (i - 1) ((i, i * 2) :: acc)
let churn (k: int) = List.length (build k [])
let runAll (feat: int) =

    let m = mem 3
    fill m [| 97; 98; 99 |]
    let o = mem 64
    churn 50 |> ignore
    let r = cryptoHash 3 (addr o) (addr m) 3 feat
    check "sha256 abc" o [| 186; 120; 22; 191; 143; 1; 207; 234; 65; 65; 64; 222; 93; 174; 34; 35; 176; 3; 97; 163; 150; 23; 122; 156; 180; 16; 255; 97; 242; 0; 21; 173 |]
    if r <> 32 then fails <- fails + 1
    cryptoHash 1 (addr o) (addr m) 3 feat |> ignore
    check "sha1 abc" o [| 169; 153; 62; 54; 71; 6; 129; 106; 186; 62; 37; 113; 120; 80; 194; 108; 156; 208; 216; 157 |]
    churn 30 |> ignore
    cryptoHash 5 (addr o) (addr m) 3 feat |> ignore
    check "sha512 abc" o [| 221; 175; 53; 161; 147; 97; 122; 186; 204; 65; 115; 73; 174; 32; 65; 49; 18; 230; 250; 78; 137; 169; 126; 162; 10; 158; 238; 230; 75; 85; 211; 154; 33; 146; 153; 42; 39; 79; 193; 168; 54; 186; 60; 35; 163; 254; 235; 189; 69; 77; 68; 35; 100; 60; 232; 14; 42; 154; 201; 79; 165; 76; 164; 159 |]
    let k = mem 20
    fill k [| 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11; 11 |]
    let d = mem 8
    fill d [| 72; 105; 32; 84; 104; 101; 114; 101 |]
    churn 40 |> ignore
    cryptoHmac 3 (addr o) (addr k) 20 (addr d) 8 feat |> ignore
    check "hmac-sha256 rfc4231 1" o [| 176; 52; 76; 97; 216; 219; 56; 83; 92; 168; 175; 206; 175; 11; 241; 43; 136; 29; 194; 0; 201; 131; 61; 167; 38; 233; 55; 108; 46; 50; 207; 247 |]
    let pw = mem 8
    fill pw [| 112; 97; 115; 115; 119; 111; 114; 100 |]
    let sa = mem 4
    fill sa [| 115; 97; 108; 116 |]
    churn 20 |> ignore
    cryptoPbkdf2 1 (addr o) 20 (addr pw) 8 (addr sa) 4 4096 feat |> ignore
    check "pbkdf2-sha1 rfc6070 4096" o [| 75; 0; 121; 1; 183; 101; 72; 154; 190; 173; 73; 217; 38; 247; 33; 208; 101; 164; 41; 193 |]
    let ac = mem 1472
    let ak = mem 16
    fill ak [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15 |]
    let ap = mem 16
    fill ap [| 0; 17; 34; 51; 68; 85; 102; 119; 136; 153; 170; 187; 204; 221; 238; 255 |]
    churn 60 |> ignore
    cryptoAesInit (addr ac) (addr ak) 16 feat |> ignore
    let ao = mem 16
    cryptoAesEcbEncrypt (addr ac) (addr ap) (addr ao) 1 feat |> ignore
    check "aes-128 fips197" ao [| 105; 196; 224; 216; 106; 123; 4; 48; 216; 205; 183; 128; 112; 180; 197; 90 |]
    cryptoAesEcbDecrypt (addr ac) (addr ao) (addr ap) 1 feat |> ignore
    check "aes-128 fips197 dec" ap [| 0; 17; 34; 51; 68; 85; 102; 119; 136; 153; 170; 187; 204; 221; 238; 255 |]
    let gk = mem 16
    cryptoAesInit (addr ac) (addr gk) 16 feat |> ignore
    let iv = mem 12
    let gp = mem 16
    let gc = mem 16
    let tg = mem 16
    churn 10 |> ignore
    cryptoAesGcmEncrypt (addr ac) (addr iv) 12 (addr iv) 0 (addr gp) (addr gc) 16 (addr tg) 16 feat |> ignore
    check "gcm tc2 ct" gc [| 3; 136; 218; 206; 96; 182; 163; 146; 243; 40; 194; 185; 113; 178; 254; 120 |]
    check "gcm tc2 tag" tg [| 171; 110; 71; 212; 44; 236; 19; 189; 245; 58; 103; 178; 18; 87; 189; 223 |]
    let okv = cryptoAesGcmDecrypt (addr ac) (addr iv) 12 (addr iv) 0 (addr gc) (addr gp) 16 (addr tg) 16 feat
    if okv <> 1 then (fails <- fails + 1; printfn "FAIL gcm dec ok")
    let ck = mem 32
    fill ck [| 128; 129; 130; 131; 132; 133; 134; 135; 136; 137; 138; 139; 140; 141; 142; 143; 144; 145; 146; 147; 148; 149; 150; 151; 152; 153; 154; 155; 156; 157; 158; 159 |]
    let cn = mem 12
    fill cn [| 7; 0; 0; 0; 64; 65; 66; 67; 68; 69; 70; 71 |]
    let ca = mem 12
    fill ca [| 80; 81; 82; 83; 192; 193; 194; 195; 196; 197; 198; 199 |]
    let cp = mem 114
    fill cp [| 76; 97; 100; 105; 101; 115; 32; 97; 110; 100; 32; 71; 101; 110; 116; 108; 101; 109; 101; 110; 32; 111; 102; 32; 116; 104; 101; 32; 99; 108; 97; 115; 115; 32; 111; 102; 32; 39; 57; 57; 58; 32; 73; 102; 32; 73; 32; 99; 111; 117; 108; 100; 32; 111; 102; 102; 101; 114; 32; 121; 111; 117; 32; 111; 110; 108; 121; 32; 111; 110; 101; 32; 116; 105; 112; 32; 102; 111; 114; 32; 116; 104; 101; 32; 102; 117; 116; 117; 114; 101; 44; 32; 115; 117; 110; 115; 99; 114; 101; 101; 110; 32; 119; 111; 117; 108; 100; 32; 98; 101; 32; 105; 116; 46 |]
    let cc = mem 114
    churn 70 |> ignore
    cryptoChacha20Poly1305Encrypt (addr ck) (addr cn) (addr ca) 12 (addr cp) (addr cc) 114 (addr tg) |> ignore
    check "chacha20-poly1305 ct" cc [| 211; 26; 141; 52; 100; 142; 96; 219; 123; 134; 175; 188; 83; 239; 126; 194; 164; 173; 237; 81; 41; 110; 8; 254; 169; 226; 181; 167; 54; 238; 98; 214; 61; 190; 164; 94; 140; 169; 103; 18; 130; 250; 251; 105; 218; 146; 114; 139; 26; 113; 222; 10; 158; 6; 11; 41; 5; 214; 165; 182; 126; 205; 59; 54; 146; 221; 189; 127; 45; 119; 139; 140; 152; 3; 174; 227; 40; 9; 27; 88; 250; 179; 36; 228; 250; 214; 117; 148; 85; 133; 128; 139; 72; 49; 215; 188; 63; 244; 222; 240; 142; 75; 122; 157; 229; 118; 210; 101; 134; 206; 198; 75; 97; 22 |]
    check "chacha20-poly1305 tag" tg [| 26; 225; 11; 89; 79; 9; 226; 106; 126; 144; 46; 203; 208; 96; 6; 145 |]
let runEc (feat: int) =
    let xk = mem 32
    fill xk [| 119; 7; 109; 10; 115; 24; 165; 125; 60; 22; 193; 114; 81; 178; 102; 69; 223; 76; 47; 135; 235; 192; 153; 42; 177; 119; 251; 165; 29; 185; 44; 42 |]
    let xo = mem 32
    churn 30 |> ignore
    cryptoX25519Base (addr xo) (addr xk) |> ignore
    check "x25519 rfc7748 6.1" xo [| 133; 32; 240; 9; 137; 48; 167; 84; 116; 139; 125; 220; 180; 62; 247; 90; 13; 191; 58; 13; 38; 56; 26; 244; 235; 164; 169; 142; 170; 155; 78; 106 |]
    let pk = mem 32
    fill pk [| 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 0; 2 |]
    let po = mem 64
    churn 30 |> ignore
    cryptoP256BaseMul (addr po) (addr pk) |> ignore
    check "p256 2G" po [| 124; 242; 123; 24; 141; 3; 79; 126; 138; 82; 56; 3; 4; 181; 26; 195; 192; 137; 105; 226; 119; 242; 27; 53; 166; 11; 72; 252; 71; 102; 153; 120; 7; 119; 85; 16; 219; 142; 208; 64; 41; 61; 154; 198; 159; 116; 48; 219; 186; 125; 173; 230; 60; 233; 130; 41; 158; 4; 183; 157; 34; 120; 115; 209 |]
    let ek = mem 32
    fill ek [| 76; 205; 8; 155; 40; 255; 150; 218; 157; 182; 195; 70; 236; 17; 78; 15; 91; 138; 49; 159; 53; 171; 166; 36; 218; 140; 246; 237; 79; 184; 166; 251 |]
    let em = mem 1
    fill em [| 114 |]
    let es = mem 64
    churn 30 |> ignore
    cryptoEd25519Sign (addr es) (addr ek) (addr em) 1 feat |> ignore
    check "ed25519 rfc8032 test2" es [| 146; 160; 9; 169; 240; 212; 202; 184; 114; 14; 130; 11; 95; 100; 37; 64; 162; 178; 123; 84; 22; 80; 63; 143; 179; 118; 34; 35; 235; 219; 105; 218; 8; 90; 193; 228; 62; 21; 153; 110; 69; 143; 54; 19; 208; 241; 29; 140; 56; 123; 46; 174; 180; 48; 42; 238; 176; 13; 41; 22; 18; 187; 12; 0 |]
runAll 0
let hw = cryptoCpuFeatures ()
runAll hw
runEc hw
printfn "crypto host: feat=%d pass=%d fail=%d" hw passes fails
fails
