/// ChaCha20, Poly1305 and the RFC 8439 AEAD for the crypto routines.
/// ChaCha20 uses SSE2 only (always present on x86-64); Poly1305 uses 64-bit
/// MUL with radix 2^64 limbs. Both are straight-line in the secret data.
/// SysV routines; see Crypto.fs for the GC contract.
module Fsc.Asm.CryptoChacha

open Fsc.Asm.CryptoAsm

let private sigma = u32arr [| 0x61707865u; 0x3320646eu; 0x79622d32u; 0x6b206574u |]

/// rotate each 32-bit lane of x left by n (t = scratch)
let private rotl (a: Asm) (x: int) (t: int) (n: int) =
    a.movdqa(t, x); a.pslld(x, n); a.psrld(t, 32 - n); a.por(x, t)

let private quarter (a: Asm) (x0: int) (x1: int) (x2: int) (x3: int) (t: int) =
    a.paddd(x0, x1); a.pxor(x3, x0); rotl a x3 t 16
    a.paddd(x2, x3); a.pxor(x1, x2); rotl a x1 t 12
    a.paddd(x0, x1); a.pxor(x3, x0); rotl a x3 t 8
    a.paddd(x2, x3); a.pxor(x1, x2); rotl a x1 t 7

/// chacha_block(state rdi (64 bytes, counter at word 12), out rsi): out = ChaCha20 block; counter += 1
let chachaBlock (a: Asm) =
    for i in 0 .. 3 do a.movdqu(i, m rdi (16 * i))
    for i in 0 .. 3 do a.movdqa(4 + i, i)
    a.movi(rax, 10)
    let top = a.L "dr"
    a.Label top
    quarter a 0 1 2 3 8
    a.pshufd(1, 1, 0x39); a.pshufd(2, 2, 0x4E); a.pshufd(3, 3, 0x93)
    quarter a 0 1 2 3 8
    a.pshufd(1, 1, 0x93); a.pshufd(2, 2, 0x4E); a.pshufd(3, 3, 0x39)
    a.dec rax; a.jcc(cNE, top)
    for i in 0 .. 3 do
        a.paddd(i, 4 + i)
        a.movdqus(m rsi (16 * i), i)
    a.addmi32(m rdi 48, 1)
    a.ret()

/// chacha_setup(state rdi, key rsi, nonce rdx, counter rcx)
let chachaSetup (a: Asm) =
    let sL = a.L "sigma"
    a.Data(sL, sigma)
    a.movdqu(0, rip sL); a.movdqus(m rdi 0, 0)
    a.movdqu(0, m rsi 0); a.movdqus(m rdi 16, 0)
    a.movdqu(0, m rsi 16); a.movdqus(m rdi 32, 0)
    a.st32(m rdi 48, rcx)
    a.ld32(rax, m rdx 0); a.st32(m rdi 52, rax)
    a.ld(rax, m rdx 4); a.st(m rdi 56, rax)
    a.ret()

/// chacha_xor(state rdi, in rsi, out rdx, len rcx): XOR the keystream (whole blocks consumed)
let chachaXor (a: Asm) =
    let f = prologue a calleeSaved 64
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx); a.mov(r14, rcx)
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.test(r14, r14); a.jcc(cE, done_)
    a.mov(rdi, rbx); a.mov(rsi, rsp); a.call "chacha_block"
    a.movi(rcx, 64); a.cmp(rcx, r14); a.cmov(cA, rcx, r14)
    a.sub(r14, rcx)
    a.xor32(rdx, rdx)
    let xl = a.L "xl"
    let xb = a.L "xb"
    let xe = a.L "xe"
    a.Label xl
    a.lea(rax, m rdx 8); a.cmp(rax, rcx); a.jcc(cA, xb)
    a.ld(rax, mx r12 rdx 1 0); a.xorm(rax, mx rsp rdx 1 0); a.st(mx r13 rdx 1 0, rax)
    a.addi(rdx, 8); a.jmp xl
    a.Label xb
    a.cmp(rdx, rcx); a.jcc(cAE, xe)
    a.ld8(rax, mx r12 rdx 1 0); a.ld8(r8, mx rsp rdx 1 0); a.xor32(rax, r8); a.st8(mx r13 rdx 1 0, rax)
    a.inc rdx; a.jmp xb
    a.Label xe
    a.add(r12, rcx); a.add(r13, rcx)
    a.jmp top
    a.Label done_
    zeroBytes a rsp 0 64
    epilogue a f

/// crypto_chacha20(key rdi, nonce rsi, counter rdx, in rcx, out r8, len r9) (RFC 8439 2.4)
let chacha20 (a: Asm) =
    let f = prologue a calleeSaved 64
    a.mov(r12, rcx); a.mov(r13, r8); a.mov(r14, r9)
    a.mov(rcx, rdx); a.mov(rdx, rsi); a.mov(rsi, rdi); a.mov(rdi, rsp)
    a.call "chacha_setup"
    a.mov(rdi, rsp); a.mov(rsi, r12); a.mov(rdx, r13); a.mov(rcx, r14)
    a.call "chacha_xor"
    zeroBytes a rsp 0 64
    epilogue a f

// ---------------------------------------------------------------------------
// Poly1305. State (64 bytes): h0 h1 h2 r0 r1 s1 | s (16)
// ---------------------------------------------------------------------------
let PS_H0, PS_H1, PS_H2, PS_R0, PS_R1, PS_S1, PS_S = 0, 8, 16, 24, 32, 40, 48

/// poly_init(st rdi, key rsi)
let polyInit (a: Asm) =
    a.xor32(rax, rax)
    a.st(m rdi PS_H0, rax); a.st(m rdi PS_H1, rax); a.st(m rdi PS_H2, rax)
    // r0 &= 0x0ffffffc0fffffff, r1 &= 0x0ffffffc0ffffffc
    a.ld(rax, m rsi 0)
    a.movi(rcx, 0x0ffffffc); a.shl(rcx, 32); a.movi(rdx, 0x0fffffff); a.or_(rcx, rdx); a.and_(rax, rcx)
    a.st(m rdi PS_R0, rax)
    a.ld(rax, m rsi 8)
    a.movi(rcx, 0x0ffffffc); a.shl(rcx, 32); a.movi(rdx, 0x0ffffffc); a.or_(rcx, rdx); a.and_(rax, rcx)
    a.st(m rdi PS_R1, rax)
    a.mov(rcx, rax); a.shr(rcx, 2); a.add(rcx, rax); a.st(m rdi PS_S1, rcx)
    a.ld(rax, m rsi 16); a.st(m rdi PS_S, rax)
    a.ld(rax, m rsi 24); a.st(m rdi (PS_S + 8), rax)
    a.ret()

/// poly_blocks(st rdi, data rsi, nblocks rdx, padbit rcx)
let polyBlocks (a: Asm) =
    // h0 r8, h1 r9, h2 r10; r0 r11, r1 r12, s1 r13; padbit r14; counter r15
    let f = prologue a calleeSaved 0
    a.ld(r8, m rdi PS_H0); a.ld(r9, m rdi PS_H1); a.ld(r10, m rdi PS_H2)
    a.ld(r11, m rdi PS_R0); a.ld(r12, m rdi PS_R1); a.ld(r13, m rdi PS_S1)
    a.mov(r14, rcx); a.mov(r15, rdx)
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.test(r15, r15); a.jcc(cE, done_)
    // h += m (+ padbit << 128)
    a.addm(r8, m rsi 0); a.adcm(r9, m rsi 8); a.adc(r10, r14)
    // d0 = h0*r0 + h1*s1 -> (rbx:rcx), d1 = h0*r1 + h1*r0 + h2*s1 -> (rdi? no) use stack-free regs
    // d0
    a.mov(rax, r8); a.mul r11; a.mov(rcx, rax); a.mov(rbx, rdx)            // h0*r0
    a.mov(rax, r9); a.mul r13; a.add(rcx, rax); a.adc(rbx, rdx)            // + h1*s1
    // d1 into (rdx-free): save rcx/rbx; use rsi? rsi is data -> push it
    a.push rsi; a.push rdi
    a.mov(rax, r8); a.mul r12; a.mov(rsi, rax); a.mov(rdi, rdx)            // h0*r1
    a.mov(rax, r9); a.mul r11; a.add(rsi, rax); a.adc(rdi, rdx)            // + h1*r0
    a.mov(rax, r10); a.imul(rax, r13); a.add(rsi, rax); a.adci(rdi, 0)     // + h2*s1 (h2 small: 64-bit product)
    // d2 = h2*r0
    a.mov(rax, r10); a.imul(rax, r11)
    // combine: h0 = lo(d0); h1 = hi(d0) + lo(d1); h2 = hi(d1) + d2 + carry
    a.mov(r8, rcx)
    a.mov(r9, rbx); a.add(r9, rsi)
    a.adc(rdi, rax)
    a.mov(r10, rdi)
    a.pop rdi; a.pop rsi
    // partial reduction: c = h2 >> 2; h2 &= 3; h += 5c
    a.mov(rax, r10); a.shr(rax, 2); a.andi(r10, 3)
    a.lea(rax, mx rax rax 4 0)
    a.add(r8, rax); a.adci(r9, 0); a.adci(r10, 0)
    a.addi(rsi, 16); a.dec r15
    a.jmp top
    a.Label done_
    a.st(m rdi PS_H0, r8); a.st(m rdi PS_H1, r9); a.st(m rdi PS_H2, r10)
    epilogue a f

/// poly_finish(st rdi, tag rsi): full reduction (constant time) and + s
let polyFinish (a: Asm) =
    a.ld(r8, m rdi PS_H0); a.ld(r9, m rdi PS_H1); a.ld(r10, m rdi PS_H2)
    // g = h + 5
    a.mov(rax, r8); a.addi(rax, 5); a.mov(rcx, r9); a.adci(rcx, 0); a.mov(rdx, r10); a.adci(rdx, 0)
    // mask = -(g2 >> 2)
    a.shr(rdx, 2); a.neg rdx
    // h = mask ? g : h
    a.xor(rax, r8); a.and_(rax, rdx); a.xor(r8, rax)
    a.xor(rcx, r9); a.and_(rcx, rdx); a.xor(r9, rcx)
    // + s (mod 2^128)
    a.addm(r8, m rdi PS_S); a.adcm(r9, m rdi (PS_S + 8))
    a.st(m rsi 0, r8); a.st(m rsi 8, r9)
    a.ret()

/// poly_update_pad(st rdi, data rsi, len rdx): full blocks + final partial block zero-padded
/// to 16 bytes as a full block (AEAD padding)
let polyUpdatePad (a: Asm) =
    let f = prologue a calleeSaved 16
    a.mov(rbx, rdi); a.mov(r12, rsi); a.mov(r13, rdx)
    a.mov(rdx, r13); a.shr(rdx, 4); a.movi(rcx, 1); a.call "poly_blocks"
    a.mov(rax, r13); a.andi(rax, -16); a.add(r12, rax)
    a.andi(r13, 15)
    let done_ = a.L "d"
    a.jcc(cE, done_)
    zeroBytes a rsp 0 16
    a.mov(rdi, rsp); a.mov(rsi, r12); a.mov(rcx, r13); a.repMovsb()
    a.mov(rdi, rbx); a.mov(rsi, rsp); a.movi(rdx, 1); a.movi(rcx, 1); a.call "poly_blocks"
    a.Label done_
    epilogue a f

/// crypto_poly1305(tag rdi, key rsi, msg rdx, len rcx) (RFC 8439 2.5)
let poly1305 (a: Asm) =
    // frame: st(64) last(16)
    let f = prologue a calleeSaved 80
    a.mov(rbx, rdi); a.mov(r12, rdx); a.mov(r13, rcx)
    a.mov(rdi, rsp); a.call "poly_init"
    a.mov(rdi, rsp); a.mov(rsi, r12); a.mov(rdx, r13); a.shr(rdx, 4); a.movi(rcx, 1); a.call "poly_blocks"
    a.mov(rax, r13); a.andi(rax, -16); a.add(r12, rax)
    a.andi(r13, 15)
    let fin = a.L "f"
    a.jcc(cE, fin)
    zeroBytes a rsp 64 16
    a.lea(rdi, m rsp 64); a.mov(rsi, r12); a.mov(rcx, r13); a.repMovsb()
    a.movi(rax, 1); a.st8(mx rsp r13 1 64, rax)
    a.mov(rdi, rsp); a.lea(rsi, m rsp 64); a.movi(rdx, 1); a.xor32(rcx, rcx); a.call "poly_blocks"
    a.Label fin
    a.mov(rdi, rsp); a.mov(rsi, rbx); a.call "poly_finish"
    zeroBytes a rsp 0 80
    epilogue a f

/// aead_core(key rdi, nonce rsi, aad rdx, aadLen rcx, in r8, out r9, len [s0], tag [s1], dec [s2]) -> 1 / 0
let aeadCore (a: Asm) =
    // frame: chacha state(64) block(64) poly st(64) lens(16) tag(16)
    let CS, BK, PS, LN, TG = 0, 64, 128, 192, 208
    let f = prologue a calleeSaved 224
    a.mov(rbx, rdx); a.mov(r12, rcx); a.mov(r13, r8); a.mov(r14, r9)
    // chacha state with counter 0; poly key = first 32 bytes of block 0
    a.mov(rdx, rsi); a.mov(rsi, rdi); a.lea(rdi, m rsp CS); a.xor32(rcx, rcx); a.call "chacha_setup"
    a.lea(rdi, m rsp CS); a.lea(rsi, m rsp BK); a.call "chacha_block"     // counter now 1
    a.lea(rdi, m rsp PS); a.lea(rsi, m rsp BK); a.call "poly_init"
    a.lea(rdi, m rsp PS); a.mov(rsi, rbx); a.mov(rdx, r12); a.call "poly_update_pad"
    let encMode = a.L "enc"
    let macd = a.L "md"
    a.cmpmi(stackArg 2, 0); a.jcc(cE, encMode)
    a.lea(rdi, m rsp PS); a.mov(rsi, r13); a.ld(rdx, stackArg 0); a.call "poly_update_pad"
    a.lea(rdi, m rsp CS); a.mov(rsi, r13); a.mov(rdx, r14); a.ld(rcx, stackArg 0); a.call "chacha_xor"
    a.jmp macd
    a.Label encMode
    a.lea(rdi, m rsp CS); a.mov(rsi, r13); a.mov(rdx, r14); a.ld(rcx, stackArg 0); a.call "chacha_xor"
    a.lea(rdi, m rsp PS); a.mov(rsi, r14); a.ld(rdx, stackArg 0); a.call "poly_update_pad"
    a.Label macd
    a.st(m rsp LN, r12); a.ld(rax, stackArg 0); a.st(m rsp (LN + 8), rax)
    a.lea(rdi, m rsp PS); a.lea(rsi, m rsp LN); a.movi(rdx, 1); a.movi(rcx, 1); a.call "poly_blocks"
    a.lea(rdi, m rsp PS); a.lea(rsi, m rsp TG); a.call "poly_finish"
    let decCheck = a.L "dc"
    let ok = a.L "ok"
    let bad = a.L "bad"
    a.cmpmi(stackArg 2, 0); a.jcc(cNE, decCheck)
    a.ld(rdi, stackArg 1); a.lea(rsi, m rsp TG); a.movi(rcx, 16); a.repMovsb()
    a.jmp ok
    a.Label decCheck
    a.ld(rdi, stackArg 1); a.lea(rsi, m rsp TG); a.movi(rdx, 16); a.call "crypto_ct_eq"
    a.test(rax, rax); a.jcc(cNE, ok)
    a.mov(rdi, r14); a.ld(rcx, stackArg 0); a.xor32(rax, rax); a.repStosb()
    a.jmp bad
    a.Label ok
    zeroBytes a rsp 0 224
    a.movi(rax, 1)
    epilogue a f
    a.Label bad
    zeroBytes a rsp 0 224
    a.xor32(rax, rax)
    epilogue a f

/// crypto_chacha20_poly1305_encrypt/decrypt(key, nonce, aad, aadLen, in, out, len, tag)
let aeadEntry (dec: int) (a: Asm) =
    a.push rbp
    a.mov(rbp, rsp)
    a.push rax                     // pad: 3 stack args + this = 16-aligned
    a.movi(rax, dec); a.push rax
    a.ld(rax, stackArg 1); a.push rax
    a.ld(rax, stackArg 0); a.push rax
    a.call "aead_core"
    a.mov(rsp, rbp)
    a.pop rbp
    a.ret()
