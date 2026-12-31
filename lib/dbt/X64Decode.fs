/// Freestanding pure-F# x86_64 + SSE/SSE2 instruction decoder (`Rbt.X64ToArm64.X64Decode`).
/// Zero BCL dependencies, 100% compatible with both `rbtc --define RBT` and `.NET 10`.
module Rbt.X64ToArm64.X64Decode

// ============================================================================
// x86_64 Condition Codes (low 4 bits of Jcc/CMOVcc/SETcc opcode)
// ============================================================================

[<Literal>]
let CC_O  = 0   // OF=1
[<Literal>]
let CC_NO = 1   // OF=0
[<Literal>]
let CC_B  = 2   // CF=1 (JB/JC/JNAE)
[<Literal>]
let CC_AE = 3   // CF=0 (JAE/JNB/JNC)
[<Literal>]
let CC_E  = 4   // ZF=1 (JE/JZ)
[<Literal>]
let CC_NE = 5   // ZF=0 (JNE/JNZ)
[<Literal>]
let CC_BE = 6   // CF=1 || ZF=1 (JBE/JNA)
[<Literal>]
let CC_A  = 7   // CF=0 && ZF=0 (JA/JNBE)
[<Literal>]
let CC_S  = 8   // SF=1 (JS)
[<Literal>]
let CC_NS = 9   // SF=0 (JNS)
[<Literal>]
let CC_P  = 10  // PF=1 (JP/JPE)
[<Literal>]
let CC_NP = 11  // PF=0 (JNP/JPO)
[<Literal>]
let CC_L  = 12  // SF!=OF (JL/JNGE)
[<Literal>]
let CC_GE = 13  // SF==OF (JGE/JNL)
[<Literal>]
let CC_LE = 14  // ZF=1 || SF!=OF (JLE/JNG)
[<Literal>]
let CC_G  = 15  // ZF=0 && SF==OF (JG/JNLE)

// ============================================================================
// x86_64 GPR indices (0..15; 16..19 = AH/CH/DH/BH high 8-bit regs; -1 = None)
// ============================================================================

[<Literal>]
let REG_NONE = -1
[<Literal>]
let REG_RAX = 0
[<Literal>]
let REG_RCX = 1
[<Literal>]
let REG_RDX = 2
[<Literal>]
let REG_RBX = 3
[<Literal>]
let REG_RSP = 4
[<Literal>]
let REG_RBP = 5
[<Literal>]
let REG_RSI = 6
[<Literal>]
let REG_RDI = 7
[<Literal>]
let REG_R8  = 8
[<Literal>]
let REG_R9  = 9
[<Literal>]
let REG_R10 = 10
[<Literal>]
let REG_R11 = 11
[<Literal>]
let REG_R12 = 12
[<Literal>]
let REG_R13 = 13
[<Literal>]
let REG_R14 = 14
[<Literal>]
let REG_R15 = 15
[<Literal>]
let REG_AH  = 16
[<Literal>]
let REG_CH  = 17
[<Literal>]
let REG_DH  = 18
[<Literal>]
let REG_BH  = 19

// ============================================================================
// Operand representation (flat struct — zero heap allocation per operand)
// ============================================================================

[<Literal>]
let OP_NONE = 0
[<Literal>]
let OP_REG  = 1   // GPR (Reg = 0..19)
[<Literal>]
let OP_XMM  = 2   // XMM0..15 (Reg = 0..15)
[<Literal>]
let OP_IMM  = 3   // Immediate (Disp holds int64 value)
[<Literal>]
let OP_MEM  = 4   // [Base + Index*Scale + Disp], or [RIP + Disp] if RipRel=1

[<Struct>]
type Operand =
    { Kind: int
      Size: int     // 1, 2, 4, 8, 16 (bytes)
      Reg: int      // GPR/XMM number or Base register for OP_MEM (REG_NONE if no base)
      Index: int    // Index register for OP_MEM (REG_NONE if no index)
      Scale: int    // 1, 2, 4, 8
      RipRel: int   // 1 if RIP-relative addressing
      Disp: int64 } // Displacement (OP_MEM) or immediate value (OP_IMM)

let opNone : Operand =
    { Kind = OP_NONE; Size = 0; Reg = REG_NONE; Index = REG_NONE; Scale = 1; RipRel = 0; Disp = 0L }

let inline opReg (sz: int) (r: int) : Operand =
    { Kind = OP_REG; Size = sz; Reg = r; Index = REG_NONE; Scale = 1; RipRel = 0; Disp = 0L }

let inline opXmm (sz: int) (r: int) : Operand =
    { Kind = OP_XMM; Size = sz; Reg = r; Index = REG_NONE; Scale = 1; RipRel = 0; Disp = 0L }

let inline opImm (sz: int) (v: int64) : Operand =
    { Kind = OP_IMM; Size = sz; Reg = REG_NONE; Index = REG_NONE; Scale = 1; RipRel = 0; Disp = v }

let inline opMem (sz: int) (baseR: int) (idxR: int) (scale: int) (ripRel: int) (disp: int64) : Operand =
    { Kind = OP_MEM; Size = sz; Reg = baseR; Index = idxR; Scale = scale; RipRel = ripRel; Disp = disp }

// ============================================================================
// Opcode enumeration (integer tags for ultra-fast freestanding dispatch)
// ============================================================================

[<Literal>]
let IK_INVALID     = 0
[<Literal>]
let IK_NOP         = 1
[<Literal>]
let IK_MOV         = 2
[<Literal>]
let IK_MOVZX       = 3
[<Literal>]
let IK_MOVSX       = 4
[<Literal>]
let IK_LEA         = 5
[<Literal>]
let IK_ADD         = 6
[<Literal>]
let IK_SUB         = 7
[<Literal>]
let IK_ADC         = 8
[<Literal>]
let IK_SBB         = 9
[<Literal>]
let IK_AND         = 10
[<Literal>]
let IK_OR          = 11
[<Literal>]
let IK_XOR         = 12
[<Literal>]
let IK_NOT         = 13
[<Literal>]
let IK_NEG         = 14
[<Literal>]
let IK_INC         = 15
[<Literal>]
let IK_DEC         = 16
[<Literal>]
let IK_CMP         = 17
[<Literal>]
let IK_TEST        = 18
[<Literal>]
let IK_SHL         = 19
[<Literal>]
let IK_SHR         = 20
[<Literal>]
let IK_SAR         = 21
[<Literal>]
let IK_ROL         = 22
[<Literal>]
let IK_ROR         = 23
[<Literal>]
let IK_IMUL1       = 24
[<Literal>]
let IK_IMUL2       = 25
[<Literal>]
let IK_IMUL3       = 26
[<Literal>]
let IK_MUL         = 27
[<Literal>]
let IK_IDIV        = 28
[<Literal>]
let IK_DIV         = 29
[<Literal>]
let IK_CDQ         = 30
[<Literal>]
let IK_CQO         = 31
[<Literal>]
let IK_CDQE        = 32
[<Literal>]
let IK_CWDE        = 33
[<Literal>]
let IK_PUSH        = 34
[<Literal>]
let IK_POP         = 35
[<Literal>]
let IK_XCHG        = 36
[<Literal>]
let IK_CMOVCC      = 37
[<Literal>]
let IK_SETCC       = 38
[<Literal>]
let IK_BSWAP       = 39
[<Literal>]
let IK_BT          = 40
[<Literal>]
let IK_BSF         = 41
[<Literal>]
let IK_BSR         = 42
[<Literal>]
let IK_JMP_REL     = 43
[<Literal>]
let IK_JMP_RM      = 44
[<Literal>]
let IK_JCC_REL     = 45
[<Literal>]
let IK_CALL_REL    = 46
[<Literal>]
let IK_CALL_RM     = 47
[<Literal>]
let IK_RET         = 48
[<Literal>]
let IK_SYSCALL     = 49
[<Literal>]
let IK_INT3        = 50
// SSE / SSE2 scalar & packed
[<Literal>]
let IK_MOVSS       = 51
[<Literal>]
let IK_MOVSD       = 52
[<Literal>]
let IK_MOVAPS      = 53  // also MOVUPS / MOVAPD / MOVUPD / MOVDQA / MOVDQU
[<Literal>]
let IK_MOVD        = 54  // MOVD xmm, r/m32 or r/m32, xmm
[<Literal>]
let IK_MOVQ        = 55  // MOVQ xmm, r/m64 or r/m64, xmm or xmm, xmm
[<Literal>]
let IK_MOVLPS      = 56
[<Literal>]
let IK_MOVHPS      = 57
[<Literal>]
let IK_MOVLHPS     = 58
[<Literal>]
let IK_MOVHLPS     = 59
[<Literal>]
let IK_ADDSS       = 60
[<Literal>]
let IK_SUBSS       = 61
[<Literal>]
let IK_MULSS       = 62
[<Literal>]
let IK_DIVSS       = 63
[<Literal>]
let IK_SQRTSS      = 64
[<Literal>]
let IK_MINSS       = 65
[<Literal>]
let IK_MAXSS       = 66
[<Literal>]
let IK_ADDSD       = 67
[<Literal>]
let IK_SUBSD       = 68
[<Literal>]
let IK_MULSD       = 69
[<Literal>]
let IK_DIVSD       = 70
[<Literal>]
let IK_SQRTSD      = 71
[<Literal>]
let IK_MINSD       = 72
[<Literal>]
let IK_MAXSD       = 73
[<Literal>]
let IK_ADDPS       = 74
[<Literal>]
let IK_SUBPS       = 75
[<Literal>]
let IK_MULPS       = 76
[<Literal>]
let IK_DIVPS       = 77
[<Literal>]
let IK_SQRTPS      = 78
[<Literal>]
let IK_MINPS       = 79
[<Literal>]
let IK_MAXPS       = 80
[<Literal>]
let IK_ADDPD       = 81
[<Literal>]
let IK_SUBPD       = 82
[<Literal>]
let IK_MULPD       = 83
[<Literal>]
let IK_DIVPD       = 84
[<Literal>]
let IK_SQRTPD      = 85
[<Literal>]
let IK_MINPD       = 86
[<Literal>]
let IK_MAXPD       = 87
[<Literal>]
let IK_XORPS       = 88  // also XORPD / PXOR
[<Literal>]
let IK_ANDPS       = 89  // also ANDPD / PAND
[<Literal>]
let IK_ORPS        = 90  // also ORPD / POR
[<Literal>]
let IK_ANDNPS      = 91  // also ANDNPD / PANDN
[<Literal>]
let IK_PADDD       = 92
[<Literal>]
let IK_PSUBD       = 93
[<Literal>]
let IK_PMULLD      = 94
[<Literal>]
let IK_PCMPEQD     = 95
[<Literal>]
let IK_PCMPGTD     = 96
[<Literal>]
let IK_PSHUFD      = 97
[<Literal>]
let IK_SHUFPS      = 98
[<Literal>]
let IK_SHUFPD      = 99
[<Literal>]
let IK_UNPCKLPS    = 100
[<Literal>]
let IK_UNPCKHPS    = 101
[<Literal>]
let IK_UNPCKLPD    = 102
[<Literal>]
let IK_UNPCKHPD    = 103
[<Literal>]
let IK_UCOMISS     = 104 // also COMISS
[<Literal>]
let IK_UCOMISD     = 105 // also COMISD
[<Literal>]
let IK_CVTSI2SS    = 106
[<Literal>]
let IK_CVTSI2SD    = 107
[<Literal>]
let IK_CVTTSS2SI   = 108
[<Literal>]
let IK_CVTTSD2SI   = 109
[<Literal>]
let IK_CVTSS2SI    = 110
[<Literal>]
let IK_CVTSD2SI    = 111
[<Literal>]
let IK_CVTSS2SD    = 112
[<Literal>]
let IK_CVTSD2SS    = 113
[<Literal>]
let IK_CMPPS       = 114
[<Literal>]
let IK_CMPPD       = 115
[<Literal>]
let IK_MOVMSKPS    = 116
[<Literal>]
let IK_MOVMSKPD    = 117
[<Literal>]
let IK_PSLLD_IMM   = 118
[<Literal>]
let IK_PSRLD_IMM   = 119
[<Literal>]
let IK_PSRAD_IMM   = 120
[<Literal>]
let IK_CMPXCHG     = 121
[<Literal>]
let IK_XADD        = 122

/// Total distinct x86_64 + SSE/SSE2 instruction classes supported by the decoder & translator.
[<Literal>]
let SupportedInstructionCount = 122

[<Struct>]
type X64Insn =
    { Kind: int
      Addr: uint64    // Guest virtual address of this instruction
      Length: int     // Encoded byte length
      Cond: int       // CC_* for JCC/CMOVCC/SETCC, or imm8 predicate for SHUFPS/PSHUFD/CMPPS
      OpSize: int     // Effective operand size in bytes (1,2,4,8,16)
      Dst: Operand
      Src: Operand
      Src2: Operand } // Third operand for IMUL3 / SHUFPS / PSHUFD / CMPPS / RET imm16

let invalidInsn (addr: uint64) (len: int) : X64Insn =
    { Kind = IK_INVALID; Addr = addr; Length = len; Cond = 0; OpSize = 0
      Dst = opNone; Src = opNone; Src2 = opNone }

let inline makeInsn kind addr len cond opSz dst src src2 : X64Insn =
    { Kind = kind; Addr = addr; Length = len; Cond = cond; OpSize = opSz
      Dst = dst; Src = src; Src2 = src2 }

// ============================================================================
// Byte reading helpers
// ============================================================================

let inline private readU8 (code: byte[]) (pos: int) : int = int code.[pos]
let inline private readS8 (code: byte[]) (pos: int) : int64 = int64 (sbyte code.[pos])

let inline private readU16 (code: byte[]) (pos: int) : int =
    int code.[pos] ||| (int code.[pos + 1] <<< 8)

let inline private readS16 (code: byte[]) (pos: int) : int64 =
    int64 (int16 (readU16 code pos))

let inline private readU32 (code: byte[]) (pos: int) : uint32 =
    uint32 code.[pos]
    ||| (uint32 code.[pos + 1] <<< 8)
    ||| (uint32 code.[pos + 2] <<< 16)
    ||| (uint32 code.[pos + 3] <<< 24)

let inline private readS32 (code: byte[]) (pos: int) : int64 =
    int64 (int32 (readU32 code pos))

let inline private readU64 (code: byte[]) (pos: int) : int64 =
    let lo = int64 (readU32 code pos) &&& 0xFFFFFFFFL
    let hi = int64 (readU32 code (pos + 4))
    lo ||| (hi <<< 32)

let inline private reg8 (r: int) (hasRex: bool) =
    if not hasRex && r >= 4 && r <= 7 then REG_AH + (r - 4)
    else r

let inline private gprOp (sz: int) (r: int) (hasRex: bool) =
    if sz = 1 then opReg 1 (reg8 r hasRex) else opReg sz r

// ============================================================================
// ModRM + SIB decoder
// ============================================================================

/// Decodes ModRM (+ optional SIB + disp) starting at `code.[pos]`.
/// Returns `(regField, rmOperand, nextPos)`.
let private decodeModRm
    (code: byte[])
    (pos: int)
    (rexR: int)
    (rexX: int)
    (rexB: int)
    (hasRex: bool)
    (rmSize: int)
    (rmIsXmm: bool)
    : int * Operand * int =
    let modrm = readU8 code pos
    let modBits = (modrm >>> 6) &&& 3
    let reg = ((modrm >>> 3) &&& 7) ||| (rexR <<< 3)
    let rmRaw = modrm &&& 7
    let rmFull = rmRaw ||| (rexB <<< 3)
    let mutable p = pos + 1
    if modBits = 3 then
        let op =
            if rmIsXmm then opXmm rmSize rmFull
            else gprOp rmSize rmFull hasRex
        (reg, op, p)
    else
        let mutable baseReg = rmFull
        let mutable indexReg = REG_NONE
        let mutable scale = 1
        let mutable ripRel = 0
        let mutable disp = 0L
        if rmRaw = 4 then
            // SIB byte present
            let sib = readU8 code p
            p <- p + 1
            scale <- 1 <<< ((sib >>> 6) &&& 3)
            let idxRaw = ((sib >>> 3) &&& 7) ||| (rexX <<< 3)
            let baseRaw = (sib &&& 7) ||| (rexB <<< 3)
            indexReg <- if idxRaw = 4 then REG_NONE else idxRaw
            if modBits = 0 && (sib &&& 7) = 5 then
                baseReg <- REG_NONE
                disp <- readS32 code p
                p <- p + 4
            else
                baseReg <- baseRaw
                if modBits = 1 then
                    disp <- readS8 code p
                    p <- p + 1
                elif modBits = 2 then
                    disp <- readS32 code p
                    p <- p + 4
        elif modBits = 0 && rmRaw = 5 then
            // RIP-relative disp32
            baseReg <- REG_NONE
            ripRel <- 1
            disp <- readS32 code p
            p <- p + 4
        else
            if modBits = 1 then
                disp <- readS8 code p
                p <- p + 1
            elif modBits = 2 then
                disp <- readS32 code p
                p <- p + 4
        (reg, opMem rmSize baseReg indexReg scale ripRel disp, p)

let inline private aluKindFromGroup (g: int) =
    match g with
    | 0 -> IK_ADD | 1 -> IK_OR  | 2 -> IK_ADC | 3 -> IK_SBB
    | 4 -> IK_AND | 5 -> IK_SUB | 6 -> IK_XOR | _ -> IK_CMP

let inline private shiftKindFromGroup (g: int) =
    match g with
    | 0 -> IK_ROL | 1 -> IK_ROR | 4 -> IK_SHL | 5 -> IK_SHR | 7 -> IK_SAR
    | _ -> IK_INVALID

// ============================================================================
// Main single-instruction x86_64 decoder
// ============================================================================

/// Decode one x86_64 instruction at `code.[offset]` whose guest PC is `guestAddr`.
let decodeOne (code: byte[]) (offset: int) (guestAddr: uint64) : X64Insn =
    let lenLimit = code.Length
    if offset >= lenLimit then invalidInsn guestAddr 0
    else
        let mutable p = offset
        let mutable pfx66 = false
        let mutable pfxF2 = false
        let mutable pfxF3 = false
        let mutable hasRex = false
        let mutable rexW = 0
        let mutable rexR = 0
        let mutable rexX = 0
        let mutable rexB = 0

        // 1. Legacy prefixes
        let mutable readingPrefixes = true
        while readingPrefixes && p < lenLimit do
            let b = readU8 code p
            match b with
            | 0x66 -> pfx66 <- true; p <- p + 1
            | 0xF2 -> pfxF2 <- true; p <- p + 1
            | 0xF3 -> pfxF3 <- true; p <- p + 1
            | 0x26 | 0x2E | 0x36 | 0x3E | 0x64 | 0x65 | 0x67 | 0xF0 -> p <- p + 1
            | _ -> readingPrefixes <- false

        // 2. REX prefix (0x40..0x4F)
        if p < lenLimit then
            let b = readU8 code p
            if b >= 0x40 && b <= 0x4F then
                hasRex <- true
                rexW <- (b >>> 3) &&& 1
                rexR <- (b >>> 2) &&& 1
                rexX <- (b >>> 1) &&& 1
                rexB <- b &&& 1
                p <- p + 1

        if p >= lenLimit then invalidInsn guestAddr (p - offset)
        else
            let opSz = if rexW = 1 then 8 elif pfx66 then 2 else 4
            let immSz = if opSz = 8 then 4 else opSz
            let op = readU8 code p
            p <- p + 1

            let finish kind cond sz dst src src2 =
                makeInsn kind guestAddr (p - offset) cond sz dst src src2

            // Helper: read sign-extended immediate of `sz` bytes (1, 2, 4)
            let readImm sz =
                match sz with
                | 1 -> let v = readS8 code p in p <- p + 1; v
                | 2 -> let v = readS16 code p in p <- p + 2; v
                | 4 -> let v = readS32 code p in p <- p + 4; v
                | 8 -> let v = readU64 code p in p <- p + 8; v
                | _ -> 0L

            if op = 0x0F then
                // ============================================================
                // Two-byte (0x0F xx) and Three-byte (0x0F 38 xx) opcodes
                // ============================================================
                if p >= lenLimit then invalidInsn guestAddr (p - offset)
                else
                    let op2 = readU8 code p
                    p <- p + 1
                    match op2 with
                    // 3-byte 0x0F 38 xx (SSE4.1 PMULLD)
                    | 0x38 ->
                        let op3 = readU8 code p
                        p <- p + 1
                        if op3 = 0x40 && pfx66 then
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np
                            finish IK_PMULLD 0 16 (opXmm 16 reg) rm opNone
                        else
                            invalidInsn guestAddr (p - offset)

                    // Multi-byte NOP: 0F 1F /0
                    | 0x1F ->
                        let _, _, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_NOP 0 0 opNone opNone opNone

                    // SYSCALL: 0F 05
                    | 0x05 ->
                        finish IK_SYSCALL 0 0 opNone opNone opNone

                    // Jcc rel32: 0F 80..8F
                    | b when b >= 0x80 && b <= 0x8F ->
                        let rel = readS32 code p
                        p <- p + 4
                        finish IK_JCC_REL (b &&& 0xF) 8 (opImm 8 rel) opNone opNone

                    // CMOVcc r, r/m: 0F 40..4F
                    | b when b >= 0x40 && b <= 0x4F ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_CMOVCC (b &&& 0xF) opSz (opReg opSz reg) rm opNone

                    // SETcc r/m8: 0F 90..9F
                    | b when b >= 0x90 && b <= 0x9F ->
                        let _, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                        p <- np
                        finish IK_SETCC (b &&& 0xF) 1 rm opNone opNone

                    // MOVZX r, r/m8 (0F B6) and r, r/m16 (0F B7)
                    | 0xB6 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                        p <- np
                        finish IK_MOVZX 0 opSz (opReg opSz reg) rm opNone
                    | 0xB7 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 2 false
                        p <- np
                        finish IK_MOVZX 0 opSz (opReg opSz reg) rm opNone

                    // MOVSX r, r/m8 (0F BE) and r, r/m16 (0F BF)
                    | 0xBE ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                        p <- np
                        finish IK_MOVSX 0 opSz (opReg opSz reg) rm opNone
                    | 0xBF ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 2 false
                        p <- np
                        finish IK_MOVSX 0 opSz (opReg opSz reg) rm opNone

                    // IMUL r, r/m (0F AF)
                    | 0xAF ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_IMUL2 0 opSz (opReg opSz reg) rm opNone

                    // BSWAP r32/r64 (0F C8..CF)
                    | b when b >= 0xC8 && b <= 0xCF ->
                        let r = (b &&& 7) ||| (rexB <<< 3)
                        let sz = if rexW = 1 then 8 else 4
                        finish IK_BSWAP 0 sz (opReg sz r) opNone opNone

                    // BT r/m, r (0F A3) and BT r/m, imm8 (0F BA /4)
                    | 0xA3 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_BT 0 opSz rm (opReg opSz reg) opNone
                    | 0xBA ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        let imm = int64 (readU8 code p)
                        p <- p + 1
                        if (reg &&& 7) = 4 then finish IK_BT 0 opSz rm (opImm 1 imm) opNone
                        else invalidInsn guestAddr (p - offset)

                    // BSF (0F BC) / BSR (0F BD)
                    | 0xBC ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_BSF 0 opSz (opReg opSz reg) rm opNone
                    | 0xBD ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_BSR 0 opSz (opReg opSz reg) rm opNone

                    // CMPXCHG r/m, r (0F B0 / 0F B1) and XADD (0F C0 / 0F C1)
                    | 0xB0 | 0xB1 ->
                        let sz = if op2 = 0xB0 then 1 else opSz
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                        p <- np
                        finish IK_CMPXCHG 0 sz rm (gprOp sz reg hasRex) opNone
                    | 0xC0 | 0xC1 ->
                        let sz = if op2 = 0xC0 then 1 else opSz
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                        p <- np
                        finish IK_XADD 0 sz rm (gprOp sz reg hasRex) opNone

                    // --------------------------------------------------------
                    // SSE / SSE2 Moves
                    // --------------------------------------------------------
                    // 0F 10 / 0F 11: MOVUPS (none), MOVUPD (66), MOVSS (F3), MOVSD (F2)
                    | 0x10 ->
                        let kind, sz =
                            if pfxF3 then IK_MOVSS, 4
                            elif pfxF2 then IK_MOVSD, 8
                            else IK_MOVAPS, 16
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        finish kind 0 sz (opXmm sz reg) rm opNone
                    | 0x11 ->
                        let kind, sz =
                            if pfxF3 then IK_MOVSS, 4
                            elif pfxF2 then IK_MOVSD, 8
                            else IK_MOVAPS, 16
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        finish kind 0 sz rm (opXmm sz reg) opNone

                    // 0F 12 / 0F 13: MOVLPS / MOVHLPS
                    | 0x12 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                        p <- np
                        let kind = if rm.Kind = OP_XMM then IK_MOVHLPS else IK_MOVLPS
                        finish kind 0 8 (opXmm 16 reg) rm opNone
                    | 0x13 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                        p <- np
                        finish IK_MOVLPS 0 8 rm (opXmm 16 reg) opNone

                    // 0F 16 / 0F 17: MOVHPS / MOVLHPS
                    | 0x16 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                        p <- np
                        let kind = if rm.Kind = OP_XMM then IK_MOVLHPS else IK_MOVHPS
                        finish kind 0 8 (opXmm 16 reg) rm opNone
                    | 0x17 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                        p <- np
                        finish IK_MOVHPS 0 8 rm (opXmm 16 reg) opNone

                    // 0F 14 / 0F 15: UNPCKLPS/PD, UNPCKHPS/PD
                    | 0x14 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish (if pfx66 then IK_UNPCKLPD else IK_UNPCKLPS) 0 16 (opXmm 16 reg) rm opNone
                    | 0x15 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish (if pfx66 then IK_UNPCKHPD else IK_UNPCKHPS) 0 16 (opXmm 16 reg) rm opNone

                    // 0F 28 / 0F 29: MOVAPS / MOVAPD
                    | 0x28 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_MOVAPS 0 16 (opXmm 16 reg) rm opNone
                    | 0x29 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_MOVAPS 0 16 rm (opXmm 16 reg) opNone

                    // 0F 6F / 0F 7F: MOVDQA (66) / MOVDQU (F3)
                    | 0x6F ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_MOVAPS 0 16 (opXmm 16 reg) rm opNone
                    | 0x7F ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_MOVAPS 0 16 rm (opXmm 16 reg) opNone

                    // 0F 6E: MOVD/MOVQ xmm, r/m32 or r/m64 (66 0F 6E / REX.W 66 0F 6E)
                    | 0x6E ->
                        let sz = if rexW = 1 then 8 else 4
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                        p <- np
                        finish (if sz = 8 then IK_MOVQ else IK_MOVD) 0 sz (opXmm 16 reg) rm opNone

                    // 0F 7E: MOVD/MOVQ r/m, xmm (66) OR MOVQ xmm, xmm/m64 (F3)
                    | 0x7E ->
                        if pfxF3 then
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np
                            finish IK_MOVQ 0 8 (opXmm 16 reg) rm opNone
                        else
                            let sz = if rexW = 1 then 8 else 4
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                            p <- np
                            finish (if sz = 8 then IK_MOVQ else IK_MOVD) 0 sz rm (opXmm 16 reg) opNone

                    // 66 0F D6: MOVQ xmm/m64, xmm
                    | 0xD6 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                        p <- np
                        finish IK_MOVQ 0 8 rm (opXmm 16 reg) opNone

                    // 0F 2E / 0F 2F: UCOMISS/COMISS (none), UCOMISD/COMISD (66)
                    | 0x2E | 0x2F ->
                        let sz = if pfx66 then 8 else 4
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        finish (if pfx66 then IK_UCOMISD else IK_UCOMISS) 0 sz (opXmm sz reg) rm opNone

                    // 0F 2A: CVTSI2SS (F3), CVTSI2SD (F2)
                    | 0x2A ->
                        let intSz = if rexW = 1 then 8 else 4
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex intSz false
                        p <- np
                        let kind = if pfxF2 then IK_CVTSI2SD else IK_CVTSI2SS
                        finish kind 0 intSz (opXmm 16 reg) rm opNone

                    // 0F 2C: CVTTSS2SI (F3), CVTTSD2SI (F2)
                    | 0x2C ->
                        let intSz = if rexW = 1 then 8 else 4
                        let fpSz = if pfxF2 then 8 else 4
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex fpSz true
                        p <- np
                        let kind = if pfxF2 then IK_CVTTSD2SI else IK_CVTTSS2SI
                        finish kind 0 intSz (opReg intSz reg) rm opNone

                    // 0F 2D: CVTSS2SI (F3), CVTSD2SI (F2)
                    | 0x2D ->
                        let intSz = if rexW = 1 then 8 else 4
                        let fpSz = if pfxF2 then 8 else 4
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex fpSz true
                        p <- np
                        let kind = if pfxF2 then IK_CVTSD2SI else IK_CVTSS2SI
                        finish kind 0 intSz (opReg intSz reg) rm opNone

                    // 0F 5A: CVTSS2SD (F3), CVTSD2SS (F2)
                    | 0x5A ->
                        let fpSz = if pfxF2 then 8 else 4
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex fpSz true
                        p <- np
                        let kind = if pfxF2 then IK_CVTSD2SS else IK_CVTSS2SD
                        finish kind 0 fpSz (opXmm 16 reg) rm opNone

                    // 0F 50: MOVMSKPS (none) / MOVMSKPD (66)
                    | 0x50 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish (if pfx66 then IK_MOVMSKPD else IK_MOVMSKPS) 0 4 (opReg 4 reg) rm opNone

                    // 0F 51..5F: SQRT / AND / ANDN / OR / XOR / ADD / MUL / SUB / MIN / DIV / MAX
                    | 0x51 ->
                        let kind, sz =
                            if pfxF3 then IK_SQRTSS, 4
                            elif pfxF2 then IK_SQRTSD, 8
                            elif pfx66 then IK_SQRTPD, 16
                            else IK_SQRTPS, 16
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        finish kind 0 sz (opXmm sz reg) rm opNone
                    | 0x54 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_ANDPS 0 16 (opXmm 16 reg) rm opNone
                    | 0x55 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_ANDNPS 0 16 (opXmm 16 reg) rm opNone
                    | 0x56 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_ORPS 0 16 (opXmm 16 reg) rm opNone
                    | 0x57 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_XORPS 0 16 (opXmm 16 reg) rm opNone
                    | 0x58 ->
                        let kind, sz =
                            if pfxF3 then IK_ADDSS, 4
                            elif pfxF2 then IK_ADDSD, 8
                            elif pfx66 then IK_ADDPD, 16
                            else IK_ADDPS, 16
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        finish kind 0 sz (opXmm sz reg) rm opNone
                    | 0x59 ->
                        let kind, sz =
                            if pfxF3 then IK_MULSS, 4
                            elif pfxF2 then IK_MULSD, 8
                            elif pfx66 then IK_MULPD, 16
                            else IK_MULPS, 16
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        finish kind 0 sz (opXmm sz reg) rm opNone
                    | 0x5C ->
                        let kind, sz =
                            if pfxF3 then IK_SUBSS, 4
                            elif pfxF2 then IK_SUBSD, 8
                            elif pfx66 then IK_SUBPD, 16
                            else IK_SUBPS, 16
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        finish kind 0 sz (opXmm sz reg) rm opNone
                    | 0x5D ->
                        let kind, sz =
                            if pfxF3 then IK_MINSS, 4
                            elif pfxF2 then IK_MINSD, 8
                            elif pfx66 then IK_MINPD, 16
                            else IK_MINPS, 16
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        finish kind 0 sz (opXmm sz reg) rm opNone
                    | 0x5E ->
                        let kind, sz =
                            if pfxF3 then IK_DIVSS, 4
                            elif pfxF2 then IK_DIVSD, 8
                            elif pfx66 then IK_DIVPD, 16
                            else IK_DIVPS, 16
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        finish kind 0 sz (opXmm sz reg) rm opNone
                    | 0x5F ->
                        let kind, sz =
                            if pfxF3 then IK_MAXSS, 4
                            elif pfxF2 then IK_MAXSD, 8
                            elif pfx66 then IK_MAXPD, 16
                            else IK_MAXPS, 16
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        finish kind 0 sz (opXmm sz reg) rm opNone

                    // 0F C2: CMPPS (none) / CMPPD (66) with imm8 predicate
                    | 0xC2 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        let imm = readU8 code p
                        p <- p + 1
                        finish (if pfx66 then IK_CMPPD else IK_CMPPS) imm 16 (opXmm 16 reg) rm opNone

                    // 0F C6: SHUFPS (none) / SHUFPD (66) with imm8
                    | 0xC6 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        let imm = readU8 code p
                        p <- p + 1
                        finish (if pfx66 then IK_SHUFPD else IK_SHUFPS) imm 16 (opXmm 16 reg) rm opNone

                    // 66 0F 70: PSHUFD xmm, xmm/m128, imm8
                    | 0x70 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        let imm = readU8 code p
                        p <- p + 1
                        finish IK_PSHUFD imm 16 (opXmm 16 reg) rm opNone

                    // 66 0F 72: PSRLD (/2), PSRAD (/4), PSLLD (/6) xmm, imm8
                    | 0x72 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        let imm = readU8 code p
                        p <- p + 1
                        let kind =
                            match reg &&& 7 with
                            | 2 -> IK_PSRLD_IMM
                            | 4 -> IK_PSRAD_IMM
                            | 6 -> IK_PSLLD_IMM
                            | _ -> IK_INVALID
                        finish kind imm 16 rm (opImm 1 (int64 imm)) opNone

                    // 66 0F 76: PCMPEQD / 66 0F 66: PCMPGTD
                    | 0x76 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_PCMPEQD 0 16 (opXmm 16 reg) rm opNone
                    | 0x66 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_PCMPGTD 0 16 (opXmm 16 reg) rm opNone

                    // 66 0F DB (PAND), DF (PANDN), EB (POR), EF (PXOR), FA (PSUBD), FE (PADDD)
                    | 0xDB ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_ANDPS 0 16 (opXmm 16 reg) rm opNone
                    | 0xDF ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_ANDNPS 0 16 (opXmm 16 reg) rm opNone
                    | 0xEB ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_ORPS 0 16 (opXmm 16 reg) rm opNone
                    | 0xEF ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_XORPS 0 16 (opXmm 16 reg) rm opNone
                    | 0xFA ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_PSUBD 0 16 (opXmm 16 reg) rm opNone
                    | 0xFE ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_PADDD 0 16 (opXmm 16 reg) rm opNone

                    | _ -> invalidInsn guestAddr (p - offset)
            else
                // ============================================================
                // One-byte opcodes
                // ============================================================
                match op with
                // ALU r/m, r / r, r/m / AL/RAX, imm: 0x00..0x3D
                | b when (b &&& 0xC0) = 0x00 && (b &&& 7) <= 5 ->
                    let kind = aluKindFromGroup ((b >>> 3) &&& 7)
                    match b &&& 7 with
                    | 0 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                        p <- np
                        finish kind 0 1 rm (gprOp 1 reg hasRex) opNone
                    | 1 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish kind 0 opSz rm (opReg opSz reg) opNone
                    | 2 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                        p <- np
                        finish kind 0 1 (gprOp 1 reg hasRex) rm opNone
                    | 3 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish kind 0 opSz (opReg opSz reg) rm opNone
                    | 4 ->
                        let imm = readImm 1
                        finish kind 0 1 (opReg 1 REG_RAX) (opImm 1 imm) opNone
                    | _ -> // 5
                        let imm = readImm immSz
                        finish kind 0 opSz (opReg opSz REG_RAX) (opImm opSz imm) opNone

                // PUSH r64 (50..57) / POP r64 (58..5F)
                | b when b >= 0x50 && b <= 0x57 ->
                    let r = (b &&& 7) ||| (rexB <<< 3)
                    finish IK_PUSH 0 8 (opReg 8 r) opNone opNone
                | b when b >= 0x58 && b <= 0x5F ->
                    let r = (b &&& 7) ||| (rexB <<< 3)
                    finish IK_POP 0 8 (opReg 8 r) opNone opNone

                // MOVSXD r, r/m32 (63)
                | 0x63 ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 4 false
                    p <- np
                    finish IK_MOVSX 0 opSz (opReg opSz reg) rm opNone

                // PUSH imm32 (68) / PUSH imm8 (6A)
                | 0x68 ->
                    let imm = readImm 4
                    finish IK_PUSH 0 8 (opImm 8 imm) opNone opNone
                | 0x6A ->
                    let imm = readImm 1
                    finish IK_PUSH 0 8 (opImm 8 imm) opNone opNone

                // IMUL r, r/m, imm32 (69) / imm8 (6B)
                | 0x69 ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                    p <- np
                    let imm = readImm immSz
                    finish IK_IMUL3 0 opSz (opReg opSz reg) rm (opImm opSz imm)
                | 0x6B ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                    p <- np
                    let imm = readImm 1
                    finish IK_IMUL3 0 opSz (opReg opSz reg) rm (opImm opSz imm)

                // Jcc rel8 (70..7F)
                | b when b >= 0x70 && b <= 0x7F ->
                    let rel = readS8 code p
                    p <- p + 1
                    finish IK_JCC_REL (b &&& 0xF) 8 (opImm 8 rel) opNone opNone

                // Group 1 ALU r/m, imm (80, 81, 83)
                | 0x80 ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                    p <- np
                    let imm = readImm 1
                    finish (aluKindFromGroup (reg &&& 7)) 0 1 rm (opImm 1 imm) opNone
                | 0x81 ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                    p <- np
                    let imm = readImm immSz
                    finish (aluKindFromGroup (reg &&& 7)) 0 opSz rm (opImm opSz imm) opNone
                | 0x83 ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                    p <- np
                    let imm = readImm 1
                    finish (aluKindFromGroup (reg &&& 7)) 0 opSz rm (opImm opSz imm) opNone

                // TEST r/m, r (84, 85)
                | 0x84 ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                    p <- np
                    finish IK_TEST 0 1 rm (gprOp 1 reg hasRex) opNone
                | 0x85 ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                    p <- np
                    finish IK_TEST 0 opSz rm (opReg opSz reg) opNone

                // XCHG r/m, r (86, 87)
                | 0x86 ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                    p <- np
                    finish IK_XCHG 0 1 rm (gprOp 1 reg hasRex) opNone
                | 0x87 ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                    p <- np
                    finish IK_XCHG 0 opSz rm (opReg opSz reg) opNone

                // MOV r/m, r / r, r/m (88, 89, 8A, 8B)
                | 0x88 ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                    p <- np
                    finish IK_MOV 0 1 rm (gprOp 1 reg hasRex) opNone
                | 0x89 ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                    p <- np
                    finish IK_MOV 0 opSz rm (opReg opSz reg) opNone
                | 0x8A ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                    p <- np
                    finish IK_MOV 0 1 (gprOp 1 reg hasRex) rm opNone
                | 0x8B ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                    p <- np
                    finish IK_MOV 0 opSz (opReg opSz reg) rm opNone

                // LEA r, m (8D)
                | 0x8D ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                    p <- np
                    finish IK_LEA 0 opSz (opReg opSz reg) rm opNone

                // POP r/m64 (8F /0)
                | 0x8F ->
                    let _, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 false
                    p <- np
                    finish IK_POP 0 8 rm opNone opNone

                // NOP (90) / XCHG rAX, r (91..97)
                | 0x90 when rexB = 0 ->
                    finish IK_NOP 0 0 opNone opNone opNone
                | b when b >= 0x90 && b <= 0x97 ->
                    let r = (b &&& 7) ||| (rexB <<< 3)
                    if r = 0 then finish IK_NOP 0 0 opNone opNone opNone
                    else finish IK_XCHG 0 opSz (opReg opSz REG_RAX) (opReg opSz r) opNone

                // CWDE / CDQE (98)
                | 0x98 ->
                    if rexW = 1 then finish IK_CDQE 0 8 (opReg 8 REG_RAX) opNone opNone
                    else finish IK_CWDE 0 4 (opReg 4 REG_RAX) opNone opNone

                // CDQ / CQO (99)
                | 0x99 ->
                    if rexW = 1 then finish IK_CQO 0 8 (opReg 8 REG_RDX) (opReg 8 REG_RAX) opNone
                    else finish IK_CDQ 0 4 (opReg 4 REG_RDX) (opReg 4 REG_RAX) opNone

                // TEST AL/RAX, imm (A8, A9)
                | 0xA8 ->
                    let imm = readImm 1
                    finish IK_TEST 0 1 (opReg 1 REG_RAX) (opImm 1 imm) opNone
                | 0xA9 ->
                    let imm = readImm immSz
                    finish IK_TEST 0 opSz (opReg opSz REG_RAX) (opImm opSz imm) opNone

                // MOV r8, imm8 (B0..B7) / MOV r, imm32/64 (B8..BF)
                | b when b >= 0xB0 && b <= 0xB7 ->
                    let r = (b &&& 7) ||| (rexB <<< 3)
                    let imm = readImm 1
                    finish IK_MOV 0 1 (gprOp 1 r hasRex) (opImm 1 imm) opNone
                | b when b >= 0xB8 && b <= 0xBF ->
                    let r = (b &&& 7) ||| (rexB <<< 3)
                    let imm = readImm opSz
                    finish IK_MOV 0 opSz (opReg opSz r) (opImm opSz imm) opNone

                // Shift Group 2: C0/C1 (imm8), D0/D1 (1), D2/D3 (CL)
                | 0xC0 | 0xC1 ->
                    let sz = if op = 0xC0 then 1 else opSz
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                    p <- np
                    let imm = int64 (readU8 code p)
                    p <- p + 1
                    finish (shiftKindFromGroup (reg &&& 7)) 0 sz rm (opImm 1 imm) opNone
                | 0xD0 | 0xD1 ->
                    let sz = if op = 0xD0 then 1 else opSz
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                    p <- np
                    finish (shiftKindFromGroup (reg &&& 7)) 0 sz rm (opImm 1 1L) opNone
                | 0xD2 | 0xD3 ->
                    let sz = if op = 0xD2 then 1 else opSz
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                    p <- np
                    finish (shiftKindFromGroup (reg &&& 7)) 0 sz rm (opReg 1 REG_RCX) opNone

                // RET (C3) / RET imm16 (C2)
                | 0xC3 ->
                    finish IK_RET 0 8 (opImm 2 0L) opNone opNone
                | 0xC2 ->
                    let imm = int64 (readU16 code p)
                    p <- p + 2
                    finish IK_RET 0 8 (opImm 2 imm) opNone opNone

                // MOV r/m, imm (C6 /0, C7 /0)
                | 0xC6 ->
                    let _, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                    p <- np
                    let imm = readImm 1
                    finish IK_MOV 0 1 rm (opImm 1 imm) opNone
                | 0xC7 ->
                    let _, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                    p <- np
                    let imm = readImm immSz
                    finish IK_MOV 0 opSz rm (opImm opSz imm) opNone

                // INT3 (CC)
                | 0xCC ->
                    finish IK_INT3 0 0 opNone opNone opNone

                // CALL rel32 (E8) / JMP rel32 (E9) / JMP rel8 (EB)
                | 0xE8 ->
                    let rel = readS32 code p
                    p <- p + 4
                    finish IK_CALL_REL 0 8 (opImm 8 rel) opNone opNone
                | 0xE9 ->
                    let rel = readS32 code p
                    p <- p + 4
                    finish IK_JMP_REL 0 8 (opImm 8 rel) opNone opNone
                | 0xEB ->
                    let rel = readS8 code p
                    p <- p + 1
                    finish IK_JMP_REL 0 8 (opImm 8 rel) opNone opNone

                // Group 3: F6 (8-bit) / F7 (opSz) — TEST/NOT/NEG/MUL/IMUL/DIV/IDIV
                | 0xF6 | 0xF7 ->
                    let sz = if op = 0xF6 then 1 else opSz
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                    p <- np
                    match reg &&& 7 with
                    | 0 | 1 ->
                        let imm = readImm (if sz = 8 then 4 else sz)
                        finish IK_TEST 0 sz rm (opImm sz imm) opNone
                    | 2 -> finish IK_NOT 0 sz rm opNone opNone
                    | 3 -> finish IK_NEG 0 sz rm opNone opNone
                    | 4 -> finish IK_MUL 0 sz rm opNone opNone
                    | 5 -> finish IK_IMUL1 0 sz rm opNone opNone
                    | 6 -> finish IK_DIV 0 sz rm opNone opNone
                    | _ -> finish IK_IDIV 0 sz rm opNone opNone

                // Group 4 (FE: INC/DEC r/m8) & Group 5 (FF: INC/DEC/CALL/JMP/PUSH)
                | 0xFE ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                    p <- np
                    match reg &&& 7 with
                    | 0 -> finish IK_INC 0 1 rm opNone opNone
                    | 1 -> finish IK_DEC 0 1 rm opNone opNone
                    | _ -> invalidInsn guestAddr (p - offset)
                | 0xFF ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                    p <- np
                    match reg &&& 7 with
                    | 0 -> finish IK_INC 0 opSz rm opNone opNone
                    | 1 -> finish IK_DEC 0 opSz rm opNone opNone
                    | 2 ->
                        // CALL r/m64 always 64-bit in 64-bit mode
                        let rm64 = { rm with Size = 8 }
                        finish IK_CALL_RM 0 8 rm64 opNone opNone
                    | 4 ->
                        let rm64 = { rm with Size = 8 }
                        finish IK_JMP_RM 0 8 rm64 opNone opNone
                    | 6 ->
                        let rm64 = { rm with Size = 8 }
                        finish IK_PUSH 0 8 rm64 opNone opNone
                    | _ -> invalidInsn guestAddr (p - offset)

                | _ -> invalidInsn guestAddr (p - offset)

/// True if this instruction ends a basic block.
let inline isBlockTerminator (kind: int) : bool =
    kind = IK_JMP_REL || kind = IK_JMP_RM || kind = IK_JCC_REL ||
    kind = IK_CALL_REL || kind = IK_CALL_RM || kind = IK_RET ||
    kind = IK_SYSCALL || kind = IK_INT3 || kind = IK_INVALID

/// Decode a single basic block starting at `guestAddr` (mapped to `code.[offset]`), up to `maxInsns`.
let decodeBasicBlock (code: byte[]) (baseAddr: uint64) (guestAddr: uint64) (maxInsns: int) : X64Insn[] * int =
    let buf = Array.zeroCreate<X64Insn> maxInsns
    let mutable count = 0
    let mutable pc = guestAddr
    let mutable running = true
    while running && count < maxInsns do
        let off = int (pc - baseAddr)
        if off < 0 || off >= code.Length then
            running <- false
        else
            let insn = decodeOne code off pc
            buf.[count] <- insn
            count <- count + 1
            if insn.Length <= 0 || isBlockTerminator insn.Kind then
                running <- false
            else
                pc <- pc + uint64 insn.Length
    (buf, count)
