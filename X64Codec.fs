/// x64 instruction encoding — direct byte manipulation
module Fsc.Asm.X64Codec

open Fsc.Asm.Encoding

// ============================================================================
// Private encoding helpers
// ============================================================================

let inline private hi (r: Reg) = Reg.rexBit r
let inline private lo (r: Reg) = Reg.low3 r

/// REX.W + opcode + ModRM(mod, reg, rm) — reg=src, rm=dst (standard ALU)
let inline private rrOp op (dst: Reg) (src: Reg) =
    [| rex 1 (hi src) 0 (hi dst); op; modrm 0b11 (lo src) (lo dst) |]

/// REX.W + 0x0F + opcode + ModRM(11, reg, rm) — reg=dst, rm=src (0F-prefixed)
let inline private rr2Op op (dst: Reg) (src: Reg) =
    [| rex 1 (hi dst) 0 (hi src); 0x0Fuy; op; modrm 0b11 (lo dst) (lo src) |]

/// REX.W + opcode + ModRM(11, ext, rm) — opcode extension in Reg field
let inline private extOp op ext (r: Reg) =
    [| rex 1 0 0 (hi r); op; modrm 0b11 ext (lo r) |]

/// REX.W + opcode + ModRM(mod, reg, rm) with displacement bytes
/// When rm is RSP/R12 (low3=4), a SIB byte 0x24 is emitted (no index, base=rm)
let inline private regMemOp op md (reg: Reg) (rm: Reg) =
    if lo rm = 4 then
        [| rex 1 (hi reg) 0 (hi rm); op; modrm md (lo reg) 4; 0x24uy |]
    else
        [| rex 1 (hi reg) 0 (hi rm); op; modrm md (lo reg) (lo rm) |]

/// SETcc helper: optional REX + 0F + cc + ModRM(11, 0, rm)
let inline private setcc cc (dst: Reg) =
    if int dst >= 4 then
        [| 0x40uy ||| (if int dst >= 8 then 0x01uy else 0uy)
           0x0Fuy; cc; 0xC0uy + (byte dst &&& 7uy) |]
    else
        [| 0x0Fuy; cc; 0xC0uy + byte dst |]

/// Optional REX for 32-bit ops
let inline private optRex (r: Reg) (x: Reg) (b: Reg) =
    if int r >= 8 || int x >= 8 || int b >= 8 then
        0x40uy ||| (if int r >= 8 then 0x04uy else 0uy)
               ||| (if int x >= 8 then 0x02uy else 0uy)
               ||| (if int b >= 8 then 0x01uy else 0uy)
    else 0uy

// ============================================================================
// MOV instructions (64-bit, REX.W)
// ============================================================================

/// MOV r64, [r64+disp8]
let movRegMemDisp8 (dst: Reg) (src: Reg) (disp: int8) =
    Array.append (regMemOp 0x8Buy 0b01 dst src) [| byte disp |]

/// MOV r64, [r64+disp32]
let movRegMemDisp32 (dst: Reg) (src: Reg) (disp: int32) =
    Array.append (regMemOp 0x8Buy 0b10 dst src) (System.BitConverter.GetBytes(disp))

/// MOV [r64+disp8], r64
let movMemDisp8Reg (dst: Reg) (disp: int8) (src: Reg) =
    Array.append (regMemOp 0x89uy 0b01 src dst) [| byte disp |]

/// MOV [r64+disp32], r64
let movMemDisp32Reg (dst: Reg) (disp: int32) (src: Reg) =
    Array.append (regMemOp 0x89uy 0b10 src dst) (System.BitConverter.GetBytes(disp))

/// MOV r64, [r64]
let movRegMem (dst: Reg) (baseReg: Reg) = regMemOp 0x8Buy 0b00 dst baseReg

/// MOV [r64], r64
let movMemReg (baseReg: Reg) (src: Reg) = regMemOp 0x89uy 0b00 src baseReg

// ============================================================================
// Arithmetic (64-bit, REX.W)
// ============================================================================

/// SUB r64, r64
let subRegReg (dst: Reg) (src: Reg) = rrOp 0x29uy dst src

/// IMUL r64, r64  (2-byte opcode 0F AF, reg=dst, rm=src)
let imulRegReg (dst: Reg) (src: Reg) = rr2Op 0xAFuy dst src

/// CQO — sign-extend RAX to RDX:RAX
let cqo () = [| 0x48uy; 0x99uy |]

/// IDIV r64  (0xF7 /7)
let idivReg (divisor: Reg) = extOp 0xF7uy 7 divisor

/// MOVZX r64, r8  (2-byte opcode 0F B6)
let movzxRegByte (dst: Reg) (src: Reg) = rr2Op 0xB6uy dst src

/// LEA r64, [base + index*scale]
let leaRegSib (dst: Reg) (baseReg: Reg) (index: Reg) (scale: int) =
    let s = match scale with 1 -> 0 | 2 -> 1 | 4 -> 2 | 8 -> 3
                           | _ -> failwithf "Invalid scale %d" scale
    [| rex 1 (hi dst) (hi index) (hi baseReg)
       0x8Duy
       modrm 0b00 (lo dst) 0b100
       byte ((s <<< 6) ||| ((lo index) <<< 3) ||| lo baseReg) |]

/// LEA r64, [base + disp32]
let leaRegMemDisp32 (dst: Reg) (baseReg: Reg) (disp: int) =
    let d = System.BitConverter.GetBytes(disp)
    [| rex 1 (hi dst) 0 (hi baseReg)
       0x8Duy
       modrm 0b10 (lo dst) (lo baseReg)
       d.[0]; d.[1]; d.[2]; d.[3] |]

// ============================================================================
// Call and Jump
// ============================================================================

/// CALL r64  (optional REX + FF /2)
let callReg (target: Reg) =
    if int target >= 8 then
        [| 0x41uy; 0xFFuy; modrm 0b11 2 (lo target) |]
    else
        [| 0xFFuy; 0xD0uy + byte target |]

/// JMP r64  (optional REX + FF /4)
let jmpReg (target: Reg) =
    if int target >= 8 then
        [| 0x41uy; 0xFFuy; modrm 0b11 4 (lo target) |]
    else
        [| 0xFFuy; 0xE0uy + byte target |]

// ============================================================================
// 32-bit operand size (no REX.W)
// ============================================================================

/// MOV r32, [r64]  (load dword, zero-extends to r64)
let movReg32Mem (dst: Reg) (src: Reg) =
    let r = optRex dst (enum 0) src
    if r <> 0uy then [| r; 0x8Buy; ((byte dst &&& 7uy) <<< 3) + (byte src &&& 7uy) |]
    else [| 0x8Buy; ((byte dst &&& 7uy) <<< 3) + byte src |]

/// MOV r32, [r64+disp8]
let movReg32MemDisp8 (dst: Reg) (src: Reg) (disp: int8) =
    let r = optRex dst (enum 0) src
    if r <> 0uy then [| r; 0x8Buy; 0x40uy + ((byte dst &&& 7uy) <<< 3) + (byte src &&& 7uy); byte disp |]
    else [| 0x8Buy; 0x40uy + ((byte dst &&& 7uy) <<< 3) + byte src; byte disp |]

/// MOV [r64], r8  (store byte)
let movMemReg8 (dst: Reg) (src: Reg) =
    let needsRex = int dst >= 8 || int src >= 4
    if needsRex then
        let r = 0x40uy ||| (if int src >= 8 then 0x04uy else 0uy) ||| (if int dst >= 8 then 0x01uy else 0uy)
        [| r; 0x88uy; ((byte src &&& 7uy) <<< 3) + (byte dst &&& 7uy) |]
    else
        [| 0x88uy; ((byte src &&& 7uy) <<< 3) + byte dst |]

/// MOV [r64], r32  (store dword)
let movMemReg32 (dst: Reg) (src: Reg) =
    let r = optRex src (enum 0) dst
    if r <> 0uy then [| r; 0x89uy; ((byte src &&& 7uy) <<< 3) + (byte dst &&& 7uy) |]
    else [| 0x89uy; ((byte src &&& 7uy) <<< 3) + byte dst |]

/// MOVZX r64, byte [r64]
let movzxRegMemByte (dst: Reg) (src: Reg) =
    [| 0x48uy ||| (if int dst >= 8 then 0x04uy else 0uy) ||| (if int src >= 8 then 0x01uy else 0uy)
       0x0Fuy; 0xB6uy; ((byte dst &&& 7uy) <<< 3) + (byte src &&& 7uy) |]

/// MOVZX r64, word [r64]
let movzxRegMemWord (dst: Reg) (src: Reg) =
    [| 0x48uy ||| (if int dst >= 8 then 0x04uy else 0uy) ||| (if int src >= 8 then 0x01uy else 0uy)
       0x0Fuy; 0xB7uy; ((byte dst &&& 7uy) <<< 3) + (byte src &&& 7uy) |]

/// MOV [r64], r16  (store word)
let movMemReg16 (dst: Reg) (src: Reg) =
    let r = optRex src (enum 0) dst
    if r <> 0uy then [| 0x66uy; r; 0x89uy; ((byte src &&& 7uy) <<< 3) + (byte dst &&& 7uy) |]
    else [| 0x66uy; 0x89uy; ((byte src &&& 7uy) <<< 3) + byte dst |]

// ============================================================================
// Memory operand with ADD
// ============================================================================

/// ADD r64, [r64+disp8]
let addRegMemDisp8 (dst: Reg) (src: Reg) (disp: int8) =
    [| 0x48uy ||| (if int dst >= 8 then 0x04uy else 0uy) ||| (if int src >= 8 then 0x01uy else 0uy)
       0x03uy; 0x40uy + ((byte dst &&& 7uy) <<< 3) + (byte src &&& 7uy); byte disp |]

// ============================================================================
// SETcc instructions
// ============================================================================

let sete  (dst: Reg) = setcc 0x94uy dst
let setne (dst: Reg) = setcc 0x95uy dst
let setl  (dst: Reg) = setcc 0x9Cuy dst
let setle (dst: Reg) = setcc 0x9Euy dst
let setg  (dst: Reg) = setcc 0x9Fuy dst
let setge (dst: Reg) = setcc 0x9Duy dst

// ============================================================================
// Miscellaneous
// ============================================================================

/// MFENCE
let mfence () = [| 0x0Fuy; 0xAEuy; 0xF0uy |]

/// IN AL, DX — read byte from port in DX
let inAlDx () = [| 0xECuy |]

/// IN AX, DX — read word from port in DX (needs 0x66 prefix)
let inAxDx () = [| 0x66uy; 0xEDuy |]

/// IN EAX, DX — read dword from port in DX
let inEaxDx () = [| 0xEDuy |]

/// OUT DX, AL — write byte to port in DX
let outDxAl () = [| 0xEEuy |]

/// OUT DX, AX — write word to port in DX (needs 0x66 prefix)
let outDxAx () = [| 0x66uy; 0xEFuy |]

/// OUT DX, EAX — write dword to port in DX
let outDxEax () = [| 0xEFuy |]

/// HLT — halt processor
let hlt () = [| 0xF4uy |]

/// STI — enable interrupts
let sti () = [| 0xFBuy |]

/// CLI — disable interrupts
let cli () = [| 0xFAuy |]

/// PAUSE — spin-loop hint
let pause () = [| 0xF3uy; 0x90uy |]

/// RDTSC — read time-stamp counter into EDX:EAX
let rdtsc () = [| 0x0Fuy; 0x31uy |]

/// LIDT [RAX] — load interrupt descriptor table register
let lidt () = [| 0x0Fuy; 0x01uy; 0x18uy |]

/// MOV RAX, CS — read code segment selector
let readCS () = [| 0x48uy; 0x8Cuy; 0xC8uy |]

/// XCHG [RCX], RAX — atomic exchange (REX.W 0x87 ModRM=01/000/001)
let xchgRcxMemRax () = [| 0x48uy; 0x87uy; 0x01uy |]

/// MOV RAX, CR3 — read page table base register
let readCR3 () = [| 0x0Fuy; 0x20uy; 0xD8uy |]

/// MOV r32, [r64+r64]  (SIB, zero-extends to r64)
let movReg32MemSib (dst: Reg) (baseReg: Reg) (index: Reg) =
    let r = optRex dst index baseReg
    if r <> 0uy then
        [| r; 0x8Buy; 0x04uy + ((byte dst &&& 7uy) <<< 3)
           ((byte index &&& 7uy) <<< 3) + (byte baseReg &&& 7uy) |]
    else
        [| 0x8Buy; 0x04uy + ((byte dst &&& 7uy) <<< 3)
           ((byte index &&& 7uy) <<< 3) + (byte baseReg &&& 7uy) |]

/// MOVSXD r64, [r64+r64]  (sign-extend dword, SIB)
let movsxdRegMemSib (dst: Reg) (baseReg: Reg) (index: Reg) =
    [| 0x48uy ||| (if int dst >= 8 then 0x04uy else 0uy)
               ||| (if int index >= 8 then 0x02uy else 0uy)
               ||| (if int baseReg >= 8 then 0x01uy else 0uy)
       0x63uy; 0x04uy + ((byte dst &&& 7uy) <<< 3)
       ((byte index &&& 7uy) <<< 3) + (byte baseReg &&& 7uy) |]

// ============================================================================
// Bitwise operations (64-bit, REX.W)
// ============================================================================

let andRegReg (dst: Reg) (src: Reg) = rrOp 0x21uy dst src
let orRegReg  (dst: Reg) (src: Reg) = rrOp 0x09uy dst src
let xorRegReg (dst: Reg) (src: Reg) = rrOp 0x31uy dst src
let testRegReg (left: Reg) (right: Reg) = rrOp 0x85uy left right

/// AND r64, imm32  (0x81 /4)
let andImm32 (dst: Reg) (imm: int32) =
    Array.append (extOp 0x81uy 4 dst) (System.BitConverter.GetBytes(imm))

// ============================================================================
// Shift operations (64-bit, REX.W)
// ============================================================================

/// SHL r64, CL  (0xD3 /4)
let shlRegCl (dst: Reg) = extOp 0xD3uy 4 dst

/// SHR r64, CL  (0xD3 /5)
let shrRegCl (dst: Reg) = extOp 0xD3uy 5 dst

/// SHL r64, imm8  (0xC1 /4)
let shlRegImm8 (dst: Reg) (imm: byte) =
    Array.append (extOp 0xC1uy 4 dst) [| imm |]

/// SAR r64, CL  (0xD3 /7) — arithmetic shift right (sign-extending)
let sarRegCl (dst: Reg) = extOp 0xD3uy 7 dst

/// SHR r64, imm8  (0xC1 /5)
let shrRegImm8 (dst: Reg) (imm: byte) =
    Array.append (extOp 0xC1uy 5 dst) [| imm |]

// ============================================================================
// 32-bit ALU operations (no REX.W — operand size defaults to 32-bit)
// ============================================================================

/// 32-bit register-register op helper (like rrOp but with optRex instead of REX.W)
let inline private rrOp32 op (dst: Reg) (src: Reg) =
    let r = optRex src (enum 0) dst
    if r <> 0uy then [| r; op; modrm 0b11 (lo src) (lo dst) |]
    else [| op; modrm 0b11 (lo src) (lo dst) |]

/// 32-bit opcode extension helper (like extOp but without REX.W)
let inline private extOp32 op ext (r: Reg) =
    let rx = optRex (enum 0) (enum 0) r
    if rx <> 0uy then [| rx; op; modrm 0b11 ext (lo r) |]
    else [| op; modrm 0b11 ext (lo r) |]

/// 32-bit 0F-prefixed register-register op helper (like rr2Op but without REX.W)
let inline private rr2Op32 op (dst: Reg) (src: Reg) =
    let r = optRex dst (enum 0) src
    if r <> 0uy then [| r; 0x0Fuy; op; modrm 0b11 (lo dst) (lo src) |]
    else [| 0x0Fuy; op; modrm 0b11 (lo dst) (lo src) |]

/// SUB r32, r32
let subRegReg32 (dst: Reg) (src: Reg) = rrOp32 0x29uy dst src

/// IMUL r32, r32  (2-byte opcode 0F AF)
let imulRegReg32 (dst: Reg) (src: Reg) = rr2Op32 0xAFuy dst src

/// AND r32, r32
let andRegReg32 (dst: Reg) (src: Reg) = rrOp32 0x21uy dst src

/// OR r32, r32
let orRegReg32 (dst: Reg) (src: Reg) = rrOp32 0x09uy dst src

/// XOR r32, r32
let xorRegReg32 (dst: Reg) (src: Reg) = rrOp32 0x31uy dst src

/// SHL r32, CL  (0xD3 /4, 32-bit)
let shlRegCl32 (dst: Reg) = extOp32 0xD3uy 4 dst

/// SHR r32, CL  (0xD3 /5, 32-bit, logical)
let shrRegCl32 (dst: Reg) = extOp32 0xD3uy 5 dst

/// SAR r32, CL  (0xD3 /7, 32-bit, arithmetic)
let sarRegCl32 (dst: Reg) = extOp32 0xD3uy 7 dst

/// CMP r32, r32
let cmpRegReg32 (dst: Reg) (src: Reg) = rrOp32 0x39uy dst src

// ============================================================================
// SSE2 instructions (for float intrinsics)
// ============================================================================

/// XMM registers (only xmm0/xmm1 used as scratch)
type Xmm = Xmm0 = 0 | Xmm1 = 1

/// MOVQ xmm, r64 — Move GP register bits to XMM (66 REX.W 0F 6E /r)
let movqXmmReg (xmm: Xmm) (src: Reg) : byte[] =
    [| 0x66uy; rex 1 (int xmm >>> 3) 0 (hi src); 0x0Fuy; 0x6Euy;
       modrm 0b11 (int xmm &&& 7) (lo src) |]

/// MOVQ r64, xmm — Move XMM bits to GP register (66 REX.W 0F 7E /r)
let movqRegXmm (dst: Reg) (xmm: Xmm) : byte[] =
    [| 0x66uy; rex 1 (int xmm >>> 3) 0 (hi dst); 0x0Fuy; 0x7Euy;
       modrm 0b11 (int xmm &&& 7) (lo dst) |]

/// SQRTSD xmm0, xmm0 — Square root of double (F2 0F 51 C0)
let sqrtsdXmm0 () : byte[] =
    [| 0xF2uy; 0x0Fuy; 0x51uy; 0xC0uy |]

/// CVTSI2SD xmm, r64 — Convert int64 to double (F2 REX.W 0F 2A /r)
let cvtsi2sdXmmReg (xmm: Xmm) (src: Reg) : byte[] =
    [| 0xF2uy; rex 1 (int xmm >>> 3) 0 (hi src); 0x0Fuy; 0x2Auy;
       modrm 0b11 (int xmm &&& 7) (lo src) |]

/// MOVSD xmm1, xmm0 — Move between XMM regs (F2 0F 10 C8 = movsd xmm1, xmm0)
let movsdXmm1Xmm0 () : byte[] =
    [| 0xF2uy; 0x0Fuy; 0x10uy; 0xC8uy |]

/// ADDSD xmm0, xmm1 — Add double (F2 0F 58 C1)
let addsdXmm0Xmm1 () : byte[] =
    [| 0xF2uy; 0x0Fuy; 0x58uy; 0xC1uy |]

/// SUBSD xmm0, xmm1 — Subtract double (F2 0F 5C C1)
let subsdXmm0Xmm1 () : byte[] =
    [| 0xF2uy; 0x0Fuy; 0x5Cuy; 0xC1uy |]

/// MULSD xmm0, xmm1 — Multiply double (F2 0F 59 C1)
let mulsdXmm0Xmm1 () : byte[] =
    [| 0xF2uy; 0x0Fuy; 0x59uy; 0xC1uy |]

/// DIVSD xmm0, xmm1 — Divide double (F2 0F 5E C1)
let divsdXmm0Xmm1 () : byte[] =
    [| 0xF2uy; 0x0Fuy; 0x5Euy; 0xC1uy |]

/// UCOMISD xmm0, xmm1 — Unordered compare double (66 0F 2E C1)
let ucomisd () : byte[] =
    [| 0x66uy; 0x0Fuy; 0x2Euy; 0xC1uy |]

/// CVTTSD2SI r64, xmm0 — Truncate double to int64 (F2 REX.W 0F 2C /r)
let cvttsd2siRegXmm (dst: Reg) (xmm: Xmm) : byte[] =
    [| 0xF2uy; rex 1 (hi dst) 0 (int xmm >>> 3); 0x0Fuy; 0x2Cuy;
       modrm 0b11 (lo dst) (int xmm &&& 7) |]

/// XORPD xmm0, xmm0 — Zero xmm0 (66 0F 57 C0)
let xorpdXmm0 () : byte[] =
    [| 0x66uy; 0x0Fuy; 0x57uy; 0xC0uy |]

/// SUBSD xmm0, xmm1 but with xmm1 holding the value — Negate: 0 - x
/// (Use xorpd xmm0,xmm0 then subsd xmm0,xmm1)

/// SETcc instructions for unsigned comparisons (used after UCOMISD)
let seta (dst: Reg) = setcc 0x97uy dst   // above (CF=0 and ZF=0)
let setae (dst: Reg) = setcc 0x93uy dst  // above or equal (CF=0)
let setb (dst: Reg) = setcc 0x92uy dst   // below (CF=1)
let setbe (dst: Reg) = setcc 0x96uy dst  // below or equal (CF=1 or ZF=1)
