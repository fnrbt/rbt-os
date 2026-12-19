/// AES family for the crypto routines: key schedule, AES-NI and constant-time
/// bit-sliced software block functions (BearSSL aes_ct64 design: 4 blocks in
/// eight 64-bit words, Boyar-Peralta S-box circuit; no tables, no
/// secret-dependent branches), CTR/ECB/CBC, GHASH (PCLMULQDQ or constant-time
/// shift-and-xor), GCM, CCM, XTS, CMAC and RFC 3394 key wrap.
/// SysV routines; see Crypto.fs for the GC contract.
module Fsc.Asm.CryptoAes

open Fsc.Asm.CryptoAsm
open Fsc.Asm.CryptoHash

// AES context (caller memory, AES_CTX_SIZE bytes, any alignment)
let AC_ROUNDS = 0
let AC_NI = 8          // 1 when the AES-NI decryption keys were computed
let AC_ENC = 16        // (rounds+1) x 16 bytes: FIPS-197 round keys (byte order = AES-NI)
let AC_DEC = 256       // AES-NI equivalent-inverse-cipher keys (dec order)
let AC_SOFT = 512      // bit-sliced expanded keys: (rounds+1) x 8 qwords
let AES_CTX_SIZE = 512 + 15 * 64

// ============================================================================
// Bit-sliced S-box (Boyar-Peralta, as in BearSSL br_aes_ct_bitslice_Sbox)
// ============================================================================

type BitOps<'T> = { Xor: 'T -> 'T -> 'T; And: 'T -> 'T -> 'T; Not: 'T -> 'T }

let sboxCircuit (o: BitOps<'T>) (q: 'T[]) : 'T[] =
    let (^) = o.Xor
    let (&) = o.And
    let x0, x1, x2, x3, x4, x5, x6, x7 = q.[7], q.[6], q.[5], q.[4], q.[3], q.[2], q.[1], q.[0]
    let y14 = x3 ^ x5
    let y13 = x0 ^ x6
    let y9 = x0 ^ x3
    let y8 = x0 ^ x5
    let t0 = x1 ^ x2
    let y1 = t0 ^ x7
    let y4 = y1 ^ x3
    let y12 = y13 ^ y14
    let y2 = y1 ^ x0
    let y5 = y1 ^ x6
    let y3 = y5 ^ y8
    let t1 = x4 ^ y12
    let y15 = t1 ^ x5
    let y20 = t1 ^ x1
    let y6 = y15 ^ x7
    let y10 = y15 ^ t0
    let y11 = y20 ^ y9
    let y7 = x7 ^ y11
    let y17 = y10 ^ y11
    let y19 = y10 ^ y8
    let y16 = t0 ^ y11
    let y21 = y13 ^ y16
    let y18 = x0 ^ y16
    let t2 = y12 & y15
    let t3 = y3 & y6
    let t4 = t3 ^ t2
    let t5 = y4 & x7
    let t6 = t5 ^ t2
    let t7 = y13 & y16
    let t8 = y5 & y1
    let t9 = t8 ^ t7
    let t10 = y2 & y7
    let t11 = t10 ^ t7
    let t12 = y9 & y11
    let t13 = y14 & y17
    let t14 = t13 ^ t12
    let t15 = y8 & y10
    let t16 = t15 ^ t12
    let t17 = t4 ^ t14
    let t18 = t6 ^ t16
    let t19 = t9 ^ t14
    let t20 = t11 ^ t16
    let t21 = t17 ^ y20
    let t22 = t18 ^ y19
    let t23 = t19 ^ y21
    let t24 = t20 ^ y18
    let t25 = t21 ^ t22
    let t26 = t21 & t23
    let t27 = t24 ^ t26
    let t28 = t25 & t27
    let t29 = t28 ^ t22
    let t30 = t23 ^ t24
    let t31 = t22 ^ t26
    let t32 = t31 & t30
    let t33 = t32 ^ t24
    let t34 = t23 ^ t33
    let t35 = t27 ^ t33
    let t36 = t24 & t35
    let t37 = t36 ^ t34
    let t38 = t27 ^ t36
    let t39 = t29 & t38
    let t40 = t25 ^ t39
    let t41 = t40 ^ t37
    let t42 = t29 ^ t33
    let t43 = t29 ^ t40
    let t44 = t33 ^ t37
    let t45 = t42 ^ t41
    let z0 = t44 & y15
    let z1 = t37 & y6
    let z2 = t33 & x7
    let z3 = t43 & y16
    let z4 = t40 & y1
    let z5 = t29 & y7
    let z6 = t42 & y11
    let z7 = t45 & y17
    let z8 = t41 & y10
    let z9 = t44 & y12
    let z10 = t37 & y3
    let z11 = t33 & y4
    let z12 = t43 & y13
    let z13 = t40 & y5
    let z14 = t29 & y2
    let z15 = t42 & y9
    let z16 = t45 & y14
    let z17 = t41 & y8
    let t46 = z15 ^ z16
    let t47 = z10 ^ z11
    let t48 = z5 ^ z13
    let t49 = z9 ^ z10
    let t50 = z2 ^ z12
    let t51 = z2 ^ z5
    let t52 = z7 ^ z8
    let t53 = z0 ^ z3
    let t54 = z6 ^ z7
    let t55 = z16 ^ z17
    let t56 = z12 ^ t48
    let t57 = t50 ^ t53
    let t58 = z4 ^ t46
    let t59 = z3 ^ t54
    let t60 = t46 ^ t57
    let t61 = z14 ^ t57
    let t62 = t52 ^ t58
    let t63 = t49 ^ t58
    let t64 = z4 ^ t59
    let t65 = t61 ^ t62
    let t66 = z1 ^ t63
    let s0 = t59 ^ t63
    let s6 = t56 ^ o.Not t62
    let s7 = t48 ^ o.Not t60
    let t67 = t64 ^ t65
    let s3 = t53 ^ t66
    let s4 = t51 ^ t66
    let s5 = t47 ^ t65
    let s1 = t64 ^ o.Not s3
    let s2 = t55 ^ o.Not t67
    [| s7; s6; s5; s4; s3; s2; s1; s0 |]

/// Inverse affine transform used around the forward S-box to get the inverse S-box
let invAffine (o: BitOps<'T>) (q: 'T[]) : 'T[] =
    let (^) = o.Xor
    let q0, q1, q2, q3, q4, q5, q6, q7 = o.Not q.[0], o.Not q.[1], q.[2], q.[3], q.[4], o.Not q.[5], o.Not q.[6], q.[7]
    [| q2 ^ q5 ^ q7
       q3 ^ q6 ^ q0
       q4 ^ q7 ^ q1
       q5 ^ q0 ^ q2
       q6 ^ q1 ^ q3
       q7 ^ q2 ^ q4
       q0 ^ q3 ^ q5
       q1 ^ q4 ^ q6 |]

let invSboxCircuit (o: BitOps<'T>) (q: 'T[]) = invAffine o (sboxCircuit o (invAffine o q))

// ============================================================================
// Gen helpers (bit-sliced layer, values in Gen)
// ============================================================================

let private gops (g: Gen) : BitOps<GV> = { Xor = (fun x y -> g.Xor(x, y)); And = (fun x y -> g.And(x, y)); Not = g.Not }

let private swapN (g: Gen) (cl: uint64) (ch: uint64) (s: int) (x: GV) (y: GV) =
    let x' = g.Or(g.AndC(x, cl), g.Shl(g.AndC(y, cl), s))
    let y' = g.Or(g.Shr(g.AndC(x, ch), s), g.AndC(y, ch))
    (x', y')

let orthoG (g: Gen) (q: GV[]) =
    let q = Array.copy q
    let sw cl ch s i j =
        let (a, b) = swapN g cl ch s q.[i] q.[j]
        q.[i] <- a; q.[j] <- b
    let c2l, c2h = 0x5555555555555555UL, 0xAAAAAAAAAAAAAAAAUL
    let c4l, c4h = 0x3333333333333333UL, 0xCCCCCCCCCCCCCCCCUL
    let c8l, c8h = 0x0F0F0F0F0F0F0F0FUL, 0xF0F0F0F0F0F0F0F0UL
    sw c2l c2h 1 0 1; sw c2l c2h 1 2 3; sw c2l c2h 1 4 5; sw c2l c2h 1 6 7
    sw c4l c4h 2 0 2; sw c4l c4h 2 1 3; sw c4l c4h 2 4 6; sw c4l c4h 2 5 7
    sw c8l c8h 4 0 4; sw c8l c8h 4 1 5; sw c8l c8h 4 2 6; sw c8l c8h 4 3 7
    q

let shiftRowsG (g: Gen) (x: GV) =
    g.XorN [
        g.AndC(x, 0x000000000000FFFFUL)
        g.Shr(g.AndC(x, 0x00000000FFF00000UL), 4)
        g.Shl(g.AndC(x, 0x00000000000F0000UL), 12)
        g.Shr(g.AndC(x, 0x0000FF0000000000UL), 8)
        g.Shl(g.AndC(x, 0x000000FF00000000UL), 8)
        g.Shr(g.AndC(x, 0xF000000000000000UL), 12)
        g.Shl(g.AndC(x, 0x0FFF000000000000UL), 4) ]

let mixColumnsG (g: Gen) (q: GV[]) =
    let r = q |> Array.map (fun x -> g.Ror(x, 16))
    let rot32 x = g.Ror(x, 32)
    let X = g.XorN
    [| X [ q.[7]; r.[7]; r.[0]; rot32 (g.Xor(q.[0], r.[0])) ]
       X [ q.[0]; r.[0]; q.[7]; r.[7]; r.[1]; rot32 (g.Xor(q.[1], r.[1])) ]
       X [ q.[1]; r.[1]; r.[2]; rot32 (g.Xor(q.[2], r.[2])) ]
       X [ q.[2]; r.[2]; q.[7]; r.[7]; r.[3]; rot32 (g.Xor(q.[3], r.[3])) ]
       X [ q.[3]; r.[3]; q.[7]; r.[7]; r.[4]; rot32 (g.Xor(q.[4], r.[4])) ]
       X [ q.[4]; r.[4]; r.[5]; rot32 (g.Xor(q.[5], r.[5])) ]
       X [ q.[5]; r.[5]; r.[6]; rot32 (g.Xor(q.[6], r.[6])) ]
       X [ q.[6]; r.[6]; r.[7]; rot32 (g.Xor(q.[7], r.[7])) ] |]

/// interleave_in of 4 LE words at [p+off] -> (q0, q1)
let interleaveInG (g: Gen) (p: int) (off: int) =
    let w = Array.init 4 (fun i -> g.Load32(m p (off + 4 * i)))
    let spread x =
        let x = g.AndC(g.Or(x, g.Shl(x, 16)), 0x0000FFFF0000FFFFUL)
        g.AndC(g.Or(x, g.Shl(x, 8)), 0x00FF00FF00FF00FFUL)
    let x = w |> Array.map spread
    (g.Or(x.[0], g.Shl(x.[2], 8)), g.Or(x.[1], g.Shl(x.[3], 8)))

/// interleave_out (q0, q1) -> 4 LE words at [p+off]
let interleaveOutG (g: Gen) (p: int) (off: int) (q0: GV) (q1: GV) =
    let m8 = 0x00FF00FF00FF00FFUL
    let xs = [| g.AndC(q0, m8); g.AndC(q1, m8); g.AndC(g.Shr(q0, 8), m8); g.AndC(g.Shr(q1, 8), m8) |]
    for i in 0 .. 3 do
        let x = g.AndC(g.Or(xs.[i], g.Shr(xs.[i], 8)), 0x0000FFFF0000FFFFUL)
        let y = g.Or(x, g.Shr(x, 16))
        g.Store32(m p (off + 4 * i), y)

// Registers available to Gen inside routines whose only live pointer is rdi (and rsi)
let private poolNoDiSi = [ rbx; rcx; rdx; r8; r9; r10; r11; r12; r13; r14; r15 ]

/// Wrap a Gen body in a frame: saves callee-saved regs, slots at [rsp].
let private genRoutine (a: Asm) (body: Gen -> unit) =
    // generate into a temporary Asm to learn the slot count, then emit for real
    let probe = Asm("probe")
    let gp = Gen(probe, poolNoDiSi, m rsp 0)
    body gp
    let nslots = gp.Emit()
    let f = prologue a calleeSaved (8 * nslots + 8)
    let g = Gen(a, poolNoDiSi, m rsp 0)
    body g
    let n2 = g.Emit()
    if n2 <> nslots then failwith "genRoutine: slot count changed"
    epilogue a f

let private loadQ (g: Gen) (p: int) = Array.init 8 (fun i -> g.Load(m p (8 * i)))
let private storeQ (g: Gen) (p: int) (q: GV[]) = q |> Array.iteri (fun i v -> g.Store(m p (8 * i), v))

/// aes_ct_round(q rdi, sk rsi): SubBytes, ShiftRows, MixColumns, AddRoundKey
let aesCtRound (a: Asm) =
    genRoutine a (fun g ->
        let q = loadQ g rdi
        let s = sboxCircuit (gops g) q
        let s = s |> Array.map (shiftRowsG g)
        let s = mixColumnsG g s
        let s = s |> Array.mapi (fun i v -> g.Xor(v, g.Load(m rsi (8 * i))))
        storeQ g rdi s)

/// aes_ct_last(q rdi, sk rsi): SubBytes, ShiftRows, AddRoundKey
let aesCtLast (a: Asm) =
    genRoutine a (fun g ->
        let q = loadQ g rdi
        let s = sboxCircuit (gops g) q
        let s = s |> Array.map (shiftRowsG g)
        let s = s |> Array.mapi (fun i v -> g.Xor(v, g.Load(m rsi (8 * i))))
        storeQ g rdi s)

/// aes_ct_invround(q rdi, sk rsi): InvShiftRows, InvSubBytes, AddRoundKey, InvMixColumns
/// (InvShiftRows = ShiftRows^3, InvMixColumns = MixColumns^3)
let aesCtInvRound (a: Asm) =
    genRoutine a (fun g ->
        let q = loadQ g rdi
        let q = q |> Array.map (fun x -> shiftRowsG g (shiftRowsG g (shiftRowsG g x)))
        let q = invSboxCircuit (gops g) q
        let q = q |> Array.mapi (fun i v -> g.Xor(v, g.Load(m rsi (8 * i))))
        storeQ g rdi q)

let aesCtInvMix (a: Asm) =
    genRoutine a (fun g ->
        let q = loadQ g rdi
        let q = mixColumnsG g (mixColumnsG g (mixColumnsG g q))
        storeQ g rdi q)

/// aes_ct_addkey(q rdi, sk rsi)
let aesCtAddKey (a: Asm) =
    for i in 0 .. 7 do
        a.ld(rax, m rsi (8 * i)); a.xormr(m rdi (8 * i), rax)
    a.ret()

/// aes_ct_load4(q rdi, in rsi): 4 blocks (64 bytes) -> bit-sliced q
let aesCtLoad4 (a: Asm) =
    genRoutine a (fun g ->
        let q = Array.zeroCreate 8
        for i in 0 .. 3 do
            let (q0, q1) = interleaveInG g rsi (16 * i)
            q.[i] <- q0; q.[i + 4] <- q1
        storeQ g rdi (orthoG g q))

/// aes_ct_store4(out rdi, q rsi): bit-sliced q -> 4 blocks
let aesCtStore4 (a: Asm) =
    genRoutine a (fun g ->
        let q = orthoG g (loadQ g rsi)
        for i in 0 .. 3 do interleaveOutG g rdi (16 * i) q.[i] q.[i + 4])

/// aes_ct_ortho(q rdi) in place
let aesCtOrtho (a: Asm) =
    genRoutine a (fun g -> storeQ g rdi (orthoG g (loadQ g rdi)))

/// aes_ct_sbox(q rdi) in place
let aesCtSbox (a: Asm) =
    genRoutine a (fun g -> storeQ g rdi (sboxCircuit (gops g) (loadQ g rdi)))

/// aes_ct_skey_round(out rdi (8 qwords), w rsi (4 LE words)): expanded bit-sliced round key
let aesCtSkeyRound (a: Asm) =
    genRoutine a (fun g ->
        let (q0, q4) = interleaveInG g rsi 0
        let q = orthoG g [| q0; q0; q0; q0; q4; q4; q4; q4 |]
        let comp (b: int) =
            g.XorN [ g.AndC(q.[b], 0x1111111111111111UL); g.AndC(q.[b + 1], 0x2222222222222222UL)
                     g.AndC(q.[b + 2], 0x4444444444444444UL); g.AndC(q.[b + 3], 0x8888888888888888UL) ]
        let expand (c: GV) (outOff: int) =
            let xs = [| g.AndC(c, 0x1111111111111111UL)
                        g.Shr(g.AndC(c, 0x2222222222222222UL), 1)
                        g.Shr(g.AndC(c, 0x4444444444444444UL), 2)
                        g.Shr(g.AndC(c, 0x8888888888888888UL), 3) |]
            for k in 0 .. 3 do
                g.Store(m rdi (outOff + 8 * k), g.Sub(g.Shl(xs.[k], 4), xs.[k]))
        expand (comp 0) 0
        expand (comp 4) 32)

/// aes_ct_subword(x rdi) -> rax = SubWord(x) (constant time)
let aesCtSubword (a: Asm) =
    let f = prologue a [] 64
    zeroBytes a rsp 0 64
    a.st32(m rsp 0, rdi)
    a.mov(rdi, rsp); a.call "aes_ct_ortho"
    a.mov(rdi, rsp); a.call "aes_ct_sbox"
    a.mov(rdi, rsp); a.call "aes_ct_ortho"
    a.ld32(rax, m rsp 0)
    epilogue a f

/// crypto_aes_init(ctx rdi, key rsi, keyLen rdx, feat rcx) -> rounds (10/12/14), 0 for a bad length
let aesInit (a: Asm) =
    // rbx=ctx r12=Nk r13=i r14=feat r15=nwords
    let f = prologue a calleeSaved 16
    a.mov(rbx, rdi); a.mov(r14, rcx)
    let bad = a.L "bad"
    let ok = a.L "ok"
    a.cmpi(rdx, 16); a.jcc(cE, ok)
    a.cmpi(rdx, 24); a.jcc(cE, ok)
    a.cmpi(rdx, 32); a.jcc(cNE, bad)
    a.Label ok
    a.mov(r12, rdx); a.shr(r12, 2)                  // Nk
    a.lea(rax, m r12 6); a.st(m rbx AC_ROUNDS, rax) // Nr = Nk + 6
    a.lea(r15, m rax 1); a.shl(r15, 2)              // 4*(Nr+1)
    // copy key words
    a.lea(rdi, m rbx AC_ENC); a.mov(rcx, rdx); a.repMovsb()
    // expansion: i = Nk .. nwords-1 ; rcon kept at [rsp]
    a.sti(m rsp 0, 1)
    a.mov(r13, r12)
    let top = a.L "ks"
    let fin = a.L "ksx"
    a.Label top
    a.cmp(r13, r15); a.jcc(cAE, fin)
    a.ld32(rdi, mx rbx r13 4 (AC_ENC - 4))          // tmp = w[i-1]
    // j = i mod Nk  (public)
    a.mov(rax, r13); a.xor32(rdx, rdx)
    a.Byte 0x49uy; a.Byte 0xF7uy; a.Byte 0xF4uy      // div r12 -> rdx = i mod Nk
    let notZero = a.L "nz"
    let mixed = a.L "mx"
    a.test(rdx, rdx); a.jcc(cNE, notZero)
    a.ror32(rdi, 8)
    a.call "aes_ct_subword"
    a.mov32(rdi, rax)
    a.ld(rax, m rsp 0); a.xor32(rdi, rax)
    // rcon = xtime(rcon)
    a.mov(rcx, rax); a.shl32(rcx, 1); a.shr32(rax, 7); a.imuli(rax, rax, 0x1b); a.xor32(rcx, rax); a.andi32(rcx, 0xff)
    a.st(m rsp 0, rcx)
    a.jmp mixed
    a.Label notZero
    a.cmpi(r12, 6); a.jcc(cBE, mixed)
    a.cmpi(rdx, 4); a.jcc(cNE, mixed)
    a.call "aes_ct_subword"
    a.mov32(rdi, rax)
    a.Label mixed
    a.mov(rax, r13); a.sub(rax, r12)
    a.xor32m(rdi, mx rbx rax 4 AC_ENC)
    a.st32(mx rbx r13 4 AC_ENC, rdi)
    a.inc r13
    a.jmp top
    a.Label fin
    // bit-sliced keys
    a.xor32(r13, r13)
    let sk = a.L "sk"
    let skx = a.L "skx"
    a.Label sk
    a.mov(rax, r13); a.shl(rax, 2); a.cmp(rax, r15); a.jcc(cAE, skx)
    a.mov(rax, r13); a.shl(rax, 6); a.lea(rdi, mx rbx rax 1 AC_SOFT)
    a.mov(rax, r13); a.shl(rax, 4); a.lea(rsi, mx rbx rax 1 AC_ENC)
    a.call "aes_ct_skey_round"
    a.inc r13
    a.jmp sk
    a.Label skx
    // AES-NI decryption keys
    a.sti(m rbx AC_NI, 0)
    let noNi = a.L "noni"
    a.testi(r14, FEAT_AES); a.jcc(cE, noNi)
    a.sti(m rbx AC_NI, 1)
    a.ld(rcx, m rbx AC_ROUNDS)       // Nr
    a.mov(rax, rcx); a.shl(rax, 4)
    a.movdqu(0, mx rbx rax 1 AC_ENC); a.movdqus(m rbx AC_DEC, 0)   // dk[0] = ek[Nr]
    a.movdqu(0, m rbx AC_ENC); a.movdqus(mx rbx rax 1 AC_DEC, 0)   // dk[Nr] = ek[0]
    a.movi(rdx, 1)
    let dk = a.L "dk"
    let dkx = a.L "dkx"
    a.Label dk
    a.cmp(rdx, rcx); a.jcc(cAE, dkx)
    a.mov(rax, rcx); a.sub(rax, rdx); a.shl(rax, 4)
    a.movdqu(0, mx rbx rax 1 AC_ENC); a.aesimc(0, 0)
    a.mov(rax, rdx); a.shl(rax, 4)
    a.movdqus(mx rbx rax 1 AC_DEC, 0)
    a.inc rdx
    a.jmp dk
    a.Label dkx
    a.Label noNi
    a.ld(rax, m rbx AC_ROUNDS)
    epilogue a f
    a.Label bad
    a.xor32(rax, rax)
    epilogue a f

/// aes_ni_blocks(ctx rdi, in rsi, out rdx, n rcx, dec r8): AES-NI ECB, 4 blocks at a time
let aesNiBlocks (a: Asm) =
    let f = prologue a calleeSaved 0
    a.ld(r9, m rdi AC_ROUNDS)
    // r10 = key base (enc or dec)
    let isDec = a.L "dec"
    let go = a.L "go"
    a.lea(r10, m rdi AC_ENC)
    a.test(r8, r8); a.jcc(cE, go)
    a.lea(r10, m rdi AC_DEC)
    a.Label go
    let emitLoop (w: int) =
        let top = a.L "t"
        let exit = a.L "x"
        a.Label top
        a.cmpi(rcx, w); a.jcc(cB, exit)
        for b in 0 .. w - 1 do a.movdqu(b, m rsi (16 * b))
        a.movdqu(8, m r10 0)
        for b in 0 .. w - 1 do a.pxor(b, 8)
        a.mov(r11, r10); a.mov(rax, r9); a.dec rax
        let rl = a.L "r"
        let rx = a.L "rx"
        let decR = a.L "dr"
        let lastR = a.L "lr"
        a.Label rl
        a.addi(r11, 16)
        a.movdqu(8, m r11 0)
        a.test(r8, r8); a.jcc(cNE, decR)
        for b in 0 .. w - 1 do a.aesenc(b, 8)
        a.jmp rx
        a.Label decR
        for b in 0 .. w - 1 do a.aesdec(b, 8)
        a.Label rx
        a.dec rax; a.jcc(cNE, rl)
        a.addi(r11, 16)
        a.movdqu(8, m r11 0)
        a.test(r8, r8); a.jcc(cNE, lastR)
        for b in 0 .. w - 1 do a.aesenclast(b, 8)
        let st = a.L "st"
        a.jmp st
        a.Label lastR
        for b in 0 .. w - 1 do a.aesdeclast(b, 8)
        a.Label st
        for b in 0 .. w - 1 do a.movdqus(m rdx (16 * b), b)
        a.addi(rsi, 16 * w); a.addi(rdx, 16 * w); a.subi(rcx, w)
        a.jmp top
        a.Label exit
    emitLoop 4
    emitLoop 1
    ignore isDec
    epilogue a f

/// aes_soft_blocks(ctx rdi, in rsi, out rdx, n rcx, dec r8): bit-sliced ECB, 4 blocks per pass
let aesSoftBlocks (a: Asm) =
    // frame: [0..63] q, [64..127] staging blocks; rbx=ctx r12=in r13=out r14=n r15=dec
    let f = prologue a calleeSaved 128
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx); a.mov(r15, r8)
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.test(r14, r14); a.jcc(cE, done_)
    // staging: copy min(4, n) blocks, zero the rest
    zeroBytes a rsp 64 64
    a.movi(rcx, 4); a.cmp(rcx, r14); a.cmov(cA, rcx, r14)
    a.push rcx; a.push rcx
    a.shl(rcx, 4)
    a.lea(rdi, m rsp (64 + 16)); a.mov(rsi, r12); a.repMovsb()
    a.lea(rdi, m rsp 16); a.lea(rsi, m rsp (64 + 16)); a.call "aes_ct_load4"
    // q is at rsp+16 now (two pushes)
    let decP = a.L "dp"
    let after = a.L "af"
    a.test(r15, r15); a.jcc(cNE, decP)
    // encrypt
    a.lea(rdi, m rsp 16); a.lea(rsi, m rbx AC_SOFT); a.call "aes_ct_addkey"
    a.movi(rax, 1)
    a.push rax; a.push rax
    let el = a.L "el"
    let ex = a.L "ex"
    a.Label el
    a.ld(rax, m rsp 0); a.cmpm(rax, m rbx AC_ROUNDS); a.jcc(cAE, ex)
    a.shl(rax, 6); a.lea(rsi, mx rbx rax 1 AC_SOFT); a.lea(rdi, m rsp 32); a.call "aes_ct_round"
    a.addmi(m rsp 0, 1)
    a.jmp el
    a.Label ex
    a.ld(rax, m rbx AC_ROUNDS); a.shl(rax, 6); a.lea(rsi, mx rbx rax 1 AC_SOFT); a.lea(rdi, m rsp 32); a.call "aes_ct_last"
    a.pop rax; a.pop rax
    a.jmp after
    a.Label decP
    // decrypt: addkey(Nr); for u = Nr-1 .. 1: invround(u), invmix; invround(0)
    a.ld(rax, m rbx AC_ROUNDS); a.shl(rax, 6); a.lea(rsi, mx rbx rax 1 AC_SOFT); a.lea(rdi, m rsp 16); a.call "aes_ct_addkey"
    a.ld(rax, m rbx AC_ROUNDS); a.dec rax
    a.push rax; a.push rax
    let dl = a.L "dl"
    let dx = a.L "dx"
    a.Label dl
    a.cmpmi(m rsp 0, 0); a.jcc(cE, dx)
    a.ld(rax, m rsp 0); a.shl(rax, 6); a.lea(rsi, mx rbx rax 1 AC_SOFT); a.lea(rdi, m rsp 32); a.call "aes_ct_invround"
    a.lea(rdi, m rsp 32); a.call "aes_ct_invmix"
    a.addmi(m rsp 0, -1)
    a.jmp dl
    a.Label dx
    a.lea(rsi, m rbx AC_SOFT); a.lea(rdi, m rsp 32); a.call "aes_ct_invround"
    a.pop rax; a.pop rax
    a.Label after
    a.lea(rdi, m rsp (64 + 16)); a.lea(rsi, m rsp 16); a.call "aes_ct_store4"
    a.pop rcx; a.pop rcx
    a.sub(r14, rcx)
    a.shl(rcx, 4)
    a.mov(rdi, r13); a.lea(rsi, m rsp 64); a.add(r13, rcx); a.add(r12, rcx); a.repMovsb()
    a.jmp top
    a.Label done_
    zeroBytes a rsp 0 128
    epilogue a f

/// aes_blocks(ctx rdi, in rsi, out rdx, n rcx, dec r8, feat r9): dispatch NI / soft
let aesBlocks (a: Asm) =
    let soft = a.L "soft"
    a.testi(r9, FEAT_AES); a.jcc(cE, soft)
    a.cmpmi(m rdi AC_NI, 0); a.jcc(cE, soft)
    a.jmpExt "aes_ni_blocks"
    a.Label soft
    a.jmpExt "aes_soft_blocks"

/// crypto_aes_ecb_encrypt(ctx, in, out, nblocks, feat) / decrypt
let aesEcb (dec: int) (a: Asm) =
    a.mov(r9, r8)
    a.movi(r8, dec)
    a.jmpExt "aes_blocks"

/// Encrypt one block: aes_enc1(ctx rdi, in rsi, out rdx, feat rcx)
let aesEnc1 (a: Asm) =
    a.mov(r9, rcx); a.movi(rcx, 1); a.xor32(r8, r8)
    a.jmpExt "aes_blocks"

/// crypto_aes_ctr(ctx rdi, ctr rsi, in rdx, out rcx, len r8, feat r9)
/// CTR mode with a 32-bit big-endian counter in ctr[12..15] (GCM/CCM style);
/// ctr is updated (one increment per block, including a final partial block).
let aesCtr (a: Asm) =
    // frame: [0..63] counter blocks / keystream; rbx=ctx r12=ctr r13=in r14=out r15=len, [64]=feat
    let f = prologue a calleeSaved 80
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx); a.mov(r15, r8)
    a.st(m rsp 64, r9)
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.test(r15, r15); a.jcc(cE, done_)
    // nb = min(4, ceil(len/16))
    a.lea(rcx, m r15 15); a.shr(rcx, 4)
    a.movi(rax, 4); a.cmp(rcx, rax); a.cmov(cA, rcx, rax)
    a.st(m rsp 72, rcx)
    // build counter blocks
    a.ld32(rdx, m r12 12); a.bswap32 rdx
    a.movdqu(0, m r12 0)
    for b in 0 .. 3 do
        a.movdqus(m rsp (16 * b), 0)
        a.mov32(rax, rdx); a.addi32(rax, b); a.bswap32 rax; a.st32(m rsp (16 * b + 12), rax)
    a.add32(rdx, rcx); a.bswap32 rdx; a.st32(m r12 12, rdx)
    // keystream
    a.mov(rdi, rbx); a.mov(rsi, rsp); a.mov(rdx, rsp); a.xor32(r8, r8); a.ld(r9, m rsp 64)
    a.call "aes_blocks"
    // xor min(len, 16*nb) bytes
    a.ld(rcx, m rsp 72); a.shl(rcx, 4)
    a.cmp(rcx, r15); a.cmov(cA, rcx, r15)
    a.sub(r15, rcx)
    a.xor32(rdx, rdx)
    let xl = a.L "xl"
    let xb = a.L "xb"
    let xe = a.L "xe"
    a.Label xl
    a.lea(rax, m rdx 8); a.cmp(rax, rcx); a.jcc(cA, xb)
    a.ld(rax, mx r13 rdx 1 0); a.xorm(rax, mx rsp rdx 1 0); a.st(mx r14 rdx 1 0, rax)
    a.addi(rdx, 8); a.jmp xl
    a.Label xb
    a.cmp(rdx, rcx); a.jcc(cAE, xe)
    a.ld8(rax, mx r13 rdx 1 0); a.ld8(r8, mx rsp rdx 1 0); a.xor32(rax, r8); a.st8(mx r14 rdx 1 0, rax)
    a.inc rdx; a.jmp xb
    a.Label xe
    a.add(r13, rcx); a.add(r14, rcx)
    a.jmp top
    a.Label done_
    zeroBytes a rsp 0 64
    epilogue a f

/// crypto_aes_cbc_encrypt(ctx rdi, iv rsi, in rdx, out rcx, nblocks r8, feat r9); iv updated
let aesCbcEnc (a: Asm) =
    let f = prologue a calleeSaved 32
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx); a.mov(r15, r8)
    a.st(m rsp 16, r9)
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.test(r15, r15); a.jcc(cE, done_)
    a.movdqu(0, m r12 0); a.movdqu(1, m r13 0); a.pxor(0, 1); a.movdqus(m rsp 0, 0)
    a.mov(rdi, rbx); a.mov(rsi, rsp); a.mov(rdx, r14); a.ld(rcx, m rsp 16); a.call "aes_enc1"
    a.movdqu(0, m r14 0); a.movdqus(m r12 0, 0)
    a.addi(r13, 16); a.addi(r14, 16); a.dec r15
    a.jmp top
    a.Label done_
    epilogue a f

/// crypto_aes_cbc_decrypt(ctx rdi, iv rsi, in rdx, out rcx, nblocks r8, feat r9); iv updated; in-place safe
let aesCbcDec (a: Asm) =
    let f = prologue a calleeSaved 48
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx); a.mov(r15, r8)
    a.st(m rsp 32, r9)
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.test(r15, r15); a.jcc(cE, done_)
    a.movdqu(0, m r13 0); a.movdqus(m rsp 16, 0)            // save C
    a.mov(rdi, rbx); a.mov(rsi, r13); a.mov(rdx, rsp); a.movi(rcx, 1); a.movi(r8, 1); a.ld(r9, m rsp 32)
    a.call "aes_blocks"
    a.movdqu(0, m rsp 0); a.movdqu(1, m r12 0); a.pxor(0, 1); a.movdqus(m r14 0, 0)
    a.movdqu(0, m rsp 16); a.movdqus(m r12 0, 0)
    a.addi(r13, 16); a.addi(r14, 16); a.dec r15
    a.jmp top
    a.Label done_
    epilogue a f

// ============================================================================
// GHASH
// ============================================================================

/// ghash_ni(y rdi, h rsi, data rdx, nblocks rcx): Y = (Y ^ X_i) * H, PCLMULQDQ
let ghashNi (a: Asm) =
    let mL = a.L "bsw"
    a.Data(mL, bswap128Mask)
    a.movdqu(15, rip mL)
    a.movdqu(0, m rdi 0); a.pshufb(0, 15)       // Y (reflected)
    a.movdqu(1, m rsi 0); a.pshufb(1, 15)       // H
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.test(rcx, rcx); a.jcc(cE, done_)
    a.movdqu(2, m rdx 0); a.pshufb(2, 15); a.pxor(0, 2)
    // gfmul (Intel CLMUL white paper, algorithm 5): a = xmm0, b = xmm1 -> xmm6
    a.movdqa(3, 0); a.pclmulqdq(3, 1, 0x00)
    a.movdqa(4, 0); a.pclmulqdq(4, 1, 0x10)
    a.movdqa(5, 0); a.pclmulqdq(5, 1, 0x01)
    a.movdqa(6, 0); a.pclmulqdq(6, 1, 0x11)
    a.pxor(4, 5)
    a.movdqa(5, 4); a.psrldq(4, 8); a.pslldq(5, 8)
    a.pxor(3, 5); a.pxor(6, 4)
    a.movdqa(7, 3); a.movdqa(8, 6)
    a.pslld(3, 1); a.pslld(6, 1)
    a.psrld(7, 31); a.psrld(8, 31)
    a.movdqa(9, 7)
    a.pslldq(8, 4); a.pslldq(7, 4); a.psrldq(9, 12)
    a.por(3, 7); a.por(6, 8); a.por(6, 9)
    a.movdqa(7, 3); a.movdqa(8, 3); a.movdqa(9, 3)
    a.pslld(7, 31); a.pslld(8, 30); a.pslld(9, 25)
    a.pxor(7, 8); a.pxor(7, 9)
    a.movdqa(8, 7)
    a.pslldq(7, 12); a.psrldq(8, 4)
    a.pxor(3, 7)
    a.movdqa(2, 3); a.movdqa(4, 3); a.movdqa(5, 3)
    a.psrld(2, 1); a.psrld(4, 2); a.psrld(5, 7)
    a.pxor(2, 4); a.pxor(2, 5); a.pxor(2, 8)
    a.pxor(3, 2)
    a.pxor(6, 3)
    a.movdqa(0, 6)
    a.addi(rdx, 16); a.dec rcx
    a.jmp top
    a.Label done_
    a.pshufb(0, 15)
    a.movdqus(m rdi 0, 0)
    a.ret()

/// ghash_soft(y rdi, h rsi, data rdx, nblocks rcx): constant-time shift-and-xor (SP 800-38D 6.3)
let ghashSoft (a: Asm) =
    // r8:r9 = V (hi, lo as big-endian), r10:r11 = Z, r12:r13 = X, rbx = bit counter
    let f = prologue a calleeSaved 0
    a.ld(r10, m rdi 0); a.bswap r10; a.ld(r11, m rdi 8); a.bswap r11       // Y
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.test(rcx, rcx); a.jcc(cE, done_)
    a.ld(r12, m rdx 0); a.bswap r12; a.ld(r13, m rdx 8); a.bswap r13
    a.xor(r12, r10); a.xor(r13, r11)                                        // X = Y ^ block
    a.ld(r8, m rsi 0); a.bswap r8; a.ld(r9, m rsi 8); a.bswap r9            // V = H
    a.xor32(r10, r10); a.xor32(r11, r11)                                    // Z = 0
    a.movi(rbx, 128)
    let bl = a.L "b"
    a.Label bl
    // mask = -(msb of X); X <<= 1
    a.mov(rax, r12); a.sar(rax, 63)
    a.shld(r12, r13, 1); a.shl(r13, 1)
    a.mov(r14, r8); a.and_(r14, rax); a.xor(r10, r14)
    a.mov(r14, r9); a.and_(r14, rax); a.xor(r11, r14)
    // V = V >> 1 ^ (lsb(V) ? 0xE1 << 120 : 0)
    a.mov(rax, r9); a.shl(rax, 63); a.sar(rax, 63)                          // -(lsb)
    a.shrd(r9, r8, 1); a.shr(r8, 1)
    a.movi(r14, 0xE1); a.shl(r14, 56); a.and_(r14, rax); a.xor(r8, r14)
    a.dec rbx; a.jcc(cNE, bl)
    a.addi(rdx, 16); a.dec rcx
    a.jmp top
    a.Label done_
    a.bswap r10; a.st(m rdi 0, r10); a.bswap r11; a.st(m rdi 8, r11)
    epilogue a f

/// ghash_blocks(y, h, data, n, feat r8)
let ghashBlocks (a: Asm) =
    let soft = a.L "soft"
    a.testi(r8, FEAT_PCLMUL); a.jcc(cE, soft)
    a.jmpExt "ghash_ni"
    a.Label soft
    a.jmpExt "ghash_soft"

/// ghash_update(y rdi, h rsi, data rdx, len rcx, feat r8): full blocks, then the
/// final partial block zero-padded (GCM pads each segment separately)
let ghashUpdate (a: Asm) =
    let f = prologue a calleeSaved 16
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx); a.mov(r15, r8)
    a.mov(rcx, r14); a.shr(rcx, 4)
    a.call "ghash_blocks"
    a.mov(rax, r14); a.andi(rax, -16); a.add(r13, rax)
    a.andi(r14, 15)
    let done_ = a.L "d"
    a.jcc(cE, done_)
    zeroBytes a rsp 0 16
    a.mov(rdi, rsp); a.mov(rsi, r13); a.mov(rcx, r14); a.repMovsb()
    a.mov(rdi, rbx); a.mov(rsi, r12); a.mov(rdx, rsp); a.movi(rcx, 1); a.mov(r8, r15)
    a.call "ghash_blocks"
    a.Label done_
    epilogue a f

// ============================================================================
// GCM
// ============================================================================

/// gcm_core(ctx rdi, iv rsi, ivLen rdx, aad rcx, aadLen r8, in r9,
///          out [s0], len [s1], tag [s2], tagLen [s3], feat [s4], dec [s5]) -> 1 ok / 0
/// frame: H(16) Y(16) J0(16) ctr(16) EJ0(16) lenblk(16) computed tag(16)
let gcmCore (a: Asm) =
    let H, Y, J0, CTR, EJ0, LB, TG = 0, 16, 32, 48, 64, 80, 96
    let f = prologue a calleeSaved 128
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx); a.mov(r15, r8)
    let bad = a.L "bad"
    a.cmpmi(stackArg 3, 1); a.jcc(cL, bad)
    a.cmpmi(stackArg 3, 16); a.jcc(cG, bad)
    a.test(r13, r13); a.jcc(cE, bad)
    // keep `in` in the frame (r9 is clobbered by calls)
    a.st(m rsp TG, r9)
    // H = E(K, 0)
    zeroBytes a rsp H 16
    a.mov(rdi, rbx); a.lea(rsi, m rsp H); a.lea(rdx, m rsp H); a.ld(rcx, stackArg 4); a.call "aes_enc1"
    // J0
    let longIv = a.L "liv"
    let haveJ0 = a.L "hj"
    a.cmpi(r13, 12); a.jcc(cNE, longIv)
    a.ld(rax, m r12 0); a.st(m rsp J0, rax)
    a.ld32(rax, m r12 8); a.st32(m rsp (J0 + 8), rax)
    a.movi(rax, 0x01000000); a.st32(m rsp (J0 + 12), rax)
    a.jmp haveJ0
    a.Label longIv
    zeroBytes a rsp J0 16
    a.lea(rdi, m rsp J0); a.lea(rsi, m rsp H); a.mov(rdx, r12); a.mov(rcx, r13); a.ld(r8, stackArg 4); a.call "ghash_update"
    zeroBytes a rsp LB 16
    a.mov(rax, r13); a.shl(rax, 3); a.bswap rax; a.st(m rsp (LB + 8), rax)
    a.lea(rdi, m rsp J0); a.lea(rsi, m rsp H); a.lea(rdx, m rsp LB); a.movi(rcx, 16); a.ld(r8, stackArg 4); a.call "ghash_update"
    a.Label haveJ0
    // E(K, J0)
    a.mov(rdi, rbx); a.lea(rsi, m rsp J0); a.lea(rdx, m rsp EJ0); a.ld(rcx, stackArg 4); a.call "aes_enc1"
    // Y = GHASH(AAD)
    zeroBytes a rsp Y 16
    a.lea(rdi, m rsp Y); a.lea(rsi, m rsp H); a.mov(rdx, r14); a.mov(rcx, r15); a.ld(r8, stackArg 4); a.call "ghash_update"
    // counter = inc32(J0)
    a.movdqu(0, m rsp J0); a.movdqus(m rsp CTR, 0)
    a.ld32(rax, m rsp (CTR + 12)); a.bswap32 rax; a.inc rax; a.bswap32 rax; a.st32(m rsp (CTR + 12), rax)
    let encFirst = a.L "ef"
    let macDone = a.L "md"
    a.cmpmi(stackArg 5, 0); a.jcc(cE, encFirst)
    // decrypt: GHASH(C) before CTR (in-place safe)
    a.lea(rdi, m rsp Y); a.lea(rsi, m rsp H); a.ld(rdx, m rsp TG); a.ld(rcx, stackArg 1); a.ld(r8, stackArg 4); a.call "ghash_update"
    a.mov(rdi, rbx); a.lea(rsi, m rsp CTR); a.ld(rdx, m rsp TG); a.ld(rcx, stackArg 0); a.ld(r8, stackArg 1); a.ld(r9, stackArg 4)
    a.call "crypto_aes_ctr"
    a.jmp macDone
    a.Label encFirst
    a.mov(rdi, rbx); a.lea(rsi, m rsp CTR); a.ld(rdx, m rsp TG); a.ld(rcx, stackArg 0); a.ld(r8, stackArg 1); a.ld(r9, stackArg 4)
    a.call "crypto_aes_ctr"
    a.lea(rdi, m rsp Y); a.lea(rsi, m rsp H); a.ld(rdx, stackArg 0); a.ld(rcx, stackArg 1); a.ld(r8, stackArg 4); a.call "ghash_update"
    a.Label macDone
    // length block
    a.mov(rax, r15); a.shl(rax, 3); a.bswap rax; a.st(m rsp LB, rax)
    a.ld(rax, stackArg 1); a.shl(rax, 3); a.bswap rax; a.st(m rsp (LB + 8), rax)
    a.lea(rdi, m rsp Y); a.lea(rsi, m rsp H); a.lea(rdx, m rsp LB); a.movi(rcx, 16); a.ld(r8, stackArg 4); a.call "ghash_update"
    // T = E(K,J0) ^ Y
    a.movdqu(0, m rsp Y); a.movdqu(1, m rsp EJ0); a.pxor(0, 1); a.movdqus(m rsp TG, 0)
    let decCheck = a.L "dc"
    let out1 = a.L "o1"
    a.cmpmi(stackArg 5, 0); a.jcc(cNE, decCheck)
    a.ld(rdi, stackArg 2); a.lea(rsi, m rsp TG); a.ld(rcx, stackArg 3); a.repMovsb()
    a.jmp out1
    a.Label decCheck
    a.ld(rdi, stackArg 2); a.lea(rsi, m rsp TG); a.ld(rdx, stackArg 3); a.call "crypto_ct_eq"
    a.test(rax, rax); a.jcc(cNE, out1)
    // authentication failed: wipe the plaintext
    a.ld(rdi, stackArg 0); a.ld(rcx, stackArg 1); a.xor32(rax, rax); a.repStosb()
    a.jmp bad
    a.Label out1
    zeroBytes a rsp 0 128
    a.movi(rax, 1)
    epilogue a f
    a.Label bad
    zeroBytes a rsp 0 128
    a.xor32(rax, rax)
    epilogue a f

/// crypto_aes_gcm_encrypt/decrypt(ctx, iv, ivLen, aad, aadLen, in, out, len, tag, tagLen, feat)
let gcmEntry (dec: int) (a: Asm) =
    // re-push the 5 stack args plus the dec flag (6 stack args, 16-aligned)
    a.push rbp
    a.mov(rbp, rsp)
    a.movi(rax, dec); a.push rax
    for k in 4 .. -1 .. 0 do
        a.ld(rax, stackArg k); a.push rax
    a.call "gcm_core"
    a.mov(rsp, rbp)
    a.pop rbp
    a.ret()

// ============================================================================
// CBC-MAC absorber (CCM) and CMAC
// ============================================================================

// absorber state: X(16) buf(16) n(8) at a pointer
/// cbcmac_absorb(st rdi, ctx rsi, data rdx, len rcx, feat r8)
let cbcmacAbsorb (a: Asm) =
    let f = prologue a calleeSaved 16
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx); a.mov(r15, r8)
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.test(r14, r14); a.jcc(cE, done_)
    // n = st.n; take = min(16 - n, len)
    a.ld(rax, m rbx 32)
    a.movi(rcx, 16); a.sub(rcx, rax)
    a.cmp(rcx, r14); a.cmov(cA, rcx, r14)
    a.lea(rdi, mx rbx rax 1 16); a.mov(rsi, r13); a.add(r13, rcx); a.sub(r14, rcx)
    a.addmr(m rbx 32, rcx)
    a.repMovsb()
    a.cmpmi(m rbx 32, 16); a.jcc(cNE, top)
    a.movdqu(0, m rbx 0); a.movdqu(1, m rbx 16); a.pxor(0, 1); a.movdqus(m rbx 0, 0)
    a.mov(rdi, r12); a.mov(rsi, rbx); a.mov(rdx, rbx); a.mov(rcx, r15); a.call "aes_enc1"
    a.sti(m rbx 32, 0)
    a.jmp top
    a.Label done_
    epilogue a f

/// cbcmac_pad(st rdi, ctx rsi, feat rdx): flush a partial block with zero padding
let cbcmacPad (a: Asm) =
    let f = prologue a calleeSaved 16
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx)
    let done_ = a.L "d"
    a.ld(rax, m rbx 32); a.test(rax, rax); a.jcc(cE, done_)
    a.lea(rdi, mx rbx rax 1 16); a.movi(rcx, 16); a.sub(rcx, rax); a.xor32(rax, rax); a.repStosb()
    a.movdqu(0, m rbx 0); a.movdqu(1, m rbx 16); a.pxor(0, 1); a.movdqus(m rbx 0, 0)
    a.mov(rdi, r12); a.mov(rsi, rbx); a.mov(rdx, rbx); a.mov(rcx, r13); a.call "aes_enc1"
    a.sti(m rbx 32, 0)
    a.Label done_
    epilogue a f

/// ccm_core(ctx rdi, nonce rsi, nonceLen rdx, aad rcx, aadLen r8, in r9,
///          out [s0], len [s1], tag [s2], tagLen [s3], feat [s4], dec [s5]) -> 1 ok / 0
let ccmCore (a: Asm) =
    // frame: ST(48 absorber) A0(16) S0(16) B(16) T(16) save(16)
    let ST, A0, S0, B, T, SV = 0, 48, 64, 80, 96, 112
    let f = prologue a calleeSaved 128
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx); a.mov(r15, r8)
    a.st(m rsp SV, r9)
    let bad = a.L "bad"
    // validate nonce length 7..13, tag length even 4..16
    a.cmpi(r13, 7); a.jcc(cL, bad)
    a.cmpi(r13, 13); a.jcc(cG, bad)
    a.ld(rax, stackArg 3)
    a.cmpi(rax, 4); a.jcc(cL, bad)
    a.cmpi(rax, 16); a.jcc(cG, bad)
    a.testi(rax, 1); a.jcc(cNE, bad)
    // q = 15 - n; check len < 2^(8q) (only matters for q < 8)
    a.movi(rcx, 15); a.sub(rcx, r13); a.shl(rcx, 3)        // 8q
    let lenOk = a.L "lo"
    a.cmpi(rcx, 64); a.jcc(cAE, lenOk)
    a.ld(rax, stackArg 1); a.shrcl rax; a.test(rax, rax); a.jcc(cNE, bad)
    a.Label lenOk
    // B0 = flags | N | Q
    zeroBytes a rsp B 16
    a.ld(rax, stackArg 3); a.subi(rax, 2); a.shl(rax, 2)    // 8*((t-2)/2) = 4*(t-2)
    a.movi(rcx, 14); a.sub(rcx, r13); a.or_(rax, rcx)        // q-1 = 14-n
    a.test(r15, r15)
    let noAad = a.L "na"
    a.jcc(cE, noAad); a.ori(rax, 64); a.Label noAad
    a.st8(m rsp B, rax)
    a.lea(rdi, m rsp (B + 1)); a.mov(rsi, r12); a.mov(rcx, r13); a.repMovsb()
    // Q: big-endian len in the last q bytes (write 8 bytes BE at the end; q >= 2, bytes beyond q are overwritten by N? no: write only q bytes)
    a.ld(rax, stackArg 1)
    a.movi(rcx, 15)
    let ql = a.L "ql"
    let qx = a.L "qx"
    a.Label ql
    a.cmp(rcx, r13); a.jcc(cBE, qx)
    a.st8(mx rsp rcx 1 B, rax); a.shr(rax, 8)
    a.dec rcx; a.jmp ql
    a.Label qx
    // A0 = (q-1) | N | 0
    zeroBytes a rsp A0 16
    a.movi(rax, 14); a.sub(rax, r13); a.st8(m rsp A0, rax)
    a.lea(rdi, m rsp (A0 + 1)); a.mov(rsi, r12); a.mov(rcx, r13); a.repMovsb()
    // S0 = E(A0)
    a.mov(rdi, rbx); a.lea(rsi, m rsp A0); a.lea(rdx, m rsp S0); a.ld(rcx, stackArg 4); a.call "aes_enc1"
    // MAC: X = E(B0)
    a.mov(rdi, rbx); a.lea(rsi, m rsp B); a.lea(rdx, m rsp ST); a.ld(rcx, stackArg 4); a.call "aes_enc1"
    a.sti(m rsp (ST + 32), 0)
    // AAD with length encoding
    let aadDone = a.L "ad"
    a.test(r15, r15); a.jcc(cE, aadDone)
    let enc6 = a.L "e6"
    let enc10 = a.L "e10"
    let encd = a.L "ed"
    a.cmpi(r15, 0xFF00); a.jcc(cAE, enc6)
    a.mov(rax, r15); a.bswap32 rax; a.shr32(rax, 16); a.st(m rsp B, rax); a.movi(rcx, 2); a.jmp encd
    a.Label enc6
    a.mov(rax, r15); a.shr(rax, 32); a.jcc(cNE, enc10)
    a.mov(rax, r15); a.bswap32 rax; a.shl(rax, 16); a.ori(rax, 0xFEFF); a.st(m rsp B, rax); a.movi(rcx, 6); a.jmp encd
    a.Label enc10
    a.movi(rax, 0xFFFF); a.st(m rsp B, rax); a.mov(rax, r15); a.bswap rax; a.st(m rsp (B + 2), rax); a.movi(rcx, 10)
    a.Label encd
    a.lea(rdi, m rsp ST); a.mov(rsi, rbx); a.lea(rdx, m rsp B); a.ld(r8, stackArg 4); a.call "cbcmac_absorb"
    a.lea(rdi, m rsp ST); a.mov(rsi, rbx); a.mov(rdx, r14); a.mov(rcx, r15); a.ld(r8, stackArg 4); a.call "cbcmac_absorb"
    a.lea(rdi, m rsp ST); a.mov(rsi, rbx); a.ld(rdx, stackArg 4); a.call "cbcmac_pad"
    a.Label aadDone
    // counter A1
    a.movdqu(0, m rsp A0); a.movdqus(m rsp B, 0)
    a.sti8(m rsp (B + 15), 1)
    let encMode = a.L "enc"
    let ctrDone = a.L "cd"
    a.cmpmi(stackArg 5, 0); a.jcc(cE, encMode)
    // decrypt: CTR first, then MAC the plaintext
    a.mov(rdi, rbx); a.lea(rsi, m rsp B); a.ld(rdx, m rsp SV); a.ld(rcx, stackArg 0); a.ld(r8, stackArg 1); a.ld(r9, stackArg 4)
    a.call "crypto_aes_ctr"
    a.lea(rdi, m rsp ST); a.mov(rsi, rbx); a.ld(rdx, stackArg 0); a.ld(rcx, stackArg 1); a.ld(r8, stackArg 4); a.call "cbcmac_absorb"
    a.jmp ctrDone
    a.Label encMode
    a.lea(rdi, m rsp ST); a.mov(rsi, rbx); a.ld(rdx, m rsp SV); a.ld(rcx, stackArg 1); a.ld(r8, stackArg 4); a.call "cbcmac_absorb"
    a.mov(rdi, rbx); a.lea(rsi, m rsp B); a.ld(rdx, m rsp SV); a.ld(rcx, stackArg 0); a.ld(r8, stackArg 1); a.ld(r9, stackArg 4)
    a.call "crypto_aes_ctr"
    a.Label ctrDone
    a.lea(rdi, m rsp ST); a.mov(rsi, rbx); a.ld(rdx, stackArg 4); a.call "cbcmac_pad"
    // U = T ^ S0
    a.movdqu(0, m rsp ST); a.movdqu(1, m rsp S0); a.pxor(0, 1); a.movdqus(m rsp T, 0)
    let decCheck = a.L "dc"
    let ok = a.L "ok"
    a.cmpmi(stackArg 5, 0); a.jcc(cNE, decCheck)
    a.ld(rdi, stackArg 2); a.lea(rsi, m rsp T); a.ld(rcx, stackArg 3); a.repMovsb()
    a.jmp ok
    a.Label decCheck
    a.ld(rdi, stackArg 2); a.lea(rsi, m rsp T); a.ld(rdx, stackArg 3); a.call "crypto_ct_eq"
    a.test(rax, rax); a.jcc(cNE, ok)
    a.ld(rdi, stackArg 0); a.ld(rcx, stackArg 1); a.xor32(rax, rax); a.repStosb()
    a.jmp bad
    a.Label ok
    zeroBytes a rsp 0 128
    a.movi(rax, 1)
    epilogue a f
    a.Label bad
    zeroBytes a rsp 0 128
    a.xor32(rax, rax)
    epilogue a f

let ccmEntry (dec: int) (a: Asm) =
    a.push rbp
    a.mov(rbp, rsp)
    a.movi(rax, dec); a.push rax
    for k in 4 .. -1 .. 0 do
        a.ld(rax, stackArg k); a.push rax
    a.call "ccm_core"
    a.mov(rsp, rbp)
    a.pop rbp
    a.ret()

/// dbl in GF(2^128) (big-endian, CMAC): [p] = [p] << 1 ^ (msb ? 0x87 : 0). Constant time. Clobbers rax, rcx, rdx.
let private gfDblBE (a: Asm) (p: int) (off: int) =
    a.ld(rax, m p off); a.bswap rax            // hi
    a.ld(rcx, m p (off + 8)); a.bswap rcx      // lo
    a.mov(rdx, rax); a.sar(rdx, 63); a.andi(rdx, 0x87)
    a.shld(rax, rcx, 1); a.shl(rcx, 1); a.xor(rcx, rdx)
    a.bswap rax; a.st(m p off, rax); a.bswap rcx; a.st(m p (off + 8), rcx)

/// crypto_aes_cmac(ctx rdi, out rsi, msg rdx, len rcx, feat r8) (RFC 4493 / SP 800-38B)
let aesCmac (a: Asm) =
    // frame: ST(48) K(16) LAST(16)
    let ST, K, LAST = 0, 48, 64
    let f = prologue a calleeSaved 96
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx); a.mov(r15, r8)
    // K1 = dbl(E(0))
    zeroBytes a rsp K 16
    a.mov(rdi, rbx); a.lea(rsi, m rsp K); a.lea(rdx, m rsp K); a.mov(rcx, r15); a.call "aes_enc1"
    gfDblBE a rsp K
    zeroBytes a rsp ST 48
    // n-1 full blocks: all but the last (the last block is the final 1..16 bytes; empty -> 0)
    a.mov(rax, r14); a.test(rax, rax)
    let nz = a.L "nz"
    let have = a.L "hv"
    a.jcc(cNE, nz)
    a.xor32(rcx, rcx); a.jmp have
    a.Label nz
    a.lea(rcx, m rax -1); a.andi(rcx, -16)      // bytes before the last block
    a.Label have
    a.push rcx; a.push rcx
    a.lea(rdi, m rsp (ST + 16)); a.mov(rsi, rbx); a.mov(rdx, r13); a.mov(r8, r15); a.call "cbcmac_absorb"
    a.pop rcx; a.pop rcx
    a.add(r13, rcx); a.sub(r14, rcx)            // r14 = last block length 0..16
    zeroBytes a rsp LAST 16
    a.lea(rdi, m rsp LAST); a.mov(rsi, r13); a.mov(rcx, r14); a.repMovsb()
    let complete = a.L "cp"
    let mix = a.L "mx"
    a.cmpi(r14, 16); a.jcc(cE, complete)
    // incomplete: pad 0x80 and use K2 = dbl(K1)
    a.st8(mx rsp r14 1 LAST, rax)   // placeholder overwritten below
    a.movi(rax, 0x80); a.st8(mx rsp r14 1 LAST, rax)
    gfDblBE a rsp K
    a.Label complete
    a.Label mix
    a.movdqu(0, m rsp LAST); a.movdqu(1, m rsp K); a.pxor(0, 1)
    a.movdqu(1, m rsp ST); a.pxor(0, 1); a.movdqus(m rsp ST, 0)
    a.mov(rdi, rbx); a.mov(rsi, rsp); a.mov(rdx, r12); a.mov(rcx, r15); a.call "aes_enc1"
    zeroBytes a rsp 0 96
    a.movi(rax, 16)
    epilogue a f

// ============================================================================
// XTS (IEEE 1619)
// ============================================================================

/// xts mul-by-alpha on the little-endian tweak at [p+off]. Clobbers rax, rcx, rdx.
let private xtsMul (a: Asm) (p: int) (off: int) =
    a.ld(rax, m p off); a.ld(rcx, m p (off + 8))
    a.mov(rdx, rcx); a.sar(rdx, 63); a.andi(rdx, 0x87)
    a.shld(rcx, rax, 1); a.shl(rax, 1); a.xor(rax, rdx)
    a.st(m p off, rax); a.st(m p (off + 8), rcx)

/// xts_block(ctx rdi, T rsi, in rdx, out rcx, dec r8, feat r9): out = E/D(in ^ T) ^ T
let xtsBlock (a: Asm) =
    let f = prologue a [] 16
    a.movdqu(0, m rdx 0); a.movdqu(1, m rsi 0); a.pxor(0, 1); a.movdqus(m rsp 0, 0)
    a.push rsi; a.push rcx
    a.mov(rdx, rcx); a.lea(rsi, m rsp 16); a.movi(rcx, 1)
    a.call "aes_blocks"
    a.pop rcx; a.pop rsi
    a.movdqu(0, m rcx 0); a.movdqu(1, m rsi 0); a.pxor(0, 1); a.movdqus(m rcx 0, 0)
    epilogue a f

/// xts_core(ctx1 rdi, ctx2 rsi, tweak rdx, in rcx, out r8, len r9, feat [s0], dec [s1]) -> 1, 0 if len < 16
let xtsCore (a: Asm) =
    // frame: T(16) T2(16) PP(16) CC(16) feat(8) dec(8)
    let T, T2, PP, CC, FT, DC = 0, 16, 32, 48, 64, 72
    let f = prologue a calleeSaved 80
    a.mov(rbx, rdi); a.mov(r12, rcx); a.mov(r13, r8); a.mov(r14, r9)
    a.ld(rax, stackArg 0); a.st(m rsp FT, rax)
    a.ld(rax, stackArg 1); a.st(m rsp DC, rax)
    let bad = a.L "bad"
    a.cmpi(r14, 16); a.jcc(cB, bad)
    // T = E(K2, tweak)
    a.mov(rdi, rsi); a.mov(rsi, rdx); a.lea(rdx, m rsp T); a.ld(rcx, m rsp FT); a.call "aes_enc1"
    // m full blocks to do plainly: if len%16 == 0: all; else all but the last full block
    a.mov(r15, r14); a.shr(r15, 4)
    let noSteal = a.L "ns"
    a.testi(r14, 15); a.jcc(cE, noSteal)
    a.dec r15
    a.Label noSteal
    let top = a.L "t"
    let fin = a.L "f"
    a.Label top
    a.test(r15, r15); a.jcc(cE, fin)
    a.mov(rdi, rbx); a.lea(rsi, m rsp T); a.mov(rdx, r12); a.mov(rcx, r13); a.ld(r8, m rsp DC); a.ld(r9, m rsp FT)
    a.call "xts_block"
    xtsMul a rsp T
    a.addi(r12, 16); a.addi(r13, 16); a.subi(r14, 16); a.dec r15
    a.jmp top
    a.Label fin
    let ok = a.L "ok"
    a.test(r14, r14); a.jcc(cE, ok)
    // ciphertext stealing: r14 = 16 + r (r = 1..15)
    // enc: CC = E(P_{m-1}, T_{m-1}); C_m(partial) = CC[0..r); PP = P_m || CC[r..16); C_{m-1} = E(PP, T_m)
    // dec: PP = D(C_{m-1}, T_m); P_m = PP[0..r); CC = C_m || PP[r..16); P_{m-1} = D(CC, T_{m-1})
    a.movdqu(0, m rsp T); a.movdqus(m rsp T2, 0)
    xtsMul a rsp T2                                  // T2 = T_m, T = T_{m-1}
    let decSteal = a.L "ds"
    a.cmpmi(m rsp DC, 0); a.jcc(cNE, decSteal)
    // ---- encrypt ----
    a.mov(rdi, rbx); a.lea(rsi, m rsp T); a.mov(rdx, r12); a.lea(rcx, m rsp CC); a.xor32(r8, r8); a.ld(r9, m rsp FT)
    a.call "xts_block"
    a.movdqu(0, m rsp CC); a.movdqus(m rsp PP, 0)
    a.lea(rcx, m r14 -16)                             // r
    a.lea(rdi, m rsp PP); a.lea(rsi, m r12 16); a.push rcx; a.push rcx; a.repMovsb(); a.pop rcx; a.pop rcx       // PP[0..r) = P_m
    a.lea(rdi, m r13 16); a.lea(rsi, m rsp CC); a.repMovsb()                                               // C_m = CC[0..r)
    a.mov(rdi, rbx); a.lea(rsi, m rsp T2); a.lea(rdx, m rsp PP); a.mov(rcx, r13); a.xor32(r8, r8); a.ld(r9, m rsp FT)
    a.call "xts_block"
    a.jmp ok
    a.Label decSteal
    // ---- decrypt ----
    a.mov(rdi, rbx); a.lea(rsi, m rsp T2); a.mov(rdx, r12); a.lea(rcx, m rsp PP); a.movi(r8, 1); a.ld(r9, m rsp FT)
    a.call "xts_block"
    a.movdqu(0, m rsp PP); a.movdqus(m rsp CC, 0)
    a.lea(rcx, m r14 -16)
    a.lea(rdi, m rsp CC); a.lea(rsi, m r12 16); a.push rcx; a.push rcx; a.repMovsb(); a.pop rcx; a.pop rcx       // CC[0..r) = C_m
    a.lea(rdi, m r13 16); a.lea(rsi, m rsp PP); a.repMovsb()                                               // P_m = PP[0..r)
    a.mov(rdi, rbx); a.lea(rsi, m rsp T); a.lea(rdx, m rsp CC); a.mov(rcx, r13); a.movi(r8, 1); a.ld(r9, m rsp FT)
    a.call "xts_block"
    a.Label ok
    zeroBytes a rsp 0 64
    a.movi(rax, 1)
    epilogue a f
    a.Label bad
    a.xor32(rax, rax)
    epilogue a f

/// crypto_aes_xts_encrypt/decrypt(ctx1, ctx2, tweak16, in, out, len, feat)
let xtsEntry (dec: int) (a: Asm) =
    a.push rbp
    a.mov(rbp, rsp)
    a.movi(rax, dec); a.push rax
    a.ld(rax, stackArg 0); a.push rax
    a.call "xts_core"
    a.mov(rsp, rbp)
    a.pop rbp
    a.ret()

// ============================================================================
// RFC 3394 key wrap
// ============================================================================

/// crypto_aes_keywrap(ctx rdi, out rsi, in rdx, inLen rcx, feat r8) -> inLen+8, 0 if inLen%8 or < 16
let aesKeyWrap (a: Asm) =
    // frame: B(16) feat(8); rbx=ctx r12=out r13=n r14=t r15=j
    let f = prologue a calleeSaved 32
    a.mov(rbx, rdi); a.mov(r12, rsi); a.st(m rsp 16, r8)
    let bad = a.L "bad"
    a.cmpi(rcx, 16); a.jcc(cB, bad)
    a.testi(rcx, 7); a.jcc(cNE, bad)
    a.mov(r13, rcx); a.shr(r13, 3)
    // R = P (out+8 ..), A = IV
    a.lea(rdi, m r12 8); a.mov(rsi, rdx); a.repMovsb()
    a.movsi(rax, -1); a.movi(rcx, 0xA6A6A6A6); a.shl(rcx, 32); a.movi(rdx, 0xA6A6A6A6); a.or_(rcx, rdx)
    a.st(m r12 0, rcx)
    a.xor32(r14, r14)
    a.xor32(r15, r15)
    let jl = a.L "j"
    let jx = a.L "jx"
    a.Label jl
    a.cmpi(r15, 6); a.jcc(cAE, jx)
    a.movi(rcx, 1)
    let il = a.L "i"
    let ix = a.L "ix"
    a.Label il
    a.cmp(rcx, r13); a.jcc(cA, ix)
    a.push rcx; a.push rcx
    // B = AES(A | R[i])
    a.ld(rax, m r12 0); a.st(m rsp 16, rax)
    a.ld(rax, mx r12 rcx 8 0); a.st(m rsp 24, rax)
    a.mov(rdi, rbx); a.lea(rsi, m rsp 16); a.lea(rdx, m rsp 16); a.ld(rcx, m rsp 32); a.call "aes_enc1"
    a.pop rcx; a.pop rcx
    a.inc r14
    a.ld(rax, m rsp 0); a.mov(rdx, r14); a.bswap rdx; a.xor(rax, rdx); a.st(m r12 0, rax)
    a.ld(rax, m rsp 8); a.st(mx r12 rcx 8 0, rax)
    a.inc rcx
    a.jmp il
    a.Label ix
    a.inc r15
    a.jmp jl
    a.Label jx
    zeroBytes a rsp 0 16
    a.lea(rax, m r13 1); a.shl(rax, 3)
    epilogue a f
    a.Label bad
    a.xor32(rax, rax)
    epilogue a f

/// crypto_aes_keyunwrap(ctx rdi, out rsi, in rdx, inLen rcx, feat r8) -> inLen-8 ok, 0 on bad length or integrity failure
let aesKeyUnwrap (a: Asm) =
    // frame: B(16) feat(8) A(8); rbx=ctx r12=out r13=n r14=t r15=j
    let f = prologue a calleeSaved 48
    a.mov(rbx, rdi); a.mov(r12, rsi); a.st(m rsp 16, r8)
    let bad = a.L "bad"
    a.cmpi(rcx, 24); a.jcc(cB, bad)
    a.testi(rcx, 7); a.jcc(cNE, bad)
    a.mov(r13, rcx); a.shr(r13, 3); a.dec r13
    a.ld(rax, m rdx 0); a.st(m rsp 24, rax)
    a.lea(rdi, m r12 0); a.lea(rsi, m rdx 8); a.lea(rcx, m rcx -8); a.repMovsb()
    // t = 6n
    a.imuli(r14, r13, 6)
    a.movi(r15, 6)
    let jl = a.L "j"
    let jx = a.L "jx"
    a.Label jl
    a.test(r15, r15); a.jcc(cE, jx)
    a.mov(rcx, r13)
    let il = a.L "i"
    let ix = a.L "ix"
    a.Label il
    a.test(rcx, rcx); a.jcc(cE, ix)
    a.push rcx; a.push rcx
    // B = AES-1((A ^ t) | R[i])
    a.ld(rax, m rsp 40); a.mov(rdx, r14); a.bswap rdx; a.xor(rax, rdx); a.st(m rsp 16, rax)
    a.ld(rax, mx r12 rcx 8 -8); a.st(m rsp 24, rax)
    a.mov(rdi, rbx); a.lea(rsi, m rsp 16); a.lea(rdx, m rsp 16); a.movi(rcx, 1); a.movi(r8, 1); a.ld(r9, m rsp 32)
    a.call "aes_blocks"
    a.pop rcx; a.pop rcx
    a.dec r14
    a.ld(rax, m rsp 0); a.st(m rsp 24, rax)
    a.ld(rax, m rsp 8); a.st(mx r12 rcx 8 -8, rax)
    a.dec rcx
    a.jmp il
    a.Label ix
    a.dec r15
    a.jmp jl
    a.Label jx
    // constant-time IV check: r15 = 1 if A != IV
    a.movi(rcx, 0xA6A6A6A6); a.shl(rcx, 32); a.movi(rdx, 0xA6A6A6A6); a.or_(rcx, rdx)
    a.xorm(rcx, m rsp 24)
    a.mov(r15, rcx); a.neg r15; a.or_(r15, rcx); a.shr(r15, 63)
    zeroBytes a rsp 0 32
    a.test(r15, r15)
    let fail = a.L "fail"
    a.jcc(cNE, fail)
    a.mov(rax, r13); a.shl(rax, 3)
    epilogue a f
    a.Label fail
    a.mov(rdi, r12); a.mov(rcx, r13); a.shl(rcx, 3); a.xor32(rax, rax); a.repStosb()
    epilogue a f
    a.Label bad
    a.xor32(rax, rax)
    epilogue a f

// ============================================================================
// Bluetooth LE Secure Connections (Core 5.3 Vol 3 Part H 2.2.5-2.2.9, 2.2.2):
// f4, f5, f6, g2 (AES-CMAC) and ah (AES-128). Inputs and outputs are byte
// strings most significant octet first, as in the spec text (SMP PDUs carry
// them little endian: the caller reverses). Keys live only in the routine's
// frame (zeroed on exit).
// ============================================================================
let private leFrame = AES_CTX_SIZE + 128            // ctx | message (<= 80) | T (16)
let private leMsg = AES_CTX_SIZE
let private leT = AES_CTX_SIZE + 96

/// copy n bytes from register src to [rsp + off] (clobbers rdi, rsi, rcx)
let private leCopy (a: Asm) (off: int) (src: Mem) (n: int) =
    a.lea(rdi, m rsp off); a.ld(rsi, src); a.movi(rcx, n); a.repMovsb()

/// key init from [key] (16 bytes) then CMAC over [rsp+leMsg, len) into out
let private leCmac (a: Asm) (key: Mem) (out: Mem) (len: int) (feat: Mem) =
    a.mov(rdi, rsp); a.ld(rsi, key); a.movi(rdx, 16); a.ld(rcx, feat); a.call "crypto_aes_init"
    a.mov(rdi, rsp); a.ld(rsi, out); a.lea(rdx, m rsp leMsg); a.movi(rcx, len); a.ld(r8, feat); a.call "crypto_aes_cmac"

/// Save the register args to the frame (slots at leT + 16 + 8k) so helpers can use them as memory operands.
let private leArgs (a: Asm) (n: int) =
    let regs = [| rdi; rsi; rdx; rcx; r8; r9 |]
    for k in 0 .. min n 6 - 1 do a.st(m rsp (leT + 16 + 8 * k), regs.[k])
    for k in 6 .. n - 1 do (a.ld(rax, stackArg (k - 6)); a.st(m rsp (leT + 16 + 8 * k), rax))
let private arg k = m rsp (leT + 16 + 8 * k)

/// crypto_le_f4(out16, u32, v32, x16, z, feat) = AES-CMAC_X(U || V || Z)
let leF4 (a: Asm) =
    let f = prologue a calleeSaved (leFrame + 128)
    leArgs a 6
    leCopy a leMsg (arg 1) 32; leCopy a (leMsg + 32) (arg 2) 32
    a.ld(rax, arg 4); a.st8(m rsp (leMsg + 64), rax)
    leCmac a (arg 3) (arg 0) 65 (arg 5)
    zeroBytes a rsp 0 (leFrame + 128)
    a.movi(rax, 1)
    epilogue a f

/// crypto_le_f5(out32 = MacKey || LTK, w32, n1, n2, a1 (7), a2 (7), feat)
let leF5 (a: Asm) =
    let salt = a.L "salt"
    a.Data(salt, System.Convert.FromHexString "6C888391AAF5A53860370BDB5A6083BE")
    let f = prologue a calleeSaved (leFrame + 128)
    leArgs a 7
    // T = AES-CMAC_SALT(W)
    leCopy a leMsg (arg 1) 32
    a.lea(rax, rip salt); a.st(m rsp (leT + 8), rax); a.lea(rax, m rsp leT); a.st(m rsp (leT + 16 + 8 * 7), rax)
    leCmac a (m rsp (leT + 8)) (arg 7) 32 (arg 6)
    // M = counter || "btle" || N1 || N2 || A1 || A2 || 0x0100
    a.sti8(m rsp leMsg, 0); a.sti32(m rsp (leMsg + 1), 0x656c7462)
    leCopy a (leMsg + 5) (arg 2) 16; leCopy a (leMsg + 21) (arg 3) 16
    leCopy a (leMsg + 37) (arg 4) 7; leCopy a (leMsg + 44) (arg 5) 7
    a.sti8(m rsp (leMsg + 51), 1); a.sti8(m rsp (leMsg + 52), 0)
    leCmac a (arg 7) (arg 0) 53 (arg 6)
    a.sti8(m rsp leMsg, 1)
    a.ld(rax, arg 0); a.addi(rax, 16); a.st(m rsp (leT + 8), rax)
    a.mov(rdi, rsp); a.ld(rsi, m rsp (leT + 8)); a.lea(rdx, m rsp leMsg); a.movi(rcx, 53); a.ld(r8, arg 6); a.call "crypto_aes_cmac"
    zeroBytes a rsp 0 (leFrame + 128)
    a.movi(rax, 1)
    epilogue a f

/// crypto_le_f6(out16, w16, n1, n2, r16, iocap3, a1 (7), a2 (7), feat)
///   = AES-CMAC_W(N1 || N2 || R || IOcap || A1 || A2)
let leF6 (a: Asm) =
    let f = prologue a calleeSaved (leFrame + 128)
    leArgs a 9
    leCopy a leMsg (arg 2) 16; leCopy a (leMsg + 16) (arg 3) 16; leCopy a (leMsg + 32) (arg 4) 16
    leCopy a (leMsg + 48) (arg 5) 3; leCopy a (leMsg + 51) (arg 6) 7; leCopy a (leMsg + 58) (arg 7) 7
    leCmac a (arg 1) (arg 0) 65 (arg 8)
    zeroBytes a rsp 0 (leFrame + 128)
    a.movi(rax, 1)
    epilogue a f

/// crypto_le_g2(u32, v32, x16, y16, feat) -> AES-CMAC_X(U || V || Y) mod 2^32
/// (the 6-digit comparison value is result % 1000000)
let leG2 (a: Asm) =
    let f = prologue a calleeSaved (leFrame + 128)
    leArgs a 5
    leCopy a leMsg (arg 0) 32; leCopy a (leMsg + 32) (arg 1) 32; leCopy a (leMsg + 64) (arg 3) 16
    a.lea(rax, m rsp leT); a.st(m rsp (leT + 16 + 8 * 5), rax)
    leCmac a (arg 2) (arg 5) 80 (arg 4)
    a.ld32(rbx, m rsp (leT + 12)); a.bswap32 rbx
    zeroBytes a rsp 0 (leFrame + 128)
    a.mov32(rax, rbx)
    epilogue a f

/// crypto_le_ah(out3, irk16, r3, feat): ah = e(IRK, 0^104 || r) mod 2^24
let leAh (a: Asm) =
    let f = prologue a calleeSaved (leFrame + 128)
    leArgs a 4
    a.mov(rdi, rsp); a.ld(rsi, arg 1); a.movi(rdx, 16); a.ld(rcx, arg 3); a.call "crypto_aes_init"
    zeroBytes a rsp leMsg 16
    leCopy a (leMsg + 13) (arg 2) 3
    a.mov(rdi, rsp); a.lea(rsi, m rsp leMsg); a.lea(rdx, m rsp leT); a.movi(rcx, 1); a.ld(r8, arg 3); a.call "crypto_aes_ecb_encrypt"
    a.ld(rdi, arg 0); a.lea(rsi, m rsp (leT + 13)); a.movi(rcx, 3); a.repMovsb()
    zeroBytes a rsp 0 (leFrame + 128)
    a.movi(rax, 1)
    epilogue a f
