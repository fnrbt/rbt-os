/// Hash family for the crypto routines: SHA-1, SHA-224/256, SHA-384/512
/// (soft and SHA-NI block functions), streaming contexts, HMAC, HKDF,
/// PBKDF2 and the IEEE 802.11 PRF/KDF.
///
/// All routines are SysV (args rdi, rsi, rdx, rcx, r8, r9, then stack;
/// rbx/rbp/r12-r15 preserved; any xmm clobbered). They never allocate and
/// never reach a GC safepoint, so a crypto frame is never on the stack during
/// a collection and needs no stack map.
module Fsc.Asm.CryptoHash

open Fsc.Asm.CryptoAsm

// Feature bits (crypto_cpu_features)
let FEAT_AES = 1        // AES-NI (+SSSE3)
let FEAT_PCLMUL = 2     // PCLMULQDQ (+SSSE3)
let FEAT_SHA = 4        // SHA-NI (+SSSE3, SSE4.1)
let FEAT_RDRAND = 8
let FEAT_RDSEED = 16

// Algorithm ids
let ALG_SHA1 = 1
let ALG_SHA224 = 2
let ALG_SHA256 = 3
let ALG_SHA384 = 4
let ALG_SHA512 = 5

// Hash context layout (HASH_CTX_SIZE bytes, caller memory, any alignment)
let HC_ALG = 0
let HC_BUFN = 8
let HC_TOTAL = 16
let HC_STATE = 32
let HC_BUF = 96
let HASH_CTX_SIZE = 224
let HMAC_CTX_SIZE = 2 * HASH_CTX_SIZE

// ============================================================================
// Constants
// ============================================================================

let sha256K : uint32[] = [|
    0x428a2f98u; 0x71374491u; 0xb5c0fbcfu; 0xe9b5dba5u; 0x3956c25bu; 0x59f111f1u; 0x923f82a4u; 0xab1c5ed5u
    0xd807aa98u; 0x12835b01u; 0x243185beu; 0x550c7dc3u; 0x72be5d74u; 0x80deb1feu; 0x9bdc06a7u; 0xc19bf174u
    0xe49b69c1u; 0xefbe4786u; 0x0fc19dc6u; 0x240ca1ccu; 0x2de92c6fu; 0x4a7484aau; 0x5cb0a9dcu; 0x76f988dau
    0x983e5152u; 0xa831c66du; 0xb00327c8u; 0xbf597fc7u; 0xc6e00bf3u; 0xd5a79147u; 0x06ca6351u; 0x14292967u
    0x27b70a85u; 0x2e1b2138u; 0x4d2c6dfcu; 0x53380d13u; 0x650a7354u; 0x766a0abbu; 0x81c2c92eu; 0x92722c85u
    0xa2bfe8a1u; 0xa81a664bu; 0xc24b8b70u; 0xc76c51a3u; 0xd192e819u; 0xd6990624u; 0xf40e3585u; 0x106aa070u
    0x19a4c116u; 0x1e376c08u; 0x2748774cu; 0x34b0bcb5u; 0x391c0cb3u; 0x4ed8aa4au; 0x5b9cca4fu; 0x682e6ff3u
    0x748f82eeu; 0x78a5636fu; 0x84c87814u; 0x8cc70208u; 0x90befffau; 0xa4506cebu; 0xbef9a3f7u; 0xc67178f2u |]

let sha512K : uint64[] = [|
    0x428a2f98d728ae22UL; 0x7137449123ef65cdUL; 0xb5c0fbcfec4d3b2fUL; 0xe9b5dba58189dbbcUL
    0x3956c25bf348b538UL; 0x59f111f1b605d019UL; 0x923f82a4af194f9bUL; 0xab1c5ed5da6d8118UL
    0xd807aa98a3030242UL; 0x12835b0145706fbeUL; 0x243185be4ee4b28cUL; 0x550c7dc3d5ffb4e2UL
    0x72be5d74f27b896fUL; 0x80deb1fe3b1696b1UL; 0x9bdc06a725c71235UL; 0xc19bf174cf692694UL
    0xe49b69c19ef14ad2UL; 0xefbe4786384f25e3UL; 0x0fc19dc68b8cd5b5UL; 0x240ca1cc77ac9c65UL
    0x2de92c6f592b0275UL; 0x4a7484aa6ea6e483UL; 0x5cb0a9dcbd41fbd4UL; 0x76f988da831153b5UL
    0x983e5152ee66dfabUL; 0xa831c66d2db43210UL; 0xb00327c898fb213fUL; 0xbf597fc7beef0ee4UL
    0xc6e00bf33da88fc2UL; 0xd5a79147930aa725UL; 0x06ca6351e003826fUL; 0x142929670a0e6e70UL
    0x27b70a8546d22ffcUL; 0x2e1b21385c26c926UL; 0x4d2c6dfc5ac42aedUL; 0x53380d139d95b3dfUL
    0x650a73548baf63deUL; 0x766a0abb3c77b2a8UL; 0x81c2c92e47edaee6UL; 0x92722c851482353bUL
    0xa2bfe8a14cf10364UL; 0xa81a664bbc423001UL; 0xc24b8b70d0f89791UL; 0xc76c51a30654be30UL
    0xd192e819d6ef5218UL; 0xd69906245565a910UL; 0xf40e35855771202aUL; 0x106aa07032bbd1b8UL
    0x19a4c116b8d2d0c8UL; 0x1e376c085141ab53UL; 0x2748774cdf8eeb99UL; 0x34b0bcb5e19b48a8UL
    0x391c0cb3c5c95a63UL; 0x4ed8aa4ae3418acbUL; 0x5b9cca4f7763e373UL; 0x682e6ff3d6b2b8a3UL
    0x748f82ee5defb2fcUL; 0x78a5636f43172f60UL; 0x84c87814a1f0ab72UL; 0x8cc702081a6439ecUL
    0x90befffa23631e28UL; 0xa4506cebde82bde9UL; 0xbef9a3f7b2c67915UL; 0xc67178f2e372532bUL
    0xca273eceea26619cUL; 0xd186b8c721c0c207UL; 0xeada7dd6cde0eb1eUL; 0xf57d4f7fee6ed178UL
    0x06f067aa72176fbaUL; 0x0a637dc5a2c898a6UL; 0x113f9804bef90daeUL; 0x1b710b35131c471bUL
    0x28db77f523047d84UL; 0x32caab7b40c72493UL; 0x3c9ebe0a15c9bebcUL; 0x431d67c49c100d4cUL
    0x4cc5d4becb3e42b6UL; 0x597f299cfc657e2aUL; 0x5fcb6fab3ad6faecUL; 0x6c44198c4a475817UL |]

let ivSha1 = u32arr [| 0x67452301u; 0xEFCDAB89u; 0x98BADCFEu; 0x10325476u; 0xC3D2E1F0u |]
let ivSha224 = u32arr [| 0xc1059ed8u; 0x367cd507u; 0x3070dd17u; 0xf70e5939u; 0xffc00b31u; 0x68581511u; 0x64f98fa7u; 0xbefa4fa4u |]
let ivSha256 = u32arr [| 0x6a09e667u; 0xbb67ae85u; 0x3c6ef372u; 0xa54ff53au; 0x510e527fu; 0x9b05688cu; 0x1f83d9abu; 0x5be0cd19u |]
let ivSha384 = u64arr [| 0xcbbb9d5dc1059ed8UL; 0x629a292a367cd507UL; 0x9159015a3070dd17UL; 0x152fecd8f70e5939UL
                         0x67332667ffc00b31UL; 0x8eb44a8768581511UL; 0xdb0c2e0d64f98fa7UL; 0x47b5481dbefa4fa4UL |]
let ivSha512 = u64arr [| 0x6a09e667f3bcc908UL; 0xbb67ae8584caa73bUL; 0x3c6ef372fe94f82bUL; 0xa54ff53a5f1d36f1UL
                         0x510e527fade682d1UL; 0x9b05688c2b3e6c1fUL; 0x1f83d9abfb41bd6bUL; 0x5be0cd19137e2179UL |]

/// pshufb mask that byte-swaps each 32-bit lane
let bswap32Mask = [| 3uy;2uy;1uy;0uy; 7uy;6uy;5uy;4uy; 11uy;10uy;9uy;8uy; 15uy;14uy;13uy;12uy |]
/// pshufb mask that reverses all 16 bytes
let bswap128Mask = [| 15uy;14uy;13uy;12uy;11uy;10uy;9uy;8uy;7uy;6uy;5uy;4uy;3uy;2uy;1uy;0uy |]

// ============================================================================
// Block functions: (state rdi, data rsi, nblocks rdx). State is native words.
// ============================================================================

/// SHA-256 soft. a..h in r8d..r15d; temps eax/ebx/ecx/edx; W[64] at [rsp].
let sha256BlocksSoft (a: Asm) =
    let f = prologue a calleeSaved (256 + 16)
    let kL = a.L "k256"
    a.Data(kL, u32arr sha256K)
    a.st(m rsp 256, rdx)
    let top = a.L "blk"
    let done_ = a.L "done"
    a.Label top
    a.cmpmi(m rsp 256, 0)
    a.jcc(cE, done_)
    let v = [| r8; r9; r10; r11; r12; r13; r14; r15 |]
    for i in 0 .. 7 do a.ld32(v.[i], m rdi (4 * i))
    for i in 0 .. 63 do
        // message schedule
        if i < 16 then
            a.ld32(rax, m rsi (4 * i)); a.bswap32 rax; a.st32(m rsp (4 * i), rax)
        else
            a.ld32(rax, m rsp (4 * (i - 15)))
            a.mov32(rbx, rax); a.mov32(rcx, rax)
            a.ror32(rax, 7); a.ror32(rbx, 18); a.shr32(rcx, 3)
            a.xor32(rax, rbx); a.xor32(rax, rcx)
            a.ld32(rbx, m rsp (4 * (i - 2)))
            a.mov32(rcx, rbx); a.mov32(rdx, rbx)
            a.ror32(rbx, 17); a.ror32(rcx, 19); a.shr32(rdx, 10)
            a.xor32(rbx, rcx); a.xor32(rbx, rdx)
            a.add32(rax, rbx)
            a.add32m(rax, m rsp (4 * (i - 7)))
            a.add32m(rax, m rsp (4 * (i - 16)))
            a.st32(m rsp (4 * i), rax)
        let A = v.[(64 - i) % 8]
        let B = v.[(65 - i) % 8]
        let C = v.[(66 - i) % 8]
        let D = v.[(67 - i) % 8]
        let E = v.[(68 - i) % 8]
        let F = v.[(69 - i) % 8]
        let G = v.[(70 - i) % 8]
        let H = v.[(71 - i) % 8]
        // S1(e)
        a.mov32(rax, E); a.ror32(rax, 6); a.mov32(rbx, E); a.ror32(rbx, 11); a.xor32(rax, rbx)
        a.ror32(rbx, 14); a.xor32(rax, rbx)
        // Ch(e,f,g) = ((f^g)&e)^g
        a.mov32(rbx, F); a.xor32(rbx, G); a.and32(rbx, E); a.xor32(rbx, G)
        a.add32(H, rax); a.add32(H, rbx)
        a.add32m(H, ripd kL (4 * i))
        a.add32m(H, m rsp (4 * i))
        a.add32(D, H)
        // S0(a)
        a.mov32(rax, A); a.ror32(rax, 2); a.mov32(rbx, A); a.ror32(rbx, 13); a.xor32(rax, rbx)
        a.ror32(rbx, 9); a.xor32(rax, rbx)
        a.add32(H, rax)
        // Maj(a,b,c) = ((a|b)&c)|(a&b)
        a.mov32(rbx, A); a.or32(rbx, B); a.and32(rbx, C); a.mov32(rcx, A); a.and32(rcx, B); a.or32(rbx, rcx)
        a.add32(H, rbx)
    for i in 0 .. 7 do a.add32mr(m rdi (4 * i), v.[i])
    a.addi(rsi, 64)
    a.addmi(m rsp 256, -1)
    a.jmp top
    a.Label done_
    zeroBytes a rsp 0 256
    epilogue a f

/// SHA-512 soft. a..h in r8..r15; W[80] at [rsp].
let sha512BlocksSoft (a: Asm) =
    let f = prologue a calleeSaved (640 + 16)
    let kL = a.L "k512"
    a.Data(kL, u64arr sha512K)
    a.st(m rsp 640, rdx)
    let top = a.L "blk"
    let done_ = a.L "done"
    a.Label top
    a.cmpmi(m rsp 640, 0)
    a.jcc(cE, done_)
    let v = [| r8; r9; r10; r11; r12; r13; r14; r15 |]
    for i in 0 .. 7 do a.ld(v.[i], m rdi (8 * i))
    for i in 0 .. 79 do
        if i < 16 then
            a.ld(rax, m rsi (8 * i)); a.bswap rax; a.st(m rsp (8 * i), rax)
        else
            a.ld(rax, m rsp (8 * (i - 15)))
            a.mov(rbx, rax); a.mov(rcx, rax)
            a.ror(rax, 1); a.ror(rbx, 8); a.shr(rcx, 7)
            a.xor(rax, rbx); a.xor(rax, rcx)
            a.ld(rbx, m rsp (8 * (i - 2)))
            a.mov(rcx, rbx); a.mov(rdx, rbx)
            a.ror(rbx, 19); a.ror(rcx, 61); a.shr(rdx, 6)
            a.xor(rbx, rcx); a.xor(rbx, rdx)
            a.add(rax, rbx)
            a.addm(rax, m rsp (8 * (i - 7)))
            a.addm(rax, m rsp (8 * (i - 16)))
            a.st(m rsp (8 * i), rax)
        let A = v.[(80 - i) % 8]
        let B = v.[(81 - i) % 8]
        let C = v.[(82 - i) % 8]
        let D = v.[(83 - i) % 8]
        let E = v.[(84 - i) % 8]
        let F = v.[(85 - i) % 8]
        let G = v.[(86 - i) % 8]
        let H = v.[(87 - i) % 8]
        // S1(e) = ror14 ^ ror18 ^ ror41
        a.mov(rax, E); a.ror(rax, 14); a.mov(rbx, E); a.ror(rbx, 18); a.xor(rax, rbx)
        a.ror(rbx, 23); a.xor(rax, rbx)
        a.mov(rbx, F); a.xor(rbx, G); a.and_(rbx, E); a.xor(rbx, G)
        a.add(H, rax); a.add(H, rbx)
        a.addm(H, ripd kL (8 * i))
        a.addm(H, m rsp (8 * i))
        a.add(D, H)
        // S0(a) = ror28 ^ ror34 ^ ror39
        a.mov(rax, A); a.ror(rax, 28); a.mov(rbx, A); a.ror(rbx, 34); a.xor(rax, rbx)
        a.ror(rbx, 5); a.xor(rax, rbx)
        a.add(H, rax)
        a.mov(rbx, A); a.or_(rbx, B); a.and_(rbx, C); a.mov(rcx, A); a.and_(rcx, B); a.or_(rbx, rcx)
        a.add(H, rbx)
    for i in 0 .. 7 do a.addmr(m rdi (8 * i), v.[i])
    a.addi(rsi, 128)
    a.addmi(m rsp 640, -1)
    a.jmp top
    a.Label done_
    zeroBytes a rsp 0 640
    epilogue a f

/// SHA-1 soft. a..e in r8d..r12d; W[80] at [rsp].
let sha1BlocksSoft (a: Asm) =
    let f = prologue a calleeSaved (320 + 16)
    a.st(m rsp 320, rdx)
    let top = a.L "blk"
    let done_ = a.L "done"
    a.Label top
    a.cmpmi(m rsp 320, 0)
    a.jcc(cE, done_)
    let v = [| r8; r9; r10; r11; r12 |]
    for i in 0 .. 4 do a.ld32(v.[i], m rdi (4 * i))
    for i in 0 .. 79 do
        if i < 16 then
            a.ld32(rax, m rsi (4 * i)); a.bswap32 rax; a.st32(m rsp (4 * i), rax)
        else
            a.ld32(rax, m rsp (4 * (i - 3)))
            a.xor32m(rax, m rsp (4 * (i - 8)))
            a.xor32m(rax, m rsp (4 * (i - 14)))
            a.xor32m(rax, m rsp (4 * (i - 16)))
            a.rol32(rax, 1)
            a.st32(m rsp (4 * i), rax)
        let A = v.[(80 - i) % 5]
        let B = v.[(81 - i) % 5]
        let C = v.[(82 - i) % 5]
        let D = v.[(83 - i) % 5]
        let E = v.[(84 - i) % 5]
        // f(b,c,d)
        if i < 20 then
            a.mov32(rbx, C); a.xor32(rbx, D); a.and32(rbx, B); a.xor32(rbx, D)
        elif i < 40 || i >= 60 then
            a.mov32(rbx, B); a.xor32(rbx, C); a.xor32(rbx, D)
        else
            a.mov32(rbx, B); a.or32(rbx, C); a.and32(rbx, D); a.mov32(rcx, B); a.and32(rcx, C); a.or32(rbx, rcx)
        let k = if i < 20 then 0x5A827999 elif i < 40 then 0x6ED9EBA1 elif i < 60 then int 0x8F1BBCDCu else int 0xCA62C1D6u
        a.add32(E, rbx)
        a.addi32(E, k)
        a.add32m(E, m rsp (4 * i))
        a.mov32(rax, A); a.rol32(rax, 5); a.add32(E, rax)
        a.rol32(B, 30)
    for i in 0 .. 4 do a.add32mr(m rdi (4 * i), v.[i])
    a.addi(rsi, 64)
    a.addmi(m rsp 320, -1)
    a.jmp top
    a.Label done_
    zeroBytes a rsp 0 320
    epilogue a f

type Asm with
    member a.pblendw(d: int, s: int, imm: int) =
        // 66 0F 3A 0E /r ib
        a.Byte 0x66uy
        if d >= 8 || s >= 8 then a.Byte(byte (0x40 ||| (((d >>> 3) &&& 1) <<< 2) ||| ((s >>> 3) &&& 1)))
        a.Bytes [0x0Fuy; 0x3Auy; 0x0Euy]
        a.Byte(byte (0xC0 ||| ((d &&& 7) <<< 3) ||| (s &&& 7)))
        a.Byte(byte imm)

/// SHA-256 with SHA-NI (Linux sha256_ni_asm.S structure)
let sha256BlocksNi (a: Asm) =
    let kL = a.L "k256"
    let mL = a.L "bsw"
    a.Data(kL, u32arr sha256K)
    a.Data(mL, bswap32Mask)
    let MSG, S0, S1, TMP, SHUF, A0, B0 = 0, 1, 2, 7, 8, 9, 10
    let M = [| 3; 4; 5; 6 |]
    a.movdqu(S0, m rdi 0)
    a.movdqu(S1, m rdi 16)
    a.pshufd(S0, S0, 0xB1)
    a.pshufd(S1, S1, 0x1B)
    a.movdqa(TMP, S0)
    a.palignr(S0, S1, 8)
    a.pblendw(S1, TMP, 0xF0)
    a.movdqu(SHUF, rip mL)
    let top = a.L "blk"
    let done_ = a.L "done"
    a.Label top
    a.test(rdx, rdx)
    a.jcc(cE, done_)
    a.movdqa(A0, S0)
    a.movdqa(B0, S1)
    for g in 0 .. 15 do
        let i = g * 4
        let m0 = M.[g % 4]
        let m1 = M.[(g + 1) % 4]
        let m3 = M.[(g + 3) % 4]
        if i < 16 then
            a.movdqu(m0, m rsi (i * 4))
            a.pshufb(m0, SHUF)
        a.movdqu(MSG, ripd kL (i * 4))
        a.paddd(MSG, m0)
        a.sha256rnds2(S1, S0)
        if i >= 12 && i < 60 then
            a.movdqa(TMP, m0)
            a.palignr(TMP, m3, 4)
            a.paddd(m1, TMP)
            a.sha256msg2(m1, m0)
        a.punpckhqdq(MSG, MSG)
        a.sha256rnds2(S0, S1)
        if i >= 4 && i < 52 then
            a.sha256msg1(m3, m0)
    a.paddd(S0, A0)
    a.paddd(S1, B0)
    a.addi(rsi, 64)
    a.dec rdx
    a.jmp top
    a.Label done_
    a.pshufd(S0, S0, 0x1B)
    a.pshufd(S1, S1, 0xB1)
    a.movdqa(TMP, S0)
    a.pblendw(S0, S1, 0xF0)
    a.palignr(S1, TMP, 8)
    a.movdqus(m rdi 0, S0)
    a.movdqus(m rdi 16, S1)
    a.ret()

/// SHA-1 with SHA-NI (Linux sha1_ni_asm.S structure)
let sha1BlocksNi (a: Asm) =
    let mL = a.L "bsw"
    a.Data(mL, bswap128Mask)
    let ABCD, E0, E1, SHUF, SE, SABCD = 0, 1, 2, 7, 8, 9
    let M = [| 3; 4; 5; 6 |]
    a.ld32(rax, m rdi 16)
    a.pxor(E0, E0)
    a.pinsrd(E0, rax, 3)
    a.movdqu(ABCD, m rdi 0)
    a.pshufd(ABCD, ABCD, 0x1B)
    a.movdqu(SHUF, rip mL)
    let top = a.L "blk"
    let done_ = a.L "done"
    a.Label top
    a.test(rdx, rdx)
    a.jcc(cE, done_)
    a.movdqa(SE, E0)
    a.movdqa(SABCD, ABCD)
    for g in 0 .. 19 do
        let fn = g / 5
        let mg = M.[g % 4]
        if g < 4 then
            a.movdqu(mg, m rsi (16 * g))
            a.pshufb(mg, SHUF)
        if g = 0 then
            a.paddd(E0, mg)
            a.movdqa(E1, ABCD)
            a.sha1rnds4(ABCD, E0, fn)
        else
            let eg = if g % 2 = 0 then E0 else E1
            let en = if g % 2 = 0 then E1 else E0
            a.sha1nexte(eg, mg)
            a.movdqa(en, ABCD)
            if g >= 3 && g <= 18 then a.sha1msg2(M.[(g + 1) % 4], mg)
            a.sha1rnds4(ABCD, eg, fn)
            if g >= 1 && g <= 16 then a.sha1msg1(M.[(g + 3) % 4], mg)
            if g >= 2 && g <= 17 then a.pxor(M.[(g + 2) % 4], mg)
    a.sha1nexte(E0, SE)
    a.paddd(ABCD, SABCD)
    a.addi(rsi, 64)
    a.dec rdx
    a.jmp top
    a.Label done_
    a.pshufd(ABCD, ABCD, 0x1B)
    a.movdqus(m rdi 0, ABCD)
    a.pextrd(rax, E0, 3)
    a.st32(m rdi 16, rax)
    a.ret()

// ============================================================================
// Streaming hash context
// ============================================================================

/// hash_compress(ctx rdi, data rsi, nblocks rdx, feat rcx): dispatch on alg.
let hashCompress (a: Asm) =
    let lSha1 = a.L "s1"
    let lSha256 = a.L "s256"
    let lSha512 = a.L "s512"
    a.ld(rax, m rdi HC_ALG)
    a.lea(rdi, m rdi HC_STATE)
    a.cmpi(rax, ALG_SHA1); a.jcc(cE, lSha1)
    a.cmpi(rax, ALG_SHA256); a.jcc(cBE, lSha256)
    a.jmp lSha512
    a.Label lSha1
    let soft1 = a.L "s1s"
    a.testi(rcx, FEAT_SHA); a.jcc(cE, soft1)
    a.jmpExt "sha1_blocks_ni"
    a.Label soft1
    a.jmpExt "sha1_blocks_soft"
    a.Label lSha256
    let soft2 = a.L "s2s"
    a.testi(rcx, FEAT_SHA); a.jcc(cE, soft2)
    a.jmpExt "sha256_blocks_ni"
    a.Label soft2
    a.jmpExt "sha256_blocks_soft"
    a.Label lSha512
    a.jmpExt "sha512_blocks_soft"

/// Block size (rax) for alg in rax-holding register; clobbers nothing else.
let private blockSizeOf (a: Asm) (dst: int) (algReg: int) =
    // 64 for alg <= 3, else 128
    a.movi(dst, 64)
    let l = a.L "bs"
    a.cmpi(algReg, ALG_SHA256)
    a.jcc(cBE, l)
    a.movi(dst, 128)
    a.Label l

/// hash_init(ctx rdi, alg rsi). Returns digest length, or 0 for a bad alg.
let hashInit (a: Asm) =
    let ivs = [| ivSha1; ivSha224; ivSha256; ivSha384; ivSha512 |]
    let lens = [| 20; 28; 32; 48; 64 |]
    let bad = a.L "bad"
    a.cmpi(rsi, 1); a.jcc(cL, bad)
    a.cmpi(rsi, 5); a.jcc(cG, bad)
    a.st(m rdi HC_ALG, rsi)
    a.sti(m rdi HC_BUFN, 0)
    a.sti(m rdi HC_TOTAL, 0)
    a.sti(m rdi (HC_TOTAL + 8), 0)
    for k in 0 .. 4 do
        let nxt = a.L "nx"
        let lab = a.L "iv"
        let iv = Array.append ivs.[k] (Array.zeroCreate (64 - ivs.[k].Length))
        a.Data(lab, iv)
        a.cmpi(rsi, k + 1); a.jcc(cNE, nxt)
        for j in 0 .. 3 do
            a.movdqu(0, ripd lab (16 * j))
            a.movdqus(m rdi (HC_STATE + 16 * j), 0)
        a.movi(rax, lens.[k])
        a.ret()
        a.Label nxt
    a.Label bad
    a.xor32(rax, rax)
    a.ret()

/// hash_update(ctx rdi, data rsi, len rdx, feat rcx)
let hashUpdate (a: Asm) =
    // rbx=ctx r12=data r13=len r14=feat r15=blocksize
    let f = prologue a calleeSaved 0
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx)
    a.ld(rax, m rbx HC_ALG)
    blockSizeOf a r15 rax
    a.addmr(m rbx HC_TOTAL, r13)
    // partial buffer fill
    let noPartial = a.L "np"
    let done_ = a.L "done"
    a.ld(rax, m rbx HC_BUFN)
    a.test(rax, rax); a.jcc(cE, noPartial)
    // n = min(len, B - bufn)
    a.mov(rcx, r15); a.sub(rcx, rax)
    a.cmp(rcx, r13); a.cmov(cA, rcx, r13)
    // copy rcx bytes to buf+bufn
    a.lea(rdi, mx rbx rax 1 HC_BUF)
    a.mov(rsi, r12)
    a.add(r12, rcx); a.sub(r13, rcx)
    a.addmr(m rbx HC_BUFN, rcx)
    a.repMovsb()
    a.ld(rax, m rbx HC_BUFN)
    a.cmp(rax, r15); a.jcc(cNE, done_)
    a.mov(rdi, rbx); a.lea(rsi, m rbx HC_BUF); a.movi(rdx, 1); a.mov(rcx, r14)
    a.call "hash_compress"
    a.sti(m rbx HC_BUFN, 0)
    a.Label noPartial
    // full blocks directly from data
    a.mov(rax, r13); a.xor32(rdx, rdx)
    // nblocks = len / B  (B is 64 or 128: shift)
    let b128 = a.L "b128"
    let have = a.L "have"
    a.cmpi(r15, 64); a.jcc(cNE, b128)
    a.shr(rax, 6); a.jmp have
    a.Label b128
    a.shr(rax, 7)
    a.Label have
    let noFull = a.L "nf"
    a.test(rax, rax); a.jcc(cE, noFull)
    a.mov(rdx, rax)
    a.imul(rax, r15)
    a.add(r12, rax); a.sub(r13, rax)
    a.sub(r12, rax)   // r12 back to start for the call; advanced after
    a.push rax; a.push rax
    a.mov(rdi, rbx); a.mov(rsi, r12); a.mov(rcx, r14)
    a.call "hash_compress"
    a.pop rax; a.pop rax
    a.add(r12, rax)
    a.Label noFull
    // remainder (< B) into the buffer
    a.test(r13, r13); a.jcc(cE, done_)
    a.lea(rdi, m rbx HC_BUF)
    a.mov(rsi, r12); a.mov(rcx, r13)
    a.st(m rbx HC_BUFN, r13)
    a.repMovsb()
    a.Label done_
    epilogue a f

/// hash_final(ctx rdi, out rsi, feat rdx). Returns digest length.
let hashFinal (a: Asm) =
    // rbx=ctx r12=out r13=feat r14=B r15=alg
    let f = prologue a calleeSaved 0
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx)
    a.ld(r15, m rbx HC_ALG)
    blockSizeOf a r14 r15
    // buf[bufn++] = 0x80
    a.ld(rax, m rbx HC_BUFN)
    a.sti8(mx rbx rax 1 HC_BUF, 0x80)
    a.inc rax
    // lenField = 8 (B=64) or 16 (B=128)
    a.mov(rcx, r14); a.shr(rcx, 3)       // 8 or 16
    a.mov(rdx, r14); a.sub(rdx, rcx)     // B - lenField
    let fits = a.L "fits"
    a.cmp(rax, rdx); a.jcc(cBE, fits)
    // zero rest, compress, start fresh
    a.lea(rdi, mx rbx rax 1 HC_BUF)
    a.mov(rcx, r14); a.sub(rcx, rax)
    a.push rax; a.xor32(rax, rax); a.repStosb(); a.pop rax
    a.mov(rdi, rbx); a.lea(rsi, m rbx HC_BUF); a.movi(rdx, 1); a.mov(rcx, r13)
    a.call "hash_compress"
    a.xor32(rax, rax)
    a.Label fits
    // zero from rax to B-8
    a.lea(rdi, mx rbx rax 1 HC_BUF)
    a.mov(rcx, r14); a.subi(rcx, 8); a.sub(rcx, rax)
    a.xor32(rax, rax); a.repStosb()
    // big-endian bit length in the last 8 bytes; for B=128 the high 8 bytes
    // (already zeroed above for the low part) get total>>61.
    a.ld(rax, m rbx HC_TOTAL)
    a.mov(rcx, rax); a.shr(rcx, 61)
    a.shl(rax, 3); a.bswap rax
    a.st(mx rbx r14 1 (HC_BUF - 8), rax)
    let b64 = a.L "b64"
    a.cmpi(r14, 64); a.jcc(cE, b64)
    a.bswap rcx
    a.st(mx rbx r14 1 (HC_BUF - 16), rcx)
    a.Label b64
    a.mov(rdi, rbx); a.lea(rsi, m rbx HC_BUF); a.movi(rdx, 1); a.mov(rcx, r13)
    a.call "hash_compress"
    // output: SHA-1/224/256: big-endian 32-bit words; 384/512: 64-bit words
    let w64 = a.L "w64"
    let fin = a.L "fin"
    // digest length into rdx
    a.movi(rdx, 20)
    a.cmpi(r15, ALG_SHA224); a.movi(rax, 28); a.cmov(cE, rdx, rax)
    a.cmpi(r15, ALG_SHA256); a.movi(rax, 32); a.cmov(cE, rdx, rax)
    a.cmpi(r15, ALG_SHA384); a.movi(rax, 48); a.cmov(cE, rdx, rax)
    a.cmpi(r15, ALG_SHA512); a.movi(rax, 64); a.cmov(cE, rdx, rax)
    a.push rdx; a.push rdx
    a.cmpi(r15, ALG_SHA256); a.jcc(cA, w64)
    // 32-bit words: n = len/4
    a.xor32(rcx, rcx)
    let l32 = a.L "l32"
    a.Label l32
    a.ld32(rax, mx rbx rcx 4 HC_STATE); a.bswap32 rax; a.st32(mx r12 rcx 4 0, rax)
    a.inc rcx
    a.mov(rax, rcx); a.shl(rax, 2); a.cmp(rax, rdx); a.jcc(cB, l32)
    a.jmp fin
    a.Label w64
    a.xor32(rcx, rcx)
    let l64 = a.L "l64"
    a.Label l64
    a.ld(rax, mx rbx rcx 8 HC_STATE); a.bswap rax; a.st(mx r12 rcx 8 0, rax)
    a.inc rcx
    a.mov(rax, rcx); a.shl(rax, 3); a.cmp(rax, rdx); a.jcc(cB, l64)
    a.Label fin
    a.pop rax; a.pop rax
    epilogue a f

/// crypto_hash(alg rdi, out rsi, data rdx, len rcx, feat r8) -> digest length (0 = bad alg)
let hashOneShot (a: Asm) =
    let f = prologue a calleeSaved HASH_CTX_SIZE
    a.mov(rbx, rsi); a.mov(r12, rdx); a.mov(r13, rcx); a.mov(r14, r8)
    a.mov(rsi, rdi); a.mov(rdi, rsp)
    a.call "hash_init"
    let bad = a.L "bad"
    a.test(rax, rax); a.jcc(cE, bad)
    a.mov(rdi, rsp); a.mov(rsi, r12); a.mov(rdx, r13); a.mov(rcx, r14)
    a.call "hash_update"
    a.mov(rdi, rsp); a.mov(rsi, rbx); a.mov(rdx, r14)
    a.call "hash_final"
    a.Label bad
    epilogue a f

// ============================================================================
// HMAC (ctx = inner hash ctx || outer hash ctx)
// ============================================================================

/// hmac_init(hctx rdi, alg rsi, key rdx, keyLen rcx, feat r8) -> digest length (0 = bad alg)
let hmacInit (a: Asm) =
    // frame: [rsp+0..127] key block, [rsp+128..] temp hash ctx
    let f = prologue a calleeSaved (128 + HASH_CTX_SIZE)
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx); a.mov(r15, r8)
    // zero key block
    a.mov(rdi, rsp); a.movi(rcx, 128); a.xor32(rax, rax); a.repStosb()
    // init inner ctx to learn digest length / validate alg
    a.mov(rdi, rbx); a.mov(rsi, r12); a.call "hash_init"
    let bad = a.L "bad"
    a.test(rax, rax); a.jcc(cE, bad)
    a.ld(rax, m rbx HC_ALG)
    blockSizeOf a rcx rax
    let short = a.L "short"
    a.cmp(r14, rcx); a.jcc(cBE, short)
    // long key: hash it into the key block
    a.lea(rdi, m rsp 128); a.mov(rsi, r12); a.call "hash_init"
    a.lea(rdi, m rsp 128); a.mov(rsi, r13); a.mov(rdx, r14); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp 128); a.mov(rsi, rsp); a.mov(rdx, r15); a.call "hash_final"
    let keyed = a.L "keyed"
    a.jmp keyed
    a.Label short
    a.mov(rdi, rsp); a.mov(rsi, r13); a.mov(rcx, r14); a.repMovsb()
    a.Label keyed
    // ipad
    a.movi(rax, 0x36363636); a.mov(rcx, rax); a.shl(rcx, 32); a.or_(rax, rcx)
    for i in 0 .. 15 do a.xormr(m rsp (8 * i), rax)
    a.mov(rdi, rbx); a.mov(rsi, r12); a.call "hash_init"
    a.ld(rax, m rbx HC_ALG)
    blockSizeOf a rdx rax
    a.mov(rdi, rbx); a.mov(rsi, rsp); a.mov(rcx, r15); a.call "hash_update"
    // opad = ipad ^ (0x36 ^ 0x5c)
    a.movi(rax, 0x6a6a6a6a); a.mov(rcx, rax); a.shl(rcx, 32); a.or_(rax, rcx)
    for i in 0 .. 15 do a.xormr(m rsp (8 * i), rax)
    a.lea(rdi, m rbx HASH_CTX_SIZE); a.mov(rsi, r12); a.call "hash_init"
    a.ld(rax, m rbx HC_ALG)
    blockSizeOf a rdx rax
    a.lea(rdi, m rbx HASH_CTX_SIZE); a.mov(rsi, rsp); a.mov(rcx, r15); a.call "hash_update"
    zeroBytes a rsp 0 128
    a.mov(rdi, r12)
    a.call "hash_digest_len"
    a.Label bad
    epilogue a f

/// hash_digest_len(alg rdi) -> rax
let hashDigestLen (a: Asm) =
    a.xor32(rax, rax)
    for (alg, len) in [ (1, 20); (2, 28); (3, 32); (4, 48); (5, 64) ] do
        a.cmpi(rdi, alg); a.movi(rcx, len); a.cmov(cE, rax, rcx)
    a.ret()

/// hmac_update(hctx rdi, data rsi, len rdx, feat rcx) = hash_update on the inner ctx
let hmacUpdate (a: Asm) =
    a.push rbp   // keep the stack 16-aligned for the tail call target
    a.call "hash_update"
    a.pop rbp
    a.ret()

/// hmac_final(hctx rdi, out rsi, feat rdx) -> digest length
let hmacFinal (a: Asm) =
    let f = prologue a calleeSaved 64
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx)
    a.mov(rsi, rsp); a.call "hash_final"
    a.mov(r14, rax)
    a.lea(rdi, m rbx HASH_CTX_SIZE); a.mov(rsi, rsp); a.mov(rdx, r14); a.mov(rcx, r13); a.call "hash_update"
    a.lea(rdi, m rbx HASH_CTX_SIZE); a.mov(rsi, r12); a.mov(rdx, r13); a.call "hash_final"
    a.mov(r14, rax)
    zeroBytes a rsp 0 64
    a.mov(rax, r14)
    epilogue a f

/// crypto_hmac(alg rdi, out rsi, key rdx, keyLen rcx, msg r8, msgLen r9, feat [stack0]) -> digest length
let hmacOneShot (a: Asm) =
    let f = prologue a calleeSaved HMAC_CTX_SIZE
    a.mov(rbx, rsi); a.mov(r12, r8); a.mov(r13, r9); a.ld(r14, stackArg 0)
    a.mov(rsi, rdi); a.mov(rdi, rsp); a.mov(r8, r14)
    a.call "hmac_init"
    let bad = a.L "bad"
    a.test(rax, rax); a.jcc(cE, bad)
    a.mov(rdi, rsp); a.mov(rsi, r12); a.mov(rdx, r13); a.mov(rcx, r14); a.call "hash_update"
    a.mov(rdi, rsp); a.mov(rsi, rbx); a.mov(rdx, r14); a.call "hmac_final"
    a.Label bad
    epilogue a f

/// Copy n bytes (constant) from [src] to [dst] with xmm0. Clobbers xmm0, rax.
let private copyConst (a: Asm) (dst: Mem) (src: Mem) (n: int) =
    let mutable i = 0
    while i + 16 <= n do
        a.movdqu(0, { src with Disp = src.Disp + i }); a.movdqus({ dst with Disp = dst.Disp + i }, 0); i <- i + 16
    while i + 8 <= n do
        a.ld(rax, { src with Disp = src.Disp + i }); a.st({ dst with Disp = dst.Disp + i }, rax); i <- i + 8

/// crypto_hkdf_extract(alg rdi, prk rsi, salt rdx, saltLen rcx, ikm r8, ikmLen r9, feat [s0]) -> prk length
/// (= HMAC(salt, ikm); an empty salt means HashLen zero bytes, which HMAC treats identically)
let hkdfExtract (a: Asm) =
    a.push rbp
    a.mov(rbp, rsp)
    a.ld(rax, stackArg 0)
    a.push rax
    a.push rax   // stack arg for crypto_hmac (keeps 16-byte alignment)
    a.call "crypto_hmac"
    a.mov(rsp, rbp)
    a.pop rbp
    a.ret()

/// crypto_hkdf_expand(alg rdi, okm rsi, okmLen rdx, prk rcx, prkLen r8, info r9, infoLen [s0], feat [s1])
/// -> okmLen, or 0 if okmLen > 255*HashLen or bad alg
let hkdfExpand (a: Asm) =
    // frame: [0..447] base hmac ctx, [448..895] working ctx, [896..959] T, [960] counter byte, [968] hashlen
    let f = prologue a calleeSaved (HMAC_CTX_SIZE * 2 + 64 + 32)
    let ctxB = 0
    let ctxW = HMAC_CTX_SIZE
    let tOff = 2 * HMAC_CTX_SIZE
    let cOff = tOff + 64
    let hOff = cOff + 8
    a.mov(rbx, rsi); a.mov(r12, rdx); a.mov(r13, r9)
    a.ld(r14, stackArg 0); a.ld(r15, stackArg 1)
    // hmac_init(base, alg, prk, prkLen, feat)
    a.mov(rax, rdi)
    a.lea(rdi, m rsp ctxB); a.mov(rsi, rax); a.mov(rdx, rcx); a.mov(rcx, r8); a.mov(r8, r15)
    a.call "hmac_init"
    let bad = a.L "bad"
    a.test(rax, rax); a.jcc(cE, bad)
    a.st(m rsp hOff, rax)
    // check okmLen <= 255*hashlen
    a.imuli(rcx, rax, 255)
    a.cmp(r12, rcx); a.jcc(cA, bad)
    a.sti(m rsp cOff, 0)
    a.push r12; a.push r12   // save okmLen for the return value
    let top = a.L "top"
    let done_ = a.L "done"
    a.Label top
    a.test(r12, r12); a.jcc(cE, done_)
    a.addmi(m rsp (cOff + 16), 1)
    // working = base
    a.lea(rdi, m rsp (ctxW + 16)); a.lea(rsi, m rsp (ctxB + 16)); a.movi(rcx, HMAC_CTX_SIZE); a.repMovsb()
    // update T(i-1) (absent for i = 1)
    let first = a.L "first"
    a.cmpmi(m rsp (cOff + 16), 1); a.jcc(cE, first)
    a.lea(rdi, m rsp (ctxW + 16)); a.lea(rsi, m rsp (tOff + 16)); a.ld(rdx, m rsp (hOff + 16)); a.mov(rcx, r15)
    a.call "hash_update"
    a.Label first
    a.lea(rdi, m rsp (ctxW + 16)); a.mov(rsi, r13); a.mov(rdx, r14); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp (ctxW + 16)); a.lea(rsi, m rsp (cOff + 16)); a.movi(rdx, 1); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp (ctxW + 16)); a.lea(rsi, m rsp (tOff + 16)); a.mov(rdx, r15); a.call "hmac_final"
    // copy min(hashlen, remaining)
    a.ld(rcx, m rsp (hOff + 16))
    a.cmp(rcx, r12); a.cmov(cA, rcx, r12)
    a.sub(r12, rcx)
    a.mov(rdi, rbx); a.lea(rsi, m rsp (tOff + 16)); a.add(rbx, rcx); a.repMovsb()
    a.jmp top
    a.Label done_
    a.pop rax; a.pop rax
    let out = a.L "out"
    a.jmp out
    a.Label bad
    a.xor32(rax, rax)
    a.Label out
    a.push rax
    a.push rax
    a.lea(rdi, m rsp 16); a.movi(rcx, HMAC_CTX_SIZE * 2 + 64); a.xor32(rax, rax); a.repStosb()
    a.pop rax; a.pop rax
    epilogue a f

/// crypto_pbkdf2(alg rdi, out rsi, outLen rdx, pass rcx, passLen r8, salt r9, saltLen [s0], iters [s1], feat [s2])
/// -> outLen, 0 on bad alg / iters < 1
let pbkdf2 (a: Asm) =
    // frame: base ctx, work ctx, U (64), T (64), INT(i) (8), hashlen (8), outer counter (8)
    let ctxB = 0
    let ctxW = HMAC_CTX_SIZE
    let uOff = 2 * HMAC_CTX_SIZE
    let tOff = uOff + 64
    let iOff = tOff + 64
    let hOff = iOff + 8
    let saveOut = hOff + 8
    let f = prologue a calleeSaved (saveOut + 8 + 16)
    a.mov(rbx, rsi); a.mov(r12, rdx); a.mov(r13, r9)
    a.ld(r15, stackArg 2)
    a.st(m rsp saveOut, rdx)
    a.mov(rax, rdi)
    a.lea(rdi, m rsp ctxB); a.mov(rsi, rax); a.mov(rdx, rcx); a.mov(rcx, r8); a.mov(r8, r15)
    a.call "hmac_init"
    let bad = a.L "bad"
    a.test(rax, rax); a.jcc(cE, bad)
    a.st(m rsp hOff, rax)
    a.cmpmi(stackArg 1, 1); a.jcc(cL, bad)
    a.sti(m rsp iOff, 0)
    let top = a.L "top"
    let done_ = a.L "done"
    a.Label top
    a.test(r12, r12); a.jcc(cE, done_)
    // i++ ; INT(i) big-endian 32-bit
    a.ld32(rax, m rsp iOff); a.bswap32 rax; a.inc rax; a.bswap32 rax; a.st32(m rsp iOff, rax)
    // U1 = PRF(P, S || INT(i))
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp ctxB); a.movi(rcx, HMAC_CTX_SIZE); a.repMovsb()
    a.lea(rdi, m rsp ctxW); a.mov(rsi, r13); a.ld(rdx, stackArg 0); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp iOff); a.movi(rdx, 4); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp uOff); a.mov(rdx, r15); a.call "hmac_final"
    copyConst a (m rsp tOff) (m rsp uOff) 64
    // remaining iterations in r14
    a.ld(r14, stackArg 1); a.dec r14
    let it = a.L "it"
    let itx = a.L "itx"
    a.Label it
    a.test(r14, r14); a.jcc(cE, itx)
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp ctxB); a.movi(rcx, HMAC_CTX_SIZE); a.repMovsb()
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp uOff); a.ld(rdx, m rsp hOff); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp uOff); a.mov(rdx, r15); a.call "hmac_final"
    for k in 0 .. 3 do
        a.movdqu(0, m rsp (uOff + 16 * k)); a.movdqu(1, m rsp (tOff + 16 * k)); a.pxor(0, 1)
        a.movdqus(m rsp (tOff + 16 * k), 0)
    a.dec r14
    a.jmp it
    a.Label itx
    a.ld(rcx, m rsp hOff)
    a.cmp(rcx, r12); a.cmov(cA, rcx, r12)
    a.sub(r12, rcx)
    a.mov(rdi, rbx); a.lea(rsi, m rsp tOff); a.add(rbx, rcx); a.repMovsb()
    a.jmp top
    a.Label done_
    a.ld(rbx, m rsp saveOut)
    let out = a.L "out"
    a.jmp out
    a.Label bad
    a.xor32(rbx, rbx)
    a.Label out
    a.mov(rdi, rsp); a.movi(rcx, saveOut); a.xor32(rax, rax); a.repStosb()
    a.mov(rax, rbx)
    epilogue a f

/// IEEE 802.11 PRF (12.7.1.2) with HMAC-SHA-1:
/// crypto_wlan_prf(out rdi, outLen rsi, key rdx, keyLen rcx, label r8, labelLen r9, data [s0], dataLen [s1], feat [s2])
/// R = HMAC-SHA1(K, A || 0x00 || B || i) for i = 0,1,...; returns outLen.
let wlanPrf (a: Asm) =
    let ctxB = 0
    let ctxW = HMAC_CTX_SIZE
    let tOff = 2 * HMAC_CTX_SIZE
    let cOff = tOff + 32
    let f = prologue a calleeSaved (cOff + 24)
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, r8); a.mov(r14, r9); a.ld(r15, stackArg 2)
    a.st(m rsp (cOff + 16), rsi)
    a.lea(rdi, m rsp ctxB); a.movi(rsi, ALG_SHA1); a.mov(r8, r15)
    a.call "hmac_init"     // rdx=key rcx=keyLen still intact
    a.sti(m rsp cOff, 0)
    let top = a.L "top"
    let done_ = a.L "done"
    a.Label top
    a.test(r12, r12); a.jcc(cE, done_)
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp ctxB); a.movi(rcx, HMAC_CTX_SIZE); a.repMovsb()
    a.lea(rdi, m rsp ctxW); a.mov(rsi, r13); a.mov(rdx, r14); a.mov(rcx, r15); a.call "hash_update"
    a.sti8(m rsp (cOff + 8), 0)
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp (cOff + 8)); a.movi(rdx, 1); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp ctxW); a.ld(rsi, stackArg 0); a.ld(rdx, stackArg 1); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp cOff); a.movi(rdx, 1); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp tOff); a.mov(rdx, r15); a.call "hmac_final"
    a.addmi(m rsp cOff, 1)
    a.movi(rcx, 20)
    a.cmp(rcx, r12); a.cmov(cA, rcx, r12)
    a.sub(r12, rcx)
    a.mov(rdi, rbx); a.lea(rsi, m rsp tOff); a.add(rbx, rcx); a.repMovsb()
    a.jmp top
    a.Label done_
    a.mov(rdi, rsp); a.movi(rcx, cOff + 8); a.xor32(rax, rax); a.repStosb()
    a.ld(rax, m rsp (cOff + 16))
    epilogue a f

/// IEEE 802.11 KDF (12.7.1.7.2):
/// crypto_wlan_kdf(alg rdi, out rsi, outBits rdx, key rcx, keyLen r8, label r9, labelLen [s0], ctx [s1], ctxLen [s2], feat [s3])
/// result = HMAC-Hash(K, i || label || context || Length) with i, Length 16-bit LE, i = 1..;
/// writes ceil(outBits/8) bytes (a partial last byte keeps its high bits). Returns the byte count, 0 on bad alg.
let wlanKdf (a: Asm) =
    let ctxB = 0
    let ctxW = HMAC_CTX_SIZE
    let tOff = 2 * HMAC_CTX_SIZE
    let cOff = tOff + 64
    let lOff = cOff + 8
    let hOff = lOff + 8
    let nOff = hOff + 8
    let f = prologue a calleeSaved (nOff + 16)
    a.mov(rbx, rsi); a.mov(r12, rdx); a.mov(r13, r9); a.ld(r15, stackArg 3)
    a.st(m rsp lOff, rdx)
    // byte count
    a.lea(rax, m rdx 7); a.shr(rax, 3); a.st(m rsp nOff, rax)
    a.mov(r12, rax)
    a.mov(rax, rdi)
    a.lea(rdi, m rsp ctxB); a.mov(rsi, rax); a.mov(rdx, rcx); a.mov(rcx, r8); a.mov(r8, r15)
    a.call "hmac_init"
    let bad = a.L "bad"
    a.test(rax, rax); a.jcc(cE, bad)
    a.st(m rsp hOff, rax)
    a.sti(m rsp cOff, 0)
    let top = a.L "top"
    let done_ = a.L "done"
    a.Label top
    a.test(r12, r12); a.jcc(cE, done_)
    a.addmi(m rsp cOff, 1)
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp ctxB); a.movi(rcx, HMAC_CTX_SIZE); a.repMovsb()
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp cOff); a.movi(rdx, 2); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp ctxW); a.mov(rsi, r13); a.ld(rdx, stackArg 0); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp ctxW); a.ld(rsi, stackArg 1); a.ld(rdx, stackArg 2); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp lOff); a.movi(rdx, 2); a.mov(rcx, r15); a.call "hash_update"
    a.lea(rdi, m rsp ctxW); a.lea(rsi, m rsp tOff); a.mov(rdx, r15); a.call "hmac_final"
    a.ld(rcx, m rsp hOff)
    a.cmp(rcx, r12); a.cmov(cA, rcx, r12)
    a.sub(r12, rcx)
    a.mov(rdi, rbx); a.lea(rsi, m rsp tOff); a.add(rbx, rcx); a.repMovsb()
    a.jmp top
    a.Label done_
    // mask a partial final byte: keep the top (bits % 8) bits
    a.ld(rcx, m rsp lOff); a.andi(rcx, 7)
    let whole = a.L "whole"
    a.jcc(cE, whole)
    a.movi(rax, 0xFF00); a.shrcl rax          // 0xFF00 >> r : top r bits of a byte in low 8
    a.ld8(rdx, m rbx -1); a.and32(rdx, rax); a.st8(m rbx -1, rdx)
    a.Label whole
    a.ld(rbx, m rsp nOff)
    let out = a.L "out"
    a.jmp out
    a.Label bad
    a.xor32(rbx, rbx)
    a.Label out
    a.mov(rdi, rsp); a.movi(rcx, nOff); a.xor32(rax, rax); a.repStosb()
    a.mov(rax, rbx)
    epilogue a f
