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

[<Literal>]
let ADDR_NORMAL = 0
[<Literal>]
let ADDR_RIPREL = 1
[<Literal>]
let ADDR_GS     = 2
[<Literal>]
let ADDR_FS     = 3

[<Struct>]
type Operand =
    { Kind: int
      Size: int     // 1, 2, 4, 8, 16 (bytes)
      Reg: int      // GPR/XMM number or Base register for OP_MEM (REG_NONE if no base)
      Index: int    // Index register for OP_MEM (REG_NONE if no index)
      Scale: int    // 1, 2, 4, 8
      RipRel: int   // ADDR_NORMAL (0), ADDR_RIPREL (1), ADDR_GS (2), ADDR_FS (3)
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
[<Literal>]
let IK_LEAVE       = 123
[<Literal>]
let IK_MOVS        = 124
[<Literal>]
let IK_REP_MOVS    = 125
[<Literal>]
let IK_STOS        = 126
[<Literal>]
let IK_REP_STOS    = 127
[<Literal>]
let IK_SHLD        = 128
[<Literal>]
let IK_SHRD        = 129
[<Literal>]
let IK_CPUID       = 130
[<Literal>]
let IK_RDTSC       = 131
[<Literal>]
let IK_RDTSCP      = 132
[<Literal>]
let IK_XGETBV      = 133
[<Literal>]
let IK_UD2         = 134
[<Literal>]
let IK_INT_IMM     = 135
[<Literal>]
let IK_FENCE       = 136
[<Literal>]
let IK_LDMXCSR     = 137
[<Literal>]
let IK_STMXCSR     = 138
[<Literal>]
let IK_CLD         = 139
[<Literal>]
let IK_STD         = 140
[<Literal>]
let IK_CLC         = 141
[<Literal>]
let IK_STC         = 142
[<Literal>]
let IK_CMC         = 143
[<Literal>]
let IK_PUSHFQ      = 144
[<Literal>]
let IK_POPFQ       = 145
[<Literal>]
let IK_LAHF        = 146
[<Literal>]
let IK_SAHF        = 147
[<Literal>]
let IK_CMPS        = 148
[<Literal>]
let IK_REP_CMPS    = 149 // Cond=1 for REPE (F3), 0 for REPNE (F2)
[<Literal>]
let IK_SCAS        = 150
[<Literal>]
let IK_REP_SCAS    = 151 // Cond=1 for REPE (F3), 0 for REPNE (F2)
[<Literal>]
let IK_LODS        = 152
[<Literal>]
let IK_REP_LODS    = 153
[<Literal>]
let IK_BTS         = 154
[<Literal>]
let IK_BTR         = 155
[<Literal>]
let IK_BTC         = 156
[<Literal>]
let IK_TZCNT       = 157
[<Literal>]
let IK_LZCNT       = 158
[<Literal>]
let IK_POPCNT      = 159
[<Literal>]
let IK_CMPXCHG8B   = 160 // OpSize=8 (8B) or 16 (16B)
[<Literal>]
let IK_JRCXZ       = 161
[<Literal>]
let IK_LOOP        = 162 // Cond: 0=LOOPNE(E0), 1=LOOPE(E1), 2=LOOP(E2)
[<Literal>]
let IK_CBW         = 163
[<Literal>]
let IK_CWD         = 164
[<Literal>]
let IK_MOV_FROM_SEG = 165 // Cond=sreg (0=ES,1=CS,2=SS,3=DS,4=FS,5=GS)
// Extended SSE2 / SSSE3 / SSE4.1
[<Literal>]
let IK_PMOVMSKB    = 166
[<Literal>]
let IK_PCMPEQB     = 167
[<Literal>]
let IK_PCMPEQW     = 168
[<Literal>]
let IK_PCMPEQQ     = 169
[<Literal>]
let IK_PCMPGTB     = 170
[<Literal>]
let IK_PCMPGTW     = 171
[<Literal>]
let IK_PADDB       = 172
[<Literal>]
let IK_PADDW       = 173
[<Literal>]
let IK_PADDQ       = 174
[<Literal>]
let IK_PSUBB       = 175
[<Literal>]
let IK_PSUBW       = 176
[<Literal>]
let IK_PSUBQ       = 177
[<Literal>]
let IK_PADDUSB     = 178
[<Literal>]
let IK_PADDUSW     = 179
[<Literal>]
let IK_PADDSB      = 180
[<Literal>]
let IK_PADDSW      = 181
[<Literal>]
let IK_PSUBUSB     = 182
[<Literal>]
let IK_PSUBUSW     = 183
[<Literal>]
let IK_PSUBSB      = 184
[<Literal>]
let IK_PSUBSW      = 185
[<Literal>]
let IK_PUNPCKLBW   = 186
[<Literal>]
let IK_PUNPCKLWD   = 187
[<Literal>]
let IK_PUNPCKHBW   = 188
[<Literal>]
let IK_PUNPCKHWD   = 189
[<Literal>]
let IK_PACKUSWB    = 190
[<Literal>]
let IK_PACKSSWB    = 191
[<Literal>]
let IK_PACKSSDW    = 192
[<Literal>]
let IK_PACKUSDW    = 193
[<Literal>]
let IK_PMULLW      = 194
[<Literal>]
let IK_PMULHW      = 195
[<Literal>]
let IK_PMULHUW     = 196
[<Literal>]
let IK_PMULUDQ     = 197
[<Literal>]
let IK_PMADDWD     = 198
[<Literal>]
let IK_PSLLW_IMM   = 199
[<Literal>]
let IK_PSRLW_IMM   = 200
[<Literal>]
let IK_PSRAW_IMM   = 201
[<Literal>]
let IK_PSLLQ_IMM   = 202
[<Literal>]
let IK_PSRLQ_IMM   = 203
[<Literal>]
let IK_PSLLDQ      = 204
[<Literal>]
let IK_PSRLDQ      = 205
[<Literal>]
let IK_PSLLW_REG   = 206
[<Literal>]
let IK_PSLLD_REG   = 207
[<Literal>]
let IK_PSLLQ_REG   = 208
[<Literal>]
let IK_PSRLW_REG   = 209
[<Literal>]
let IK_PSRLD_REG   = 210
[<Literal>]
let IK_PSRLQ_REG   = 211
[<Literal>]
let IK_PSRAW_REG   = 212
[<Literal>]
let IK_PSRAD_REG   = 213
[<Literal>]
let IK_PSHUFB      = 214
[<Literal>]
let IK_PSHUFLW     = 215
[<Literal>]
let IK_PSHUFHW     = 216
[<Literal>]
let IK_PALIGNR     = 217
[<Literal>]
let IK_PMINUB      = 218
[<Literal>]
let IK_PMAXUB      = 219
[<Literal>]
let IK_PMINSW      = 220
[<Literal>]
let IK_PMAXSW      = 221
[<Literal>]
let IK_PMINSB      = 222
[<Literal>]
let IK_PMAXSB      = 223
[<Literal>]
let IK_PMINSD      = 224
[<Literal>]
let IK_PMAXSD      = 225
[<Literal>]
let IK_PMINUW      = 226
[<Literal>]
let IK_PMAXUW      = 227
[<Literal>]
let IK_PMINUD      = 228
[<Literal>]
let IK_PMAXUD      = 229
[<Literal>]
let IK_PAVGB       = 230
[<Literal>]
let IK_PAVGW       = 231
[<Literal>]
let IK_PSADBW      = 232
[<Literal>]
let IK_PINSR       = 233 // OpSize=1,2,4,8; Cond=imm8
[<Literal>]
let IK_PEXTR       = 234 // OpSize=1,2,4,8; Cond=imm8
[<Literal>]
let IK_PTEST       = 235
[<Literal>]
let IK_PMOVZX      = 236 // Cond = (srcElemSz << 4) | dstElemSz
[<Literal>]
let IK_PMOVSX      = 237 // Cond = (srcElemSz << 4) | dstElemSz
[<Literal>]
let IK_PBLENDVB    = 238
[<Literal>]
let IK_MOVDDUP     = 239
[<Literal>]
let IK_MOVSLDUP    = 240
[<Literal>]
let IK_MOVSHDUP    = 241
[<Literal>]
let IK_CMPSS       = 242
[<Literal>]
let IK_CMPSD       = 243
[<Literal>]
let IK_CVTDQ2PS    = 244
[<Literal>]
let IK_CVTPS2DQ    = 245
[<Literal>]
let IK_CVTTPS2DQ   = 246
[<Literal>]
let IK_CVTDQ2PD    = 247
[<Literal>]
let IK_CVTPD2DQ    = 248
[<Literal>]
let IK_CVTTPD2DQ   = 249
[<Literal>]
let IK_CVTPS2PD    = 250
[<Literal>]
let IK_CVTPD2PS    = 251
[<Literal>]
let IK_ROUNDSS     = 252
[<Literal>]
let IK_ROUNDSD     = 253
[<Literal>]
let IK_IRETQ       = 254
[<Literal>]
let IK_PMULHRSW    = 255
[<Literal>]
let IK_PMADDUBSW   = 256
[<Literal>]
let IK_PHADDW      = 257
[<Literal>]
let IK_PHADDD      = 258
[<Literal>]
let IK_PHADDSW     = 259
[<Literal>]
let IK_PHSUBW      = 260
[<Literal>]
let IK_PHSUBD      = 261
[<Literal>]
let IK_PHSUBSW     = 262
[<Literal>]
let IK_PABSB       = 263
[<Literal>]
let IK_PABSW       = 264
[<Literal>]
let IK_PABSD       = 265
[<Literal>]
let IK_PSIGNB      = 266
[<Literal>]
let IK_PSIGNW      = 267
[<Literal>]
let IK_PSIGND      = 268
[<Literal>]
let IK_FLDCW       = 269
[<Literal>]
let IK_FNSTCW      = 270
[<Literal>]
let IK_FNSTSW      = 271
[<Literal>]
let IK_FNINIT      = 272
[<Literal>]
let IK_FXSAVE      = 273
[<Literal>]
let IK_FXRSTOR     = 274
[<Literal>]
let IK_BLENDPS     = 275
[<Literal>]
let IK_BLENDPD     = 276
[<Literal>]
let IK_PBLENDW     = 277
[<Literal>]
let IK_INSERTPS    = 278
[<Literal>]
let IK_MOV_TO_SEG  = 279

/// Total distinct x86_64 + SSE/SSE2/SSSE3/SSE4.1 instruction classes supported by the decoder & translator.
[<Literal>]
let SupportedInstructionCount = 279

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
        let mutable segMode = ADDR_NORMAL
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
            | 0x65 -> segMode <- ADDR_GS; p <- p + 1
            | 0x64 -> segMode <- ADDR_FS; p <- p + 1
            | 0x26 | 0x2E | 0x36 | 0x3E | 0x67 | 0xF0 -> p <- p + 1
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

            let applySeg (o: Operand) : Operand =
                if segMode <> ADDR_NORMAL && o.Kind = OP_MEM && o.RipRel = ADDR_NORMAL then
                    { o with RipRel = segMode }
                else o

            let finish kind cond sz dst src src2 =
                makeInsn kind guestAddr (p - offset) cond sz (applySeg dst) (applySeg src) (applySeg src2)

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
                    // 3-byte 0x0F 38 xx (SSSE3 / SSE4.1)
                    | 0x38 ->
                        let op3 = readU8 code p
                        p <- p + 1
                        match op3 with
                        | 0x00 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PSHUFB 0 16 (opXmm 16 reg) rm opNone
                        | 0x01 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PHADDW 0 16 (opXmm 16 reg) rm opNone
                        | 0x02 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PHADDD 0 16 (opXmm 16 reg) rm opNone
                        | 0x03 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PHADDSW 0 16 (opXmm 16 reg) rm opNone
                        | 0x04 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PMADDUBSW 0 16 (opXmm 16 reg) rm opNone
                        | 0x05 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PHSUBW 0 16 (opXmm 16 reg) rm opNone
                        | 0x06 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PHSUBD 0 16 (opXmm 16 reg) rm opNone
                        | 0x07 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PHSUBSW 0 16 (opXmm 16 reg) rm opNone
                        | 0x08 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PSIGNB 0 16 (opXmm 16 reg) rm opNone
                        | 0x09 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PSIGNW 0 16 (opXmm 16 reg) rm opNone
                        | 0x0A when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PSIGND 0 16 (opXmm 16 reg) rm opNone
                        | 0x0B when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PMULHRSW 0 16 (opXmm 16 reg) rm opNone
                        | 0x10 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PBLENDVB 0 16 (opXmm 16 reg) rm opNone
                        | 0x17 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PTEST 0 16 (opXmm 16 reg) rm opNone
                        | 0x1C when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PABSB 0 16 (opXmm 16 reg) rm opNone
                        | 0x1D when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PABSW 0 16 (opXmm 16 reg) rm opNone
                        | 0x1E when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PABSD 0 16 (opXmm 16 reg) rm opNone
                        | 0x20 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np; finish IK_PMOVSX 0x12 16 (opXmm 16 reg) rm opNone
                        | 0x21 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 4 true
                            p <- np; finish IK_PMOVSX 0x14 16 (opXmm 16 reg) rm opNone
                        | 0x22 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 2 true
                            p <- np; finish IK_PMOVSX 0x18 16 (opXmm 16 reg) rm opNone
                        | 0x23 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np; finish IK_PMOVSX 0x24 16 (opXmm 16 reg) rm opNone
                        | 0x24 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 4 true
                            p <- np; finish IK_PMOVSX 0x28 16 (opXmm 16 reg) rm opNone
                        | 0x25 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np; finish IK_PMOVSX 0x48 16 (opXmm 16 reg) rm opNone
                        | 0x29 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PCMPEQQ 0 16 (opXmm 16 reg) rm opNone
                        | 0x2B when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PACKUSDW 0 16 (opXmm 16 reg) rm opNone
                        | 0x30 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np; finish IK_PMOVZX 0x12 16 (opXmm 16 reg) rm opNone
                        | 0x31 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 4 true
                            p <- np; finish IK_PMOVZX 0x14 16 (opXmm 16 reg) rm opNone
                        | 0x32 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 2 true
                            p <- np; finish IK_PMOVZX 0x18 16 (opXmm 16 reg) rm opNone
                        | 0x33 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np; finish IK_PMOVZX 0x24 16 (opXmm 16 reg) rm opNone
                        | 0x34 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 4 true
                            p <- np; finish IK_PMOVZX 0x28 16 (opXmm 16 reg) rm opNone
                        | 0x35 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np; finish IK_PMOVZX 0x48 16 (opXmm 16 reg) rm opNone
                        | 0x38 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PMINSB 0 16 (opXmm 16 reg) rm opNone
                        | 0x39 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PMINSD 0 16 (opXmm 16 reg) rm opNone
                        | 0x3A when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PMINUW 0 16 (opXmm 16 reg) rm opNone
                        | 0x3B when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PMINUD 0 16 (opXmm 16 reg) rm opNone
                        | 0x3C when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PMAXSB 0 16 (opXmm 16 reg) rm opNone
                        | 0x3D when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PMAXSD 0 16 (opXmm 16 reg) rm opNone
                        | 0x3E when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PMAXUW 0 16 (opXmm 16 reg) rm opNone
                        | 0x3F when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PMAXUD 0 16 (opXmm 16 reg) rm opNone
                        | 0x40 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_PMULLD 0 16 (opXmm 16 reg) rm opNone
                        | _ -> invalidInsn guestAddr (p - offset)

                    // 3-byte 0x0F 3A xx (SSSE3 / SSE4.1 with imm8)
                    | 0x3A ->
                        let op3 = readU8 code p
                        p <- p + 1
                        match op3 with
                        | 0x0A when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 4 true
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_ROUNDSS imm 4 (opXmm 16 reg) rm opNone
                        | 0x0B when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_ROUNDSD imm 8 (opXmm 16 reg) rm opNone
                        | 0x0C when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_BLENDPS imm 16 (opXmm 16 reg) rm opNone
                        | 0x0D when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_BLENDPD imm 16 (opXmm 16 reg) rm opNone
                        | 0x0E when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_PBLENDW imm 16 (opXmm 16 reg) rm opNone
                        | 0x0F when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_PALIGNR imm 16 (opXmm 16 reg) rm opNone
                        | 0x21 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 4 true
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_INSERTPS imm 16 (opXmm 16 reg) rm opNone
                        | 0x14 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_PEXTR imm 1 rm (opXmm 16 reg) opNone
                        | 0x15 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 2 false
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_PEXTR imm 2 rm (opXmm 16 reg) opNone
                        | 0x16 when pfx66 ->
                            let sz = if rexW = 1 then 8 else 4
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_PEXTR imm sz rm (opXmm 16 reg) opNone
                        | 0x20 when pfx66 ->
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 1 false
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_PINSR imm 1 (opXmm 16 reg) rm opNone
                        | 0x22 when pfx66 ->
                            let sz = if rexW = 1 then 8 else 4
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                            p <- np; let imm = readU8 code p in p <- p + 1
                            finish IK_PINSR imm sz (opXmm 16 reg) rm opNone
                        | _ -> invalidInsn guestAddr (p - offset)

                    // Multi-byte NOP (0F 1F) and PREFETCH* (0F 18 / 0F 0D)
                    | 0x1F | 0x18 | 0x0D ->
                        let _, _, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_NOP 0 0 opNone opNone opNone

                    // 0F 01: XGETBV (D0) / SWAPGS (F8) / RDTSCP (F9)
                    | 0x01 ->
                        let b2 = readU8 code p
                        p <- p + 1
                        if b2 = 0xD0 then finish IK_XGETBV 0 4 opNone opNone opNone
                        elif b2 = 0xF8 then finish IK_NOP 0 0 opNone opNone opNone
                        elif b2 = 0xF9 then finish IK_RDTSCP 0 8 opNone opNone opNone
                        else invalidInsn guestAddr (p - offset)

                    // SYSCALL (0F 05) / UD2 (0F 0B) / RDTSC (0F 31)
                    | 0x05 -> finish IK_SYSCALL 0 0 opNone opNone opNone
                    | 0x0B -> finish IK_UD2 0 0 opNone opNone opNone
                    | 0x31 -> finish IK_RDTSC 0 8 opNone opNone opNone

                    // 0F AE: FXSAVE (/0), FXRSTOR (/1), LDMXCSR (/2), STMXCSR (/3), LFENCE (/5), MFENCE (/6), SFENCE (/7)
                    | 0xAE ->
                        let b2 = readU8 code p
                        let md = (b2 >>> 6) &&& 3
                        let rg = (b2 >>> 3) &&& 7
                        if md = 3 && (rg = 5 || rg = 6 || rg = 7) then
                            p <- p + 1
                            finish IK_FENCE rg 0 opNone opNone opNone
                        else
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 4 false
                            p <- np
                            match reg &&& 7 with
                            | 0 -> finish IK_FXSAVE 0 16 rm opNone opNone
                            | 1 -> finish IK_FXRSTOR 0 16 rm opNone opNone
                            | 2 -> finish IK_LDMXCSR 0 4 rm opNone opNone
                            | 3 -> finish IK_STMXCSR 0 4 rm opNone opNone
                            | _ -> finish IK_NOP 0 0 opNone opNone opNone

                    // PUSH/POP FS/GS (0F A0/A1/A8/A9)
                    | 0xA0 -> finish IK_PUSH 0 8 (opImm 8 0x53L) opNone opNone
                    | 0xA8 -> finish IK_PUSH 0 8 (opImm 8 0x2BL) opNone opNone
                    | 0xA1 | 0xA9 -> finish IK_ADD 0 8 (opReg 8 REG_RSP) (opImm 4 8L) opNone

                    // CPUID: 0F A2
                    | 0xA2 ->
                        finish IK_CPUID 0 4 opNone opNone opNone

                    // SHLD / SHRD (0F A4/A5, 0F AC/AD)
                    | 0xA4 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        let imm = int64 (readU8 code p)
                        p <- p + 1
                        finish IK_SHLD 0 opSz rm (opReg opSz reg) (opImm 1 imm)
                    | 0xA5 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_SHLD 0 opSz rm (opReg opSz reg) (opReg 1 REG_RCX)
                    | 0xAC ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        let imm = int64 (readU8 code p)
                        p <- p + 1
                        finish IK_SHRD 0 opSz rm (opReg opSz reg) (opImm 1 imm)
                    | 0xAD ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_SHRD 0 opSz rm (opReg opSz reg) (opReg 1 REG_RCX)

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

                    // BT/BTS/BTR/BTC r/m, r (0F A3/AB/B3/BB) and imm8 (0F BA /4../7)
                    | 0xA3 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_BT 0 opSz rm (opReg opSz reg) opNone
                    | 0xAB ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_BTS 0 opSz rm (opReg opSz reg) opNone
                    | 0xB3 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_BTR 0 opSz rm (opReg opSz reg) opNone
                    | 0xBB ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_BTC 0 opSz rm (opReg opSz reg) opNone
                    | 0xBA ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        let imm = int64 (readU8 code p)
                        p <- p + 1
                        match reg &&& 7 with
                        | 4 -> finish IK_BT 0 opSz rm (opImm 1 imm) opNone
                        | 5 -> finish IK_BTS 0 opSz rm (opImm 1 imm) opNone
                        | 6 -> finish IK_BTR 0 opSz rm (opImm 1 imm) opNone
                        | 7 -> finish IK_BTC 0 opSz rm (opImm 1 imm) opNone
                        | _ -> invalidInsn guestAddr (p - offset)

                    // POPCNT (F3 0F B8)
                    | 0xB8 when pfxF3 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish IK_POPCNT 0 opSz (opReg opSz reg) rm opNone

                    // BSF (0F BC) / TZCNT (F3 0F BC) and BSR (0F BD) / LZCNT (F3 0F BD)
                    | 0xBC ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish (if pfxF3 then IK_TZCNT else IK_BSF) 0 opSz (opReg opSz reg) rm opNone
                    | 0xBD ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex opSz false
                        p <- np
                        finish (if pfxF3 then IK_LZCNT else IK_BSR) 0 opSz (opReg opSz reg) rm opNone

                    // CMPXCHG8B / CMPXCHG16B (0F C7 /1)
                    | 0xC7 ->
                        let sz = if rexW = 1 then 16 else 8
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                        p <- np
                        if (reg &&& 7) = 1 then finish IK_CMPXCHG8B 0 sz rm opNone opNone
                        else invalidInsn guestAddr (p - offset)

                    // MOVNTI (0F C3)
                    | 0xC3 ->
                        let sz = if rexW = 1 then 8 else 4
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz false
                        p <- np
                        finish IK_MOV 0 sz rm (opReg sz reg) opNone

                    // PINSRW (66 0F C4) / PEXTRW (66 0F C5)
                    | 0xC4 when pfx66 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 2 false
                        p <- np; let imm = readU8 code p in p <- p + 1
                        finish IK_PINSR imm 2 (opXmm 16 reg) rm opNone
                    | 0xC5 when pfx66 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np; let imm = readU8 code p in p <- p + 1
                        finish IK_PEXTR imm 2 (opReg 4 reg) rm opNone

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

                    // 0F 12 / 0F 13: MOVLPS / MOVHLPS / MOVDDUP (F2) / MOVSLDUP (F3)
                    | 0x12 ->
                        if pfxF2 then
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np; finish IK_MOVDDUP 0 8 (opXmm 16 reg) rm opNone
                        elif pfxF3 then
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_MOVSLDUP 0 16 (opXmm 16 reg) rm opNone
                        else
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np
                            let kind = if rm.Kind = OP_XMM then IK_MOVHLPS else IK_MOVLPS
                            finish kind 0 8 (opXmm 16 reg) rm opNone
                    | 0x13 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                        p <- np
                        finish IK_MOVLPS 0 8 rm (opXmm 16 reg) opNone

                    // 0F 16 / 0F 17: MOVHPS / MOVLHPS / MOVSHDUP (F3)
                    | 0x16 ->
                        if pfxF3 then
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_MOVSHDUP 0 16 (opXmm 16 reg) rm opNone
                        else
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np
                            let kind = if rm.Kind = OP_XMM then IK_MOVLHPS else IK_MOVHPS
                            finish kind 0 8 (opXmm 16 reg) rm opNone
                    | 0x17 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                        p <- np
                        finish IK_MOVHPS 0 8 rm (opXmm 16 reg) opNone

                    // 0F 2B / 0F E7: MOVNTPS / MOVNTPD / MOVNTDQ & F2 0F F0: LDDQU
                    | 0x2B | 0xE7 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np; finish IK_MOVAPS 0 16 rm (opXmm 16 reg) opNone
                    | 0xF0 when pfxF2 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np; finish IK_MOVAPS 0 16 (opXmm 16 reg) rm opNone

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

                    // 0F 6C / 0F 6D: PUNPCKLQDQ / PUNPCKHQDQ (identical to UNPCKLPD / UNPCKHPD!)
                    | 0x6C ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_UNPCKLPD 0 16 (opXmm 16 reg) rm opNone
                    | 0x6D ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_UNPCKHPD 0 16 (opXmm 16 reg) rm opNone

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

                    // 0F 5A: CVTSS2SD (F3), CVTSD2SS (F2), CVTPS2PD (none), CVTPD2PS (66)
                    | 0x5A ->
                        if pfxF3 then
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 4 true
                            p <- np; finish IK_CVTSS2SD 0 4 (opXmm 16 reg) rm opNone
                        elif pfxF2 then
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np; finish IK_CVTSD2SS 0 8 (opXmm 16 reg) rm opNone
                        elif pfx66 then
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                            p <- np; finish IK_CVTPD2PS 0 16 (opXmm 16 reg) rm opNone
                        else
                            let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 8 true
                            p <- np; finish IK_CVTPS2PD 0 8 (opXmm 16 reg) rm opNone

                    // 0F 5B: CVTDQ2PS (none), CVTPS2DQ (66), CVTTPS2DQ (F3)
                    | 0x5B ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        let kind = if pfxF3 then IK_CVTTPS2DQ elif pfx66 then IK_CVTPS2DQ else IK_CVTDQ2PS
                        finish kind 0 16 (opXmm 16 reg) rm opNone

                    // 0F E6: CVTTPD2DQ (66), CVTDQ2PD (F3), CVTPD2DQ (F2)
                    | 0xE6 ->
                        let sz = if pfxF3 then 8 else 16
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        let kind = if pfxF3 then IK_CVTDQ2PD elif pfxF2 then IK_CVTPD2DQ else IK_CVTTPD2DQ
                        finish kind 0 sz (opXmm 16 reg) rm opNone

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

                    // 0F C2: CMPPS (none) / CMPPD (66) / CMPSS (F3) / CMPSD (F2) with imm8 predicate
                    | 0xC2 ->
                        let kind, sz =
                            if pfxF3 then IK_CMPSS, 4
                            elif pfxF2 then IK_CMPSD, 8
                            elif pfx66 then IK_CMPPD, 16
                            else IK_CMPPS, 16
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex sz true
                        p <- np
                        let imm = readU8 code p
                        p <- p + 1
                        finish kind imm sz (opXmm 16 reg) rm opNone

                    // 0F C6: SHUFPS (none) / SHUFPD (66) with imm8
                    | 0xC6 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        let imm = readU8 code p
                        p <- p + 1
                        finish (if pfx66 then IK_SHUFPD else IK_SHUFPS) imm 16 (opXmm 16 reg) rm opNone

                    // 0F 70: PSHUFD (66) / PSHUFLW (F2) / PSHUFHW (F3)
                    | 0x70 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        let imm = readU8 code p
                        p <- p + 1
                        let kind = if pfxF2 then IK_PSHUFLW elif pfxF3 then IK_PSHUFHW else IK_PSHUFD
                        finish kind imm 16 (opXmm 16 reg) rm opNone

                    // 66 0F 71: PSRLW (/2), PSRAW (/4), PSLLW (/6) xmm, imm8
                    | 0x71 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        let imm = readU8 code p
                        p <- p + 1
                        let kind =
                            match reg &&& 7 with
                            | 2 -> IK_PSRLW_IMM
                            | 4 -> IK_PSRAW_IMM
                            | 6 -> IK_PSLLW_IMM
                            | _ -> IK_INVALID
                        finish kind imm 16 rm (opImm 1 (int64 imm)) opNone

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

                    // 66 0F 73: PSRLQ (/2), PSRLDQ (/3), PSLLQ (/6), PSLLDQ (/7) xmm, imm8
                    | 0x73 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        let imm = readU8 code p
                        p <- p + 1
                        let kind =
                            match reg &&& 7 with
                            | 2 -> IK_PSRLQ_IMM
                            | 3 -> IK_PSRLDQ
                            | 6 -> IK_PSLLQ_IMM
                            | 7 -> IK_PSLLDQ
                            | _ -> IK_INVALID
                        finish kind imm 16 rm (opImm 1 (int64 imm)) opNone

                    // 66 0F D7: PMOVMSKB r32, xmm
                    | 0xD7 ->
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true
                        p <- np
                        finish IK_PMOVMSKB 0 4 (opReg 4 reg) rm opNone

                    // Packed integer unpack / pack / compare / add / sub / mul / min / max / shift
                    | 0x60 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PUNPCKLBW 0 16 (opXmm 16 reg) rm opNone
                    | 0x61 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PUNPCKLWD 0 16 (opXmm 16 reg) rm opNone
                    | 0x62 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_UNPCKLPS 0 16 (opXmm 16 reg) rm opNone
                    | 0x63 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PACKSSWB 0 16 (opXmm 16 reg) rm opNone
                    | 0x64 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PCMPGTB 0 16 (opXmm 16 reg) rm opNone
                    | 0x65 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PCMPGTW 0 16 (opXmm 16 reg) rm opNone
                    | 0x66 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PCMPGTD 0 16 (opXmm 16 reg) rm opNone
                    | 0x67 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PACKUSWB 0 16 (opXmm 16 reg) rm opNone
                    | 0x68 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PUNPCKHBW 0 16 (opXmm 16 reg) rm opNone
                    | 0x69 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PUNPCKHWD 0 16 (opXmm 16 reg) rm opNone
                    | 0x6A -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_UNPCKHPS 0 16 (opXmm 16 reg) rm opNone
                    | 0x6B -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PACKSSDW 0 16 (opXmm 16 reg) rm opNone
                    | 0x74 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PCMPEQB 0 16 (opXmm 16 reg) rm opNone
                    | 0x75 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PCMPEQW 0 16 (opXmm 16 reg) rm opNone
                    | 0x76 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PCMPEQD 0 16 (opXmm 16 reg) rm opNone
                    | 0xD1 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSRLW_REG 0 16 (opXmm 16 reg) rm opNone
                    | 0xD2 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSRLD_REG 0 16 (opXmm 16 reg) rm opNone
                    | 0xD3 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSRLQ_REG 0 16 (opXmm 16 reg) rm opNone
                    | 0xD4 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PADDQ 0 16 (opXmm 16 reg) rm opNone
                    | 0xD5 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PMULLW 0 16 (opXmm 16 reg) rm opNone
                    | 0xD8 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSUBUSB 0 16 (opXmm 16 reg) rm opNone
                    | 0xD9 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSUBUSW 0 16 (opXmm 16 reg) rm opNone
                    | 0xDA -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PMINUB 0 16 (opXmm 16 reg) rm opNone
                    | 0xDB -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_ANDPS 0 16 (opXmm 16 reg) rm opNone
                    | 0xDC -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PADDUSB 0 16 (opXmm 16 reg) rm opNone
                    | 0xDD -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PADDUSW 0 16 (opXmm 16 reg) rm opNone
                    | 0xDE -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PMAXUB 0 16 (opXmm 16 reg) rm opNone
                    | 0xDF -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_ANDNPS 0 16 (opXmm 16 reg) rm opNone
                    | 0xE0 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PAVGB 0 16 (opXmm 16 reg) rm opNone
                    | 0xE1 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSRAW_REG 0 16 (opXmm 16 reg) rm opNone
                    | 0xE2 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSRAD_REG 0 16 (opXmm 16 reg) rm opNone
                    | 0xE3 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PAVGW 0 16 (opXmm 16 reg) rm opNone
                    | 0xE4 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PMULHUW 0 16 (opXmm 16 reg) rm opNone
                    | 0xE5 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PMULHW 0 16 (opXmm 16 reg) rm opNone
                    | 0xE8 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSUBSB 0 16 (opXmm 16 reg) rm opNone
                    | 0xE9 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSUBSW 0 16 (opXmm 16 reg) rm opNone
                    | 0xEA -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PMINSW 0 16 (opXmm 16 reg) rm opNone
                    | 0xEB -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_ORPS 0 16 (opXmm 16 reg) rm opNone
                    | 0xEC -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PADDSB 0 16 (opXmm 16 reg) rm opNone
                    | 0xED -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PADDSW 0 16 (opXmm 16 reg) rm opNone
                    | 0xEE -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PMAXSW 0 16 (opXmm 16 reg) rm opNone
                    | 0xEF -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_XORPS 0 16 (opXmm 16 reg) rm opNone
                    | 0xF1 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSLLW_REG 0 16 (opXmm 16 reg) rm opNone
                    | 0xF2 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSLLD_REG 0 16 (opXmm 16 reg) rm opNone
                    | 0xF3 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSLLQ_REG 0 16 (opXmm 16 reg) rm opNone
                    | 0xF4 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PMULUDQ 0 16 (opXmm 16 reg) rm opNone
                    | 0xF5 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PMADDWD 0 16 (opXmm 16 reg) rm opNone
                    | 0xF6 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSADBW 0 16 (opXmm 16 reg) rm opNone
                    | 0xF8 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSUBB 0 16 (opXmm 16 reg) rm opNone
                    | 0xF9 -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSUBW 0 16 (opXmm 16 reg) rm opNone
                    | 0xFA -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSUBD 0 16 (opXmm 16 reg) rm opNone
                    | 0xFB -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PSUBQ 0 16 (opXmm 16 reg) rm opNone
                    | 0xFC -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PADDB 0 16 (opXmm 16 reg) rm opNone
                    | 0xFD -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PADDW 0 16 (opXmm 16 reg) rm opNone
                    | 0xFE -> let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 16 true in p <- np; finish IK_PADDD 0 16 (opXmm 16 reg) rm opNone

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

                // MOV r/m16, Sreg (8C)
                // MOV r/m16, Sreg (8C) / MOV Sreg, r/m16 (8E)
                | 0x8C ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 2 false
                    p <- np
                    finish IK_MOV_FROM_SEG (reg &&& 7) 2 rm opNone opNone
                | 0x8E ->
                    let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 2 false
                    p <- np
                    finish IK_MOV_TO_SEG (reg &&& 7) 2 rm opNone opNone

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

                // CBW / CWDE / CDQE (98)
                | 0x98 ->
                    if rexW = 1 then finish IK_CDQE 0 8 (opReg 8 REG_RAX) opNone opNone
                    elif pfx66 then finish IK_CBW 0 2 (opReg 2 REG_RAX) opNone opNone
                    else finish IK_CWDE 0 4 (opReg 4 REG_RAX) opNone opNone

                // CWD / CDQ / CQO (99)
                | 0x99 ->
                    if rexW = 1 then finish IK_CQO 0 8 (opReg 8 REG_RDX) (opReg 8 REG_RAX) opNone
                    elif pfx66 then finish IK_CWD 0 2 (opReg 2 REG_RDX) (opReg 2 REG_RAX) opNone
                    else finish IK_CDQ 0 4 (opReg 4 REG_RDX) (opReg 4 REG_RAX) opNone

                // FWAIT / WAIT (9B)
                | 0x9B -> finish IK_NOP 0 0 opNone opNone opNone

                // PUSHFQ (9C), POPFQ (9D), SAHF (9E), LAHF (9F)
                | 0x9C -> finish IK_PUSHFQ 0 8 opNone opNone opNone
                | 0x9D -> finish IK_POPFQ 0 8 opNone opNone opNone
                | 0x9E -> finish IK_SAHF 0 1 opNone opNone opNone
                | 0x9F -> finish IK_LAHF 0 1 opNone opNone opNone

                // MOV AL/rAX, moffs (A0..A3)
                | 0xA0 ->
                    let addr = readImm 8
                    finish IK_MOV 0 1 (opReg 1 REG_RAX) (opMem 1 REG_NONE REG_NONE 1 0 addr) opNone
                | 0xA1 ->
                    let addr = readImm 8
                    finish IK_MOV 0 opSz (opReg opSz REG_RAX) (opMem opSz REG_NONE REG_NONE 1 0 addr) opNone
                | 0xA2 ->
                    let addr = readImm 8
                    finish IK_MOV 0 1 (opMem 1 REG_NONE REG_NONE 1 0 addr) (opReg 1 REG_RAX) opNone
                | 0xA3 ->
                    let addr = readImm 8
                    finish IK_MOV 0 opSz (opMem opSz REG_NONE REG_NONE 1 0 addr) (opReg opSz REG_RAX) opNone

                // MOVS / CMPS / STOS / LODS / SCAS (A4..AF)
                | 0xA4 -> finish (if pfxF3 then IK_REP_MOVS else IK_MOVS) 0 1 opNone opNone opNone
                | 0xA5 -> finish (if pfxF3 then IK_REP_MOVS else IK_MOVS) 0 opSz opNone opNone opNone
                | 0xA6 ->
                    if pfxF3 then finish IK_REP_CMPS 1 1 opNone opNone opNone
                    elif pfxF2 then finish IK_REP_CMPS 0 1 opNone opNone opNone
                    else finish IK_CMPS 0 1 opNone opNone opNone
                | 0xA7 ->
                    if pfxF3 then finish IK_REP_CMPS 1 opSz opNone opNone opNone
                    elif pfxF2 then finish IK_REP_CMPS 0 opSz opNone opNone opNone
                    else finish IK_CMPS 0 opSz opNone opNone opNone
                | 0xAA -> finish (if pfxF3 then IK_REP_STOS else IK_STOS) 0 1 opNone opNone opNone
                | 0xAB -> finish (if pfxF3 then IK_REP_STOS else IK_STOS) 0 opSz opNone opNone opNone
                | 0xAC -> finish (if pfxF3 then IK_REP_LODS else IK_LODS) 0 1 opNone opNone opNone
                | 0xAD -> finish (if pfxF3 then IK_REP_LODS else IK_LODS) 0 opSz opNone opNone opNone
                | 0xAE ->
                    if pfxF3 then finish IK_REP_SCAS 1 1 opNone opNone opNone
                    elif pfxF2 then finish IK_REP_SCAS 0 1 opNone opNone opNone
                    else finish IK_SCAS 0 1 opNone opNone opNone
                | 0xAF ->
                    if pfxF3 then finish IK_REP_SCAS 1 opSz opNone opNone opNone
                    elif pfxF2 then finish IK_REP_SCAS 0 opSz opNone opNone opNone
                    else finish IK_SCAS 0 opSz opNone opNone opNone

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

                // LEAVE (C9) / INT3 (CC) / INT imm8 (CD) / IRETQ (CF)
                | 0xC9 -> finish IK_LEAVE 0 8 opNone opNone opNone
                | 0xCC -> finish IK_INT3 0 0 opNone opNone opNone
                | 0xCD ->
                    let vec = readU8 code p
                    p <- p + 1
                    finish IK_INT_IMM vec 0 opNone opNone opNone
                | 0xCF -> finish IK_IRETQ 0 8 opNone opNone opNone

                // x87 FPU Control / Status / Env (used by Win64 CRT setjmp/longjmp/_fpreset/_controlfp)
                | 0xD9 ->
                    let b2 = readU8 code p
                    let md = (b2 >>> 6) &&& 3
                    if md = 3 && b2 = 0xD0 then
                        p <- p + 1
                        finish IK_NOP 0 0 opNone opNone opNone
                    elif md <> 3 then
                        let reg, rm, np = decodeModRm code p rexR rexX rexB hasRex 2 false
                        p <- np
                        match reg &&& 7 with
                        | 4 | 5 -> finish IK_FLDCW 0 2 rm opNone opNone
                        | 6 | 7 -> finish IK_FNSTCW 0 2 rm opNone opNone
                        | _ -> invalidInsn guestAddr (p - offset)
                    else invalidInsn guestAddr (p - offset)
                | 0xDB ->
                    let b2 = readU8 code p
                    if b2 = 0xE2 || b2 = 0xE3 then
                        p <- p + 1
                        finish (if b2 = 0xE3 then IK_FNINIT else IK_NOP) 0 0 opNone opNone opNone
                    else invalidInsn guestAddr (p - offset)
                | 0xDD ->
                    let b2 = readU8 code p
                    let md = (b2 >>> 6) &&& 3
                    if md <> 3 && ((b2 >>> 3) &&& 7) = 7 then
                        let _, rm, np = decodeModRm code p rexR rexX rexB hasRex 2 false
                        p <- np
                        finish IK_FNSTSW 0 2 rm opNone opNone
                    else invalidInsn guestAddr (p - offset)
                | 0xDF ->
                    let b2 = readU8 code p
                    if b2 = 0xE0 then
                        p <- p + 1
                        finish IK_FNSTSW 0 2 (opReg 2 REG_RAX) opNone opNone
                    else invalidInsn guestAddr (p - offset)

                // LOOPNE (E0), LOOPE (E1), LOOP (E2), JRCXZ (E3)
                | 0xE0 | 0xE1 | 0xE2 ->
                    let rel = readS8 code p
                    p <- p + 1
                    finish IK_LOOP (op - 0xE0) 8 (opImm 8 rel) opNone opNone
                | 0xE3 ->
                    let rel = readS8 code p
                    p <- p + 1
                    finish IK_JRCXZ 0 8 (opImm 8 rel) opNone opNone

                // CMC (F5), CLC (F8), STC (F9), CLD (FC), STD (FD)
                | 0xF5 -> finish IK_CMC 0 0 opNone opNone opNone
                | 0xF8 -> finish IK_CLC 0 0 opNone opNone opNone
                | 0xF9 -> finish IK_STC 0 0 opNone opNone opNone
                | 0xFC -> finish IK_CLD 0 0 opNone opNone opNone
                | 0xFD -> finish IK_STD 0 0 opNone opNone opNone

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
    kind = IK_JRCXZ || kind = IK_LOOP ||
    kind = IK_CALL_REL || kind = IK_CALL_RM || kind = IK_RET || kind = IK_IRETQ ||
    kind = IK_SYSCALL || kind = IK_INT3 || kind = IK_INT_IMM ||
    kind = IK_UD2 || kind = IK_INVALID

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
