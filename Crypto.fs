/// Crypto primitives using Structured Assembly
module Fsc.Asm.Crypto

open Fsc.Asm.Encoding
open Fsc.Asm.BackendInterface
open Fsc.Asm.X64Codec
open Fsc.Asm.StructuredAsm

// ============================================================================
// Helpers
// ============================================================================

/// Emit raw instruction bytes as SA statement
let private I (bytes: byte[]) = Instr bytes

/// Sequence of instructions
let private seq2 a b = Seq(a, b)
let private seq3 a b c = Seq(a, Seq(b, c))

/// Store 64-bit value to [baseReg + offset]
let private store64 (baseReg: Reg) (offset: int) (srcReg: Reg) : S =
    if offset = 0 then I(movMemReg baseReg srcReg)
    elif offset >= -128 && offset <= 127 then I(movMemDisp8Reg baseReg (int8 offset) srcReg)
    else I(movMemDisp32Reg baseReg (int32 offset) srcReg)

/// Load 64-bit value from [baseReg + offset] to dstReg
let private load64 (dstReg: Reg) (baseReg: Reg) (offset: int) : S =
    if offset = 0 then I(movRegMem dstReg baseReg)
    elif offset >= -128 && offset <= 127 then I(movRegMemDisp8 dstReg baseReg (int8 offset))
    else I(movRegMemDisp32 dstReg baseReg (int32 offset))

/// Copy count qwords from [src+srcOff] to [dst+dstOff], clobbers RAX
let private copyQwords (dst: Reg) (dstOff: int) (src: Reg) (srcOff: int) (count: int) : S =
    Unroll count (fun i ->
        seqList [ load64 Reg.RAX src (srcOff + i * 8); store64 dst (dstOff + i * 8) Reg.RAX ])

/// Zero 64 bytes at [baseReg + offset] using XMM
let private zeroBlock64 (baseReg: Reg) (offset: int) : S =
    seqList [
        I(pxor Xmm.Xmm0 Xmm.Xmm0)
        I(movdqu_store baseReg offset Xmm.Xmm0)
        I(movdqu_store baseReg (offset + 16) Xmm.Xmm0)
        I(movdqu_store baseReg (offset + 32) Xmm.Xmm0)
        I(movdqu_store baseReg (offset + 48) Xmm.Xmm0)
    ]

// ============================================================================
// SHA-256 Round Constants
// ============================================================================

let private sha256K : uint32[] = [|
    0x428a2f98u; 0x71374491u; 0xb5c0fbcfu; 0xe9b5dba5u
    0x3956c25bu; 0x59f111f1u; 0x923f82a4u; 0xab1c5ed5u
    0xd807aa98u; 0x12835b01u; 0x243185beu; 0x550c7dc3u
    0x72be5d74u; 0x80deb1feu; 0x9bdc06a7u; 0xc19bf174u
    0xe49b69c1u; 0xefbe4786u; 0x0fc19dc6u; 0x240ca1ccu
    0x2de92c6fu; 0x4a7484aau; 0x5cb0a9dcu; 0x76f988dau
    0x983e5152u; 0xa831c66du; 0xb00327c8u; 0xbf597fc7u
    0xc6e00bf3u; 0xd5a79147u; 0x06ca6351u; 0x14292967u
    0x27b70a85u; 0x2e1b2138u; 0x4d2c6dfcu; 0x53380d13u
    0x650a7354u; 0x766a0abbu; 0x81c2c92eu; 0x92722c85u
    0xa2bfe8a1u; 0xa81a664bu; 0xc24b8b70u; 0xc76c51a3u
    0xd192e819u; 0xd6990624u; 0xf40e3585u; 0x106aa070u
    0x19a4c116u; 0x1e376c08u; 0x2748774cu; 0x34b0bcb5u
    0x391c0cb3u; 0x4ed8aa4au; 0x5b9cca4fu; 0x682e6ff3u
    0x748f82eeu; 0x78a5636fu; 0x84c87814u; 0x8cc70208u
    0x90befffau; 0xa4506cebu; 0xbef9a3f7u; 0xc67178f2u
|]

// ============================================================================
// 7a. SHA-256 using SHA-NI (hardware acceleration)
// ============================================================================

/// SHA-256 block processing using SHA-NI instructions
/// statePtr (RDI): pointer to 8x uint32 state (H0..H7, 32 bytes, no scratch needed)
/// dataPtr (RSI): pointer to 64 bytes of message data
/// Uses: XMM0-XMM11, RAX
let sha256Block (statePtr: Reg) (dataPtr: Reg) : S =
    let x0 = Xmm.Xmm0        // implicit SHA256RNDS2 operand + temp
    let abef = Xmm.Xmm1      // STATE0: bits [127:96]=A [95:64]=B [63:32]=E [31:0]=F
    let cdgh = Xmm.Xmm2      // STATE1: bits [127:96]=C [95:64]=D [63:32]=G [31:0]=H
    let msg0 = Xmm.Xmm3
    let msg1 = Xmm.Xmm4
    let msg2 = Xmm.Xmm5
    let msg3 = Xmm.Xmm6
    let shuf = Xmm.Xmm7      // byte-swap mask
    let abefS = Xmm.Xmm8     // saved initial state
    let cdghS = Xmm.Xmm9     // saved initial state
    let pa1 = Xmm.Xmm10      // palignr emulation temp
    let pa2 = Xmm.Xmm11      // palignr emulation temp
    let kReg = Reg.RAX
    let msgs = [| msg0; msg1; msg2; msg3 |]

    let dataLabel = "__sha256ni_data"
    let bodyLabel = "__sha256ni_body"
    let doneLabel = "__sha256ni_done"

    // Big-endian byte-swap mask
    let shufBytes = [|
        3uy; 2uy; 1uy; 0uy; 7uy; 6uy; 5uy; 4uy
        11uy; 10uy; 9uy; 8uy; 15uy; 14uy; 13uy; 12uy
    |]

    // Emulate PALIGNR(a, b, 4) → result in pa1
    // PALIGNR computes (a:b) >> 32, giving [b1, b2, b3, a0]
    let emulPalignr4 a b =
        seqList [
            I(movdqa_rr pa1 b)
            I(psrldq_imm pa1 4uy)         // [b1, b2, b3, 0]
            I(movdqa_rr pa2 a)
            I(pslldq_imm pa2 12uy)        // [0, 0, 0, a0]
            I(por pa1 pa2)                 // [b1, b2, b3, a0]
        ]

    // One round group (4 SHA-256 rounds) with message schedule updates
    // Following Intel canonical SHA-NI sequence:
    //   sha256msg1 at groups 1..12
    //   complete step (palignr+paddd+sha256msg2) at groups 3..14
    let roundGroup gi =
        let m = msgs.[gi % 4]

        let rounds = seqList [
            I(movdqu_load x0 kReg (gi * 16))
            I(paddd x0 m)
            I(sha256rnds2 cdgh abef)
            I(pshufd x0 x0 0x0Euy)
            I(sha256rnds2 abef cdgh)
        ]

        let completeStep =
            if gi >= 3 && gi <= 14 then
                let target = msgs.[(gi + 1) % 4]
                let aReg = msgs.[gi % 4]
                let bReg = msgs.[(gi - 1) % 4]
                seqList [
                    emulPalignr4 aReg bReg
                    I(paddd target pa1)
                    I(sha256msg2 target aReg)
                ]
            else Nil

        let msg1Step =
            if gi >= 1 && gi <= 12 then
                I(sha256msg1 msgs.[(gi - 1) % 4] msgs.[gi % 4])
            else Nil

        seqList [ rounds; completeStep; msg1Step ]

    // Data block: shuffle mask (16 bytes) + K constants (64 × 4 = 256 bytes)
    let dataBlock = seqList [
        Instr shufBytes
        Unroll 64 (fun i -> Instr (System.BitConverter.GetBytes(sha256K.[i])))
    ]

    LabelBlock [
        (bodyLabel, seqList [
            LeaLabel(kReg, dataLabel)

            // Load shuffle mask (first 16 bytes of data block)
            I(movdqu_load shuf kReg 0)
            // Advance kReg past shuffle mask to K constants
            I(X64.addImm32 kReg 16l)

            // Load state and transform to SHA-NI register layout
            // Memory: [A,B,C,D] at +0, [E,F,G,H] at +16
            // After MOVDQU: XMM has [A(31:0), B(63:32), C(95:64), D(127:96)]
            // SHA-NI ABEF needs: [F(31:0), E(63:32), B(95:64), A(127:96)]
            // SHA-NI CDGH needs: [H(31:0), G(63:32), D(95:64), C(127:96)]
            I(movdqu_load x0 statePtr 0)         // x0 = [A, B, C, D]
            I(pshufd x0 x0 0x1Buy)                // x0 = [D, C, B, A]
            I(movdqu_load cdgh statePtr 16)       // cdgh = [E, F, G, H]
            I(pshufd cdgh cdgh 0x1Buy)             // cdgh = [H, G, F, E]
            I(movdqa_rr abef cdgh)                // abef = [H, G, F, E]
            I(punpckhqdq abef x0)                 // abef = [F, E, B, A] = ABEF
            I(punpcklqdq cdgh x0)                 // cdgh = [H, G, D, C] = CDGH

            // Save state for final addition
            I(movdqa_rr abefS abef)
            I(movdqa_rr cdghS cdgh)

            // Load and byte-swap message blocks
            I(movdqu_load msg0 dataPtr 0)
            I(pshufb msg0 shuf)
            I(movdqu_load msg1 dataPtr 16)
            I(pshufb msg1 shuf)
            I(movdqu_load msg2 dataPtr 32)
            I(pshufb msg2 shuf)
            I(movdqu_load msg3 dataPtr 48)
            I(pshufb msg3 shuf)

            // 16 round groups = 64 rounds
            Unroll 16 roundGroup

            // Add saved state
            I(paddd abef abefS)
            I(paddd cdgh cdghS)

            // Convert back to memory layout and store
            // abef = [F, E, B, A], cdgh = [H, G, D, C]
            // PUNPCKHQDQ(abef_copy, cdgh) → [B, A, D, C]
            // PSHUFD 0xB1 → [A, B, C, D]
            I(movdqa_rr x0 abef)
            I(punpckhqdq x0 cdgh)                 // x0 = [B, A, D, C]
            I(pshufd x0 x0 0xB1uy)                // x0 = [A, B, C, D]
            I(movdqu_store statePtr 0 x0)

            // PUNPCKLQDQ(abef, cdgh) → [F, E, H, G]
            // PSHUFD 0xB1 → [E, F, G, H]
            I(punpcklqdq abef cdgh)               // abef = [F, E, H, G]
            I(pshufd abef abef 0xB1uy)             // abef = [E, F, G, H]
            I(movdqu_store statePtr 16 abef)

            Goto doneLabel
        ])
        (dataLabel, dataBlock)
        (doneLabel, Nil)
    ]

// ============================================================================
// 7b. SHA-256 Software Fallback (pure GP registers)
// ============================================================================

/// SHA-256 block processing using pure GP registers
/// statePtr (RDI): pointer to 8x uint32 state (caller provides 320+ bytes scratch at +32)
/// dataPtr (RSI): pointer to 64 bytes of message data
/// Layout: state[0..31] = H0..H7, scratch[32..63] = saved state, W[64..319] = schedule
/// Uses: RAX, RCX, RDX, R8-R11, R13, R15, RBX, RBP (callee-saved pushed/popped)
let sha256BlockSoft (statePtr: Reg) (dataPtr: Reg) : S =
    let a = Reg.RAX
    let b = Reg.RCX
    let c = Reg.RDX
    let d = Reg.R8
    let e = Reg.R9
    let f = Reg.R10
    let g = Reg.R11
    let h = Reg.R13
    let t1 = Reg.R15
    let t2 = Reg.RBX
    let kReg = Reg.RBP
    let kLabel = "__sha256soft_k"

    let rotr32 dst imm = I(rorImm32 dst imm)

    // Load/store helpers that auto-select disp8 vs disp32
    let ld32 dst baseR off =
        if off >= -128 && off <= 127 then I(movReg32MemDisp8 dst baseR (int8 off))
        else I(movReg32MemDisp32 dst baseR (int32 off))
    let st32 baseR off src =
        if off >= -128 && off <= 127 then I(movMemDisp8Reg32 baseR (int8 off) src)
        else I(movMemDisp32Reg32 baseR (int32 off) src)

    // W schedule offset from statePtr
    let wOff j = 64 + j * 4
    // K table offset from kReg
    let kOff i = i * 4

    seqList [
        I(X64.push Reg.RBX)
        I(X64.push Reg.RBP)
        I(X64.push Reg.R13)
        I(X64.push Reg.R15)

        LeaLabel(kReg, kLabel)

        // Load initial hash state (32-bit values, zero-extended)
        ld32 a statePtr 0;  ld32 b statePtr 4;  ld32 c statePtr 8;  ld32 d statePtr 12
        ld32 e statePtr 16; ld32 f statePtr 20; ld32 g statePtr 24; ld32 h statePtr 28

        // Save initial state for final addition (32-bit stores, non-overlapping)
        st32 statePtr 32 a;  st32 statePtr 36 b;  st32 statePtr 40 c;  st32 statePtr 44 d
        st32 statePtr 48 e;  st32 statePtr 52 f;  st32 statePtr 56 g;  st32 statePtr 60 h

        Unroll 64 (fun i ->
            // Compute W[i] into t1
            let computeW =
                if i < 16 then
                    seqList [
                        ld32 t1 dataPtr (i * 4)
                        I(bswap32 t1)
                    ]
                else
                    // sigma1(x) = ROTR(x,17) ^ ROTR(x,19) ^ (x >> 10)
                    // sigma0(x) = ROTR(x,7) ^ ROTR(x,18) ^ (x >> 3)
                    // W[i] = sigma1(W[i-2]) + W[i-7] + sigma0(W[i-15]) + W[i-16]
                    seqList [
                        // t1 = sigma1(W[i-2]): need 3 copies → t1, t2, kReg
                        ld32 t1 statePtr (wOff (i-2))
                        I(X64.movRegReg t2 t1)
                        I(X64.movRegReg kReg t1)
                        rotr32 t1 17uy
                        rotr32 t2 19uy
                        I(xorRegReg32 t1 t2)
                        I(shrRegImm8 kReg 10uy)
                        I(xorRegReg32 t1 kReg)

                        // + W[i-7]
                        ld32 t2 statePtr (wOff (i-7))
                        I(addRegReg32 t1 t2)

                        // + sigma0(W[i-15]): need 3 copies → t2, kReg, reload
                        ld32 t2 statePtr (wOff (i-15))
                        I(X64.movRegReg kReg t2)
                        rotr32 t2 7uy
                        rotr32 kReg 18uy
                        I(xorRegReg32 t2 kReg)
                        ld32 kReg statePtr (wOff (i-15))
                        I(shrRegImm8 kReg 3uy)
                        I(xorRegReg32 t2 kReg)
                        I(addRegReg32 t1 t2)

                        // + W[i-16]
                        ld32 t2 statePtr (wOff (i-16))
                        I(addRegReg32 t1 t2)

                        // Reload K table pointer (clobbered above)
                        LeaLabel(kReg, kLabel)
                    ]

            seqList [
                computeW
                st32 statePtr (wOff i) t1

                // T1 = h + Sigma1(e) + Ch(e,f,g) + K[i] + W[i]
                // t1 already has W[i]
                I(addRegReg32 t1 h)

                // + K[i]
                ld32 t2 kReg (kOff i)
                I(addRegReg32 t1 t2)

                // + Sigma1(e) = ROTR(e,6) ^ ROTR(e,11) ^ ROTR(e,25)
                I(X64.movRegReg t2 e)
                I(X64.movRegReg kReg e)
                rotr32 t2 6uy
                rotr32 kReg 11uy
                I(xorRegReg32 t2 kReg)
                I(X64.movRegReg kReg e)
                rotr32 kReg 25uy
                I(xorRegReg32 t2 kReg)
                I(addRegReg32 t1 t2)

                // + Ch(e,f,g) = (e & f) ^ (~e & g)
                I(X64.movRegReg t2 e)
                I(andRegReg32 t2 f)
                I(X64.movRegReg kReg e)
                I(notReg32 kReg)
                I(andRegReg32 kReg g)
                I(xorRegReg32 t2 kReg)
                I(addRegReg32 t1 t2)

                // T2 = Sigma0(a) + Maj(a,b,c)
                // Sigma0(a) = ROTR(a,2) ^ ROTR(a,13) ^ ROTR(a,22)
                I(X64.movRegReg t2 a)
                I(X64.movRegReg kReg a)
                rotr32 t2 2uy
                rotr32 kReg 13uy
                I(xorRegReg32 t2 kReg)
                I(X64.movRegReg kReg a)
                rotr32 kReg 22uy
                I(xorRegReg32 t2 kReg)

                // + Maj(a,b,c) = (a & b) ^ (a & c) ^ (b & c)
                I(X64.movRegReg kReg a)
                I(andRegReg32 kReg b)
                I(xorRegReg32 t2 kReg)
                I(X64.movRegReg kReg a)
                I(andRegReg32 kReg c)
                I(xorRegReg32 t2 kReg)
                I(X64.movRegReg kReg b)
                I(andRegReg32 kReg c)
                I(xorRegReg32 t2 kReg)

                // Shift: h=g, g=f, f=e, e=d+T1, d=c, c=b, b=a, a=T1+T2
                I(X64.movRegReg h g)
                I(X64.movRegReg g f)
                I(X64.movRegReg f e)
                I(X64.movRegReg e d)
                I(addRegReg32 e t1)
                I(X64.movRegReg d c)
                I(X64.movRegReg c b)
                I(X64.movRegReg b a)
                I(X64.movRegReg a t1)
                I(addRegReg32 a t2)

                // Reload K table pointer for next round
                LeaLabel(kReg, kLabel)
            ]
        )

        // Add saved initial state
        ld32 t1 statePtr 32; I(addRegReg32 a t1); st32 statePtr 0 a
        ld32 t1 statePtr 36; I(addRegReg32 b t1); st32 statePtr 4 b
        ld32 t1 statePtr 40; I(addRegReg32 c t1); st32 statePtr 8 c
        ld32 t1 statePtr 44; I(addRegReg32 d t1); st32 statePtr 12 d
        ld32 t1 statePtr 48; I(addRegReg32 e t1); st32 statePtr 16 e
        ld32 t1 statePtr 52; I(addRegReg32 f t1); st32 statePtr 20 f
        ld32 t1 statePtr 56; I(addRegReg32 g t1); st32 statePtr 24 g
        ld32 t1 statePtr 60; I(addRegReg32 h t1); st32 statePtr 28 h

        I(X64.pop Reg.R15)
        I(X64.pop Reg.R13)
        I(X64.pop Reg.RBP)
        I(X64.pop Reg.RBX)

        // K constants data block
        LabelBlock [(kLabel, seqList [
            Unroll 64 (fun i ->
                Instr (System.BitConverter.GetBytes(sha256K.[i]))
            )
        ])]
    ]

// ============================================================================
// 7c. AES Key Expansion
// ============================================================================

/// AES-128 key expansion: 10 rounds, produces 11 round keys (176 bytes)
/// keyPtr (RDI): pointer to 16-byte key
/// schedPtr (RSI): pointer to 176-byte output buffer
let aes128KeyExpand (keyPtr: Reg) (schedPtr: Reg) : S =
    let key = Xmm.Xmm1
    let tmp = Xmm.Xmm2
    let tmp2 = Xmm.Xmm3

    // Standard AES-128 key schedule using XOR cascade
    // key' = key ^ (key<<32) ^ (key<<64) ^ (key<<96) ^ aeskeygenassist_result
    // Must reload original key for each shifted copy (can't shift cumulatively)
    let keyExpand i rcon =
        seqList [
            I(aeskeygenassist tmp key rcon)
            I(pshufd tmp tmp 0xFFuy)           // broadcast word 3 of SubWord(RotWord(key[3]))

            // Save original key to scratch for reload
            I(movdqa_store schedPtr 0 key)

            // key ^= (original << 4 bytes)
            I(movdqu_load tmp2 schedPtr 0)
            I(pslldq_imm tmp2 4uy)
            I(pxor key tmp2)

            // key ^= (original << 8 bytes)
            I(movdqu_load tmp2 schedPtr 0)
            I(pslldq_imm tmp2 8uy)
            I(pxor key tmp2)

            // key ^= (original << 12 bytes)
            I(movdqu_load tmp2 schedPtr 0)
            I(pslldq_imm tmp2 12uy)
            I(pxor key tmp2)

            // key ^= rcon result
            I(pxor key tmp)
            I(movdqu_store schedPtr ((i + 1) * 16) key)
        ]

    seqList [
        // Load original key and store as round key 0
        I(movdqu_load key keyPtr 0)
        I(movdqu_store schedPtr 0 key)

        // 10 rounds of key expansion
        keyExpand 0 0x01uy
        keyExpand 1 0x02uy
        keyExpand 2 0x04uy
        keyExpand 3 0x08uy
        keyExpand 4 0x10uy
        keyExpand 5 0x20uy
        keyExpand 6 0x40uy
        keyExpand 7 0x80uy
        keyExpand 8 0x1Buy
        keyExpand 9 0x36uy
    ]

/// AES-256 key expansion: 14 rounds, produces 15 round keys (240 bytes)
/// keyPtr (RDI): pointer to 32-byte key
/// schedPtr (RSI): pointer to 240-byte output buffer
let aes256KeyExpand (keyPtr: Reg) (schedPtr: Reg) : S =
    let key1 = Xmm.Xmm1
    let key2 = Xmm.Xmm2
    let tmp = Xmm.Xmm3
    let tmp2 = Xmm.Xmm4

    let expandOdd i rcon =
        seqList [
            I(aeskeygenassist tmp key2 rcon)
            I(pshufd tmp tmp 0xFFuy)
            // XOR cascade on key1 (reload original for each shift)
            I(movdqa_store schedPtr 0 key1)
            I(movdqu_load tmp2 schedPtr 0)
            I(pslldq_imm tmp2 4uy)
            I(pxor key1 tmp2)
            I(movdqu_load tmp2 schedPtr 0)
            I(pslldq_imm tmp2 8uy)
            I(pxor key1 tmp2)
            I(movdqu_load tmp2 schedPtr 0)
            I(pslldq_imm tmp2 12uy)
            I(pxor key1 tmp2)
            I(pxor key1 tmp)
            I(movdqu_store schedPtr (i * 16) key1)
        ]

    let expandEven i =
        seqList [
            I(aeskeygenassist tmp key1 0uy)
            I(pshufd tmp tmp 0xAAuy)         // broadcast word 2 (SubWord only, no RCON)
            // XOR cascade on key2 (reload original for each shift)
            I(movdqa_store schedPtr 0 key2)
            I(movdqu_load tmp2 schedPtr 0)
            I(pslldq_imm tmp2 4uy)
            I(pxor key2 tmp2)
            I(movdqu_load tmp2 schedPtr 0)
            I(pslldq_imm tmp2 8uy)
            I(pxor key2 tmp2)
            I(movdqu_load tmp2 schedPtr 0)
            I(pslldq_imm tmp2 12uy)
            I(pxor key2 tmp2)
            I(pxor key2 tmp)
            I(movdqu_store schedPtr (i * 16) key2)
        ]

    seqList [
        I(movdqu_load key1 keyPtr 0)
        I(movdqu_load key2 keyPtr 16)
        I(movdqu_store schedPtr 0 key1)
        I(movdqu_store schedPtr 16 key2)

        expandOdd 2 0x01uy
        expandEven 3
        expandOdd 4 0x02uy
        expandEven 5
        expandOdd 6 0x04uy
        expandEven 7
        expandOdd 8 0x08uy
        expandEven 9
        expandOdd 10 0x10uy
        expandEven 11
        expandOdd 12 0x20uy
        expandEven 13
        expandOdd 14 0x40uy
    ]

// ============================================================================
// 7d. AES-ECB Core
// ============================================================================

/// AES-128 encrypt single block
/// blockPtr (RDI): pointer to 16-byte plaintext (overwritten with ciphertext)
/// schedPtr (RSI): pointer to 176-byte key schedule
let aes128Encrypt (blockPtr: Reg) (schedPtr: Reg) : S =
    let block = Xmm.Xmm0
    seqList [
        I(movdqu_load block blockPtr 0)
        // XOR with round key 0
        I(movdqu_load Xmm.Xmm1 schedPtr 0)
        I(pxor block Xmm.Xmm1)
        // 9 middle rounds
        Unroll 9 (fun i ->
            seqList [
                I(movdqu_load Xmm.Xmm1 schedPtr ((i + 1) * 16))
                I(aesenc block Xmm.Xmm1)
            ]
        )
        // Final round
        I(movdqu_load Xmm.Xmm1 schedPtr 160)
        I(aesenclast block Xmm.Xmm1)
        // Store result
        I(movdqu_store blockPtr 0 block)
    ]

/// AES-128 decrypt single block
/// blockPtr (RDI): pointer to 16-byte ciphertext (overwritten with plaintext)
/// schedPtr (RSI): pointer to 176-byte key schedule
let aes128Decrypt (blockPtr: Reg) (schedPtr: Reg) : S =
    let block = Xmm.Xmm0
    seqList [
        I(movdqu_load block blockPtr 0)
        I(movdqu_load Xmm.Xmm1 schedPtr 160)
        I(pxor block Xmm.Xmm1)
        // 9 middle rounds (reverse key schedule, with AESIMC)
        Unroll 9 (fun i ->
            seqList [
                I(movdqu_load Xmm.Xmm1 schedPtr ((9 - i) * 16))
                I(aesimc Xmm.Xmm1 Xmm.Xmm1)
                I(aesdec block Xmm.Xmm1)
            ]
        )
        I(movdqu_load Xmm.Xmm1 schedPtr 0)
        I(aesdeclast block Xmm.Xmm1)
        I(movdqu_store blockPtr 0 block)
    ]

/// AES-256 encrypt single block
/// blockPtr (RDI): 16-byte plaintext/ciphertext
/// schedPtr (RSI): 240-byte key schedule
let aes256Encrypt (blockPtr: Reg) (schedPtr: Reg) : S =
    let block = Xmm.Xmm0
    seqList [
        I(movdqu_load block blockPtr 0)
        I(movdqu_load Xmm.Xmm1 schedPtr 0)
        I(pxor block Xmm.Xmm1)
        // 13 middle rounds
        Unroll 13 (fun i ->
            seqList [
                I(movdqu_load Xmm.Xmm1 schedPtr ((i + 1) * 16))
                I(aesenc block Xmm.Xmm1)
            ]
        )
        I(movdqu_load Xmm.Xmm1 schedPtr 224)
        I(aesenclast block Xmm.Xmm1)
        I(movdqu_store blockPtr 0 block)
    ]

/// AES-256 decrypt single block
let aes256Decrypt (blockPtr: Reg) (schedPtr: Reg) : S =
    let block = Xmm.Xmm0
    seqList [
        I(movdqu_load block blockPtr 0)
        I(movdqu_load Xmm.Xmm1 schedPtr 224)
        I(pxor block Xmm.Xmm1)
        Unroll 13 (fun i ->
            seqList [
                I(movdqu_load Xmm.Xmm1 schedPtr ((13 - i) * 16))
                I(aesimc Xmm.Xmm1 Xmm.Xmm1)
                I(aesdec block Xmm.Xmm1)
            ]
        )
        I(movdqu_load Xmm.Xmm1 schedPtr 0)
        I(aesdeclast block Xmm.Xmm1)
        I(movdqu_store blockPtr 0 block)
    ]

// ============================================================================
// 7e. AES-GCM
// ============================================================================

/// Inline GHASH GF(2^128) multiply-reduce: acc = acc * hk mod x^128+x^7+x^2+x+1
/// acc: XMM register holding accumulator (already XOR'd with data)
/// hk: XMM register holding hash key H
/// Clobbers XMM0-XMM7 as working registers
let private ghashMulReduce (acc: Xmm) (hk: Xmm) : S =
    let x = Xmm.Xmm0
    let xs = Xmm.Xmm7
    let lo = Xmm.Xmm2
    let mid = Xmm.Xmm3
    let hi = Xmm.Xmm4
    let t1 = Xmm.Xmm5
    let t2 = Xmm.Xmm6

    seqList [
        I(movdqa_rr x acc)
        I(movdqa_rr xs acc)

        // Schoolbook multiply: 4 partial products via PCLMULQDQ
        I(movdqa_rr lo x)
        I(pclmulqdq lo hk 0x00uy)             // lo = X_lo * H_lo
        I(movdqa_rr mid xs)
        I(pclmulqdq mid hk 0x10uy)            // mid = X_hi * H_lo
        I(movdqa_rr t1 xs)
        I(pclmulqdq t1 hk 0x01uy)             // t1 = X_lo * H_hi
        I(pxor mid t1)                          // mid = cross terms
        I(movdqa_rr hi xs)
        I(pclmulqdq hi hk 0x11uy)             // hi = X_hi * H_hi

        // Combine into 256-bit result [hi:lo]
        I(movdqa_rr t1 mid)
        I(pslldq_imm t1 8uy)
        I(pxor lo t1)
        I(psrldq_imm mid 8uy)
        I(pxor hi mid)

        // Reduce mod x^128 + x^7 + x^2 + x + 1
        I(pxor lo hi)

        // lo ^= (hi << 1)
        I(movdqa_rr t1 hi)
        I(movdqa_rr t2 hi)
        I(psllq_imm t1 1uy)
        I(psrlq_imm t2 63uy)
        I(pslldq_imm t2 8uy)
        I(por t1 t2)
        I(pxor lo t1)

        // lo ^= (hi << 2)
        I(movdqa_rr t1 hi)
        I(movdqa_rr t2 hi)
        I(psllq_imm t1 2uy)
        I(psrlq_imm t2 62uy)
        I(pslldq_imm t2 8uy)
        I(por t1 t2)
        I(pxor lo t1)

        // lo ^= (hi << 7)
        I(movdqa_rr t1 hi)
        I(movdqa_rr t2 hi)
        I(psllq_imm t1 7uy)
        I(psrlq_imm t2 57uy)
        I(pslldq_imm t2 8uy)
        I(por t1 t2)
        I(pxor lo t1)

        // Overflow correction: carry = (hi>>121) ^ (hi>>126) ^ (hi>>127)
        I(movdqa_rr t1 hi)
        I(psrldq_imm t1 15uy)
        I(psrlq_imm t1 1uy)
        I(movdqa_rr t2 hi)
        I(psrldq_imm t2 15uy)
        I(psrlq_imm t2 6uy)
        I(pxor t1 t2)
        I(movdqa_rr t2 hi)
        I(psrldq_imm t2 15uy)
        I(psrlq_imm t2 7uy)
        I(pxor t1 t2)

        // Reduce carry
        I(pxor lo t1)
        I(movdqa_rr t2 t1)
        I(psllq_imm t2 1uy)
        I(pxor lo t2)
        I(movdqa_rr t2 t1)
        I(psllq_imm t2 2uy)
        I(pxor lo t2)
        I(movdqa_rr t2 t1)
        I(psllq_imm t2 7uy)
        I(pxor lo t2)

        // Store result back to accumulator
        I(movdqa_rr acc lo)
    ]

/// GHASH block: XOR data into accumulator, then multiply by H in GF(2^128)
/// hPtr (R8): pointer to 16-byte hash key H
/// xPtr (RCX): pointer to 16-byte GHASH accumulator X (updated in-place)
/// dataPtr (RDX): pointer to 16-byte data block
/// Uses: XMM0-XMM9
let ghashBlock (hPtr: Reg) (xPtr: Reg) (dataPtr: Reg) : S =
    seqList [
        I(movdqu_load Xmm.Xmm8 xPtr 0)
        I(movdqu_load Xmm.Xmm0 dataPtr 0)
        I(movdqu_load Xmm.Xmm9 hPtr 0)
        I(pxor Xmm.Xmm8 Xmm.Xmm0)
        ghashMulReduce Xmm.Xmm8 Xmm.Xmm9
        I(movdqu_store xPtr 0 Xmm.Xmm8)
    ]

/// AES-128-GCM encrypt (no AAD, len must be multiple of 16)
/// blockPtr (RDI): plaintext buffer (encrypted in-place)
/// len (RSI): data length in bytes (multiple of 16)
/// schedPtr (RDX): 176-byte AES-128 key schedule
/// ivPtr (RCX): 12-byte nonce
/// hPtr (R8): 16-byte GHASH key H = E(K, 0^128)
/// tagPtr (R9): output 16-byte authentication tag
/// Uses: RBX, RBP (callee-saved, pushed/popped), XMM0-9
let aesGcmEncrypt (blockPtr: Reg) (len: Reg) (schedPtr: Reg) (ivPtr: Reg) (hPtr: Reg) (tagPtr: Reg) : S =
    let ghashAcc = Xmm.Xmm8
    let hKey = Xmm.Xmm9

    seqList [
        I(X64.push Reg.RBX)
        I(X64.push Reg.RBP)
        I(X64.subImm32 Reg.RSP 32l)           // [RSP+0..15]=counter block, [RSP+16..31]=E(K,Y0)

        // Build Y0 = IV || big-endian(1) on stack
        I(movRegMem Reg.RAX ivPtr)             // IV bytes 0-7
        I(movMemReg Reg.RSP Reg.RAX)
        I(movRegMemDisp8 Reg.RAX ivPtr 8y)     // IV bytes 8-15 (only 8-11 valid)
        I(shlRegImm8 Reg.RAX 32uy)
        I(shrRegImm8 Reg.RAX 32uy)             // clear upper 32 bits
        I(X64.movRegReg Reg.RBX Reg.RAX)       // RBX = IV[8..11] (persistent)
        I(X64.movImm32 Reg.RCX 1u)
        I(bswap32 Reg.RCX)                     // 0x01000000
        I(shlRegImm8 Reg.RCX 32uy)
        I(orRegReg Reg.RAX Reg.RCX)
        I(movMemDisp8Reg Reg.RSP 8y Reg.RAX)

        // Encrypt Y0 to get E(K, Y0) for final tag
        I(movdqu_load Xmm.Xmm0 Reg.RSP 0)
        I(movdqu_load Xmm.Xmm1 schedPtr 0)
        I(pxor Xmm.Xmm0 Xmm.Xmm1)
        Unroll 9 (fun i ->
            seqList [
                I(movdqu_load Xmm.Xmm1 schedPtr ((i+1) * 16))
                I(aesenc Xmm.Xmm0 Xmm.Xmm1)
            ])
        I(movdqu_load Xmm.Xmm1 schedPtr 160)
        I(aesenclast Xmm.Xmm0 Xmm.Xmm1)
        I(movdqu_store Reg.RSP 16 Xmm.Xmm0)   // save E(K,Y0)

        // Init GHASH
        I(pxor ghashAcc ghashAcc)
        I(movdqu_load hKey hPtr 0)

        // Data loop: counter starts at 2
        I(X64.movImm32 Reg.RBP 2u)
        I(X64.xorRegReg Reg.R10 Reg.R10)       // bytes processed

        While (CBelow(Reg.R10, len)) (
            seqList [
                // Build counter block: IV || big-endian(counter)
                I(X64.movRegReg Reg.RAX Reg.RBX)
                I(X64.movRegReg Reg.RCX Reg.RBP)
                I(bswap32 Reg.RCX)
                I(shlRegImm8 Reg.RCX 32uy)
                I(orRegReg Reg.RAX Reg.RCX)
                I(movMemDisp8Reg Reg.RSP 8y Reg.RAX)

                // AES-128 encrypt counter
                I(movdqu_load Xmm.Xmm0 Reg.RSP 0)
                I(movdqu_load Xmm.Xmm1 schedPtr 0)
                I(pxor Xmm.Xmm0 Xmm.Xmm1)
                Unroll 9 (fun i ->
                    seqList [
                        I(movdqu_load Xmm.Xmm1 schedPtr ((i+1) * 16))
                        I(aesenc Xmm.Xmm0 Xmm.Xmm1)
                    ])
                I(movdqu_load Xmm.Xmm1 schedPtr 160)
                I(aesenclast Xmm.Xmm0 Xmm.Xmm1)

                // XOR keystream with plaintext → ciphertext
                I(movdqu_load Xmm.Xmm1 blockPtr 0)
                I(pxor Xmm.Xmm1 Xmm.Xmm0)
                I(movdqu_store blockPtr 0 Xmm.Xmm1)

                // GHASH: acc ^= ciphertext, then multiply by H
                I(pxor ghashAcc Xmm.Xmm1)
                ghashMulReduce ghashAcc hKey

                // Advance
                I(X64.addImm32 Reg.RBP 1l)
                I(X64.addImm32 blockPtr 16l)
                I(X64.addImm32 Reg.R10 16l)
            ])

        // GHASH length block: [AAD_bits_BE(0), CT_bits_BE(len*8)]
        I(X64.xorRegReg Reg.RAX Reg.RAX)
        I(movMemReg Reg.RSP Reg.RAX)           // AAD len = 0
        I(X64.movRegReg Reg.RAX len)
        I(shlRegImm8 Reg.RAX 3uy)              // len * 8 (bits)
        I(bswap Reg.RAX)                        // big-endian
        I(movMemDisp8Reg Reg.RSP 8y Reg.RAX)
        I(movdqu_load Xmm.Xmm0 Reg.RSP 0)
        I(pxor ghashAcc Xmm.Xmm0)
        ghashMulReduce ghashAcc hKey

        // Final tag = GHASH ^ E(K, Y0)
        I(movdqu_load Xmm.Xmm0 Reg.RSP 16)
        I(pxor ghashAcc Xmm.Xmm0)
        I(movdqu_store tagPtr 0 ghashAcc)

        I(X64.addImm32 Reg.RSP 32l)
        I(X64.pop Reg.RBP)
        I(X64.pop Reg.RBX)
    ]

/// AES-128-GCM decrypt (no AAD, len must be multiple of 16)
/// Same arguments as encrypt. GHASH processes ciphertext before decryption.
let aesGcmDecrypt (blockPtr: Reg) (len: Reg) (schedPtr: Reg) (ivPtr: Reg) (hPtr: Reg) (tagPtr: Reg) : S =
    let ghashAcc = Xmm.Xmm8
    let hKey = Xmm.Xmm9

    seqList [
        I(X64.push Reg.RBX)
        I(X64.push Reg.RBP)
        I(X64.subImm32 Reg.RSP 32l)

        // Build Y0 and encrypt (same as encrypt)
        I(movRegMem Reg.RAX ivPtr)
        I(movMemReg Reg.RSP Reg.RAX)
        I(movRegMemDisp8 Reg.RAX ivPtr 8y)
        I(shlRegImm8 Reg.RAX 32uy)
        I(shrRegImm8 Reg.RAX 32uy)
        I(X64.movRegReg Reg.RBX Reg.RAX)
        I(X64.movImm32 Reg.RCX 1u)
        I(bswap32 Reg.RCX)
        I(shlRegImm8 Reg.RCX 32uy)
        I(orRegReg Reg.RAX Reg.RCX)
        I(movMemDisp8Reg Reg.RSP 8y Reg.RAX)

        I(movdqu_load Xmm.Xmm0 Reg.RSP 0)
        I(movdqu_load Xmm.Xmm1 schedPtr 0)
        I(pxor Xmm.Xmm0 Xmm.Xmm1)
        Unroll 9 (fun i ->
            seqList [
                I(movdqu_load Xmm.Xmm1 schedPtr ((i+1) * 16))
                I(aesenc Xmm.Xmm0 Xmm.Xmm1)
            ])
        I(movdqu_load Xmm.Xmm1 schedPtr 160)
        I(aesenclast Xmm.Xmm0 Xmm.Xmm1)
        I(movdqu_store Reg.RSP 16 Xmm.Xmm0)

        I(pxor ghashAcc ghashAcc)
        I(movdqu_load hKey hPtr 0)

        I(X64.movImm32 Reg.RBP 2u)
        I(X64.xorRegReg Reg.R10 Reg.R10)

        While (CBelow(Reg.R10, len)) (
            seqList [
                // Build and encrypt counter (same as encrypt)
                I(X64.movRegReg Reg.RAX Reg.RBX)
                I(X64.movRegReg Reg.RCX Reg.RBP)
                I(bswap32 Reg.RCX)
                I(shlRegImm8 Reg.RCX 32uy)
                I(orRegReg Reg.RAX Reg.RCX)
                I(movMemDisp8Reg Reg.RSP 8y Reg.RAX)

                I(movdqu_load Xmm.Xmm0 Reg.RSP 0)
                I(movdqu_load Xmm.Xmm1 schedPtr 0)
                I(pxor Xmm.Xmm0 Xmm.Xmm1)
                Unroll 9 (fun i ->
                    seqList [
                        I(movdqu_load Xmm.Xmm1 schedPtr ((i+1) * 16))
                        I(aesenc Xmm.Xmm0 Xmm.Xmm1)
                    ])
                I(movdqu_load Xmm.Xmm1 schedPtr 160)
                I(aesenclast Xmm.Xmm0 Xmm.Xmm1)

                // GHASH ciphertext (input) BEFORE decryption
                I(movdqu_load Xmm.Xmm1 blockPtr 0)  // ciphertext
                I(pxor ghashAcc Xmm.Xmm1)
                // Decrypt: plaintext = ciphertext ^ keystream
                I(pxor Xmm.Xmm1 Xmm.Xmm0)
                I(movdqu_store blockPtr 0 Xmm.Xmm1)
                // GHASH multiply (after store, since it clobbers XMM0-7)
                ghashMulReduce ghashAcc hKey

                I(X64.addImm32 Reg.RBP 1l)
                I(X64.addImm32 blockPtr 16l)
                I(X64.addImm32 Reg.R10 16l)
            ])

        // Length block + tag (same as encrypt)
        I(X64.xorRegReg Reg.RAX Reg.RAX)
        I(movMemReg Reg.RSP Reg.RAX)
        I(X64.movRegReg Reg.RAX len)
        I(shlRegImm8 Reg.RAX 3uy)
        I(bswap Reg.RAX)
        I(movMemDisp8Reg Reg.RSP 8y Reg.RAX)
        I(movdqu_load Xmm.Xmm0 Reg.RSP 0)
        I(pxor ghashAcc Xmm.Xmm0)
        ghashMulReduce ghashAcc hKey

        I(movdqu_load Xmm.Xmm0 Reg.RSP 16)
        I(pxor ghashAcc Xmm.Xmm0)
        I(movdqu_store tagPtr 0 ghashAcc)

        I(X64.addImm32 Reg.RSP 32l)
        I(X64.pop Reg.RBP)
        I(X64.pop Reg.RBX)
    ]

// ============================================================================
// 7f. AES-XTS (XEX mode for disk encryption)
// ============================================================================

/// AES-XTS encrypt: XEX tweakable block cipher
/// blockPtr (RDI): 16-byte data block (in-place)
/// schedPtr (RSI): AES key schedule (data key)
/// tweakPtr (RDX): current tweak value (16 bytes, updated in-place)
/// Update tweak: multiply by x in GF(2^128) with polynomial x^128+x^7+x^2+x+1
/// tweakPtr (RDX): pointer to 16-byte tweak (updated in-place)
/// Uses GP registers RAX, RCX for the 128-bit shift + conditional XOR
/// The polynomial reduction constant is 0x87 (bits 0,1,2,7 of x^128 mod P)
let private tweakGfMul (tweakPtr: Reg) : S =
    let lo = Reg.RAX
    let hi = Reg.RCX
    seqList [
        // Load tweak as two 64-bit halves (little-endian)
        I(movRegMem lo tweakPtr)                  // low 64 bits
        I(movRegMemDisp8 hi tweakPtr 8y)          // high 64 bits

        // Extract MSB (bit 63 of high qword = bit 127 of 128-bit value)
        I(X64.movRegReg Reg.R11 hi)
        I(shrRegImm8 Reg.R11 63uy)                // R11 = 0 or 1

        // Shift 128-bit value left by 1: {hi, lo} <<= 1
        // hi = (hi << 1) | (lo >> 63)
        I(shlRegImm8 hi 1uy)
        I(X64.movRegReg Reg.R10 lo)
        I(shrRegImm8 Reg.R10 63uy)
        I(orRegReg hi Reg.R10)
        I(shlRegImm8 lo 1uy)

        // Conditionally XOR 0x87 into low byte if original MSB was set
        // R11 is 0 or 1. Negate to mask: 0 → 0, 1 → -1 (0xFFFFFFFFFFFFFFFF)
        I(X64.xorRegReg Reg.R10 Reg.R10)
        I(subRegReg Reg.R10 Reg.R11)              // R10 = 0 or -1
        I(andImm32 Reg.R10 0x87l)                 // R10 = 0 or 0x87
        I(xorRegReg lo Reg.R10)

        // Store result
        I(movMemReg tweakPtr lo)
        I(movMemDisp8Reg tweakPtr 8y hi)
    ]

/// AES-XTS encrypt: XEX tweakable block cipher
/// blockPtr (RDI): 16-byte data block (in-place)
/// schedPtr (RSI): AES key schedule (data key)
/// tweakPtr (RDX): current tweak value (16 bytes, updated in-place after)
let aesXtsEncrypt (blockPtr: Reg) (schedPtr: Reg) (tweakPtr: Reg) : S =
    let block = Xmm.Xmm0
    let tweak = Xmm.Xmm1
    let rkey = Xmm.Xmm2

    seqList [
        I(movdqu_load tweak tweakPtr 0)
        I(movdqu_load block blockPtr 0)

        // Pre-XOR with tweak
        I(pxor block tweak)

        // AES-128 encrypt
        I(movdqu_load rkey schedPtr 0)
        I(pxor block rkey)
        Unroll 9 (fun i ->
            seqList [
                I(movdqu_load rkey schedPtr ((i + 1) * 16))
                I(aesenc block rkey)
            ]
        )
        I(movdqu_load rkey schedPtr 160)
        I(aesenclast block rkey)

        // Post-XOR with tweak
        I(pxor block tweak)
        I(movdqu_store blockPtr 0 block)

        // Advance tweak for next block
        tweakGfMul tweakPtr
    ]

/// AES-XTS decrypt
let aesXtsDecrypt (blockPtr: Reg) (schedPtr: Reg) (tweakPtr: Reg) : S =
    let block = Xmm.Xmm0
    let tweak = Xmm.Xmm1
    let rkey = Xmm.Xmm2

    seqList [
        I(movdqu_load tweak tweakPtr 0)
        I(movdqu_load block blockPtr 0)
        I(pxor block tweak)

        // AES-128 decrypt
        I(movdqu_load rkey schedPtr 160)
        I(pxor block rkey)
        Unroll 9 (fun i ->
            seqList [
                I(movdqu_load rkey schedPtr ((9 - i) * 16))
                I(aesimc rkey rkey)
                I(aesdec block rkey)
            ]
        )
        I(movdqu_load rkey schedPtr 0)
        I(aesdeclast block rkey)

        I(pxor block tweak)
        I(movdqu_store blockPtr 0 block)

        // Advance tweak for next block
        tweakGfMul tweakPtr
    ]

// ============================================================================
// 7g. ChaCha20
// ============================================================================

/// ChaCha20 quarter round on XMM registers (operates on columns/diagonals)
/// a, b, c, d are XMM registers containing packed 32-bit state
let private chacha20QR (a: Xmm) (b: Xmm) (c: Xmm) (d: Xmm) (tmp: Xmm) : S =
    seqList [
        // a += b; d ^= a; d <<<= 16
        I(paddd a b)
        I(pxor d a)
        // Rotate left 16: use PSHUFB or shift-OR
        // PSHUFB with mask [2,3,0,1, 6,7,4,5, 10,11,8,9, 14,15,12,13] for 16-bit rotate
        // For now use shift approach: (d << 16) | (d >> 16) on 32-bit lanes
        I(pxor tmp tmp)
        I(por tmp d)
        I(pslld_imm d 16uy)
        I(psrld_imm tmp 16uy)
        I(por d tmp)

        // c += d; b ^= c; b <<<= 12
        I(paddd c d)
        I(pxor b c)
        I(pxor tmp tmp)
        I(por tmp b)
        I(pslld_imm b 12uy)
        I(psrld_imm tmp 20uy)
        I(por b tmp)

        // a += b; d ^= a; d <<<= 8
        I(paddd a b)
        I(pxor d a)
        I(pxor tmp tmp)
        I(por tmp d)
        I(pslld_imm d 8uy)
        I(psrld_imm tmp 24uy)
        I(por d tmp)

        // c += d; b ^= c; b <<<= 7
        I(paddd c d)
        I(pxor b c)
        I(pxor tmp tmp)
        I(por tmp b)
        I(pslld_imm b 7uy)
        I(psrld_imm tmp 25uy)
        I(por b tmp)
    ]

/// ChaCha20 block function
/// statePtr (RDI): pointer to 64-byte state (constants + key + counter + nonce)
/// outPtr (RSI): pointer to 64-byte output buffer
/// State layout: [constant(16), key(32), counter(4), nonce(12)]
/// Packed as 4 XMM regs with state[0..3], state[4..7], state[8..11], state[12..15]
let chacha20Block (statePtr: Reg) (outPtr: Reg) : S =
    let s0 = Xmm.Xmm0   // state rows 0-3
    let s1 = Xmm.Xmm1   // state rows 4-7
    let s2 = Xmm.Xmm2   // state rows 8-11
    let s3 = Xmm.Xmm3   // state rows 12-15
    let t0 = Xmm.Xmm4   // saved original state
    let t1 = Xmm.Xmm5
    let t2 = Xmm.Xmm6
    let t3 = Xmm.Xmm7
    let tmp = Xmm.Xmm8

    seqList [
        // Load state
        I(movdqu_load s0 statePtr 0)
        I(movdqu_load s1 statePtr 16)
        I(movdqu_load s2 statePtr 32)
        I(movdqu_load s3 statePtr 48)

        // Save original state
        I(pxor t0 t0); I(por t0 s0)
        I(pxor t1 t1); I(por t1 s1)
        I(pxor t2 t2); I(por t2 s2)
        I(pxor t3 t3); I(por t3 s3)

        // 20 rounds = 10 double rounds
        Unroll 10 (fun _ ->
            seqList [
                // Column round: QR(0,4,8,12), QR(1,5,9,13), QR(2,6,10,14), QR(3,7,11,15)
                // With column-major packing, this is just QR on the 4 XMM regs
                chacha20QR s0 s1 s2 s3 tmp

                // Diagonal round: QR(0,5,10,15), QR(1,6,11,12), QR(2,7,8,13), QR(3,4,9,14)
                // Rotate s1 left by 1 word, s2 by 2, s3 by 3
                I(pshufd s1 s1 0x39uy)   // [1,2,3,0] — rotate left 1
                I(pshufd s2 s2 0x4Euy)   // [2,3,0,1] — rotate left 2
                I(pshufd s3 s3 0x93uy)   // [3,0,1,2] — rotate left 3

                chacha20QR s0 s1 s2 s3 tmp

                // Rotate back
                I(pshufd s1 s1 0x93uy)   // rotate right 1
                I(pshufd s2 s2 0x4Euy)   // rotate right 2
                I(pshufd s3 s3 0x39uy)   // rotate right 3
            ]
        )

        // Add original state back
        I(paddd s0 t0)
        I(paddd s1 t1)
        I(paddd s2 t2)
        I(paddd s3 t3)

        // Store output
        I(movdqu_store outPtr 0 s0)
        I(movdqu_store outPtr 16 s1)
        I(movdqu_store outPtr 32 s2)
        I(movdqu_store outPtr 48 s3)
    ]

// ============================================================================
// 7h. Poly1305
// ============================================================================

/// Poly1305 accumulate block: acc = (acc + block) * r mod (2^130-5)
/// Uses radix 2^64 representation: 3 limbs (h0, h1, h2) where h2 is 0..4
/// accPtr (RDI): pointer to 3x uint64 accumulator [h0, h1, h2]
/// blockPtr (RSI): pointer to 16-byte message block
/// rPtr (RDX): pointer to clamped r key [r0, r1] (2x uint64, little-endian)
/// padBit (RCX): 0 or 1 (1 for full blocks, 0 for final partial)
/// Uses: RAX, RDX (clobbered by MUL), RBX, RBP, R8-R11, R13, R15
/// Caller must push/pop callee-saved registers
let poly1305Block (accPtr: Reg) (blockPtr: Reg) (rPtr: Reg) (padBit: Reg) : S =
    // acc = (acc + msg || padBit) * r mod 2^130-5
    // Representation: h = h0 + h1*2^64 + h2*2^128 (h2 ∈ 0..4)
    // r = r0 + r1*2^64 (r1 has top 4 bits cleared by clamping)

    // Register plan:
    // h0=R8, h1=R9, h2=R10 (accumulator limbs)
    // d0=R11, d1=R13, d2=R15, d3=RBP (product limbs, 4 suffice since h2*r1 < 2^63)
    // RBX = saved rPtr (callee-saved, survives MUL clobber of RDX)
    // RCX = temp for loading r values (padBit consumed during block-add)

    let h0 = Reg.R8
    let h1 = Reg.R9
    let h2 = Reg.R10
    let d0 = Reg.R11
    let d1 = Reg.R13
    let d2 = Reg.R15
    let d3 = Reg.RBP

    seqList [
        I(X64.push Reg.RBX)
        I(X64.push Reg.RBP)
        I(X64.push Reg.R13)
        I(X64.push Reg.R15)

        // Save rPtr in callee-saved RBX (MUL clobbers RDX)
        I(X64.movRegReg Reg.RBX rPtr)

        // Load accumulator
        I(movRegMem h0 accPtr)
        I(movRegMemDisp8 h1 accPtr 8y)
        I(movRegMemDisp8 h2 accPtr 16y)

        // Add message block: h += block || padBit
        I(movRegMem Reg.RAX blockPtr)           // block low 64
        I(X64.addRegReg h0 Reg.RAX)
        I(movRegMemDisp8 Reg.RAX blockPtr 8y)   // block high 64
        I(adcRegReg h1 Reg.RAX)
        I(adcRegReg h2 padBit)                  // h2 += padBit + carry

        // Multiply h × r (130 bits × 124 bits → 254 bits max)
        // Product in d3:d2:d1:d0 (no d4 needed: h2≤4, r1<2^60, so d3 won't overflow)
        // RCX = temp for loading r values from [RBX] / [RBX+8]

        // d1:d0 = h0 * r0
        I(X64.movRegReg Reg.RAX h0)
        I(movRegMem Reg.RCX Reg.RBX)            // r0
        I(mulReg Reg.RCX)                        // RDX:RAX = h0 * r0
        I(X64.movRegReg d0 Reg.RAX)
        I(X64.movRegReg d1 Reg.RDX)

        // + h0 * r1 → d2:d1
        I(X64.movRegReg Reg.RAX h0)
        I(movRegMemDisp8 Reg.RCX Reg.RBX 8y)    // r1
        I(mulReg Reg.RCX)
        I(X64.addRegReg d1 Reg.RAX)
        I(X64.xorRegReg d2 d2)
        I(adcRegReg d2 Reg.RDX)

        // + h1 * r0 → d2:d1, carry to d3
        I(X64.movRegReg Reg.RAX h1)
        I(movRegMem Reg.RCX Reg.RBX)            // r0
        I(mulReg Reg.RCX)
        I(X64.addRegReg d1 Reg.RAX)
        I(adcRegReg d2 Reg.RDX)
        I(X64.xorRegReg d3 d3)
        I(adcRegReg d3 d3)                       // d3 = carry

        // + h1 * r1 → d3:d2
        I(X64.movRegReg Reg.RAX h1)
        I(movRegMemDisp8 Reg.RCX Reg.RBX 8y)    // r1
        I(mulReg Reg.RCX)
        I(X64.addRegReg d2 Reg.RAX)
        I(adcRegReg d3 Reg.RDX)

        // + h2 * r0 → d3:d2 (h2 ≤ 4, product ≤ 67 bits)
        I(X64.movRegReg Reg.RAX h2)
        I(movRegMem Reg.RCX Reg.RBX)            // r0
        I(mulReg Reg.RCX)
        I(X64.addRegReg d2 Reg.RAX)
        I(adcRegReg d3 Reg.RDX)

        // + h2 * r1 → d3 (h2 ≤ 4, r1 < 2^60, product < 2^63, no overflow)
        I(X64.movRegReg Reg.RAX h2)
        I(movRegMemDisp8 Reg.RCX Reg.RBX 8y)    // r1
        I(mulReg Reg.RCX)
        I(X64.addRegReg d3 Reg.RAX)

        // Reduce mod 2^130-5: split product d3:d2:d1:d0 at bit 130
        // low130 = d0 + d1*2^64 + (d2 & 3)*2^128
        // high   = (d2>>2 | d3<<62) + (d3>>2)*2^64
        // result ≡ low130 + high*5 (mod 2^130-5)

        I(X64.movRegReg h2 d2)
        I(andImm32 h2 3l)                        // h2 = d2 & 3

        // Shift [d3:d2] right by 2 to get high
        I(X64.movRegReg Reg.RCX d3)
        I(shlRegImm8 Reg.RCX 62uy)
        I(shrRegImm8 d2 2uy)
        I(orRegReg d2 Reg.RCX)                   // high0 = (d2>>2)|(d3<<62)
        I(shrRegImm8 d3 2uy)                     // high1 = d3>>2

        // high *= 5 (x*5 = x + x<<2)
        I(X64.movRegReg Reg.RAX d2)
        I(shlRegImm8 d2 2uy)
        I(X64.addRegReg d2 Reg.RAX)              // high0 *= 5
        I(X64.movRegReg Reg.RAX d3)
        I(shlRegImm8 d3 2uy)
        I(X64.addRegReg d3 Reg.RAX)              // high1 *= 5

        // h0 = d0 + high0*5, h1 = d1 + high1*5 + carry, h2 += carry
        I(X64.xorRegReg Reg.RCX Reg.RCX)         // zero for final carry
        I(X64.addRegReg d0 d2)
        I(adcRegReg d1 d3)
        I(adcRegReg h2 Reg.RCX)

        // Store accumulator back
        I(movMemReg accPtr d0)
        I(movMemDisp8Reg accPtr 8y d1)
        I(movMemDisp8Reg accPtr 16y h2)

        I(X64.pop Reg.R15)
        I(X64.pop Reg.R13)
        I(X64.pop Reg.RBP)
        I(X64.pop Reg.RBX)
    ]

/// Poly1305 finalize: reduce, add S, output 128-bit tag
/// accPtr (RDI): accumulator [h0, h1, h2] (3x uint64)
/// sPtr (RSI): S = key[16..31] (16 bytes, little-endian)
/// tagPtr (RDX): output 16-byte tag
let poly1305Finalize (accPtr: Reg) (sPtr: Reg) (tagPtr: Reg) : S =
    // Final reduction: if h >= p (= 2^130-5), subtract p
    // Then: tag = (h + s) mod 2^128
    // No MUL, so RDX (tagPtr) is safe throughout
    let h0 = Reg.RAX
    let h1 = Reg.RCX
    let h2 = Reg.R8

    seqList [
        I(X64.push Reg.RBX)

        // Load accumulator
        I(movRegMem h0 accPtr)
        I(movRegMemDisp8 h1 accPtr 8y)
        I(movRegMemDisp8 h2 accPtr 16y)

        // Carry propagation: h2 might be > 3 after last multiply
        I(X64.movRegReg Reg.R9 h2)
        I(shrRegImm8 Reg.R9 2uy)                 // excess = h2 >> 2
        I(andImm32 h2 3l)                        // h2 &= 3
        I(X64.movRegReg Reg.R10 Reg.R9)
        I(shlRegImm8 Reg.R10 2uy)
        I(X64.addRegReg Reg.R10 Reg.R9)          // R10 = excess * 5
        I(X64.xorRegReg Reg.R11 Reg.R11)         // zero for carry chain
        I(X64.addRegReg h0 Reg.R10)
        I(adcRegReg h1 Reg.R11)
        I(adcRegReg h2 Reg.R11)

        // Conditional subtraction: compute g = h + 5
        // If g >= 2^130 (g2 >> 2 != 0), then h >= p, use g & (2^130-1)
        I(X64.movRegReg Reg.R9 h0)
        I(X64.addImm32 Reg.R9 5l)                // g0 = h0 + 5
        I(X64.movRegReg Reg.R10 h1)
        I(adcRegReg Reg.R10 Reg.R11)              // g1 = h1 + carry (R11=0)
        I(X64.movRegReg Reg.RBX h2)
        I(adcRegReg Reg.RBX Reg.R11)              // g2 = h2 + carry
        I(shrRegImm8 Reg.RBX 2uy)                 // mask = g2 >> 2 (0 or 1)

        // Convert mask to selection: 0→0 (keep h), 1→-1 (use g)
        // sub 1: 0→-1, 1→0; then NOT: -1→0, 0→-1
        I(X64.subImm32 Reg.RBX 1l)
        I(notReg Reg.RBX)
        // selectMask: 0 = keep h, -1 = use g

        // Constant-time select: h = h ^ ((h ^ g) & selectMask)
        I(xorRegReg Reg.R9 h0)                    // R9 = g0 ^ h0
        I(andRegReg Reg.R9 Reg.RBX)
        I(xorRegReg h0 Reg.R9)                    // h0 = selected

        I(xorRegReg Reg.R10 h1)                   // R10 = g1 ^ h1
        I(andRegReg Reg.R10 Reg.RBX)
        I(xorRegReg h1 Reg.R10)                   // h1 = selected

        // Add S: tag = (h + s) mod 2^128
        I(movRegMem Reg.R9 sPtr)                  // s0
        I(X64.addRegReg h0 Reg.R9)
        I(movRegMemDisp8 Reg.R9 sPtr 8y)          // s1
        I(adcRegReg h1 Reg.R9)

        // Store 128-bit tag
        I(movMemReg tagPtr h0)
        I(movMemDisp8Reg tagPtr 8y h1)

        I(X64.pop Reg.RBX)
    ]

// ============================================================================
// 7i. ChaCha20-Poly1305 AEAD
// ============================================================================

/// Helper: process one 16-byte block through Poly1305
/// Expects RDI = accPtr, R12 = rPtr (both persist across poly1305Block)
/// blockPtr is passed in RSI; clobbers most GP registers except RDI, RSI, R12, R14
let private poly1305One (blockReg: Reg) (padBit: int) : S =
    seqList [
        I(X64.movRegReg Reg.RSI blockReg)
        I(X64.movRegReg Reg.RDX Reg.R12)         // rPtr
        I(X64.movImm32 Reg.RCX (uint32 padBit))  // padBit
        poly1305Block Reg.RDI Reg.RSI Reg.RDX Reg.RCX
    ]

/// Helper: process 16-byte blocks from a data pointer through Poly1305
/// Uses R14 as block count (decremented), RSI as data pointer (advanced by 16 each)
/// RDI = accPtr, R12 = rPtr — both persist
/// Must be a function (not a value) to generate fresh labels each use
let private poly1305Loop () : S =
    While (CNotZero Reg.R14) (seqList [
        I(X64.movRegReg Reg.RDX Reg.R12)          // rPtr
        I(X64.movImm32 Reg.RCX 1u)                // padBit = 1
        poly1305Block Reg.RDI Reg.RSI Reg.RDX Reg.RCX
        I(X64.addImm32 Reg.RSI 16l)
        I(X64.subImm32 Reg.R14 1l)
    ])

/// Helper: handle a partial block (< 16 bytes) for Poly1305
/// RSI = pointer to remaining bytes, R14 = byte count (> 0)
/// Copies to temp at [RSP+184], zero-padded, then processes
/// RDI = accPtr, R12 = rPtr
let private poly1305Partial () : S =
    seqList [
        // Zero temp block at [RSP+184]
        I(X64.xorRegReg Reg.RAX Reg.RAX)
        store64 Reg.RSP 184 Reg.RAX
        store64 Reg.RSP 192 Reg.RAX
        // Copy remaining bytes to temp block
        I(X64.movRegReg Reg.RBX Reg.RSP)
        I(X64.addImm32 Reg.RBX 184l)
        I(X64.movRegReg Reg.RCX Reg.R14)
        While (CNotZero Reg.RCX) (seqList [
            I(movzxRegMemByte Reg.RAX Reg.RSI)
            I(movMemReg8 Reg.RBX Reg.RAX)
            I(X64.addImm32 Reg.RSI 1l)
            I(X64.addImm32 Reg.RBX 1l)
            I(X64.subImm32 Reg.RCX 1l)
        ])
        // Process padded block
        I(X64.movRegReg Reg.RSI Reg.RSP)
        I(X64.addImm32 Reg.RSI 184l)
        I(X64.movRegReg Reg.RDX Reg.R12)
        I(X64.movImm32 Reg.RCX 1u)
        poly1305Block Reg.RDI Reg.RSI Reg.RDX Reg.RCX
    ]

/// ChaCha20-Poly1305 AEAD encrypt (RFC 8439)
/// msgPtr (RDI): message buffer (encrypted in-place)
/// msgLen (RSI): message length
/// aadPtr (RDX): additional authenticated data
/// aadLen (RCX): AAD length
/// keyPtr (R8): 32-byte key
/// noncePtr (R9): 12-byte nonce
/// tagPtr (R10): 16-byte output tag
///
/// Stack layout (SUB RSP, 256):
///   +0:   ChaCha20 state (64 bytes)
///   +64:  Keystream block (64 bytes)
///   +128: Poly1305 accumulator [h0, h1, h2] (24 bytes)
///   +152: Poly1305 r key (16 bytes)
///   +168: Poly1305 s key (16 bytes)
///   +184: Temp block (16 bytes)
///   +200: origMsgLen (8), +208: origAadLen (8), +216: tagPtr (8)
///   +224: origMsgPtr (8), +232: origAadPtr (8)
let chacha20Poly1305Encrypt
    (msgPtr: Reg) (msgLen: Reg) (aadPtr: Reg) (aadLen: Reg)
    (keyPtr: Reg) (noncePtr: Reg) (tagPtr: Reg) : S =
    seqList [
        // Prologue
        I(X64.push Reg.RBX)
        I(X64.push Reg.RBP)
        I(X64.push Reg.R12)
        I(X64.push Reg.R13)
        I(X64.push Reg.R14)
        I(X64.push Reg.R15)
        I(X64.subImm32 Reg.RSP 256l)

        // Save parameters to stack
        store64 Reg.RSP 200 msgLen
        store64 Reg.RSP 208 aadLen
        store64 Reg.RSP 216 tagPtr
        store64 Reg.RSP 224 msgPtr
        store64 Reg.RSP 232 aadPtr

        // ============================================================
        // Set up ChaCha20 state at [RSP+0]
        // ============================================================
        // Constants: "expand 32-byte k"
        I(X64.movImm64 Reg.RAX 0x3320646e61707865UL)
        store64 Reg.RSP 0 Reg.RAX
        I(X64.movImm64 Reg.RAX 0x6b20657479622d32UL)
        store64 Reg.RSP 8 Reg.RAX
        // Key (32 bytes)
        copyQwords Reg.RSP 16 keyPtr 0 4
        // Counter = 0, Nonce (12 bytes)
        I(X64.xorRegReg Reg.RAX Reg.RAX)
        store64 Reg.RSP 48 Reg.RAX        // zero counter + first 4 nonce bytes area
        I(movRegMem Reg.RAX noncePtr)      // nonce[0..7]
        store64 Reg.RSP 52 Reg.RAX        // [52..59]
        I(movReg32MemDisp8 Reg.RAX noncePtr 8y)  // nonce[8..11]
        I(movMemDisp8Reg32 Reg.RSP 60y Reg.RAX)

        // ============================================================
        // Step 1: Generate Poly1305 key (ChaCha20 block 0)
        // ============================================================
        I(X64.movRegReg Reg.RDI Reg.RSP)
        I(X64.addImm32 Reg.RDI 64l)
        chacha20Block Reg.RSP Reg.RDI

        // Clamp and store r key
        load64 Reg.RAX Reg.RSP 64
        I(X64.movImm64 Reg.RCX 0x0FFFFFFC0FFFFFFFUL)
        I(andRegReg Reg.RAX Reg.RCX)
        store64 Reg.RSP 152 Reg.RAX
        load64 Reg.RAX Reg.RSP 72
        I(X64.movImm64 Reg.RCX 0x0FFFFFFC0FFFFFFCUL)
        I(andRegReg Reg.RAX Reg.RCX)
        store64 Reg.RSP 160 Reg.RAX

        // Store s key
        load64 Reg.RAX Reg.RSP 80
        store64 Reg.RSP 168 Reg.RAX
        load64 Reg.RAX Reg.RSP 88
        store64 Reg.RSP 176 Reg.RAX

        // Zero Poly1305 accumulator
        I(X64.xorRegReg Reg.RAX Reg.RAX)
        store64 Reg.RSP 128 Reg.RAX
        store64 Reg.RSP 136 Reg.RAX
        store64 Reg.RSP 144 Reg.RAX

        // ============================================================
        // Step 2: Encrypt message with ChaCha20 (counter from 1)
        // ============================================================
        I(X64.movImm32 Reg.RAX 1u)
        I(movMemDisp8Reg32 Reg.RSP 48y Reg.RAX)  // counter = 1

        load64 Reg.R12 Reg.RSP 224    // R12 = msgPtr (current)
        load64 Reg.R14 Reg.RSP 200    // R14 = msgRemaining

        // Full 64-byte blocks
        I(X64.movRegReg Reg.RBX Reg.R14)
        I(X64.shrImm Reg.RBX 6)              // RBX = block count
        While (CNotZero Reg.RBX) (seqList [
            // Generate keystream
            I(X64.movRegReg Reg.RDI Reg.RSP)
            I(X64.addImm32 Reg.RDI 64l)
            chacha20Block Reg.RSP Reg.RDI

            // XOR 64 bytes using XMM (chacha20Block output in XMM0-3)
            Unroll 4 (fun i ->
                seqList [
                    I(movdqu_load Xmm.Xmm4 Reg.R12 (i * 16))
                    I(pxor Xmm.Xmm4 (enum<Xmm> i))
                    I(movdqu_store Reg.R12 (i * 16) Xmm.Xmm4)
                ])

            I(X64.addImm32 Reg.R12 64l)
            I(X64.subImm32 Reg.R14 64l)

            // Increment counter
            I(movReg32MemDisp8 Reg.RAX Reg.RSP 48y)
            I(X64.addImm32_32 Reg.RAX 1l)
            I(movMemDisp8Reg32 Reg.RSP 48y Reg.RAX)

            I(X64.subImm32 Reg.RBX 1l)
        ])

        // Partial block (R14 = 0..63 remaining bytes)
        When (CNotZero Reg.R14) (seqList [
            I(X64.movRegReg Reg.RDI Reg.RSP)
            I(X64.addImm32 Reg.RDI 64l)
            chacha20Block Reg.RSP Reg.RDI

            // Byte-by-byte XOR with keystream at [RSP+64]
            I(X64.movRegReg Reg.RDI Reg.RSP)
            I(X64.addImm32 Reg.RDI 64l)
            I(X64.movRegReg Reg.RCX Reg.R14)
            While (CNotZero Reg.RCX) (seqList [
                I(movzxRegMemByte Reg.RAX Reg.R12)
                I(movzxRegMemByte Reg.RBX Reg.RDI)
                I(xorRegReg Reg.RAX Reg.RBX)
                I(movMemReg8 Reg.R12 Reg.RAX)
                I(X64.addImm32 Reg.R12 1l)
                I(X64.addImm32 Reg.RDI 1l)
                I(X64.subImm32 Reg.RCX 1l)
            ])
        ])

        // ============================================================
        // Step 3: Poly1305 MAC over AAD || pad || CT || pad || lengths
        // ============================================================

        // Set up persistent Poly1305 regs
        // RDI = accPtr, R12 = rPtr (both survive poly1305Block)
        I(X64.movRegReg Reg.RDI Reg.RSP)
        I(X64.addImm32 Reg.RDI 128l)
        I(X64.movRegReg Reg.R12 Reg.RSP)
        I(X64.addImm32 Reg.R12 152l)

        // AAD blocks
        load64 Reg.RSI Reg.RSP 232        // aadPtr
        load64 Reg.R14 Reg.RSP 208        // origAadLen
        I(X64.movRegReg Reg.R15 Reg.R14)  // save copy for partial check
        I(X64.shrImm Reg.R14 4)
        poly1305Loop()
        // AAD partial
        I(andImm32 Reg.R15 15l)
        I(X64.movRegReg Reg.R14 Reg.R15)
        When (CNotZero Reg.R14) (poly1305Partial())

        // Ciphertext blocks (message is now encrypted in-place)
        load64 Reg.RSI Reg.RSP 224        // origMsgPtr
        load64 Reg.R14 Reg.RSP 200        // origMsgLen
        I(X64.movRegReg Reg.R15 Reg.R14)
        I(X64.shrImm Reg.R14 4)
        poly1305Loop()
        // CT partial
        I(andImm32 Reg.R15 15l)
        I(X64.movRegReg Reg.R14 Reg.R15)
        When (CNotZero Reg.R14) (poly1305Partial())

        // Length block: LE64(aadLen) || LE64(msgLen)
        load64 Reg.RAX Reg.RSP 208
        store64 Reg.RSP 184 Reg.RAX
        load64 Reg.RAX Reg.RSP 200
        store64 Reg.RSP 192 Reg.RAX
        I(X64.movRegReg Reg.RSI Reg.RSP)
        I(X64.addImm32 Reg.RSI 184l)
        I(X64.movRegReg Reg.RDX Reg.R12)
        I(X64.movImm32 Reg.RCX 1u)
        poly1305Block Reg.RDI Reg.RSI Reg.RDX Reg.RCX

        // ============================================================
        // Step 4: Finalize Poly1305 → tag
        // ============================================================
        // RDI = accPtr (already set)
        I(X64.movRegReg Reg.RSI Reg.RSP)
        I(X64.addImm32 Reg.RSI 168l)             // sPtr
        load64 Reg.RDX Reg.RSP 216                // tagPtr
        poly1305Finalize Reg.RDI Reg.RSI Reg.RDX

        // Epilogue
        I(X64.addImm32 Reg.RSP 256l)
        I(X64.pop Reg.R15)
        I(X64.pop Reg.R14)
        I(X64.pop Reg.R13)
        I(X64.pop Reg.R12)
        I(X64.pop Reg.RBP)
        I(X64.pop Reg.RBX)
    ]

/// ChaCha20-Poly1305 AEAD decrypt (RFC 8439)
/// ctPtr (RDI): ciphertext buffer (decrypted in-place)
/// ctLen (RSI): ciphertext length
/// aadPtr (RDX): additional authenticated data
/// aadLen (RCX): AAD length
/// keyPtr (R8): 32-byte key
/// noncePtr (R9): 12-byte nonce
/// tagPtr (R10): 16-byte computed tag output (caller compares with expected)
///
/// Same stack layout as encrypt. MAC is computed over ciphertext BEFORE decryption.
let chacha20Poly1305Decrypt
    (ctPtr: Reg) (ctLen: Reg) (aadPtr: Reg) (aadLen: Reg)
    (keyPtr: Reg) (noncePtr: Reg) (tagPtr: Reg) : S =
    seqList [
        // Prologue
        I(X64.push Reg.RBX)
        I(X64.push Reg.RBP)
        I(X64.push Reg.R12)
        I(X64.push Reg.R13)
        I(X64.push Reg.R14)
        I(X64.push Reg.R15)
        I(X64.subImm32 Reg.RSP 256l)

        // Save parameters
        store64 Reg.RSP 200 ctLen
        store64 Reg.RSP 208 aadLen
        store64 Reg.RSP 216 tagPtr
        store64 Reg.RSP 224 ctPtr
        store64 Reg.RSP 232 aadPtr

        // Set up ChaCha20 state (same as encrypt)
        I(X64.movImm64 Reg.RAX 0x3320646e61707865UL)
        store64 Reg.RSP 0 Reg.RAX
        I(X64.movImm64 Reg.RAX 0x6b20657479622d32UL)
        store64 Reg.RSP 8 Reg.RAX
        copyQwords Reg.RSP 16 keyPtr 0 4
        I(X64.xorRegReg Reg.RAX Reg.RAX)
        store64 Reg.RSP 48 Reg.RAX
        I(movRegMem Reg.RAX noncePtr)
        store64 Reg.RSP 52 Reg.RAX
        I(movReg32MemDisp8 Reg.RAX noncePtr 8y)
        I(movMemDisp8Reg32 Reg.RSP 60y Reg.RAX)

        // Generate Poly1305 key
        I(X64.movRegReg Reg.RDI Reg.RSP)
        I(X64.addImm32 Reg.RDI 64l)
        chacha20Block Reg.RSP Reg.RDI

        // Clamp r, extract s (same as encrypt)
        load64 Reg.RAX Reg.RSP 64
        I(X64.movImm64 Reg.RCX 0x0FFFFFFC0FFFFFFFUL)
        I(andRegReg Reg.RAX Reg.RCX)
        store64 Reg.RSP 152 Reg.RAX
        load64 Reg.RAX Reg.RSP 72
        I(X64.movImm64 Reg.RCX 0x0FFFFFFC0FFFFFFCUL)
        I(andRegReg Reg.RAX Reg.RCX)
        store64 Reg.RSP 160 Reg.RAX
        load64 Reg.RAX Reg.RSP 80
        store64 Reg.RSP 168 Reg.RAX
        load64 Reg.RAX Reg.RSP 88
        store64 Reg.RSP 176 Reg.RAX

        // Zero Poly1305 accumulator
        I(X64.xorRegReg Reg.RAX Reg.RAX)
        store64 Reg.RSP 128 Reg.RAX
        store64 Reg.RSP 136 Reg.RAX
        store64 Reg.RSP 144 Reg.RAX

        // ============================================================
        // Step 2: MAC over AAD || pad || ciphertext || pad || lengths
        // (MAC ciphertext BEFORE decryption)
        // ============================================================
        I(X64.movRegReg Reg.RDI Reg.RSP)
        I(X64.addImm32 Reg.RDI 128l)
        I(X64.movRegReg Reg.R12 Reg.RSP)
        I(X64.addImm32 Reg.R12 152l)

        // AAD blocks
        load64 Reg.RSI Reg.RSP 232
        load64 Reg.R14 Reg.RSP 208
        I(X64.movRegReg Reg.R15 Reg.R14)
        I(X64.shrImm Reg.R14 4)
        poly1305Loop()
        I(andImm32 Reg.R15 15l)
        I(X64.movRegReg Reg.R14 Reg.R15)
        When (CNotZero Reg.R14) (poly1305Partial())

        // Ciphertext blocks
        load64 Reg.RSI Reg.RSP 224
        load64 Reg.R14 Reg.RSP 200
        I(X64.movRegReg Reg.R15 Reg.R14)
        I(X64.shrImm Reg.R14 4)
        poly1305Loop()
        I(andImm32 Reg.R15 15l)
        I(X64.movRegReg Reg.R14 Reg.R15)
        When (CNotZero Reg.R14) (poly1305Partial())

        // Length block
        load64 Reg.RAX Reg.RSP 208
        store64 Reg.RSP 184 Reg.RAX
        load64 Reg.RAX Reg.RSP 200
        store64 Reg.RSP 192 Reg.RAX
        I(X64.movRegReg Reg.RSI Reg.RSP)
        I(X64.addImm32 Reg.RSI 184l)
        I(X64.movRegReg Reg.RDX Reg.R12)
        I(X64.movImm32 Reg.RCX 1u)
        poly1305Block Reg.RDI Reg.RSI Reg.RDX Reg.RCX

        // Finalize → tag
        I(X64.movRegReg Reg.RSI Reg.RSP)
        I(X64.addImm32 Reg.RSI 168l)
        load64 Reg.RDX Reg.RSP 216
        poly1305Finalize Reg.RDI Reg.RSI Reg.RDX

        // ============================================================
        // Step 3: Decrypt with ChaCha20 (counter from 1)
        // ============================================================
        I(X64.movImm32 Reg.RAX 1u)
        I(movMemDisp8Reg32 Reg.RSP 48y Reg.RAX)

        load64 Reg.R12 Reg.RSP 224
        load64 Reg.R14 Reg.RSP 200

        // Full 64-byte blocks
        I(X64.movRegReg Reg.RBX Reg.R14)
        I(X64.shrImm Reg.RBX 6)
        While (CNotZero Reg.RBX) (seqList [
            I(X64.movRegReg Reg.RDI Reg.RSP)
            I(X64.addImm32 Reg.RDI 64l)
            chacha20Block Reg.RSP Reg.RDI

            Unroll 4 (fun i ->
                seqList [
                    I(movdqu_load Xmm.Xmm4 Reg.R12 (i * 16))
                    I(pxor Xmm.Xmm4 (enum<Xmm> i))
                    I(movdqu_store Reg.R12 (i * 16) Xmm.Xmm4)
                ])

            I(X64.addImm32 Reg.R12 64l)
            I(X64.subImm32 Reg.R14 64l)

            I(movReg32MemDisp8 Reg.RAX Reg.RSP 48y)
            I(X64.addImm32_32 Reg.RAX 1l)
            I(movMemDisp8Reg32 Reg.RSP 48y Reg.RAX)

            I(X64.subImm32 Reg.RBX 1l)
        ])

        // Partial block
        When (CNotZero Reg.R14) (seqList [
            I(X64.movRegReg Reg.RDI Reg.RSP)
            I(X64.addImm32 Reg.RDI 64l)
            chacha20Block Reg.RSP Reg.RDI

            I(X64.movRegReg Reg.RDI Reg.RSP)
            I(X64.addImm32 Reg.RDI 64l)
            I(X64.movRegReg Reg.RCX Reg.R14)
            While (CNotZero Reg.RCX) (seqList [
                I(movzxRegMemByte Reg.RAX Reg.R12)
                I(movzxRegMemByte Reg.RBX Reg.RDI)
                I(xorRegReg Reg.RAX Reg.RBX)
                I(movMemReg8 Reg.R12 Reg.RAX)
                I(X64.addImm32 Reg.R12 1l)
                I(X64.addImm32 Reg.RDI 1l)
                I(X64.subImm32 Reg.RCX 1l)
            ])
        ])

        // Epilogue
        I(X64.addImm32 Reg.RSP 256l)
        I(X64.pop Reg.R15)
        I(X64.pop Reg.R14)
        I(X64.pop Reg.R13)
        I(X64.pop Reg.R12)
        I(X64.pop Reg.RBP)
        I(X64.pop Reg.RBX)
    ]

// ============================================================================
// 7j. HMAC-SHA-256 / HKDF-SHA-256
// ============================================================================

/// Initialize SHA-256 state buffer (32 bytes) with IV constants
let private sha256Init (stateReg: Reg) : S =
    let iv = [|
        0xbb67ae856a09e667UL  // H1:H0
        0xa54ff53a3c6ef372UL  // H3:H2
        0x9b05688c510e527fUL  // H5:H4
        0x5be0cd191f83d9abUL  // H7:H6
    |]
    Unroll 4 (fun i ->
        let store =
            if i = 0 then I(movMemReg stateReg Reg.RAX)
            else I(movMemDisp8Reg stateReg (int8 (i * 8)) Reg.RAX)
        seqList [ I(X64.movImm64 Reg.RAX iv.[i]); store ])

/// HMAC-SHA-256: keyed hash using SHA-NI
/// outPtr (RDI): 32-byte output
/// keyPtr (RSI): key (up to 64 bytes; >64 not supported)
/// keyLen (RDX): key length in bytes (must be <= 64)
/// msgPtr (RCX): message data
/// msgLen (R8): message length in bytes
/// scratchPtr (R9): scratch area (>= 192 bytes)
///
/// Scratch layout:
///   +0:   SHA-256 state (32 bytes)
///   +32:  block buffer (64 bytes) — ipad_key, then padding blocks
///   +96:  opad_key (64 bytes) — saved for outer hash
///   +160: inner hash copy (32 bytes)
///
/// Register plan (callee-saved across sha256Block which only clobbers RAX + XMM0-11):
///   RBX = scratchPtr (base)
///   R12 = outPtr
///   R13 = msgPtr (advances through message)
///   R15 = remaining message bytes
///   RBP = original msgLen (constant, for padding length)
let hmacSha256 (outPtr: Reg) (keyPtr: Reg) (keyLen: Reg) (msgPtr: Reg) (msgLen: Reg) (scratchPtr: Reg) : S =
    // Persistent register aliases (callee-saved)
    let scratch = Reg.RBX
    let out = Reg.R12
    let curMsg = Reg.R13
    let remaining = Reg.R15
    let origMsgLen = Reg.RBP
    // Temp register aliases (caller-saved, safe between sha256Block calls)
    let tmp = Reg.RAX
    let cnt = Reg.RCX
    let dataArg = Reg.RDI  // reused as data pointer for sha256Block

    seqList [
        // Prologue: save callee-saved registers
        I(X64.push Reg.RBX)
        I(X64.push Reg.RBP)
        I(X64.push Reg.R12)
        I(X64.push Reg.R13)
        I(X64.push Reg.R15)

        // Save parameters into callee-saved registers
        I(X64.movRegReg out outPtr)          // R12 = outPtr (RDI)
        I(X64.movRegReg scratch scratchPtr)  // RBX = scratchPtr (R9)
        I(X64.movRegReg curMsg msgPtr)       // R13 = msgPtr (RCX)
        I(X64.movRegReg origMsgLen msgLen)   // RBP = msgLen (R8)
        I(X64.movRegReg remaining msgLen)    // R15 = remaining = msgLen (R8)
        // keyPtr = RSI, keyLen = RDX — consumed in Phase 1

        // ============================================================
        // Phase 1: Build ipad_key (+32) and opad_key (+96)
        // ============================================================

        // Zero both areas
        zeroBlock64 scratch 32
        zeroBlock64 scratch 96

        // Copy key bytes to block buffer (+32)
        // Use RDI as dest, RSI as source (already keyPtr), RDX as counter (already keyLen)
        I(X64.movRegReg Reg.RDI scratch)
        I(X64.addImm32 Reg.RDI 32l)
        // RSI = keyPtr, RDX = keyLen — both already set
        While (CNotZero Reg.RDX) (seqList [
            I(movzxRegMemByte tmp Reg.RSI)
            I(movMemReg8 Reg.RDI tmp)
            I(X64.addImm32 Reg.RSI 1l)
            I(X64.addImm32 Reg.RDI 1l)
            I(X64.subImm32 Reg.RDX 1l)
        ])

        // Copy block buffer to opad area: 8 qwords from +32 to +96
        copyQwords scratch 96 scratch 32 8

        // XOR block buffer (+32) with 0x3636...36 → ipad_key
        I(X64.movImm64 tmp 0x3636363636363636UL)
        Unroll 8 (fun i ->
            let off = 32 + i * 8
            seqList [
                load64 cnt scratch off
                I(xorRegReg cnt tmp)
                store64 scratch off cnt
            ])

        // XOR opad area (+96) with 0x5C5C...5C → opad_key
        I(X64.movImm64 tmp 0x5C5C5C5C5C5C5C5CUL)
        Unroll 8 (fun i ->
            let off = 96 + i * 8
            seqList [
                load64 cnt scratch off
                I(xorRegReg cnt tmp)
                store64 scratch off cnt
            ])

        // ============================================================
        // Phase 2: Inner hash = SHA-256(ipad_key || message)
        // ============================================================

        // Init SHA-256 state at [scratch + 0]
        sha256Init scratch

        // Process ipad_key block (64 bytes at scratch+32)
        I(X64.movRegReg dataArg scratch)
        I(X64.addImm32 dataArg 32l)
        sha256Block scratch dataArg

        // Process full 64-byte message blocks
        // cnt = number of full blocks = remaining >> 6
        I(X64.movRegReg cnt remaining)
        I(X64.shrImm cnt 6)
        While (CNotZero cnt) (seqList [
            sha256Block scratch curMsg
            I(X64.addImm32 curMsg 64l)
            I(X64.subImm32 remaining 64l)
            I(X64.subImm32 cnt 1l)
        ])

        // ============================================================
        // Phase 3: Finalize inner hash (padding)
        // ============================================================

        // Zero block buffer at +32
        zeroBlock64 scratch 32

        // Copy remaining message bytes to block buffer
        I(X64.movRegReg Reg.RDI scratch)
        I(X64.addImm32 Reg.RDI 32l)
        I(X64.movRegReg cnt remaining)
        While (CNotZero cnt) (seqList [
            I(movzxRegMemByte tmp curMsg)
            I(movMemReg8 Reg.RDI tmp)
            I(X64.addImm32 curMsg 1l)
            I(X64.addImm32 Reg.RDI 1l)
            I(X64.subImm32 cnt 1l)
        ])

        // Place 0x80 byte after remaining data (RDI already points there)
        I(X64.movImm32 tmp 0x80u)
        I(movMemReg8 Reg.RDI tmp)

        // Compute total inner message length in bits:
        // totalBytes = 64 (ipad_key) + origMsgLen
        // totalBits = totalBytes * 8
        // Store as big-endian uint64 (bswap)
        I(X64.movRegReg tmp origMsgLen)
        I(X64.addImm32 tmp 64l)
        I(X64.shlImm tmp 3)
        I(bswap tmp)
        // Save length in R8 (caller-saved, survives within this phase)
        I(X64.movRegReg Reg.R8 tmp)

        // If remaining < 56: one padding block; else two padding blocks
        I(X64.movImm32 cnt 56u)
        If (CBelow(remaining, cnt))
            // One block: store length at blockBuf[56] = scratch+88, then hash
            (seqList [
                store64 scratch 88 Reg.R8
                I(X64.movRegReg dataArg scratch)
                I(X64.addImm32 dataArg 32l)
                sha256Block scratch dataArg
            ])
            // Two blocks: hash first block (data + 0x80 + zeros), then second (zeros + length)
            (seqList [
                I(X64.movRegReg dataArg scratch)
                I(X64.addImm32 dataArg 32l)
                sha256Block scratch dataArg
                // Zero block buffer for second block
                zeroBlock64 scratch 32
                // Store length at blockBuf[56]
                store64 scratch 88 Reg.R8
                I(X64.movRegReg dataArg scratch)
                I(X64.addImm32 dataArg 32l)
                sha256Block scratch dataArg
            ])

        // ============================================================
        // Phase 4: Outer hash = SHA-256(opad_key || inner_hash)
        // ============================================================

        // Copy inner hash (state at +0) to +160
        copyQwords scratch 160 scratch 0 4

        // Re-init SHA-256 state
        sha256Init scratch

        // Process opad_key block (64 bytes at scratch+96)
        I(X64.movRegReg dataArg scratch)
        I(X64.addImm32 dataArg 96l)
        sha256Block scratch dataArg

        // Build outer padding block at +32:
        // inner_hash (32 bytes) + 0x80 + zeros + big-endian length
        // Total outer message = 64 (opad_key) + 32 (inner_hash) = 96 bytes
        // 96 * 8 = 768 bits; big-endian = 0x0003000000000000
        zeroBlock64 scratch 32
        copyQwords scratch 32 scratch 160 4
        // 0x80 byte at offset 32 in block buffer (absolute: scratch+64)
        // Store qword 0x80 — on LE x86 this places byte 0x80 at the right spot
        I(X64.movImm64 tmp 0x80UL)
        store64 scratch 64 tmp
        // Big-endian length at offset 56 in block buffer (absolute: scratch+88)
        I(X64.movImm64 tmp 0x0003000000000000UL)
        store64 scratch 88 tmp

        // Process final block
        I(X64.movRegReg dataArg scratch)
        I(X64.addImm32 dataArg 32l)
        sha256Block scratch dataArg

        // ============================================================
        // Phase 5: Copy result to output
        // ============================================================
        copyQwords out 0 scratch 0 4

        // Epilogue: restore callee-saved registers
        I(X64.pop Reg.R15)
        I(X64.pop Reg.R13)
        I(X64.pop Reg.R12)
        I(X64.pop Reg.RBP)
        I(X64.pop Reg.RBX)
    ]

/// HKDF-SHA-256 Extract: PRK = HMAC-SHA-256(salt, IKM)
/// prkPtr (RDI): 32-byte output PRK
/// saltPtr (RSI): salt (key for HMAC)
/// saltLen (RDX): salt length
/// ikmPtr (RCX): input keying material (message for HMAC)
/// ikmLen (R8): IKM length
/// scratchPtr (R9): scratch area (>= 192 bytes)
let hkdfExtract (prkPtr: Reg) (saltPtr: Reg) (saltLen: Reg) (ikmPtr: Reg) (ikmLen: Reg) (scratchPtr: Reg) : S =
    // HKDF-Extract is just HMAC(salt, IKM) — parameter mapping is identical
    hmacSha256 prkPtr saltPtr saltLen ikmPtr ikmLen scratchPtr

/// HKDF-SHA-256 Expand (single iteration, 32-byte output)
/// Produces T(1) = HMAC(PRK, info || 0x01)
/// okmPtr (RDI): 32-byte output
/// prkPtr (RSI): 32-byte PRK from Extract
/// infoPtr (RDX): info/context bytes
/// infoLen (RCX): info length (must be <= 63 bytes to fit in one HMAC message block)
/// scratchPtr (R8): scratch area (>= 256 bytes: 192 for HMAC + 64 for message assembly)
let hkdfExpand (okmPtr: Reg) (prkPtr: Reg) (infoPtr: Reg) (infoLen: Reg) (scratchPtr: Reg) : S =
    // We build the message "info || 0x01" at scratchPtr+192, then call hmacSha256
    // with key=PRK (32 bytes), msg=assembled message
    let msgBuf = 192  // offset in scratch for message assembly
    seqList [
        // Save parameters in caller-saved regs (they're consumed by setup)
        I(X64.push Reg.RBX)
        I(X64.push Reg.RBP)
        I(X64.push Reg.R12)
        I(X64.push Reg.R13)

        I(X64.movRegReg Reg.RBX scratchPtr)   // RBX = scratchPtr
        I(X64.movRegReg Reg.R12 okmPtr)       // R12 = outPtr
        I(X64.movRegReg Reg.R13 prkPtr)       // R13 = prkPtr
        I(X64.movRegReg Reg.RBP infoLen)      // RBP = infoLen

        // Copy info bytes to scratch+192
        I(X64.movRegReg Reg.RDI Reg.RBX)
        I(X64.addImm32 Reg.RDI (int32 msgBuf))
        // RSI = infoPtr... wait, infoPtr is RDX, need to set RSI
        I(X64.movRegReg Reg.RSI infoPtr)
        I(X64.movRegReg Reg.RCX Reg.RBP)     // RCX = count
        While (CNotZero Reg.RCX) (seqList [
            I(movzxRegMemByte Reg.RAX Reg.RSI)
            I(movMemReg8 Reg.RDI Reg.RAX)
            I(X64.addImm32 Reg.RSI 1l)
            I(X64.addImm32 Reg.RDI 1l)
            I(X64.subImm32 Reg.RCX 1l)
        ])

        // Append 0x01 byte (RDI already points past info)
        I(X64.movImm32 Reg.RAX 0x01u)
        I(movMemReg8 Reg.RDI Reg.RAX)

        // Message length = infoLen + 1
        I(X64.movRegReg Reg.R8 Reg.RBP)
        I(X64.addImm32 Reg.R8 1l)

        // Call hmacSha256(outPtr=R12, keyPtr=R13, keyLen=32, msgPtr=RBX+192, msgLen=R8, scratch=RBX)
        I(X64.movRegReg Reg.RDI Reg.R12)      // outPtr
        I(X64.movRegReg Reg.RSI Reg.R13)       // keyPtr (PRK)
        I(X64.movImm32 Reg.RDX 32u)            // keyLen = 32
        I(X64.movRegReg Reg.RCX Reg.RBX)
        I(X64.addImm32 Reg.RCX (int32 msgBuf)) // msgPtr = scratch+192
        // R8 = msgLen (already set)
        I(X64.movRegReg Reg.R9 Reg.RBX)        // scratchPtr
        hmacSha256 Reg.RDI Reg.RSI Reg.RDX Reg.RCX Reg.R8 Reg.R9

        I(X64.pop Reg.R13)
        I(X64.pop Reg.R12)
        I(X64.pop Reg.RBP)
        I(X64.pop Reg.RBX)
    ]

// ============================================================================
// 7k. X25519 / Ed25519
// ============================================================================

// Field arithmetic for Curve25519 (mod 2^255-19)
// Representation: 5 × 51-bit limbs in uint64

/// X25519 scalar multiplication (Montgomery ladder)
/// outPtr (RDI): 32-byte output (shared secret)
/// scalarPtr (RSI): 32-byte scalar (private key)
/// pointPtr (RDX): 32-byte u-coordinate (public key or basepoint)
/// scratchPtr (RCX): scratch area (>= 512 bytes)
let x25519 (outPtr: Reg) (scalarPtr: Reg) (pointPtr: Reg) (scratchPtr: Reg) : S =
    seqList [
        // 1. Decode scalar (clamp bits)
        // 2. Decode u-coordinate
        // 3. Montgomery ladder (255 iterations)
        //    - conditional swap
        //    - differential addition + doubling
        // 4. Inversion (using Fermat's little theorem: a^(p-2) mod p)
        // 5. Encode result
        Nil // Scaffold — most complex primitive, ~800 instructions
    ]

/// Ed25519 sign
let ed25519Sign (sigPtr: Reg) (msgPtr: Reg) (msgLen: Reg) (privKeyPtr: Reg) (scratchPtr: Reg) : S =
    seqList [
        // 1. Hash private key → (scalar, prefix)
        // 2. r = SHA-512(prefix || msg) mod l
        // 3. R = r*B (base point multiplication)
        // 4. S = (r + SHA-512(R || pubkey || msg) * scalar) mod l
        Nil // Scaffold
    ]

/// Ed25519 verify
let ed25519Verify (sigPtr: Reg) (msgPtr: Reg) (msgLen: Reg) (pubKeyPtr: Reg) (scratchPtr: Reg) : S =
    seqList [
        // 1. Decode R, S from signature
        // 2. h = SHA-512(R || pubkey || msg) mod l
        // 3. Check: S*B == R + h*pubkey
        Nil // Scaffold
    ]

// ============================================================================
// 7l. RDRAND/RDSEED wrappers
// ============================================================================

/// RDRAND with retry loop — result in RAX, success flag in RDX (-1=ok, 0=fail)
/// Retries up to 10 times if CF=0 (hardware not ready)
/// Uses SBB to capture CF: SBB RDX,RDX → RDX=-1 if CF=1, 0 if CF=0
/// After first success, When(CZero ok) skips further attempts
let rdrandRetry () : S =
    let ctr = Reg.RCX
    let ok = Reg.RDX
    seqList [
        I(X64.movImm32 ctr 10u)
        I(X64.xorRegReg ok ok)                // ok = 0 (not yet succeeded)
        DoWhile
            (seqList [
                When (CZero ok) (seqList [     // only try if not yet succeeded
                    I(rdrand Reg.RAX)
                    I(X64.xorRegReg ok ok)     // clear before SBB
                    I(sbbRegReg ok ok)          // ok = -1 if CF=1 (success), 0 if CF=0
                ])
                I(X64.subImm32 ctr 1)
            ])
            (CNotZero ctr)                     // loop while counter > 0
        // After: ok = -1 if any RDRAND succeeded, 0 if all 10 failed
    ]

/// RDSEED with retry loop — result in RAX, success flag in RDX (-1=ok, 0=fail)
let rdseedRetry () : S =
    let ctr = Reg.RCX
    let ok = Reg.RDX
    seqList [
        I(X64.movImm32 ctr 10u)
        I(X64.xorRegReg ok ok)
        DoWhile
            (seqList [
                When (CZero ok) (seqList [
                    I(rdseed Reg.RAX)
                    I(X64.xorRegReg ok ok)
                    I(sbbRegReg ok ok)
                ])
                I(X64.subImm32 ctr 1)
            ])
            (CNotZero ctr)
    ]
