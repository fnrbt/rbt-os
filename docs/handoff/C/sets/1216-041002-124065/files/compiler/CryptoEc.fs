/// Elliptic-curve crypto for the crypto routines: a generic constant-time
/// 4x64-bit Montgomery engine (one code path for every odd modulus below
/// 2^256: the P-256 field and group order, 2^255-19, the Ed25519 order L),
/// and the curve code built on it as straight-line call sequences.
///
/// Constant time: no branch or memory index depends on secret data. Loops run
/// over public counts; exponents and scalars are consumed with masks/cswaps.
/// SysV routines; see Crypto.fs for the GC contract.
module Fsc.Asm.CryptoEc

open System.Numerics
open Fsc.Asm.CryptoAsm

// ---------------------------------------------------------------------------
// Modulus descriptors (rip data): m[4] | n0 | R^2 mod m [4] | R mod m [4]
// ---------------------------------------------------------------------------
let MD_MOD, MD_N0, MD_R2, MD_ONE, MD_SIZE = 0, 32, 40, 72, 104

let R256 = BigInteger.One <<< 256
let bmod (a: BigInteger) (m: BigInteger) = let r = BigInteger.Remainder(a, m) in if r.Sign < 0 then r + m else r
let limbs (v: BigInteger) : uint64[] =
    let v = bmod v R256
    let b = v.ToByteArray(isUnsigned = true, isBigEndian = false)
    let b = Array.append b (Array.zeroCreate (32 - b.Length |> max 0))
    Array.init 4 (fun i -> System.BitConverter.ToUInt64(b, 8 * i))
let leBytes (v: BigInteger) = limbs v |> Array.collect System.BitConverter.GetBytes
let toMont (m: BigInteger) (v: BigInteger) = bmod (v * R256) m

let descriptor (m: BigInteger) : byte[] =
    let m0 = limbs m |> Array.head
    // n0 = -m^-1 mod 2^64 (Newton)
    let mutable inv = 1UL
    for _ in 1 .. 6 do inv <- inv * (2UL - m0 * inv)
    let n0 = 0UL - inv
    Array.concat [ leBytes m; System.BitConverter.GetBytes n0; leBytes (bmod (R256 * R256) m); leBytes (bmod R256 m) ]

let P256_P = BigInteger.Parse("115792089210356248762697446949407573530086143415290314195533631308867097853951")
let P256_N = BigInteger.Parse("115792089210356248762697446949407573529996955224135760342422259061068512044369")
let P256_B = BigInteger.Parse("41058363725152142129326129780047268409114441015993725554835256314039467401291")
let P256_GX = BigInteger.Parse("48439561293906451759052585252797914202762949526041747995844080717082404635286")
let P256_GY = BigInteger.Parse("36134250956749795798585127919587881956611106672985015071877198253568414405109")
let P25519 = (BigInteger.One <<< 255) - BigInteger(19)
let ED_L = (BigInteger.One <<< 252) + BigInteger.Parse("27742317777372353535851937790883648493")
let ED_D = bmod (BigInteger(-121665) * BigInteger.ModPow(BigInteger(121666), P25519 - BigInteger(2), P25519)) P25519
let ED_SQRTM1 = BigInteger.ModPow(BigInteger(2), (P25519 - BigInteger.One) / BigInteger(4), P25519)
let ED_BY = bmod (BigInteger(4) * BigInteger.ModPow(BigInteger(5), P25519 - BigInteger(2), P25519)) P25519

let private regs6 = [| rbx; r8; r9; r10; r11; r12 |]

/// mm_mul(r rdi, a rsi, b rdx, M rcx): r = a*b/R mod m (CIOS). Needs a < R,
/// b < m; result canonical (< m). r may alias a or b.
let mmMul (a: Asm) =
    let f = prologue a calleeSaved 0
    a.push rdi
    a.mov(r14, rdx); a.mov(r15, rcx)
    let t = regs6
    for k in 0 .. 5 do a.xor32(t.[k], t.[k])
    for i in 0 .. 3 do
        // t += a * b[i]
        for j in 0 .. 3 do
            a.ld(rax, m rsi (8 * j)); a.mulm(m r14 (8 * i))
            a.add(rax, t.[j]); a.adci(rdx, 0)
            if j > 0 then (a.add(rax, r13); a.adci(rdx, 0))
            a.mov(t.[j], rax); a.mov(r13, rdx)
        a.add(t.[4], r13); a.movi(t.[5], 0); a.adci(t.[5], 0)
        // mi = t0 * n0; t = (t + mi*m) / 2^64
        a.ld(rax, m r15 MD_N0); a.mov(rdi, t.[0]); a.imul(rdi, rax)
        a.mov(rax, rdi); a.mulm(m r15 0); a.add(rax, t.[0]); a.adci(rdx, 0); a.mov(r13, rdx)
        for j in 1 .. 3 do
            a.mov(rax, rdi); a.mulm(m r15 (8 * j))
            a.add(rax, t.[j]); a.adci(rdx, 0); a.add(rax, r13); a.adci(rdx, 0)
            a.mov(t.[j - 1], rax); a.mov(r13, rdx)
        a.mov(t.[3], t.[4]); a.add(t.[3], r13)
        a.mov(t.[4], t.[5]); a.adci(t.[4], 0)
    // conditional subtract m
    let d = [| rax; rdx; rsi; r14 |]
    for k in 0 .. 3 do
        a.mov(d.[k], t.[k])
        if k = 0 then a.subm(d.[k], m r15 0) else a.sbbm(d.[k], m r15 (8 * k))
    a.sbbi(t.[4], 0)
    for k in 0 .. 3 do a.cmov(cAE, t.[k], d.[k])
    a.pop rdi
    for k in 0 .. 3 do a.st(m rdi (8 * k), t.[k])
    epilogue a f

/// mm_add(r, a, b, M): r = a + b mod m (a, b < m)
let mmAdd (a: Asm) =
    let f = prologue a calleeSaved 0
    let s = [| r8; r9; r10; r11 |]
    let d = [| rax; rbx; r12; r13 |]
    for k in 0 .. 3 do a.ld(s.[k], m rsi (8 * k))
    for k in 0 .. 3 do (if k = 0 then a.addm(s.[k], m rdx 0) else a.adcm(s.[k], m rdx (8 * k)))
    a.movi(r14, 0); a.adci(r14, 0)
    for k in 0 .. 3 do
        a.mov(d.[k], s.[k])
        if k = 0 then a.subm(d.[k], m rcx 0) else a.sbbm(d.[k], m rcx (8 * k))
    a.sbbi(r14, 0)
    for k in 0 .. 3 do a.cmov(cAE, s.[k], d.[k])
    for k in 0 .. 3 do a.st(m rdi (8 * k), s.[k])
    epilogue a f

/// mm_sub(r, a, b, M): r = a - b mod m (a, b < m)
let mmSub (a: Asm) =
    let f = prologue a calleeSaved 0
    let s = [| r8; r9; r10; r11 |]
    for k in 0 .. 3 do a.ld(s.[k], m rsi (8 * k))
    for k in 0 .. 3 do (if k = 0 then a.subm(s.[k], m rdx 0) else a.sbbm(s.[k], m rdx (8 * k)))
    a.sbb(rax, rax)                  // mask = borrow ? -1 : 0
    let t = [| rbx; r12; r13; r14 |]
    for k in 0 .. 3 do (a.ld(t.[k], m rcx (8 * k)); a.and_(t.[k], rax))
    for k in 0 .. 3 do (if k = 0 then a.add(s.[k], t.[k]) else a.adc(s.[k], t.[k]))
    for k in 0 .. 3 do a.st(m rdi (8 * k), s.[k])
    epilogue a f

/// mm_cswap(a rdi, b rsi, nqwords rdx, bit rcx): swap when bit = 1 (masks)
let mmCswap (a: Asm) =
    a.neg rcx
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.test(rdx, rdx); a.jcc(cE, done_)
    a.ld(rax, m rdi 0); a.ld(r8, m rsi 0)
    a.mov(r9, rax); a.xor(r9, r8); a.and_(r9, rcx)
    a.xor(rax, r9); a.xor(r8, r9)
    a.st(m rdi 0, rax); a.st(m rsi 0, r8)
    a.addi(rdi, 8); a.addi(rsi, 8); a.dec rdx
    a.jmp top
    a.Label done_
    a.ret()

/// mm_select(r rdi, a rsi, b rdx, bit rcx): r = bit ? b : a (4 qwords)
let mmSelect (a: Asm) =
    a.neg rcx
    for k in 0 .. 3 do
        a.ld(rax, m rsi (8 * k)); a.ld(r8, m rdx (8 * k))
        a.xor(r8, rax); a.and_(r8, rcx); a.xor(rax, r8)
        a.st(m rdi (8 * k), rax)
    a.ret()

/// mm_is_zero(a rdi) -> 1 if all four qwords are zero (constant time)
let mmIsZero (a: Asm) =
    a.ld(rax, m rdi 0); a.orm(rax, m rdi 8); a.orm(rax, m rdi 16); a.orm(rax, m rdi 24)
    // (x | -x) >> 63 = 1 iff x != 0
    a.mov(rcx, rax); a.neg rcx; a.or_(rax, rcx); a.shr(rax, 63); a.xori(rax, 1)
    a.ret()

/// mm_reduce(r rdi, a rsi, M rdx): r = a mod m for a < 2^256 (via two
/// Montgomery products: (a*R^2/R)/R... = a). Result canonical.
let mmReduce (a: Asm) =
    // r = mm_mul(mm_mul(a, R2), 1)  -> a*R/R = a mod m. (a < R, R2 < m)
    let f = prologue a calleeSaved 64
    a.mov(rbx, rdi); a.mov(r12, rdx)
    a.mov(rdi, rsp); a.lea(rdx, m r12 MD_R2); a.mov(rcx, r12); a.call "mm_mul"   // t = a*R mod m
    zeroBytes a rsp 32 32
    a.sti(m rsp 32, 1)
    a.mov(rdi, rbx); a.mov(rsi, rsp); a.lea(rdx, m rsp 32); a.mov(rcx, r12); a.call "mm_mul"
    zeroBytes a rsp 0 64
    epilogue a f

/// mm_reduce_wide(r rdi, a rsi (64 bytes LE), M rdx): r = a mod m
let mmReduceWide (a: Asm) =
    let f = prologue a calleeSaved 128
    a.mov(rbx, rdi); a.mov(r12, rdx); a.mov(r13, rsi)
    // lo mod m
    a.mov(rdi, rsp); a.mov(rsi, r13); a.mov(rdx, r12); a.call "mm_reduce"
    // hi * 2^256 mod m = mm_mul(hi, R2) = hi*R mod m
    a.lea(rdi, m rsp 32); a.lea(rsi, m r13 32); a.lea(rdx, m r12 MD_R2); a.mov(rcx, r12); a.call "mm_mul"
    a.mov(rdi, rbx); a.mov(rsi, rsp); a.lea(rdx, m rsp 32); a.mov(rcx, r12); a.call "mm_add"
    zeroBytes a rsp 0 64
    epilogue a f

/// mm_pow(r rdi, a rsi, e rdx, nbits rcx, M r8): r = a^e (Montgomery domain:
/// a in Montgomery form, r in Montgomery form). Constant time in a and e
/// (always multiplies, selects by mask).
let mmPow (a: Asm) =
    // frame: acc 0, tmp 32, base 64
    let f = prologue a calleeSaved 96
    a.mov(rbx, rdi); a.mov(r12, rdx); a.mov(r13, rcx); a.mov(r14, r8)
    for k in 0 .. 3 do (a.ld(rax, m rsi (8 * k)); a.st(m rsp (64 + 8 * k), rax))
    for k in 0 .. 3 do (a.ld(rax, m r14 (MD_ONE + 8 * k)); a.st(m rsp (8 * k), rax))
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.test(r13, r13); a.jcc(cE, done_)
    a.dec r13
    a.mov(rdi, rsp); a.mov(rsi, rsp); a.mov(rdx, rsp); a.mov(rcx, r14); a.call "mm_mul"
    a.lea(rdi, m rsp 32); a.mov(rsi, rsp); a.lea(rdx, m rsp 64); a.mov(rcx, r14); a.call "mm_mul"
    // bit = (e[i>>6] >> (i&63)) & 1
    a.mov(rax, r13); a.shr(rax, 6); a.ld(rax, mx r12 rax 8 0)
    a.mov(rcx, r13); a.andi(rcx, 63); a.shrcl rax; a.andi(rax, 1)
    a.mov(rcx, rax); a.mov(rdi, rsp); a.mov(rsi, rsp); a.lea(rdx, m rsp 32); a.call "mm_select"
    a.jmp top
    a.Label done_
    for k in 0 .. 3 do (a.ld(rax, m rsp (8 * k)); a.st(m rbx (8 * k), rax))
    zeroBytes a rsp 0 96
    epilogue a f

// ---------------------------------------------------------------------------
// Straight-line field programs over stack slots
// ---------------------------------------------------------------------------

/// Emits calls to the mm_* routines on 32-byte slots at [rsp + base + 32*k].
/// `md` = rip label of the modulus descriptor. Uses rdi/rsi/rdx/rcx/r8.
type FieldProg(a: Asm, md: string, slotBase: int) =
    member _.Off(s: int) = slotBase + 32 * s
    member p.Addr(reg: int, s: int) = a.lea(reg, m rsp (p.Off s))
    member p.Mul(d: int, x: int, y: int) =
        p.Addr(rdi, d); p.Addr(rsi, x); p.Addr(rdx, y); a.lea(rcx, rip md); a.call "mm_mul"
    member p.Sqr(d: int, x: int) = p.Mul(d, x, x)
    member p.Add(d: int, x: int, y: int) =
        p.Addr(rdi, d); p.Addr(rsi, x); p.Addr(rdx, y); a.lea(rcx, rip md); a.call "mm_add"
    member p.Sub(d: int, x: int, y: int) =
        p.Addr(rdi, d); p.Addr(rsi, x); p.Addr(rdx, y); a.lea(rcx, rip md); a.call "mm_sub"
    member p.Copy(d: int, x: int) =
        for k in 0 .. 3 do (a.ld(rax, m rsp (p.Off x + 8 * k)); a.st(m rsp (p.Off d + 8 * k), rax))
    /// slot = constant (rip label of 32 bytes)
    member p.Const(d: int, lbl: string) =
        for k in 0 .. 3 do (a.ld(rax, ripd lbl (8 * k)); a.st(m rsp (p.Off d + 8 * k), rax))
    member p.One(d: int) =
        for k in 0 .. 3 do (a.ld(rax, ripd md (MD_ONE + 8 * k)); a.st(m rsp (p.Off d + 8 * k), rax))
    member p.Zero(d: int) =
        a.xor32(rax, rax)
        for k in 0 .. 3 do a.st(m rsp (p.Off d + 8 * k), rax)
    /// to Montgomery form: d = x * R2 / R
    member p.ToMont(d: int, x: int) =
        p.Addr(rdi, d); p.Addr(rsi, x); a.lea(rdx, ripd md MD_R2); a.lea(rcx, rip md); a.call "mm_mul"
    /// from Montgomery form: d = x * 1 / R  (uses slot `one1` as scratch for the literal 1)
    member p.FromMont(d: int, x: int, scratch: int) =
        p.Zero scratch
        a.sti(m rsp (p.Off scratch), 1)
        p.Mul(d, x, scratch)
    /// d = x^e for a public exponent constant (rip label, nbits)
    member p.Pow(d: int, x: int, elbl: string, nbits: int) =
        p.Addr(rdi, d); p.Addr(rsi, x); a.lea(rdx, rip elbl); a.movi(rcx, nbits); a.lea(r8, rip md); a.call "mm_pow"
    /// swap slots x/y (n consecutive slots each) when the bit in `bitReg` (callee-saved) is 1
    member p.Cswap(x: int, y: int, n: int, bitReg: int) =
        p.Addr(rdi, x); p.Addr(rsi, y); a.movi(rdx, 4 * n); a.mov(rcx, bitReg); a.call "mm_cswap"
    member p.IsZero(x: int) = p.Addr(rdi, x); a.call "mm_is_zero"

let private constData (a: Asm) (name: string) (v: BigInteger) =
    let l = a.L name
    a.Data(l, leBytes v)
    l

// ---------------------------------------------------------------------------
// X25519 (RFC 7748)
// ---------------------------------------------------------------------------

/// crypto_x25519(out rdi, scalar rsi, u rdx) -> 1, or 0 when the result is
/// all zero (small-order input; the caller must abort per RFC 7748 6.1).
let x25519 (a: Asm) =
    let md = a.L "p25519"
    a.Data(md, descriptor P25519)
    let a24 = constData a "a24" (toMont P25519 (BigInteger(121665)))
    let pm2 = constData a "pm2" (P25519 - BigInteger(2))
    // slots: 0 k | 1 x1 | 2 x2 | 3 z2 | 4 x3 | 5 z3 | 6 A | 7 AA | 8 B | 9 BB | 10 E | 11 C | 12 D | 13 DA | 14 CB | 15 t
    let K, X1, X2, Z2, X3, Z3, A_, AA, B, BB, E, C, D, DA, CB, T = 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15
    let p = FieldProg(a, md, 0)
    let f = prologue a calleeSaved (32 * 16)
    a.mov(rbx, rdi)
    // clamp scalar
    for k in 0 .. 3 do (a.ld(rax, m rsi (8 * k)); a.st(m rsp (p.Off K + 8 * k), rax))
    a.ld8(rax, m rsp (p.Off K)); a.andi32(rax, 248); a.st8(m rsp (p.Off K), rax)
    a.ld8(rax, m rsp (p.Off K + 31)); a.andi32(rax, 127); a.ori(rax, 64); a.st8(m rsp (p.Off K + 31), rax)
    // u: mask bit 255, reduce, to Montgomery
    for k in 0 .. 3 do (a.ld(rax, m rdx (8 * k)); a.st(m rsp (p.Off T + 8 * k), rax))
    a.movi(rax, 1); a.shl(rax, 63); a.not_ rax; a.andmr(m rsp (p.Off T + 24), rax)
    p.Addr(rdi, T); p.Addr(rsi, T); a.lea(rdx, rip md); a.call "mm_reduce"
    p.ToMont(X1, T)
    p.One X2; p.Zero Z2; p.Copy(X3, X1); p.One Z3
    // r12 = t (bit index), r13 = swap
    a.movi(r12, 254); a.xor32(r13, r13)
    let top = a.L "lad"
    a.Label top
    // k_t
    a.mov(rax, r12); a.shr(rax, 3); a.ld8(r14, mx rsp rax 1 (p.Off K))
    a.mov(rcx, r12); a.andi(rcx, 7); a.shrcl r14; a.andi(r14, 1)
    a.xor(r13, r14)
    p.Cswap(X2, X3, 2, r13)          // (x2,z2) <-> (x3,z3): slots 2,3 and 4,5 are adjacent
    a.mov(r13, r14)
    p.Add(A_, X2, Z2); p.Sqr(AA, A_)
    p.Sub(B, X2, Z2); p.Sqr(BB, B)
    p.Sub(E, AA, BB)
    p.Add(C, X3, Z3); p.Sub(D, X3, Z3)
    p.Mul(DA, D, A_); p.Mul(CB, C, B)
    p.Add(T, DA, CB); p.Sqr(X3, T)
    p.Sub(T, DA, CB); p.Sqr(T, T); p.Mul(Z3, X1, T)
    p.Mul(X2, AA, BB)
    a.lea(rdi, m rsp (p.Off T)); a.lea(rsi, rip a24); p.Addr(rdx, E); a.lea(rcx, rip md); a.call "mm_mul"
    p.Add(T, AA, T); p.Mul(Z2, E, T)
    a.dec r12
    a.jcc(cGE, top)
    p.Cswap(X2, X3, 2, r13)
    p.Pow(T, Z2, pm2, 255)
    p.Mul(X2, X2, T)
    p.FromMont(T, X2, A_)
    for k in 0 .. 3 do (a.ld(rax, m rsp (p.Off T + 8 * k)); a.st(m rbx (8 * k), rax))
    p.IsZero T
    a.xori(rax, 1)
    a.mov(rbx, rax)
    zeroBytes a rsp 0 (32 * 16)
    a.mov(rax, rbx)
    epilogue a f

/// crypto_x25519_base(out, scalar): scalar * 9
let x25519Base (a: Asm) =
    let nine = a.L "nine"
    a.Data(nine, leBytes (BigInteger(9)))
    a.lea(rdx, rip nine)
    a.jmpExt "crypto_x25519"

/// mm_lt(a rdi, M rsi) -> 1 if a < m (constant time)
let mmLt (a: Asm) =
    a.ld(rax, m rdi 0); a.subm(rax, m rsi 0)
    for k in 1 .. 3 do (a.ld(rax, m rdi (8 * k)); a.sbbm(rax, m rsi (8 * k)))
    a.sbb(rax, rax); a.neg rax
    a.ret()

/// be32(dst rdi, src rsi): 32-byte big-endian <-> 4 LE qwords (involution; may alias)
let be32 (a: Asm) =
    a.ld(rax, m rsi 0); a.ld(rcx, m rsi 8); a.ld(rdx, m rsi 16); a.ld(r8, m rsi 24)
    a.bswap rax; a.bswap rcx; a.bswap rdx; a.bswap r8
    a.st(m rdi 0, r8); a.st(m rdi 8, rdx); a.st(m rdi 16, rcx); a.st(m rdi 24, rax)
    a.ret()

// ---------------------------------------------------------------------------
// P-256 (a = -3), projective coordinates in the Montgomery domain, complete
// addition (Renes-Costello-Batina 2016, algorithm 4), also used to double.
// Points in memory: X | Y | Z (32 bytes each, Montgomery form).
// ---------------------------------------------------------------------------
let private p256Md (a: Asm) =
    let md = a.L "p256p"
    a.Data(md, descriptor P256_P)
    md

/// p256_padd(R rdi, P rsi, Q rdx): R = P + Q (any inputs, R may alias)
let p256Padd (a: Asm) =
    let md = p256Md a
    let bL = constData a "b" (toMont P256_P P256_B)
    let X1, Y1, Z1, X2, Y2, Z2, t0, t1, t2, t3, t4, X3, Y3, Z3, B = 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14
    let p = FieldProg(a, md, 0)
    let f = prologue a calleeSaved (32 * 15)
    a.mov(rbx, rdi)
    for k in 0 .. 11 do (a.ld(rax, m rsi (8 * k)); a.st(m rsp (8 * k), rax))
    for k in 0 .. 11 do (a.ld(rax, m rdx (8 * k)); a.st(m rsp (96 + 8 * k), rax))
    p.Const(B, bL)
    p.Mul(t0, X1, X2); p.Mul(t1, Y1, Y2); p.Mul(t2, Z1, Z2)
    p.Add(t3, X1, Y1); p.Add(t4, X2, Y2); p.Mul(t3, t3, t4)
    p.Add(t4, t0, t1); p.Sub(t3, t3, t4); p.Add(t4, Y1, Z1)
    p.Add(X3, Y2, Z2); p.Mul(t4, t4, X3); p.Add(X3, t1, t2)
    p.Sub(t4, t4, X3); p.Add(X3, X1, Z1); p.Add(Y3, X2, Z2)
    p.Mul(X3, X3, Y3); p.Add(Y3, t0, t2); p.Sub(Y3, X3, Y3)
    p.Mul(Z3, B, t2); p.Sub(X3, Y3, Z3); p.Add(Z3, X3, X3)
    p.Add(X3, X3, Z3); p.Sub(Z3, t1, X3); p.Add(X3, t1, X3)
    p.Mul(Y3, B, Y3); p.Add(t1, t2, t2); p.Add(t2, t1, t2)
    p.Sub(Y3, Y3, t2); p.Sub(Y3, Y3, t0); p.Add(t1, Y3, Y3)
    p.Add(Y3, t1, Y3); p.Add(t1, t0, t0); p.Add(t0, t1, t0)
    p.Sub(t0, t0, t2); p.Mul(t1, t4, Y3); p.Mul(t2, t0, Y3)
    p.Mul(Y3, X3, Z3); p.Add(Y3, Y3, t2); p.Mul(X3, t3, X3)
    p.Sub(X3, X3, t1); p.Mul(Z3, t4, Z3); p.Mul(t1, t3, t0)
    p.Add(Z3, Z3, t1)
    for k in 0 .. 11 do (a.ld(rax, m rsp (p.Off X3 + 8 * k)); a.st(m rbx (8 * k), rax))
    epilogue a f

/// p256_ladder(R rdi, k rsi (32 bytes LE), P rdx): R = k*P (Montgomery ladder, 256 bits)
let p256Ladder (a: Asm) =
    let md = p256Md a
    // frame: R0 (96) R1 (96) k (32)
    let f = prologue a calleeSaved 224
    a.mov(rbx, rdi)
    for k in 0 .. 3 do (a.ld(rax, m rsi (8 * k)); a.st(m rsp (192 + 8 * k), rax))
    zeroBytes a rsp 0 96
    for k in 0 .. 3 do (a.ld(rax, ripd md (MD_ONE + 8 * k)); a.st(m rsp (32 + 8 * k), rax))
    for k in 0 .. 11 do (a.ld(rax, m rdx (8 * k)); a.st(m rsp (96 + 8 * k), rax))
    a.movi(r12, 255)
    let top = a.L "lad"
    a.Label top
    a.mov(rax, r12); a.shr(rax, 3); a.ld8(r13, mx rsp rax 1 192)
    a.mov(rcx, r12); a.andi(rcx, 7); a.shrcl r13; a.andi(r13, 1)
    a.mov(rdi, rsp); a.lea(rsi, m rsp 96); a.movi(rdx, 12); a.mov(rcx, r13); a.call "mm_cswap"
    a.lea(rdi, m rsp 96); a.mov(rsi, rsp); a.lea(rdx, m rsp 96); a.call "p256_padd"
    a.mov(rdi, rsp); a.mov(rsi, rsp); a.mov(rdx, rsp); a.call "p256_padd"
    a.mov(rdi, rsp); a.lea(rsi, m rsp 96); a.movi(rdx, 12); a.mov(rcx, r13); a.call "mm_cswap"
    a.dec r12
    a.jcc(cGE, top)
    for k in 0 .. 11 do (a.ld(rax, m rsp (8 * k)); a.st(m rbx (8 * k), rax))
    zeroBytes a rsp 0 224
    epilogue a f

/// p256_load(R rdi (96, Montgomery projective), in rsi (64 bytes BE x||y)) -> 1 if
/// the point is valid (coordinates < p and on the curve), else 0 (R still written)
let p256Load (a: Asm) =
    let md = p256Md a
    let bL = constData a "b" (toMont P256_P P256_B)
    let X, Y, T, U, B = 0, 1, 2, 3, 4
    let p = FieldProg(a, md, 0)
    let f = prologue a calleeSaved (32 * 5)
    a.mov(rbx, rdi); a.mov(r12, rsi)
    p.Addr(rdi, X); a.mov(rsi, r12); a.call "be32"
    p.Addr(rdi, Y); a.lea(rsi, m r12 32); a.call "be32"
    p.Addr(rdi, X); a.lea(rsi, rip md); a.call "mm_lt"; a.mov(r13, rax)
    p.Addr(rdi, Y); a.lea(rsi, rip md); a.call "mm_lt"; a.and_(r13, rax)
    // (inputs >= p would break the Montgomery bounds only in value, not memory: still fine)
    p.ToMont(X, X); p.ToMont(Y, Y)
    p.Const(B, bL)
    // T = x^3 - 3x + b ; U = y^2
    p.Sqr(T, X); p.Mul(T, T, X)
    p.Add(U, X, X); p.Add(U, U, X); p.Sub(T, T, U); p.Add(T, T, B)
    p.Sqr(U, Y)
    for k in 0 .. 3 do (a.ld(rax, m rsp (p.Off T + 8 * k)); a.xormr(m rsp (p.Off U + 8 * k), rax))
    p.IsZero U; a.and_(r13, rax)
    for k in 0 .. 7 do (a.ld(rax, m rsp (8 * k)); a.st(m rbx (8 * k), rax))
    for k in 0 .. 3 do (a.ld(rax, ripd md (MD_ONE + 8 * k)); a.st(m rbx (64 + 8 * k), rax))
    a.mov(rax, r13)
    epilogue a f

/// p256_store(out rdi (64 bytes BE x||y), P rsi (96)) -> 0 if P is the point at infinity
let p256Store (a: Asm) =
    let md = p256Md a
    let pm2 = constData a "pm2" (P256_P - BigInteger(2))
    let X, Y, Z, I, S = 0, 1, 2, 3, 4
    let p = FieldProg(a, md, 0)
    let f = prologue a calleeSaved (32 * 5)
    a.mov(rbx, rdi)
    for k in 0 .. 11 do (a.ld(rax, m rsi (8 * k)); a.st(m rsp (8 * k), rax))
    p.IsZero Z; a.xori(rax, 1); a.mov(r13, rax)
    p.Pow(I, Z, pm2, 256)
    p.Mul(X, X, I); p.Mul(Y, Y, I)
    p.FromMont(X, X, S); p.FromMont(Y, Y, S)
    a.mov(rdi, rbx); p.Addr(rsi, X); a.call "be32"
    a.lea(rdi, m rbx 32); p.Addr(rsi, Y); a.call "be32"
    zeroBytes a rsp 0 (32 * 5)
    a.mov(rax, r13)
    epilogue a f

/// crypto_p256_mul(out64 rdi, scalar32 BE rsi, point64 rdx) -> 1, or 0 when the
/// point is invalid or the result is the point at infinity (out = 0 then)
let p256Mul (a: Asm) =
    // frame: P (96) R (96) k (32)
    let f = prologue a calleeSaved 224
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx)
    a.mov(rdi, rsp); a.mov(rsi, r13); a.call "p256_load"; a.mov(r14, rax)
    a.lea(rdi, m rsp 192); a.mov(rsi, r12); a.call "be32"
    a.lea(rdi, m rsp 96); a.lea(rsi, m rsp 192); a.mov(rdx, rsp); a.call "p256_ladder"
    a.mov(rdi, rbx); a.lea(rsi, m rsp 96); a.call "p256_store"
    a.and_(r14, rax)
    // on failure zero the output (mask)
    a.mov(rax, r14); a.neg rax
    for k in 0 .. 7 do a.andmr(m rbx (8 * k), rax)
    zeroBytes a rsp 0 224
    a.mov(rax, r14)
    epilogue a f

/// crypto_p256_base_mul(out64, scalar32 BE) = scalar * G
let p256BaseMul (a: Asm) =
    let g = a.L "G"
    let be (v: BigInteger) = v.ToByteArray(isUnsigned = true, isBigEndian = true) |> fun b -> Array.append (Array.zeroCreate (32 - b.Length)) b
    a.Data(g, Array.append (be P256_GX) (be P256_GY))
    a.lea(rdx, rip g)
    a.jmpExt "crypto_p256_mul"

/// crypto_p256_add(out64, p64, q64) -> 1, or 0 when an input is invalid or the sum is infinity
let p256Add (a: Asm) =
    let f = prologue a calleeSaved 192
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx)
    a.mov(rdi, rsp); a.mov(rsi, r12); a.call "p256_load"; a.mov(r14, rax)
    a.lea(rdi, m rsp 96); a.mov(rsi, r13); a.call "p256_load"; a.and_(r14, rax)
    a.mov(rdi, rsp); a.mov(rsi, rsp); a.lea(rdx, m rsp 96); a.call "p256_padd"
    a.mov(rdi, rbx); a.mov(rsi, rsp); a.call "p256_store"; a.and_(r14, rax)
    a.mov(rax, r14); a.neg rax
    for k in 0 .. 7 do a.andmr(m rbx (8 * k), rax)
    a.mov(rax, r14)
    epilogue a f

// ---------------------------------------------------------------------------
// P-256 helpers for SAE (IEEE 802.11-2020 12.4) and hash-to-curve (RFC 9380)
// ---------------------------------------------------------------------------
let private beBytes (v: BigInteger) =
    let b = v.ToByteArray(isUnsigned = true, isBigEndian = true)
    Array.append (Array.zeroCreate (32 - b.Length)) b
let private three = BigInteger(3)
let private inv (v: BigInteger) (m: BigInteger) = BigInteger.ModPow(bmod v m, m - BigInteger(2), m)

/// Emit: slot Y = sqrt candidate of slot V (Montgomery), slot OK-reg gets 1 if Y^2 == V.
/// Uses slot T as scratch. Result in register r13 (and-ed into it).
let private sqrtCheck (a: Asm) (p: FieldProg) (expL: string) (y: int) (v: int) (t: int) =
    p.Pow(y, v, expL, 256)
    p.Sqr(t, y)
    for k in 0 .. 3 do (a.ld(rax, m rsp (p.Off v + 8 * k)); a.xormr(m rsp (p.Off t + 8 * k), rax))
    p.IsZero t

/// Emit: slot D = canonical-domain parity fix: if (lsb(D from Montgomery) != bitReg) D = -D.
/// D in Montgomery form; uses slots s1 (scratch), s2 (scratch).
let private fixParity (a: Asm) (p: FieldProg) (d: int) (bitReg: int) (s1: int) (s2: int) =
    p.FromMont(s1, d, s2)
    a.ld(rax, m rsp (p.Off s1)); a.andi(rax, 1); a.xor(rax, bitReg); a.mov(r14, rax)
    p.Zero s2
    p.Sub(s1, s2, d)                       // -D
    p.Addr(rdi, d); p.Addr(rsi, d); p.Addr(rdx, s1); a.mov(rcx, r14); a.call "mm_select"

/// crypto_p256_y_from_x(out64 rdi, x32 BE rsi, parity rdx) -> 1 if x < p and
/// x^3 - 3x + b is a square; out = x || y with lsb(y) = parity. Constant time.
let p256YFromX (a: Asm) =
    let md = p256Md a
    let bL = constData a "b" (toMont P256_P P256_B)
    let sq = constData a "sq" ((P256_P + BigInteger.One) / BigInteger(4))
    let X, Y, T, U, S1, S2 = 0, 1, 2, 3, 4, 5
    let p = FieldProg(a, md, 0)
    let f = prologue a calleeSaved (32 * 6)
    a.mov(rbx, rdi); a.mov(r12, rdx); a.andi(r12, 1)
    p.Addr(rdi, X); a.call "be32"
    p.Addr(rdi, X); a.lea(rsi, rip md); a.call "mm_lt"; a.mov(r13, rax)
    p.ToMont(X, X)
    p.Sqr(T, X); p.Mul(T, T, X)
    p.Add(U, X, X); p.Add(U, U, X); p.Sub(T, T, U)
    p.Const(U, bL); p.Add(T, T, U)
    sqrtCheck a p sq Y T U
    a.and_(r13, rax)
    fixParity a p Y r12 S1 S2
    p.FromMont(X, X, S2); p.FromMont(Y, Y, S2)
    a.mov(rdi, rbx); p.Addr(rsi, X); a.call "be32"
    a.lea(rdi, m rbx 32); p.Addr(rsi, Y); a.call "be32"
    zeroBytes a rsp 0 (32 * 6)
    a.mov(rax, r13)
    epilogue a f

/// crypto_p256_sswu(out64 rdi, u32 BE rsi (< p)): RFC 9380 6.6.2 simplified SWU
/// for P-256 (Z = -10), constant time. Returns 1.
let p256Sswu (a: Asm) =
    let md = p256Md a
    let P = P256_P
    let bL = constData a "b" (toMont P P256_B)
    let zL = constData a "z" (toMont P (P - BigInteger(10)))
    let c1L = constData a "c1" (toMont P (bmod (P256_B * inv three P) P))                    // -B/A
    let c2L = constData a "c2" (toMont P (bmod (P256_B * inv (BigInteger(30)) P) P))         // B/(Z*A) = B/30
    let sq = constData a "sq" ((P + BigInteger.One) / BigInteger(4))
    let pm2 = constData a "pm2" (P - BigInteger(2))
    let U, TV1, TV2, TV3, X1, GX1, X2, GX2, Y, T, S1, S2, BB = 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12
    let p = FieldProg(a, md, 0)
    let f = prologue a calleeSaved (32 * 13)
    a.mov(rbx, rdi)
    p.Addr(rdi, U); a.call "be32"
    a.ld(r12, m rsp (p.Off U)); a.andi(r12, 1)             // sgn0(u)
    p.ToMont(U, U)
    p.Const(BB, bL)
    p.Sqr(TV1, U); p.Const(T, zL); p.Mul(TV1, T, TV1)        // tv1 = Z u^2
    p.Sqr(TV2, TV1); p.Add(TV2, TV2, TV1)                   // tv2 = tv1^2 + tv1
    p.Pow(TV3, TV2, pm2, 256)                               // inv0
    p.One T; p.Add(TV3, TV3, T); p.Const(T, c1L); p.Mul(X1, T, TV3)
    p.IsZero TV2; a.mov(rcx, rax)
    p.Const(T, c2L); p.Addr(rdi, X1); p.Addr(rsi, X1); p.Addr(rdx, T); a.call "mm_select"
    let gx (dst: int) (x: int) =
        p.Sqr(dst, x); p.Mul(dst, dst, x)
        p.Add(T, x, x); p.Add(T, T, x); p.Sub(dst, dst, T); p.Add(dst, dst, BB)
    gx GX1 X1
    p.Mul(X2, TV1, X1)
    gx GX2 X2
    // e = is_square(gx1): sqrt candidate squares back
    sqrtCheck a p sq Y GX1 T
    a.mov(r13, rax)                                         // 1 = gx1 square
    a.xori(r13, 1)                                          // 1 = use x2
    p.Addr(rdi, X1); p.Addr(rsi, X1); p.Addr(rdx, X2); a.mov(rcx, r13); a.call "mm_select"
    p.Addr(rdi, GX1); p.Addr(rsi, GX1); p.Addr(rdx, GX2); a.mov(rcx, r13); a.call "mm_select"
    p.Pow(Y, GX1, sq, 256)
    fixParity a p Y r12 S1 S2
    p.FromMont(X1, X1, S2); p.FromMont(Y, Y, S2)
    a.mov(rdi, rbx); p.Addr(rsi, X1); a.call "be32"
    a.lea(rdi, m rbx 32); p.Addr(rsi, Y); a.call "be32"
    zeroBytes a rsp 0 (32 * 13)
    a.movi(rax, 1)
    epilogue a f

/// crypto_p256_neg(out64, in64): (x, p - y). Returns 1.
let p256Neg (a: Asm) =
    let md = p256Md a
    let f = prologue a calleeSaved 96
    a.mov(rbx, rdi); a.mov(r12, rsi)
    for k in 0 .. 3 do (a.ld(rax, m rsi (8 * k)); a.st(m rbx (8 * k), rax))
    a.mov(rdi, rsp); a.lea(rsi, m r12 32); a.call "be32"
    zeroBytes a rsp 32 32
    a.lea(rdi, m rsp 64); a.lea(rsi, m rsp 32); a.mov(rdx, rsp); a.lea(rcx, rip md); a.call "mm_sub"
    a.lea(rdi, m rbx 32); a.lea(rsi, m rsp 64); a.call "be32"
    a.movi(rax, 1)
    epilogue a f

/// crypto_p256_reduce(out32 BE rdi, in BE rsi, inLen rdx (<= 64), which rcx):
/// which 0: in mod p; 1: in mod n; 2: (in mod (n-1)) + 1 (inLen <= 32, SAE H2E).
let p256Reduce (a: Asm) =
    let mdp = p256Md a
    let mdn = a.L "p256n"
    a.Data(mdn, descriptor P256_N)
    let nm1 = constData a "nm1" (P256_N - BigInteger.One)
    // frame: wide LE (64) | BE staging (64) | out (32)
    let f = prologue a calleeSaved 160
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx)
    zeroBytes a rsp 0 160
    // copy input right-aligned into BE staging [64..128)
    a.lea(rdi, m rsp 128); a.sub(rdi, r13); a.mov(rsi, r12); a.mov(rcx, r13); a.repMovsb()
    // reverse 64 bytes BE -> LE qwords: LE qword k = bswap(BE qword 7-k)
    for k in 0 .. 7 do (a.ld(rax, m rsp (64 + 8 * (7 - k))); a.bswap rax; a.st(m rsp (8 * k), rax))
    let modN = a.L "mn"
    let modNm1 = a.L "mn1"
    let store = a.L "st"
    a.cmpi(r14, 1); a.jcc(cE, modN); a.jcc(cA, modNm1)
    a.lea(rdi, m rsp 128); a.mov(rsi, rsp); a.lea(rdx, rip mdp); a.call "mm_reduce_wide"
    a.jmp store
    a.Label modN
    a.lea(rdi, m rsp 128); a.mov(rsi, rsp); a.lea(rdx, rip mdn); a.call "mm_reduce_wide"
    a.jmp store
    a.Label modNm1
    // v < 2^256 < 2(n-1): v -= (n-1) if v >= n-1; then + 1
    let v = [| r8; r9; r10; r11 |]
    let d = [| rax; rcx; rdx; rsi |]
    for k in 0 .. 3 do a.ld(v.[k], m rsp (8 * k))
    for k in 0 .. 3 do
        a.mov(d.[k], v.[k])
        if k = 0 then a.subm(d.[k], ripd nm1 0) else a.sbbm(d.[k], ripd nm1 (8 * k))
    for k in 0 .. 3 do a.cmov(cAE, v.[k], d.[k])
    a.addi(v.[0], 1); a.adci(v.[1], 0); a.adci(v.[2], 0); a.adci(v.[3], 0)
    for k in 0 .. 3 do a.st(m rsp (128 + 8 * k), v.[k])
    a.Label store
    a.mov(rdi, rbx); a.lea(rsi, m rsp 128); a.call "be32"
    zeroBytes a rsp 0 160
    a.movi(rax, 1)
    epilogue a f

/// crypto_p256_scalar_add(out32 BE, a32 BE, b32 BE): (a + b) mod n (any 256-bit inputs)
let p256ScalarAdd (a: Asm) =
    let mdn = a.L "p256n"
    a.Data(mdn, descriptor P256_N)
    let f = prologue a calleeSaved 96
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx)
    a.mov(rdi, rsp); a.mov(rsi, r12); a.call "be32"
    a.mov(rdi, rsp); a.mov(rsi, rsp); a.lea(rdx, rip mdn); a.call "mm_reduce"
    a.lea(rdi, m rsp 32); a.mov(rsi, r13); a.call "be32"
    a.lea(rdi, m rsp 32); a.lea(rsi, m rsp 32); a.lea(rdx, rip mdn); a.call "mm_reduce"
    a.lea(rdi, m rsp 64); a.mov(rsi, rsp); a.lea(rdx, m rsp 32); a.lea(rcx, rip mdn); a.call "mm_add"
    a.mov(rdi, rbx); a.lea(rsi, m rsp 64); a.call "be32"
    zeroBytes a rsp 0 96
    a.movi(rax, 1)
    epilogue a f

/// crypto_p256_scalar_check(s32 BE) -> 1 if 1 < s < n (SAE commit scalar range)
let p256ScalarCheck (a: Asm) =
    let mdn = a.L "p256n"
    a.Data(mdn, descriptor P256_N)
    let f = prologue a calleeSaved 32
    a.mov(rsi, rdi); a.mov(rdi, rsp); a.call "be32"
    a.mov(rdi, rsp); a.lea(rsi, rip mdn); a.call "mm_lt"; a.mov(rbx, rax)
    // s > 1  <=>  (s - 2) does not borrow
    a.ld(rax, m rsp 0); a.subi(rax, 2)
    for k in 1 .. 3 do (a.ld(rax, m rsp (8 * k)); a.sbbi(rax, 0))
    a.sbb(rax, rax); a.inc rax                 // 1 if no borrow
    a.and_(rax, rbx)
    epilogue a f

/// crypto_p256_ecdsa_verify(sig64 rdi (r||s BE), pub64 rsi (x||y BE), hash rdx, hashLen rcx)
/// -> 1 if sig is a valid ECDSA P-256 signature of the (already hashed) message
/// (FIPS 186-5 6.4.2: e = leftmost 256 bits of the hash). All inputs are public;
/// the code is constant time anyway (fixed 256-bit ladders, no early exit).
let p256EcdsaVerify (a: Asm) =
    let mdn = a.L "p256n"
    a.Data(mdn, descriptor P256_N)
    let nm2 = constData a "nm2" (P256_N - BigInteger(2))
    let g = a.L "G"
    let be (v: BigInteger) = v.ToByteArray(isUnsigned = true, isBigEndian = true) |> fun b -> Array.append (Array.zeroCreate (32 - b.Length)) b
    a.Data(g, Array.append (be P256_GX) (be P256_GY))
    // frame: Q 0 (96) | A 96 (96) | B 192 (96) | Gp 288 (96) | scalars 384 (8 x 32) | out 640 (64)
    let QP, AP, BP, GP, SB, OUT = 0, 96, 192, 288, 384, 640
    let R, S, E, W, U1, U2, T, X = 0, 1, 2, 3, 4, 5, 6, 7
    let p = FieldProg(a, mdn, SB)
    let f = prologue a calleeSaved 704
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx)
    // e = int(hash[0 .. min(len,32))) mod n
    a.movi(rax, 32); a.cmp(r14, rax); a.cmov(cA, r14, rax)
    p.Addr(rdi, E); a.mov(rsi, r13); a.mov(rdx, r14); a.movi(rcx, 1); a.call "crypto_p256_reduce"
    p.Addr(rdi, E); p.Addr(rsi, E); a.call "be32"
    // r, s in [1, n)
    p.Addr(rdi, R); a.mov(rsi, rbx); a.call "be32"
    p.Addr(rdi, S); a.lea(rsi, m rbx 32); a.call "be32"
    p.Addr(rdi, R); a.lea(rsi, rip mdn); a.call "mm_lt"; a.mov(r15, rax)
    p.Addr(rdi, S); a.lea(rsi, rip mdn); a.call "mm_lt"; a.and_(r15, rax)
    p.IsZero R; a.xori(rax, 1); a.and_(r15, rax)
    p.IsZero S; a.xori(rax, 1); a.and_(r15, rax)
    // Q valid (on the curve, coordinates < p); G
    a.lea(rdi, m rsp QP); a.mov(rsi, r12); a.call "p256_load"; a.and_(r15, rax)
    a.lea(rdi, m rsp GP); a.lea(rsi, rip g); a.call "p256_load"
    // w = s^-1 ; u1 = e*w ; u2 = r*w  (mod n, through the Montgomery domain)
    p.ToMont(S, S); p.Pow(W, S, nm2, 256)
    p.ToMont(E, E); p.Mul(U1, E, W); p.FromMont(U1, U1, T)
    p.ToMont(T, R); p.Mul(U2, T, W); p.FromMont(U2, U2, T)
    // A = u1*G + u2*Q (complete addition: infinity and doubling handled)
    a.lea(rdi, m rsp AP); p.Addr(rsi, U1); a.lea(rdx, m rsp GP); a.call "p256_ladder"
    a.lea(rdi, m rsp BP); p.Addr(rsi, U2); a.lea(rdx, m rsp QP); a.call "p256_ladder"
    a.lea(rdi, m rsp AP); a.lea(rsi, m rsp AP); a.lea(rdx, m rsp BP); a.call "p256_padd"
    a.lea(rdi, m rsp OUT); a.lea(rsi, m rsp AP); a.call "p256_store"; a.and_(r15, rax)
    // x mod n == r
    p.Addr(rdi, X); a.lea(rsi, m rsp OUT); a.call "be32"
    p.Addr(rdi, X); p.Addr(rsi, X); a.lea(rdx, rip mdn); a.call "mm_reduce"
    for k in 0 .. 3 do (a.ld(rax, m rsp (p.Off R + 8 * k)); a.xormr(m rsp (p.Off X + 8 * k), rax))
    p.IsZero X; a.and_(r15, rax)
    a.mov(rax, r15)
    epilogue a f

// ---------------------------------------------------------------------------
// SAE password element derivation (IEEE 802.11-2020 12.4.4.2), group 19
// ---------------------------------------------------------------------------

/// dst (12 bytes at [rsp+off]) = MAX(a1, a2) || MIN(a1, a2) (MAC addresses are public)
let private macOrder (a: Asm) (a1: int) (a2: int) (off: int) =
    let be48 (src: int) (dst: int) =
        a.xor32(dst, dst)
        for i in 0 .. 5 do (a.shl(dst, 8); a.ld8(rax, m src i); a.or_(dst, rax))
    be48 a1 r10; be48 a2 r11
    let keep = a.L "mo"
    a.cmp(r10, r11); a.jcc(cAE, keep)
    a.mov(r11, a1); a.mov(a1, a2); a.mov(a2, r11)
    a.Label keep
    a.ld32(rax, m a1 0); a.st32(m rsp off, rax); a.ld16(rax, m a1 4); a.st16(m rsp (off + 4), rax)
    a.ld32(rax, m a2 0); a.st32(m rsp (off + 6), rax); a.ld16(rax, m a2 4); a.st16(m rsp (off + 10), rax)

/// crypto_sae_pwe_hnp(out64 rdi, pw rsi, pwLen rdx, addr1 rcx, addr2 r8, feat r9) -> 1 if
/// a PWE was found. Hunting and pecking with all 40 iterations always run; the
/// first valid candidate is kept by masked selects (no secret-dependent branch).
let saePweHnp (a: Asm) =
    let lbl = a.L "hnp"
    a.Data(lbl, System.Text.Encoding.ASCII.GetBytes "SAE Hunting and Pecking")
    let prime = a.L "p"
    a.Data(prime, beBytes P256_P)
    let KEY, CTX, SEED, VAL, CAND, RES, CNT, FOUND = 32, 64, 512, 544, 576, 640, 704, 712
    let FRAME = 768
    let f = prologue a calleeSaved FRAME
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, r9)
    macOrder a rcx r8 KEY
    zeroBytes a rsp RES 64
    a.sti(m rsp FOUND, 0)
    a.movi(r15, 1)
    let top = a.L "t"
    a.Label top
    a.st(m rsp CNT, r15)
    a.lea(rdi, m rsp CTX); a.movi(rsi, 3); a.lea(rdx, m rsp KEY); a.movi(rcx, 12); a.mov(r8, r14); a.call "hmac_init"
    a.lea(rdi, m rsp CTX); a.mov(rsi, r12); a.mov(rdx, r13); a.mov(rcx, r14); a.call "hmac_update"
    a.lea(rdi, m rsp CTX); a.lea(rsi, m rsp CNT); a.movi(rdx, 1); a.mov(rcx, r14); a.call "hmac_update"
    a.lea(rdi, m rsp CTX); a.lea(rsi, m rsp SEED); a.mov(rdx, r14); a.call "hmac_final"
    // value = KDF-SHA256-256(seed, label, p)
    a.sti(m rsp 0, 23); a.lea(rax, rip prime); a.st(m rsp 8, rax); a.sti(m rsp 16, 32); a.st(m rsp 24, r14)
    a.movi(rdi, 3); a.lea(rsi, m rsp VAL); a.movi(rdx, 256); a.lea(rcx, m rsp SEED); a.movi(r8, 32); a.lea(r9, rip lbl)
    a.call "crypto_wlan_kdf"
    a.ld8(rdx, m rsp (SEED + 31)); a.andi(rdx, 1)
    a.lea(rdi, m rsp CAND); a.lea(rsi, m rsp VAL); a.call "crypto_p256_y_from_x"
    // take = ok & !found
    a.ld(rcx, m rsp FOUND); a.mov(r8, rcx); a.xori(rcx, 1); a.and_(rcx, rax)
    a.or_(r8, rax); a.st(m rsp FOUND, r8)
    a.st(m rsp CNT, rcx)
    a.lea(rdi, m rsp RES); a.lea(rsi, m rsp RES); a.lea(rdx, m rsp CAND); a.call "mm_select"
    a.ld(rcx, m rsp CNT)
    a.lea(rdi, m rsp (RES + 32)); a.lea(rsi, m rsp (RES + 32)); a.lea(rdx, m rsp (CAND + 32)); a.call "mm_select"
    a.inc r15
    a.cmpi(r15, 40); a.jcc(cBE, top)
    for k in 0 .. 7 do (a.ld(rax, m rsp (RES + 8 * k)); a.st(m rbx (8 * k), rax))
    a.ld(r15, m rsp FOUND)
    zeroBytes a rsp 0 FRAME
    a.mov(rax, r15)
    epilogue a f

/// crypto_sae_pt(out64 rdi, ssid rsi, ssidLen rdx, pw rcx, pwLen r8, pwid r9, pwidLen [s0], feat [s1]) -> 1
/// H2E password token: PT = SSWU(u1) + SSWU(u2) (802.11-2020 12.4.4.2.3)
let saePt (a: Asm) =
    let i1 = a.L "i1"
    a.Data(i1, System.Text.Encoding.ASCII.GetBytes "SAE Hash to Element u1 P1")
    let i2 = a.L "i2"
    a.Data(i2, System.Text.Encoding.ASCII.GetBytes "SAE Hash to Element u2 P2")
    let CTX, SEED, VAL, U, P1, P2 = 32, 512, 544, 608, 640, 704
    let FRAME = 768
    let f = prologue a calleeSaved FRAME
    a.mov(rbx, rdi); a.mov(r12, rcx); a.mov(r13, r8); a.mov(r15, r9)
    a.ld(r14, stackArg 1)
    a.lea(rdi, m rsp CTX); a.mov(rcx, rdx); a.mov(rdx, rsi); a.movi(rsi, 3); a.mov(r8, r14); a.call "hmac_init"
    a.lea(rdi, m rsp CTX); a.mov(rsi, r12); a.mov(rdx, r13); a.mov(rcx, r14); a.call "hmac_update"
    a.lea(rdi, m rsp CTX); a.mov(rsi, r15); a.ld(rdx, stackArg 0); a.mov(rcx, r14); a.call "hmac_update"
    a.lea(rdi, m rsp CTX); a.lea(rsi, m rsp SEED); a.mov(rdx, r14); a.call "hmac_final"
    for (info, pOff) in [ i1, P1; i2, P2 ] do
        a.sti(m rsp 0, 25); a.st(m rsp 8, r14)
        a.movi(rdi, 3); a.lea(rsi, m rsp VAL); a.movi(rdx, 48); a.lea(rcx, m rsp SEED); a.movi(r8, 32); a.lea(r9, rip info)
        a.call "crypto_hkdf_expand"
        a.lea(rdi, m rsp U); a.lea(rsi, m rsp VAL); a.movi(rdx, 48); a.xor32(rcx, rcx); a.call "crypto_p256_reduce"
        a.lea(rdi, m rsp pOff); a.lea(rsi, m rsp U); a.call "crypto_p256_sswu"
    a.mov(rdi, rbx); a.lea(rsi, m rsp P1); a.lea(rdx, m rsp P2); a.call "crypto_p256_add"
    a.mov(r15, rax)
    zeroBytes a rsp 0 FRAME
    a.mov(rax, r15)
    epilogue a f

/// crypto_sae_pwe_h2e(out64 rdi, pt64 rsi, addr1 rdx, addr2 rcx, feat r8) -> 1 if valid
/// PWE = val * PT, val = HMAC-SHA256(0^32, MAX||MIN) mod (n-1) + 1
let saePweH2e (a: Asm) =
    let ZK, MSG, VAL = 32, 64, 96
    let FRAME = 128
    let f = prologue a calleeSaved FRAME
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r14, r8)
    macOrder a rdx rcx MSG
    zeroBytes a rsp ZK 32
    a.st(m rsp 0, r14)
    a.movi(rdi, 3); a.lea(rsi, m rsp VAL); a.lea(rdx, m rsp ZK); a.movi(rcx, 32); a.lea(r8, m rsp MSG); a.movi(r9, 12)
    a.call "crypto_hmac"
    a.lea(rdi, m rsp VAL); a.lea(rsi, m rsp VAL); a.movi(rdx, 32); a.movi(rcx, 2); a.call "crypto_p256_reduce"
    a.mov(rdi, rbx); a.lea(rsi, m rsp VAL); a.mov(rdx, r12); a.call "crypto_p256_mul"
    a.mov(r15, rax)
    zeroBytes a rsp 0 FRAME
    a.mov(rax, r15)
    epilogue a f

// ---------------------------------------------------------------------------
// Ed25519 (RFC 8032): extended twisted Edwards coordinates (X:Y:Z:T), a = -1,
// complete unified addition (Hisil et al. add-2008-hwcd-3), Montgomery-domain
// field over 2^255-19, scalars mod L through the same engine.
// Points in memory: X | Y | Z | T (32 bytes each).
// ---------------------------------------------------------------------------
let private edMd (a: Asm) =
    let md = a.L "p25519"
    a.Data(md, descriptor P25519)
    md

let private edBase () =
    let P = P25519
    let y = ED_BY
    let u = bmod (y * y - BigInteger.One) P
    let v = bmod (ED_D * y * y + BigInteger.One) P
    let x2 = bmod (u * inv v P) P
    let mutable x = BigInteger.ModPow(x2, (P + BigInteger(3)) / BigInteger(8), P)
    if bmod (x * x - x2) P <> BigInteger.Zero then x <- bmod (x * ED_SQRTM1) P
    if not x.IsEven then x <- P - x
    (x, y)

/// ed_padd(R rdi, P rsi, Q rdx)
let edPadd (a: Asm) =
    let md = edMd a
    let d2 = constData a "d2" (toMont P25519 (bmod (BigInteger(2) * ED_D) P25519))
    let X1, Y1, Z1, T1, X2, Y2, Z2, T2, A_, B, C, D, E, F, G, H, S = 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16
    let p = FieldProg(a, md, 0)
    let f = prologue a calleeSaved (32 * 17)
    a.mov(rbx, rdi)
    for k in 0 .. 15 do (a.ld(rax, m rsi (8 * k)); a.st(m rsp (8 * k), rax))
    for k in 0 .. 15 do (a.ld(rax, m rdx (8 * k)); a.st(m rsp (128 + 8 * k), rax))
    p.Sub(A_, Y1, X1); p.Sub(S, Y2, X2); p.Mul(A_, A_, S)
    p.Add(B, Y1, X1); p.Add(S, Y2, X2); p.Mul(B, B, S)
    p.Const(S, d2); p.Mul(C, T1, S); p.Mul(C, C, T2)
    p.Mul(D, Z1, Z2); p.Add(D, D, D)
    p.Sub(E, B, A_); p.Sub(F, D, C); p.Add(G, D, C); p.Add(H, B, A_)
    p.Mul(X1, E, F); p.Mul(Y1, G, H); p.Mul(Z1, F, G); p.Mul(T1, E, H)
    for k in 0 .. 15 do (a.ld(rax, m rsp (8 * k)); a.st(m rbx (8 * k), rax))
    epilogue a f

/// ed_ladder(R rdi, k rsi (32 bytes LE), P rdx): R = k*P (256-bit ladder)
let edLadder (a: Asm) =
    let md = edMd a
    // frame: R0 (128) R1 (128) k (32)
    let f = prologue a calleeSaved 288
    a.mov(rbx, rdi)
    for k in 0 .. 3 do (a.ld(rax, m rsi (8 * k)); a.st(m rsp (256 + 8 * k), rax))
    zeroBytes a rsp 0 128
    for k in 0 .. 3 do
        a.ld(rax, ripd md (MD_ONE + 8 * k)); a.st(m rsp (32 + 8 * k), rax); a.st(m rsp (64 + 8 * k), rax)
    for k in 0 .. 15 do (a.ld(rax, m rdx (8 * k)); a.st(m rsp (128 + 8 * k), rax))
    a.movi(r12, 255)
    let top = a.L "lad"
    a.Label top
    a.mov(rax, r12); a.shr(rax, 3); a.ld8(r13, mx rsp rax 1 256)
    a.mov(rcx, r12); a.andi(rcx, 7); a.shrcl r13; a.andi(r13, 1)
    a.mov(rdi, rsp); a.lea(rsi, m rsp 128); a.movi(rdx, 16); a.mov(rcx, r13); a.call "mm_cswap"
    a.lea(rdi, m rsp 128); a.mov(rsi, rsp); a.lea(rdx, m rsp 128); a.call "ed_padd"
    a.mov(rdi, rsp); a.mov(rsi, rsp); a.mov(rdx, rsp); a.call "ed_padd"
    a.mov(rdi, rsp); a.lea(rsi, m rsp 128); a.movi(rdx, 16); a.mov(rcx, r13); a.call "mm_cswap"
    a.dec r12
    a.jcc(cGE, top)
    for k in 0 .. 15 do (a.ld(rax, m rsp (8 * k)); a.st(m rbx (8 * k), rax))
    zeroBytes a rsp 0 288
    epilogue a f

/// ed_encode(out32 rdi, P rsi)
let edEncode (a: Asm) =
    let md = edMd a
    let pm2 = constData a "pm2" (P25519 - BigInteger(2))
    let X, Y, Z, I, S = 0, 1, 2, 3, 4
    let p = FieldProg(a, md, 0)
    let f = prologue a calleeSaved (32 * 5)
    a.mov(rbx, rdi)
    for k in 0 .. 11 do (a.ld(rax, m rsi (8 * k)); a.st(m rsp (8 * k), rax))
    p.Pow(I, Z, pm2, 255)
    p.Mul(X, X, I); p.Mul(Y, Y, I)
    p.FromMont(X, X, S); p.FromMont(Y, Y, S)
    a.ld(rax, m rsp (p.Off X)); a.andi(rax, 1); a.shl(rax, 63)
    a.ld(rcx, m rsp (p.Off Y + 24)); a.or_(rcx, rax); a.st(m rsp (p.Off Y + 24), rcx)
    for k in 0 .. 3 do (a.ld(rax, m rsp (p.Off Y + 8 * k)); a.st(m rbx (8 * k), rax))
    zeroBytes a rsp 0 (32 * 5)
    epilogue a f

/// ed_decode(P rdi (128), in32 rsi) -> 1 if valid (y < p, x exists, not (x = 0 and sign = 1))
/// (public data: verification only)
let edDecode (a: Asm) =
    let md = edMd a
    let dL = constData a "d" (toMont P25519 ED_D)
    let sm1 = constData a "sqrtm1" (toMont P25519 ED_SQRTM1)
    let e58 = constData a "e58" ((P25519 - BigInteger(5)) / BigInteger(8))
    let X, Y, Z, T, U, V, W, S, S2 = 0, 1, 2, 3, 4, 5, 6, 7, 8
    let p = FieldProg(a, md, 0)
    let f = prologue a calleeSaved (32 * 9)
    a.mov(rbx, rdi)
    for k in 0 .. 3 do (a.ld(rax, m rsi (8 * k)); a.st(m rsp (p.Off Y + 8 * k), rax))
    a.ld(r12, m rsp (p.Off Y + 24)); a.shr(r12, 63)                       // sign
    a.movi(rax, 1); a.shl(rax, 63); a.not_ rax; a.andmr(m rsp (p.Off Y + 24), rax)
    p.Addr(rdi, Y); a.lea(rsi, rip md); a.call "mm_lt"; a.mov(r13, rax)
    p.ToMont(Y, Y)
    p.Sqr(U, Y); p.One S; p.Sub(V, U, S)                                  // V = y^2 - 1 (u)
    p.Const(S2, dL); p.Mul(W, U, S2); p.Add(W, W, S)                     // W = d y^2 + 1 (v)
    // x = u v^3 (u v^7)^((p-5)/8)
    p.Sqr(S, W); p.Mul(S, S, W)                                           // v^3
    p.Mul(U, V, S)                                                        // u v^3
    p.Sqr(S2, S); p.Mul(S2, S2, W); p.Mul(S2, S2, V)                      // u v^7
    p.Pow(X, S2, e58, 253)
    p.Mul(X, X, U)
    // check v x^2 == u  /  == -u
    p.Sqr(S, X); p.Mul(S, S, W)                                           // v x^2
    p.Sub(S2, S, V); p.IsZero S2; a.mov(r14, rax)                         // == u
    p.Add(S2, S, V); p.IsZero S2; a.mov(r15, rax)                         // == -u
    p.Const(S2, sm1); p.Mul(S2, X, S2)
    a.mov(rcx, r14); a.xori(rcx, 1)
    p.Addr(rdi, X); p.Addr(rsi, X); p.Addr(rdx, S2); a.call "mm_select"
    a.or_(r14, r15); a.and_(r13, r14)
    // x == 0 && sign == 1 -> invalid
    p.IsZero X; a.and_(rax, r12); a.xori(rax, 1); a.and_(r13, rax)
    // parity
    p.FromMont(S, X, S2)
    a.ld(rax, m rsp (p.Off S)); a.andi(rax, 1); a.xor(rax, r12); a.mov(r14, rax)
    p.Zero S2; p.Sub(S, S2, X)
    p.Addr(rdi, X); p.Addr(rsi, X); p.Addr(rdx, S); a.mov(rcx, r14); a.call "mm_select"
    p.One Z; p.Mul(T, X, Y)
    for k in 0 .. 15 do (a.ld(rax, m rsp (8 * k)); a.st(m rbx (8 * k), rax))
    a.mov(rax, r13)
    epilogue a f

let private edBaseData (a: Asm) =
    let (bx, by) = edBase ()
    let P = P25519
    let g = a.L "B"
    a.Data(g, Array.concat [ leBytes (toMont P bx); leBytes (toMont P by); leBytes (toMont P BigInteger.One); leBytes (toMont P (bmod (bx * by) P)) ])
    g

/// ed_scalar_from_hash(out32 LE rdi, digest64 rsi): out = digest mod L
let edScalarFromHash (a: Asm) =
    let ml = a.L "L"
    a.Data(ml, descriptor ED_L)
    a.lea(rdx, rip ml)
    a.jmpExt "mm_reduce_wide"

/// crypto_ed25519_pubkey(pub32 rdi, sk32 rsi, feat rdx) -> 1
let edPubkey (a: Asm) =
    let ml = a.L "L"
    a.Data(ml, descriptor ED_L)
    let g = edBaseData a
    // frame: h (64) a (32) A (128) ctx(224)
    let H, AS, AP = 0, 64, 96
    let f = prologue a calleeSaved 256
    a.mov(rbx, rdi); a.mov(r12, rdx)
    // crypto_hash(alg, out, data, len, feat)
    a.mov(rdx, rsi); a.lea(rsi, m rsp H); a.movi(rdi, 5)
    a.movi(rcx, 32); a.mov(r8, r12)
    a.call "crypto_hash"
    // clamp
    a.ld8(rax, m rsp H); a.andi32(rax, 248); a.st8(m rsp H, rax)
    a.ld8(rax, m rsp (H + 31)); a.andi32(rax, 127); a.ori(rax, 64); a.st8(m rsp (H + 31), rax)
    a.lea(rdi, m rsp AS); a.lea(rsi, m rsp H); a.lea(rdx, rip ml); a.call "mm_reduce"
    a.lea(rdi, m rsp AP); a.lea(rsi, m rsp AS); a.lea(rdx, rip g); a.call "ed_ladder"
    a.mov(rdi, rbx); a.lea(rsi, m rsp AP); a.call "ed_encode"
    zeroBytes a rsp 0 256
    a.movi(rax, 1)
    epilogue a f

/// crypto_ed25519_sign(sig64 rdi, sk32 rsi, msg rdx, len rcx, feat r8) -> 1
let edSign (a: Asm) =
    let ml = a.L "L"
    a.Data(ml, descriptor ED_L)
    let g = edBaseData a
    // frame: h(64) a(32) pub(32) r(32) k(32) dig(64) P(128) ctx(224) tmp(32)
    let H, AS, PUB, RS, KS, DIG, PT, CTX, TMP = 0, 64, 96, 128, 160, 192, 256, 384, 608
    let FRAME = 640
    let f = prologue a calleeSaved FRAME
    a.mov(rbx, rdi); a.mov(r12, rdx); a.mov(r13, rcx); a.mov(r14, r8); a.mov(r15, rsi)
    a.movi(rdi, 5); a.lea(rsi, m rsp H); a.mov(rdx, r15); a.movi(rcx, 32); a.mov(r8, r14); a.call "crypto_hash"
    a.ld8(rax, m rsp H); a.andi32(rax, 248); a.st8(m rsp H, rax)
    a.ld8(rax, m rsp (H + 31)); a.andi32(rax, 127); a.ori(rax, 64); a.st8(m rsp (H + 31), rax)
    a.lea(rdi, m rsp AS); a.lea(rsi, m rsp H); a.lea(rdx, rip ml); a.call "mm_reduce"
    a.lea(rdi, m rsp PT); a.lea(rsi, m rsp AS); a.lea(rdx, rip g); a.call "ed_ladder"
    a.lea(rdi, m rsp PUB); a.lea(rsi, m rsp PT); a.call "ed_encode"
    // r = SHA512(prefix || M) mod L
    let hashParts (parts: (unit -> unit) list) =
        a.lea(rdi, m rsp CTX); a.movi(rsi, 5); a.call "hash_init"
        for setArgs in parts do
            setArgs ()
            a.mov(rcx, r14); a.call "hash_update"
        a.lea(rdi, m rsp CTX); a.lea(rsi, m rsp DIG); a.mov(rdx, r14); a.call "hash_final"
    hashParts [ (fun () -> a.lea(rdi, m rsp CTX); a.lea(rsi, m rsp (H + 32)); a.movi(rdx, 32))
                (fun () -> a.lea(rdi, m rsp CTX); a.mov(rsi, r12); a.mov(rdx, r13)) ]
    a.lea(rdi, m rsp RS); a.lea(rsi, m rsp DIG); a.call "ed_scalar_from_hash"
    // R = r*B -> sig[0..32)
    a.lea(rdi, m rsp PT); a.lea(rsi, m rsp RS); a.lea(rdx, rip g); a.call "ed_ladder"
    a.mov(rdi, rbx); a.lea(rsi, m rsp PT); a.call "ed_encode"
    // k = SHA512(R || A || M) mod L
    hashParts [ (fun () -> a.lea(rdi, m rsp CTX); a.mov(rsi, rbx); a.movi(rdx, 32))
                (fun () -> a.lea(rdi, m rsp CTX); a.lea(rsi, m rsp PUB); a.movi(rdx, 32))
                (fun () -> a.lea(rdi, m rsp CTX); a.mov(rsi, r12); a.mov(rdx, r13)) ]
    a.lea(rdi, m rsp KS); a.lea(rsi, m rsp DIG); a.call "ed_scalar_from_hash"
    // S = r + k*a mod L: t = mm_mul(k, a) = k a / R; t = mm_mul(t, R2) = k a
    a.lea(rdi, m rsp TMP); a.lea(rsi, m rsp KS); a.lea(rdx, m rsp AS); a.lea(rcx, rip ml); a.call "mm_mul"
    a.lea(rdi, m rsp TMP); a.lea(rsi, m rsp TMP); a.lea(rdx, ripd ml MD_R2); a.lea(rcx, rip ml); a.call "mm_mul"
    a.lea(rdi, m rbx 32); a.lea(rsi, m rsp TMP); a.lea(rdx, m rsp RS); a.lea(rcx, rip ml); a.call "mm_add"
    zeroBytes a rsp 0 FRAME
    a.movi(rax, 1)
    epilogue a f

/// crypto_ed25519_verify(sig64 rdi, pub32 rsi, msg rdx, len rcx, feat r8) -> 1 if valid
/// (cofactorless: encode([S]B - [k]A) == R; rejects S >= L and non-canonical A/R)
let edVerify (a: Asm) =
    let ml = a.L "L"
    a.Data(ml, descriptor ED_L)
    let g = edBaseData a
    let md = edMd a
    // frame: A(128) SB(128) KA(128) k(32) dig(64) ctx(224) enc(32) zero(32)
    let AP, SB, KA, KS, DIG, CTX, ENC, ZR = 0, 128, 256, 384, 416, 480, 704, 736
    let FRAME = 768
    let f = prologue a calleeSaved FRAME
    a.mov(rbx, rdi); a.mov(r12, rdx); a.mov(r13, rcx); a.mov(r14, r8); a.mov(r15, rsi)
    // S < L
    a.lea(rdi, m rbx 32); a.lea(rsi, rip ml); a.call "mm_lt"
    a.st(m rsp ZR, rax)
    a.lea(rdi, m rsp AP); a.mov(rsi, r15); a.call "ed_decode"
    a.andmr(m rsp ZR, rax)
    // k = SHA512(R || A || M) mod L
    a.lea(rdi, m rsp CTX); a.movi(rsi, 5); a.call "hash_init"
    a.lea(rdi, m rsp CTX); a.mov(rsi, rbx); a.movi(rdx, 32); a.mov(rcx, r14); a.call "hash_update"
    a.lea(rdi, m rsp CTX); a.mov(rsi, r15); a.movi(rdx, 32); a.mov(rcx, r14); a.call "hash_update"
    a.lea(rdi, m rsp CTX); a.mov(rsi, r12); a.mov(rdx, r13); a.mov(rcx, r14); a.call "hash_update"
    a.lea(rdi, m rsp CTX); a.lea(rsi, m rsp DIG); a.mov(rdx, r14); a.call "hash_final"
    a.lea(rdi, m rsp KS); a.lea(rsi, m rsp DIG); a.call "ed_scalar_from_hash"
    // SB = S*B; KA = k*(-A)
    a.lea(rdi, m rsp SB); a.lea(rsi, m rbx 32); a.lea(rdx, rip g); a.call "ed_ladder"
    // negate A: X = -X, T = -T
    for off in [ 0; 96 ] do
        zeroBytes a rsp ENC 32
        a.lea(rdi, m rsp (AP + off)); a.lea(rsi, m rsp ENC); a.lea(rdx, m rsp (AP + off)); a.lea(rcx, rip md); a.call "mm_sub"
    a.lea(rdi, m rsp KA); a.lea(rsi, m rsp KS); a.lea(rdx, m rsp AP); a.call "ed_ladder"
    a.lea(rdi, m rsp SB); a.lea(rsi, m rsp SB); a.lea(rdx, m rsp KA); a.call "ed_padd"
    a.lea(rdi, m rsp ENC); a.lea(rsi, m rsp SB); a.call "ed_encode"
    a.lea(rdi, m rsp ENC); a.mov(rsi, rbx); a.movi(rdx, 32); a.call "crypto_ct_eq"
    a.andm(rax, m rsp ZR)
    a.mov(r15, rax)
    zeroBytes a rsp 0 FRAME
    a.mov(rax, r15)
    epilogue a f

// ---------------------------------------------------------------------------
// RSA signature verification (RFC 8017): public-key operation over a generic
// N-limb Montgomery engine (moduli of 512..4096 bits), then the EMSA-PKCS1-v1_5
// and EMSA-PSS checks. Everything here is public data (signature, key, hash),
// so loops and branches on it are fine; exponents are public too.
// ---------------------------------------------------------------------------

/// Bignum context in the caller's frame: nl | n0 | n[64 qwords] | t[66 qwords]
let BN_NL, BN_N0, BN_N, BN_T, BN_SIZE = 0, 8, 16, 528, 1056

/// bn_mont_mul(r rdi, a rsi, b rdx, ctx rcx): r = a*b/R mod n (a, b < n; CIOS;
/// r may alias a or b). nl >= 2.
let bnMontMul (a: Asm) =
    let f = prologue a calleeSaved 16
    a.mov(rbx, rsi); a.mov(r12, rdx); a.lea(r13, m rcx BN_N); a.ld(r14, m rcx BN_NL); a.lea(r15, m rcx BN_T)
    a.st(m rsp 0, rdi); a.ld(rax, m rcx BN_N0); a.st(m rsp 8, rax)
    a.xor32(rax, rax); a.xor32(rcx, rcx); a.lea(rdx, m r14 2)
    let z = a.L "z"
    a.Label z; a.st(mx r15 rcx 8 0, rax); a.inc rcx; a.cmp(rcx, rdx); a.jcc(cB, z)
    a.xor32(rsi, rsi)
    let outer = a.L "o"
    a.Label outer
    // t += a * b[i]
    a.ld(r11, mx r12 rsi 8 0); a.xor32(r10, r10); a.xor32(rcx, rcx)
    let l1 = a.L "l1"
    a.Label l1
    a.ld(rax, mx rbx rcx 8 0); a.mul r11
    a.add(rax, r10); a.adci(rdx, 0)
    a.addm(rax, mx r15 rcx 8 0); a.adci(rdx, 0)
    a.st(mx r15 rcx 8 0, rax); a.mov(r10, rdx)
    a.inc rcx; a.cmp(rcx, r14); a.jcc(cB, l1)
    a.ld(rax, mx r15 rcx 8 0); a.add(rax, r10); a.st(mx r15 rcx 8 0, rax)
    a.movi(rdx, 0); a.adci(rdx, 0); a.st(mx r15 rcx 8 8, rdx)
    // m = t[0] * n0 ; t = (t + m*n) / 2^64
    a.ld(r11, m r15 0); a.ld(rax, m rsp 8); a.imul(r11, rax)
    a.mov(rax, r11); a.mulm(m r13 0); a.addm(rax, m r15 0); a.adci(rdx, 0); a.mov(r10, rdx)
    a.movi(rcx, 1)
    let l2 = a.L "l2"
    a.Label l2
    a.ld(rax, mx r13 rcx 8 0); a.mul r11
    a.add(rax, r10); a.adci(rdx, 0)
    a.addm(rax, mx r15 rcx 8 0); a.adci(rdx, 0)
    a.st(mx r15 rcx 8 -8, rax); a.mov(r10, rdx)
    a.inc rcx; a.cmp(rcx, r14); a.jcc(cB, l2)
    a.ld(rax, mx r15 rcx 8 0); a.add(rax, r10); a.st(mx r15 rcx 8 -8, rax)
    a.ld(rax, mx r15 rcx 8 8); a.adci(rax, 0); a.st(mx r15 rcx 8 0, rax)
    a.inc rsi; a.cmp(rsi, r14); a.jcc(cB, outer)
    // r = t >= n ? t - n : t   (t < 2n)
    a.ld(rdi, m rsp 0)
    a.mov(r8, r14); a.xor32(rcx, rcx)
    let l3 = a.L "l3"
    a.Label l3
    a.ld(rax, mx r15 rcx 8 0); a.sbbm(rax, mx r13 rcx 8 0); a.st(mx rdi rcx 8 0, rax)
    a.lea(rcx, m rcx 1); a.dec r8; a.jcc(cNE, l3)
    a.ld(rax, mx r15 r14 8 0); a.sbbi(rax, 0); a.sbb(r10, r10)     // -1: t < n, keep t
    a.xor32(rcx, rcx)
    let l4 = a.L "l4"
    a.Label l4
    a.ld(rax, mx r15 rcx 8 0); a.xorm(rax, mx rdi rcx 8 0); a.and_(rax, r10); a.xormr(mx rdi rcx 8 0, rax)
    a.inc rcx; a.cmp(rcx, r14); a.jcc(cB, l4)
    epilogue a f

/// bn_from_be(dst rdi, src rsi, len rdx, nl rcx): dst (nl qwords LE) = int(src, big-endian)
let bnFromBe (a: Asm) =
    a.xor32(rax, rax); a.xor32(r8, r8)
    let z = a.L "z"
    a.Label z; a.st(mx rdi r8 8 0, rax); a.inc r8; a.cmp(r8, rcx); a.jcc(cB, z)
    let d = a.L "d"
    a.test(rdx, rdx); a.jcc(cE, d)
    a.xor32(rcx, rcx)
    let l = a.L "l"
    a.Label l
    a.mov(rax, rdx); a.sub(rax, rcx); a.ld8(rax, mx rsi rax 1 -1); a.st8(mx rdi rcx 1 0, rax)
    a.inc rcx; a.cmp(rcx, rdx); a.jcc(cB, l)
    a.Label d
    a.ret()

/// bn_to_be(dst rdi, src rsi (LE), len rdx): dst = low len bytes of src, big-endian
let bnToBe (a: Asm) =
    let d = a.L "d"
    a.test(rdx, rdx); a.jcc(cE, d)
    a.xor32(rcx, rcx)
    let l = a.L "l"
    a.Label l
    a.ld8(rax, mx rsi rcx 1 0); a.mov(r8, rdx); a.sub(r8, rcx); a.st8(mx rdi r8 1 -1, rax)
    a.inc rcx; a.cmp(rcx, rdx); a.jcc(cB, l)
    a.Label d
    a.ret()

/// bn_lt(a rdi, b rsi, nl rdx) -> 1 if a < b
let bnLt (a: Asm) =
    a.mov(r8, rdx); a.xor32(rcx, rcx)
    let l = a.L "l"
    a.Label l
    a.ld(rax, mx rdi rcx 8 0); a.sbbm(rax, mx rsi rcx 8 0)
    a.lea(rcx, m rcx 1); a.dec r8; a.jcc(cNE, l)
    a.sbb(rax, rax); a.neg rax
    a.ret()

/// bn_dbl_mod(x rdi, ctx rsi): x = 2x mod n (x < n); uses ctx.t as scratch
let bnDblMod (a: Asm) =
    a.ld(rdx, m rsi BN_NL); a.lea(r9, m rsi BN_N); a.lea(r10, m rsi BN_T)
    // t = x << 1 (carry out -> r11)
    a.mov(r8, rdx); a.xor32(rcx, rcx)
    let l1 = a.L "l1"
    a.Label l1
    a.ld(rax, mx rdi rcx 8 0); a.adc(rax, rax); a.st(mx r10 rcx 8 0, rax)
    a.lea(rcx, m rcx 1); a.dec r8; a.jcc(cNE, l1)
    a.sbb(r11, r11)
    // x = t - n (borrow -> rax)
    a.mov(r8, rdx); a.xor32(rcx, rcx)
    let l2 = a.L "l2"
    a.Label l2
    a.ld(rax, mx r10 rcx 8 0); a.sbbm(rax, mx r9 rcx 8 0); a.st(mx rdi rcx 8 0, rax)
    a.lea(rcx, m rcx 1); a.dec r8; a.jcc(cNE, l2)
    a.sbb(rax, rax)
    // keep t when (borrow and no carry)
    a.not_(r11); a.and_(rax, r11)
    a.xor32(rcx, rcx)
    let l3 = a.L "l3"
    a.Label l3
    a.ld(r8, mx r10 rcx 8 0); a.xorm(r8, mx rdi rcx 8 0); a.and_(r8, rax); a.xormr(mx rdi rcx 8 0, r8)
    a.inc rcx; a.cmp(rcx, rdx); a.jcc(cB, l3)
    a.ret()

/// crypto_rsa_public(out rdi, in rsi, inLen rdx, n rcx, nLen r8, e r9) -> 1, writing
/// out = in^e mod n as nLen big-endian bytes; 0 (out untouched) unless
/// 64 <= nLen <= 512, n[0] <> 0, n odd, inLen = nLen, in < n and e >= 1.
let rsaPublic (a: Asm) =
    let CTX, X, XM, ACC, R2, ONE, EV = 0, 1056, 1568, 2080, 2592, 3104, 3616
    let f = prologue a calleeSaved 3632
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx); a.mov(r15, r8)
    a.st(m rsp EV, r9)
    let fail = a.L "fail"
    let fin = a.L "fin"
    a.cmp(r13, r15); a.jcc(cNE, fail)
    a.cmpi(r15, 64); a.jcc(cB, fail); a.cmpi(r15, 512); a.jcc(cA, fail)
    a.ld8(rax, m r14 0); a.test(rax, rax); a.jcc(cE, fail)
    a.ld8(rax, mx r14 r15 1 -1); a.testi(rax, 1); a.jcc(cE, fail)
    a.test(r9, r9); a.jcc(cE, fail)
    // ctx: nl, n, n0
    a.lea(rcx, m r15 7); a.shr(rcx, 3); a.st(m rsp (CTX + BN_NL), rcx)
    a.lea(rdi, m rsp (CTX + BN_N)); a.mov(rsi, r14); a.mov(rdx, r15); a.call "bn_from_be"
    a.lea(rdi, m rsp X); a.mov(rsi, r12); a.mov(rdx, r13); a.ld(rcx, m rsp (CTX + BN_NL)); a.call "bn_from_be"
    a.lea(rdi, m rsp X); a.lea(rsi, m rsp (CTX + BN_N)); a.ld(rdx, m rsp (CTX + BN_NL)); a.call "bn_lt"
    a.test(rax, rax); a.jcc(cE, fail)
    // n0 = -n[0]^-1 mod 2^64 (Newton: x = n is correct to 3 bits; 5 steps -> 96)
    a.ld(rax, m rsp (CTX + BN_N)); a.mov(r8, rax)
    for _ in 1 .. 5 do
        a.mov(r9, rax); a.imul(r9, r8); a.movi(r10, 2); a.sub(r10, r9); a.imul(r8, r10)
    a.neg r8; a.st(m rsp (CTX + BN_N0), r8)
    // R2 = 2^(2*64*nl) mod n by doubling 1
    a.lea(rdi, m rsp R2); a.xor32(rsi, rsi); a.mov(rdx, rsi); a.ld(rcx, m rsp (CTX + BN_NL)); a.call "bn_from_be"
    a.lea(rdi, m rsp ONE); a.xor32(rsi, rsi); a.mov(rdx, rsi); a.ld(rcx, m rsp (CTX + BN_NL)); a.call "bn_from_be"
    a.sti(m rsp R2, 1); a.sti(m rsp ONE, 1)
    a.ld(r13, m rsp (CTX + BN_NL)); a.shl(r13, 7)
    let dbl = a.L "dbl"
    a.Label dbl
    a.lea(rdi, m rsp R2); a.lea(rsi, m rsp CTX); a.call "bn_dbl_mod"
    a.dec r13; a.jcc(cNE, dbl)
    // XM = X*R ; ACC = XM ; left-to-right square-and-multiply over e
    a.lea(rdi, m rsp XM); a.lea(rsi, m rsp X); a.lea(rdx, m rsp R2); a.lea(rcx, m rsp CTX); a.call "bn_mont_mul"
    a.lea(rdi, m rsp ACC); a.lea(rsi, m rsp X); a.lea(rdx, m rsp R2); a.lea(rcx, m rsp CTX); a.call "bn_mont_mul"
    // r13 = index of e's top bit
    a.ld(rax, m rsp EV); a.movsi(r13, -1)
    let tb = a.L "tb"
    a.Label tb; a.inc r13; a.shr(rax, 1); a.jcc(cNE, tb)
    let ex = a.L "ex"
    let exd = a.L "exd"
    let skip = a.L "sk"
    a.Label ex
    a.test(r13, r13); a.jcc(cE, exd)
    a.dec r13
    a.lea(rdi, m rsp ACC); a.lea(rsi, m rsp ACC); a.lea(rdx, m rsp ACC); a.lea(rcx, m rsp CTX); a.call "bn_mont_mul"
    a.ld(rax, m rsp EV); a.mov(rcx, r13); a.shrcl rax; a.testi(rax, 1); a.jcc(cE, skip)
    a.lea(rdi, m rsp ACC); a.lea(rsi, m rsp ACC); a.lea(rdx, m rsp XM); a.lea(rcx, m rsp CTX); a.call "bn_mont_mul"
    a.Label skip
    a.jmp ex
    a.Label exd
    a.lea(rdi, m rsp ACC); a.lea(rsi, m rsp ACC); a.lea(rdx, m rsp ONE); a.lea(rcx, m rsp CTX); a.call "bn_mont_mul"
    a.mov(rdi, rbx); a.lea(rsi, m rsp ACC); a.mov(rdx, r15); a.call "bn_to_be"
    a.movi(rax, 1); a.jmp fin
    a.Label fail
    a.xor32(rax, rax)
    a.Label fin
    epilogue a f

let private rsaHashes =
    // alg id, digest length, DER DigestInfo prefix (RFC 8017 9.2 note 1)
    [ 1, 20, "3021300906052b0e03021a05000414"
      2, 28, "302d300d06096086480165030402040500041c"
      3, 32, "3031300d060960864801650304020105000420"
      4, 48, "3041300d060960864801650304020205000430"
      5, 64, "3051300d060960864801650304020305000440" ]

/// rax = digest length of alg in `reg` (1..5), jumps to `fail` otherwise. Clobbers rax, r11.
let private hashLenOf (a: Asm) (tbl: string) (reg: int) (fail: string) =
    a.mov(rax, reg); a.subi(rax, 1); a.cmpi(rax, 5); a.jcc(cAE, fail)
    a.lea(r11, rip tbl); a.ld8(rax, mx r11 reg 1 0)

let private hashLenTable (a: Asm) =
    let t = a.L "hl"
    a.Data(t, [| 0uy; 20uy; 28uy; 32uy; 48uy; 64uy; 0uy; 0uy |])
    t

/// crypto_rsa_pkcs1_verify(sig rdi, sigLen rsi, n rdx, nLen rcx, e r8, hash r9, hashAlg [7th])
/// -> 1 if sig is a valid RSASSA-PKCS1-v1_5 signature (EMSA-PKCS1-v1_5 encoding
/// compared in full) of the digest `hash` (hashAlg 1 SHA-1 .. 5 SHA-512).
let rsaPkcs1Verify (a: Asm) =
    let EM, EXP = 0, 512
    let pfx = rsaHashes |> List.map (fun (id, hl, p) ->
        let l = a.L (sprintf "pfx%d" id)
        a.Data(l, System.Convert.FromHexString p)
        (id, hl, l, p.Length / 2))
    let f = prologue a calleeSaved 1024
    let fail = a.L "fail"
    let fin = a.L "fin"
    a.mov(rbx, r9); a.mov(r12, rcx); a.ld(r13, stackArg 0)
    a.mov(r9, r8); a.mov(r8, rcx); a.mov(rcx, rdx); a.mov(rdx, rsi); a.mov(rsi, rdi); a.lea(rdi, m rsp EM)
    a.call "crypto_rsa_public"
    a.test(rax, rax); a.jcc(cE, fail)
    let have = a.L "have"
    for (id, hl, l, plen) in pfx do
        let next = a.L "nx"
        a.cmpi(r13, id); a.jcc(cNE, next)
        a.lea(rsi, rip l); a.movi(r14, plen); a.movi(r15, hl); a.jmp have
        a.Label next
    a.jmp fail
    a.Label have
    // k >= tLen + 11
    a.lea(rax, mx r14 r15 1 11); a.cmp(r12, rax); a.jcc(cB, fail)
    // EXP = 00 01 FF.. 00 prefix hash
    a.sti8(m rsp EXP, 0); a.sti8(m rsp (EXP + 1), 1)
    a.mov(r8, rsi)
    a.lea(rdi, m rsp (EXP + 2)); a.mov(rcx, r12); a.sub(rcx, r14); a.sub(rcx, r15); a.subi(rcx, 3)
    a.movi(rax, 0xFF); a.repStosb()
    a.sti8(m rdi 0, 0); a.inc rdi
    a.mov(rsi, r8); a.mov(rcx, r14); a.repMovsb()
    a.mov(rsi, rbx); a.mov(rcx, r15); a.repMovsb()
    // compare all k bytes
    a.xor32(rax, rax); a.xor32(rcx, rcx)
    let cmpL = a.L "c"
    a.Label cmpL
    a.ld8(rdx, mx rsp rcx 1 EM); a.ld8(r8, mx rsp rcx 1 EXP); a.xor32(rdx, r8); a.or_(rax, rdx)
    a.inc rcx; a.cmp(rcx, r12); a.jcc(cB, cmpL)
    a.test(rax, rax); a.setcc(cE, rax); a.movzx8(rax, rax)
    a.jmp fin
    a.Label fail
    a.xor32(rax, rax)
    a.Label fin
    epilogue a f

/// crypto_rsa_pss_verify(sig rdi, sigLen rsi, n rdx, nLen rcx, e r8, mHash r9,
///   hashAlg [7th], mgfAlg [8th], sLen [9th] (-1 = any), feat [10th])
/// -> 1 if sig is a valid RSASSA-PSS signature (EMSA-PSS-VERIFY, MGF1) of the
/// digest mHash. emBits = modBits - 1.
let rsaPssVerify (a: Asm) =
    let EMF, DB, MP, HB, HO = 0, 512, 1024, 1632, 1712
    let MGFH, MASK, SLEN, EMLEN, CTR, OFF = 1776, 1784, 1792, 1800, 1808, 1816
    let tbl = hashLenTable a
    let f = prologue a calleeSaved 1856
    let fail = a.L "fail"
    let fin = a.L "fin"
    // rbx = mHash, r12 = k, r13 = n (then EM), r14 = dbLen, r15 = hLen
    a.mov(rbx, r9); a.mov(r12, rcx); a.mov(r13, rdx)
    a.mov(r9, r8); a.mov(r8, rcx); a.mov(rcx, rdx); a.mov(rdx, rsi); a.mov(rsi, rdi); a.lea(rdi, m rsp EMF)
    a.call "crypto_rsa_public"
    a.test(rax, rax); a.jcc(cE, fail)
    a.ld(rcx, stackArg 0); hashLenOf a tbl rcx fail; a.mov(r15, rax)
    a.ld(rcx, stackArg 1); hashLenOf a tbl rcx fail; a.st(m rsp MGFH, rax)
    // lz = leading zero bits of n[0] (n[0] <> 0); emBits = 8k - lz - 1
    a.ld8(rax, m r13 0); a.xor32(rcx, rcx)
    let lz = a.L "lz"
    let lzd = a.L "lzd"
    a.Label lz; a.testi(rax, 0x80); a.jcc(cNE, lzd); a.shl(rax, 1); a.inc rcx; a.jmp lz
    a.Label lzd
    let full = a.L "full"
    let haveEm = a.L "hem"
    a.cmpi(rcx, 7); a.jcc(cNE, full)
    // emLen = k - 1, no top bits to clear; the leading octet must be 0
    a.ld8(rax, m rsp EMF); a.test(rax, rax); a.jcc(cNE, fail)
    a.lea(r13, m rsp (EMF + 1)); a.lea(rax, m r12 -1); a.st(m rsp EMLEN, rax)
    a.movi(rax, 0xFF); a.st(m rsp MASK, rax); a.jmp haveEm
    a.Label full
    a.lea(r13, m rsp EMF); a.st(m rsp EMLEN, r12)
    a.inc rcx; a.movi(rax, 0xFF); a.shrcl rax; a.st(m rsp MASK, rax)
    a.Label haveEm
    // length checks: emLen >= hLen + max(sLen, 0) + 2
    a.ld(rax, stackArg 2); a.st(m rsp SLEN, rax)
    a.xor32(rcx, rcx); a.test(rax, rax); a.cmov(cS, rax, rcx)
    a.add(rax, r15); a.addi(rax, 2); a.ld(rcx, m rsp EMLEN); a.cmp(rcx, rax); a.jcc(cB, fail)
    // trailer 0xbc, top bits zero
    a.ld8(rax, mx r13 rcx 1 -1); a.cmpi(rax, 0xBC); a.jcc(cNE, fail)
    a.ld8(rax, m r13 0); a.ld(rdx, m rsp MASK); a.not_(rdx); a.test(rax, rdx); a.jcc(cNE, fail)
    // dbLen = emLen - hLen - 1 ; DB = maskedDB ; HB = H
    a.mov(r14, rcx); a.sub(r14, r15); a.dec r14
    a.lea(rdi, m rsp DB); a.mov(rsi, r13); a.mov(rcx, r14); a.repMovsb()
    a.lea(rdi, m rsp HB); a.lea(rsi, mx r13 r14 1 0); a.mov(rcx, r15); a.repMovsb()
    // DB ^= MGF1(H, dbLen)
    a.sti(m rsp CTR, 0); a.sti(m rsp OFF, 0)
    let mgf = a.L "mgf"
    let mgfd = a.L "mgfd"
    a.Label mgf
    a.ld(rax, m rsp OFF); a.cmp(rax, r14); a.jcc(cAE, mgfd)
    a.ld(rax, m rsp CTR); a.bswap32 rax; a.st32(mx rsp r15 1 HB, rax)
    a.ld(rdi, stackArg 1); a.lea(rsi, m rsp HO); a.lea(rdx, m rsp HB); a.lea(rcx, m r15 4); a.ld(r8, stackArg 3)
    a.call "crypto_hash"
    // n = min(mgfHLen, dbLen - off)
    a.ld(rdx, m rsp OFF); a.mov(rcx, r14); a.sub(rcx, rdx); a.ld(rax, m rsp MGFH); a.cmp(rcx, rax); a.cmov(cA, rcx, rax)
    a.xor32(r8, r8)
    let xl = a.L "xl"
    a.Label xl
    a.ld8(rax, mx rsp r8 1 HO); a.lea(r9, mx rsp rdx 1 DB); a.xor32m(rax, mx r9 r8 1 0)
    a.st8(mx r9 r8 1 0, rax)
    a.inc r8; a.cmp(r8, rcx); a.jcc(cB, xl)
    a.ld(rax, m rsp MGFH); a.addmr(m rsp OFF, rax); a.addmi(m rsp CTR, 1)
    a.jmp mgf
    a.Label mgfd
    a.ld8(rax, m rsp DB); a.andm(rax, m rsp MASK); a.st8(m rsp DB, rax)
    // DB = 00..00 01 salt
    a.xor32(rcx, rcx)
    let sc = a.L "sc"
    let scd = a.L "scd"
    a.Label sc
    a.cmp(rcx, r14); a.jcc(cAE, fail)
    a.ld8(rax, mx rsp rcx 1 DB); a.test(rax, rax); a.jcc(cNE, scd)
    a.inc rcx; a.jmp sc
    a.Label scd
    a.cmpi(rax, 1); a.jcc(cNE, fail)
    // salt length = dbLen - idx - 1 ; must equal sLen when given
    a.mov(rax, r14); a.sub(rax, rcx); a.dec rax
    a.ld(rdx, m rsp SLEN); a.test(rdx, rdx)
    let anyS = a.L "any"
    a.jcc(cS, anyS)
    a.cmp(rdx, rax); a.jcc(cNE, fail)
    a.Label anyS
    a.st(m rsp SLEN, rax)
    // M' = 00*8 | mHash | salt ; H' = Hash(M')
    a.sti(m rsp MP, 0)
    a.lea(rdi, m rsp (MP + 8)); a.mov(rsi, rbx); a.mov(rcx, r15); a.repMovsb()
    a.ld(rcx, m rsp SLEN)
    a.lea(rsi, mx rsp r14 1 DB); a.sub(rsi, rcx); a.repMovsb()
    a.ld(rdi, stackArg 0); a.lea(rsi, m rsp HO); a.lea(rdx, m rsp MP); a.ld(rcx, m rsp SLEN); a.lea(rcx, mx rcx r15 1 8); a.ld(r8, stackArg 3)
    a.call "crypto_hash"
    a.xor32(rax, rax); a.xor32(rcx, rcx)
    let cmpL = a.L "c"
    a.Label cmpL
    a.ld8(rdx, mx rsp rcx 1 HO); a.lea(r8, mx r13 r14 1 0); a.ld8(r8, mx r8 rcx 1 0); a.xor32(rdx, r8); a.or_(rax, rdx)
    a.inc rcx; a.cmp(rcx, r15); a.jcc(cB, cmpL)
    a.test(rax, rax); a.setcc(cE, rax); a.movzx8(rax, rax)
    a.jmp fin
    a.Label fail
    a.xor32(rax, rax)
    a.Label fin
    epilogue a f
