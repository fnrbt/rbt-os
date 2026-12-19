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
    Array.append (rexW (hi src) 0 (hi dst)) [| op; modrm 0b11 (lo src) (lo dst) |]

/// REX.W + 0x0F + opcode + ModRM(11, reg, rm) — reg=dst, rm=src (0F-prefixed)
let inline private rr2Op op (dst: Reg) (src: Reg) =
    Array.append (rexW (hi dst) 0 (hi src)) [| 0x0Fuy; op; modrm 0b11 (lo dst) (lo src) |]

/// REX.W + opcode + ModRM(11, ext, rm) — opcode extension in Reg field
let inline private extOp op ext (r: Reg) =
    Array.append (rexW 0 0 (hi r)) [| op; modrm 0b11 ext (lo r) |]

/// REX.W + opcode + ModRM(mod, reg, rm) with displacement bytes
/// When rm is RSP/R12 (low3=4), a SIB byte 0x24 is emitted (no index, base=rm)
let inline private regMemOp op md (reg: Reg) (rm: Reg) =
    if lo rm = 4 then
        Array.append (rexW (hi reg) 0 (hi rm)) [| op; modrm md (lo reg) 4; 0x24uy |]
    else
        Array.append (rexW (hi reg) 0 (hi rm)) [| op; modrm md (lo reg) (lo rm) |]

/// SETcc helper: optional REX + 0F + cc + ModRM(11, 0, rm)
/// On x86 only AL/CL/DL/BL are addressable (no REX to select SPL/BPL/SIL/DIL).
let inline private setcc cc (dst: Reg) =
    if int dst >= 4 then
        if not arch64 then failwith "x86: setcc requires AL/CL/DL/BL"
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

/// SBB r64, r64 — subtract with borrow (captures CF: dst = dst - src - CF)
let sbbRegReg (dst: Reg) (src: Reg) = rrOp 0x19uy dst src

/// ADC r64, r64 — add with carry (dst = dst + src + CF)
let adcRegReg (dst: Reg) (src: Reg) = rrOp 0x11uy dst src

/// MUL r64 — unsigned multiply RDX:RAX = RAX * r/m64 (REX.W F7 /4)
let mulReg (src: Reg) = extOp 0xF7uy 4 src

/// IMUL r64, r64  (2-byte opcode 0F AF, reg=dst, rm=src)
let imulRegReg (dst: Reg) (src: Reg) = rr2Op 0xAFuy dst src

/// CQO — sign-extend RAX to RDX:RAX (x86: CDQ, EAX to EDX:EAX)
let cqo () = if arch64 then [| 0x48uy; 0x99uy |] else [| 0x99uy |]

/// IDIV r64  (0xF7 /7)
let idivReg (divisor: Reg) = extOp 0xF7uy 7 divisor

/// MOVZX r64, r8  (2-byte opcode 0F B6)
let movzxRegByte (dst: Reg) (src: Reg) = rr2Op 0xB6uy dst src

/// LEA r64, [base + index*scale]
let leaRegSib (dst: Reg) (baseReg: Reg) (index: Reg) (scale: int) =
    let s = match scale with 1 -> 0 | 2 -> 1 | 4 -> 2 | 8 -> 3
                           | _ -> failwithf "Invalid scale %d" scale
    Array.append (rexW (hi dst) (hi index) (hi baseReg))
        [| 0x8Duy
           modrm 0b00 (lo dst) 0b100
           byte ((s <<< 6) ||| ((lo index) <<< 3) ||| lo baseReg) |]

/// LEA r64, [base + disp32] — handles SIB for RSP/R12
let leaRegMemDisp32 (dst: Reg) (baseReg: Reg) (disp: int) =
    let d = System.BitConverter.GetBytes(disp)
    if lo baseReg = 4 then
        // RSP/R12 needs SIB byte 0x24 (no index, base=RSP)
        Array.concat [| rexW (hi dst) 0 (hi baseReg)
                        [| 0x8Duy; modrm 0b10 (lo dst) 0b100; 0x24uy |]; d |]
    else
        Array.concat [| rexW (hi dst) 0 (hi baseReg)
                        [| 0x8Duy; modrm 0b10 (lo dst) (lo baseReg) |]; d |]

/// LEA r64, [base + disp8] — handles SIB for RSP/R12
let leaRegMemDisp8 (dst: Reg) (baseReg: Reg) (disp: int8) =
    if lo baseReg = 4 then
        Array.append (rexW (hi dst) 0 (hi baseReg))
            [| 0x8Duy; modrm 0b01 (lo dst) 0b100; 0x24uy; byte disp |]
    else
        Array.append (rexW (hi dst) 0 (hi baseReg))
            [| 0x8Duy; modrm 0b01 (lo dst) (lo baseReg); byte disp |]

/// LEA r64, [RIP + disp32].
/// On x86 the same encoding minus REX is LEA r32, [disp32] — an ABSOLUTE
/// address. Callers that patch the disp32 field must patch an absolute VA
/// instead of a RIP-relative offset when arch64 is false.
let leaRipRel32 (dst: Reg) (disp: int32) =
    let d = System.BitConverter.GetBytes(disp)
    Array.concat [| rexW (hi dst) 0 0
                    [| 0x8Duy; modrm 0b00 (lo dst) 0b101 |]; d |]

/// REP STOSQ — fill RCX qwords at [RDI] with RAX (x86: REP STOSD)
let repStosq () = if arch64 then [| 0xF3uy; 0x48uy; 0xABuy |] else [| 0xF3uy; 0xABuy |]

/// CALL [r64 + disp32] — indirect call through memory with 32-bit displacement
let callMemDisp32 (baseReg: Reg) (disp: int32) =
    let d = System.BitConverter.GetBytes(disp)
    if hi baseReg = 1 then
        if lo baseReg = 4 then
            Array.concat [| [| rex 0 0 0 1; 0xFFuy; modrm 0b10 2 0b100; 0x24uy |]; d |]
        else
            Array.concat [| [| rex 0 0 0 1; 0xFFuy; modrm 0b10 2 (lo baseReg) |]; d |]
    else
        if lo baseReg = 4 then
            Array.concat [| [| 0xFFuy; modrm 0b10 2 0b100; 0x24uy |]; d |]
        else
            Array.concat [| [| 0xFFuy; modrm 0b10 2 (lo baseReg) |]; d |]

/// MOV [abs64], RAX — store RAX to absolute 64-bit address (REX.W A3)
/// On x86: MOV [abs32], EAX (A3 moffs32)
let movabsStoreRax (addr: int64) =
    if arch64 then Array.append [| 0x48uy; 0xA3uy |] (System.BitConverter.GetBytes(addr))
    else Array.append [| 0xA3uy |] (System.BitConverter.GetBytes(int32 addr))

/// MOV RAX, [abs64] — load RAX from absolute 64-bit address (REX.W A1)
/// On x86: MOV EAX, [abs32] (A1 moffs32)
let movabsLoadRax (addr: int64) =
    if arch64 then Array.append [| 0x48uy; 0xA1uy |] (System.BitConverter.GetBytes(addr))
    else Array.append [| 0xA1uy |] (System.BitConverter.GetBytes(int32 addr))

/// MOV dword [r64+disp8], imm32 — store immediate 32-bit value, handles SIB for RSP/R12
let movMemDisp8Imm32 (baseReg: Reg) (disp: int8) (imm: int32) =
    let d = System.BitConverter.GetBytes(imm)
    if hi baseReg = 1 then
        if lo baseReg = 4 then
            [| rex 0 0 0 1; 0xC7uy; modrm 0b01 0 0b100; 0x24uy; byte disp; d.[0]; d.[1]; d.[2]; d.[3] |]
        else
            [| rex 0 0 0 1; 0xC7uy; modrm 0b01 0 (lo baseReg); byte disp; d.[0]; d.[1]; d.[2]; d.[3] |]
    else
        if lo baseReg = 4 then
            [| 0xC7uy; modrm 0b01 0 0b100; 0x24uy; byte disp; d.[0]; d.[1]; d.[2]; d.[3] |]
        else
            [| 0xC7uy; modrm 0b01 0 (lo baseReg); byte disp; d.[0]; d.[1]; d.[2]; d.[3] |]

/// MOV dword [r64], imm32 — store immediate 32-bit value, handles SIB for RSP/R12
let movMemImm32 (baseReg: Reg) (imm: int32) =
    let d = System.BitConverter.GetBytes(imm)
    if hi baseReg = 1 then
        if lo baseReg = 4 then
            [| rex 0 0 0 1; 0xC7uy; modrm 0b00 0 0b100; 0x24uy; d.[0]; d.[1]; d.[2]; d.[3] |]
        else
            [| rex 0 0 0 1; 0xC7uy; modrm 0b00 0 (lo baseReg); d.[0]; d.[1]; d.[2]; d.[3] |]
    else
        if lo baseReg = 4 then
            [| 0xC7uy; modrm 0b00 0 0b100; 0x24uy; d.[0]; d.[1]; d.[2]; d.[3] |]
        else
            [| 0xC7uy; modrm 0b00 0 (lo baseReg); d.[0]; d.[1]; d.[2]; d.[3] |]

// ============================================================================
// Control register and MSR instructions
// ============================================================================

/// MOV RAX, CR0 (0F 20 C0)
let readCR0 () = [| 0x0Fuy; 0x20uy; 0xC0uy |]

/// MOV CR0, RAX (0F 22 C0)
let writeCR0 () = [| 0x0Fuy; 0x22uy; 0xC0uy |]

/// MOV RAX, CR4 (0F 20 E0)
let readCR4 () = [| 0x0Fuy; 0x20uy; 0xE0uy |]

/// MOV CR4, RAX (0F 22 E0)
let writeCR4 () = [| 0x0Fuy; 0x22uy; 0xE0uy |]

/// RDMSR — read MSR[ECX] into EDX:EAX (0F 32)
let rdmsr () = [| 0x0Fuy; 0x32uy |]

/// WRMSR — write EDX:EAX to MSR[ECX] (0F 30)
let wrmsr () = [| 0x0Fuy; 0x30uy |]

/// CPUID — EAX=leaf → results in EAX,EBX,ECX,EDX (0F A2)
let cpuid () = [| 0x0Fuy; 0xA2uy |]

// ============================================================================
// VMX instructions
// ============================================================================

/// VMXON [RAX] — enable VMX operation (F3 0F C7 /6 with mod=00 rm=RAX)
let vmxon () = [| 0xF3uy; 0x0Fuy; 0xC7uy; 0x30uy |]

/// VMPTRLD [RAX] — load VMCS pointer (0F C7 /6 with mod=00 rm=RAX)
let vmptrld () = [| 0x0Fuy; 0xC7uy; 0x30uy |]

/// VMCLEAR [RAX] — clear VMCS (66 0F C7 /6 with mod=00 rm=RAX)
let vmclear () = [| 0x66uy; 0x0Fuy; 0xC7uy; 0x30uy |]

/// VMWRITE RCX, RAX — write value in RAX to VMCS field in RCX
/// Encoding: 0F 79 /r with ModRM(11, RAX=0, RCX=1) = 0F 79 C1
let vmwrite () = [| 0x0Fuy; 0x79uy; 0xC1uy |]

/// VMREAD RAX, RCX — read VMCS field in RCX, store in RAX
/// Encoding: 0F 78 /r with ModRM(11, RCX=1, RAX=0) = 0F 78 C8
let vmread () = [| 0x0Fuy; 0x78uy; 0xC8uy |]

/// VMLAUNCH — launch VM (0F 01 C2)
let vmlaunch () = [| 0x0Fuy; 0x01uy; 0xC2uy |]

/// VMRESUME — resume VM (0F 01 C3)
let vmresume () = [| 0x0Fuy; 0x01uy; 0xC3uy |]

/// INVEPT RAX, [RCX] — invalidate EPT entries (66 0F 38 80 /r with ModRM(00, RAX=0, RCX=1))
let invept () = [| 0x66uy; 0x0Fuy; 0x38uy; 0x80uy; 0x01uy |]

// ============================================================================
// AMD SVM instructions
// ============================================================================

/// VMRUN [RAX] — run guest VM (0F 01 D8)
let vmrun () = [| 0x0Fuy; 0x01uy; 0xD8uy |]

/// VMLOAD [RAX] — load guest state from VMCB (0F 01 DA)
let vmload () = [| 0x0Fuy; 0x01uy; 0xDAuy |]

/// VMSAVE [RAX] — save host state to VMCB (0F 01 DB)
let vmsave () = [| 0x0Fuy; 0x01uy; 0xDBuy |]

/// CLGI — clear global interrupt flag (0F 01 DD)
let clgi () = [| 0x0Fuy; 0x01uy; 0xDDuy |]

/// STGI — set global interrupt flag (0F 01 DC)
let stgi () = [| 0x0Fuy; 0x01uy; 0xDCuy |]

/// VMMCALL — guest hypercall (0F 01 D9)
let vmmcall () = [| 0x0Fuy; 0x01uy; 0xD9uy |]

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

/// MOV r32, [r64+disp32]
let movReg32MemDisp32 (dst: Reg) (src: Reg) (disp: int32) =
    let r = optRex dst (enum 0) src
    let d = System.BitConverter.GetBytes(disp)
    let needSib = lo src = 4
    if needSib then
        if r <> 0uy then Array.concat [| [| r; 0x8Buy; 0x84uy + ((byte dst &&& 7uy) <<< 3); 0x24uy |]; d |]
        else Array.concat [| [| 0x8Buy; 0x84uy + ((byte dst &&& 7uy) <<< 3); 0x24uy |]; d |]
    else
        if r <> 0uy then Array.concat [| [| r; 0x8Buy; 0x80uy + ((byte dst &&& 7uy) <<< 3) + (byte src &&& 7uy) |]; d |]
        else Array.concat [| [| 0x8Buy; 0x80uy + ((byte dst &&& 7uy) <<< 3) + byte src |]; d |]

/// MOV [r64+disp32], r32
let movMemDisp32Reg32 (dst: Reg) (disp: int32) (src: Reg) =
    let r = optRex src (enum 0) dst
    let d = System.BitConverter.GetBytes(disp)
    let needSib = lo dst = 4
    if needSib then
        if r <> 0uy then Array.concat [| [| r; 0x89uy; 0x84uy + ((byte src &&& 7uy) <<< 3); 0x24uy |]; d |]
        else Array.concat [| [| 0x89uy; 0x84uy + ((byte src &&& 7uy) <<< 3); 0x24uy |]; d |]
    else
        if r <> 0uy then Array.concat [| [| r; 0x89uy; 0x80uy + ((byte src &&& 7uy) <<< 3) + (byte dst &&& 7uy) |]; d |]
        else Array.concat [| [| 0x89uy; 0x80uy + ((byte src &&& 7uy) <<< 3) + byte dst |]; d |]

/// MOV [r64+disp8], r32
let movMemDisp8Reg32 (dst: Reg) (disp: int8) (src: Reg) =
    let r = optRex src (enum 0) dst
    if r <> 0uy then [| r; 0x89uy; 0x40uy + ((byte src &&& 7uy) <<< 3) + (byte dst &&& 7uy); byte disp |]
    else [| 0x89uy; 0x40uy + ((byte src &&& 7uy) <<< 3) + byte dst; byte disp |]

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
    Array.append (rexW (hi dst) 0 (hi src))
        [| 0x0Fuy; 0xB6uy; ((byte dst &&& 7uy) <<< 3) + (byte src &&& 7uy) |]

/// MOVZX r64, word [r64]
let movzxRegMemWord (dst: Reg) (src: Reg) =
    Array.append (rexW (hi dst) 0 (hi src))
        [| 0x0Fuy; 0xB7uy; ((byte dst &&& 7uy) <<< 3) + (byte src &&& 7uy) |]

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
    Array.append (rexW (hi dst) 0 (hi src))
        [| 0x03uy; 0x40uy + ((byte dst &&& 7uy) <<< 3) + (byte src &&& 7uy); byte disp |]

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

/// SFENCE (0F AE F8)
let sfence () = [| 0x0Fuy; 0xAEuy; 0xF8uy |]

/// CLFLUSH [RAX] (0F AE /7, ModRM mod=00 reg=7 rm=RAX → 0x38)
let clflushRax () = [| 0x0Fuy; 0xAEuy; 0x38uy |]

/// CLFLUSHOPT [RAX] (66 0F AE /7)
let clflushoptRax () = [| 0x66uy; 0x0Fuy; 0xAEuy; 0x38uy |]

/// WBINVD (0F 09)
let wbinvd () = [| 0x0Fuy; 0x09uy |]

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
/// UD2: guaranteed invalid-opcode trap (same encoding on x86 and x64)
let ud2 () = [| 0x0Fuy; 0x0Buy |]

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

/// LGDT [RAX] — load global descriptor table register
let lgdt () = [| 0x0Fuy; 0x01uy; 0x10uy |]

/// LTR AX — load task register (selector in AX, low 16 bits of RAX)
let ltr () = [| 0x0Fuy; 0x00uy; 0xD8uy |]

/// SWAPGS — swap GS base with KernelGSbase MSR
let swapgs () = [| 0x0Fuy; 0x01uy; 0xF8uy |]

/// MOV RAX, CS — read code segment selector
let readCS () = if arch64 then [| 0x48uy; 0x8Cuy; 0xC8uy |] else [| 0x8Cuy; 0xC8uy |]

/// XCHG [RCX], RAX — atomic exchange (REX.W 0x87 ModRM=01/000/001)
let xchgRcxMemRax () = if arch64 then [| 0x48uy; 0x87uy; 0x01uy |] else [| 0x87uy; 0x01uy |]

/// MOV RAX, CR3 — read page table base register
let readCR3 () = [| 0x0Fuy; 0x20uy; 0xD8uy |]

/// MOV CR3, RAX — reload page table base / flush translations
let writeCR3 () = [| 0x0Fuy; 0x22uy; 0xD8uy |]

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
/// On x86: plain MOV r32, [r32+r32] — sign extension to 32 bits is identity
let movsxdRegMemSib (dst: Reg) (baseReg: Reg) (index: Reg) =
    if arch64 then
        [| 0x48uy ||| (if int dst >= 8 then 0x04uy else 0uy)
                   ||| (if int index >= 8 then 0x02uy else 0uy)
                   ||| (if int baseReg >= 8 then 0x01uy else 0uy)
           0x63uy; 0x04uy + ((byte dst &&& 7uy) <<< 3)
           ((byte index &&& 7uy) <<< 3) + (byte baseReg &&& 7uy) |]
    else
        [| 0x8Buy; 0x04uy + ((byte dst &&& 7uy) <<< 3)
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

/// XMM registers
type Xmm =
    | Xmm0 = 0  | Xmm1 = 1  | Xmm2 = 2  | Xmm3 = 3
    | Xmm4 = 4  | Xmm5 = 5  | Xmm6 = 6  | Xmm7 = 7
    | Xmm8 = 8  | Xmm9 = 9  | Xmm10 = 10 | Xmm11 = 11
    | Xmm12 = 12 | Xmm13 = 13 | Xmm14 = 14 | Xmm15 = 15

module Xmm =
    let inline low3 (x: Xmm) = (int x) &&& 0x7
    let inline rexBit (x: Xmm) = if int x >= 8 then 1 else 0

/// MOVQ xmm, r64 — Move GP register bits to XMM (66 REX.W 0F 6E /r)
let movqXmmReg (xmm: Xmm) (src: Reg) : byte[] =
    [| 0x66uy; rex 1 (Xmm.rexBit xmm) 0 (hi src); 0x0Fuy; 0x6Euy;
       modrm 0b11 (Xmm.low3 xmm) (lo src) |]

/// MOVQ r64, xmm — Move XMM bits to GP register (66 REX.W 0F 7E /r)
let movqRegXmm (dst: Reg) (xmm: Xmm) : byte[] =
    [| 0x66uy; rex 1 (Xmm.rexBit xmm) 0 (hi dst); 0x0Fuy; 0x7Euy;
       modrm 0b11 (Xmm.low3 xmm) (lo dst) |]

/// SQRTSD xmm0, xmm0 — Square root of double (F2 0F 51 C0)
let sqrtsdXmm0 () : byte[] =
    [| 0xF2uy; 0x0Fuy; 0x51uy; 0xC0uy |]

/// CVTSI2SD xmm, r64 — Convert int64 to double (F2 REX.W 0F 2A /r)
let cvtsi2sdXmmReg (xmm: Xmm) (src: Reg) : byte[] =
    [| 0xF2uy; rex 1 (Xmm.rexBit xmm) 0 (hi src); 0x0Fuy; 0x2Auy;
       modrm 0b11 (Xmm.low3 xmm) (lo src) |]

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

/// CVTTSD2SI r64, xmm — Truncate double to int64 (F2 REX.W 0F 2C /r)
let cvttsd2siRegXmm (dst: Reg) (xmm: Xmm) : byte[] =
    [| 0xF2uy; rex 1 (hi dst) 0 (Xmm.rexBit xmm); 0x0Fuy; 0x2Cuy;
       modrm 0b11 (lo dst) (Xmm.low3 xmm) |]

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

// ============================================================================
// SSE encoding helpers (private)
// ============================================================================

/// Optional REX for SSE: REX.R from xmm reg field, REX.B from xmm r/m field
let private sseRex (regHi: int) (rmHi: int) =
    if regHi <> 0 || rmHi <> 0 then
        [| 0x40uy ||| (byte regHi <<< 2) ||| byte rmHi |]
    else [||]

/// [prefix] [REX] 0F opcode ModRM(11, dst, src) — reg-reg SSE
let private sseRR (prefix: byte) (op: byte) (dst: Xmm) (src: Xmm) =
    Array.concat [|
        [| prefix |]; sseRex (Xmm.rexBit dst) (Xmm.rexBit src)
        [| 0x0Fuy; op; modrm 0b11 (Xmm.low3 dst) (Xmm.low3 src) |]
    |]

/// No-prefix [REX] 0F opcode ModRM(11, dst, src) — NP SSE
let private sseRR_NP (op: byte) (dst: Xmm) (src: Xmm) =
    Array.append
        (sseRex (Xmm.rexBit dst) (Xmm.rexBit src))
        [| 0x0Fuy; op; modrm 0b11 (Xmm.low3 dst) (Xmm.low3 src) |]

/// [prefix] [REX] 0F 38 opcode ModRM(11, dst, src) — 3-byte escape SSE
let private sse38RR (prefix: byte) (op: byte) (dst: Xmm) (src: Xmm) =
    Array.concat [|
        [| prefix |]; sseRex (Xmm.rexBit dst) (Xmm.rexBit src)
        [| 0x0Fuy; 0x38uy; op; modrm 0b11 (Xmm.low3 dst) (Xmm.low3 src) |]
    |]

/// No-prefix [REX] 0F 38 opcode ModRM(11, dst, src) — NP 3-byte escape
let private sse38RR_NP (op: byte) (dst: Xmm) (src: Xmm) =
    Array.append
        (sseRex (Xmm.rexBit dst) (Xmm.rexBit src))
        [| 0x0Fuy; 0x38uy; op; modrm 0b11 (Xmm.low3 dst) (Xmm.low3 src) |]

/// [prefix] [REX] 0F 3A opcode ModRM(11, dst, src) imm8
let private sse3ARI (prefix: byte) (op: byte) (dst: Xmm) (src: Xmm) (imm: byte) =
    Array.concat [|
        [| prefix |]; sseRex (Xmm.rexBit dst) (Xmm.rexBit src)
        [| 0x0Fuy; 0x3Auy; op; modrm 0b11 (Xmm.low3 dst) (Xmm.low3 src); imm |]
    |]

/// [prefix] [REX] 0F opcode ModRM(11, dst, src) imm8
let private sseRRI (prefix: byte) (op: byte) (dst: Xmm) (src: Xmm) (imm: byte) =
    Array.concat [|
        [| prefix |]; sseRex (Xmm.rexBit dst) (Xmm.rexBit src)
        [| 0x0Fuy; op; modrm 0b11 (Xmm.low3 dst) (Xmm.low3 src); imm |]
    |]

/// [prefix] [REX] 0F opcode ModRM(11, ext, rm) imm8 — shift with opcode ext
let private sseExtI (prefix: byte) (op: byte) (ext: int) (rm: Xmm) (imm: byte) =
    Array.concat [|
        [| prefix |]; sseRex 0 (Xmm.rexBit rm)
        [| 0x0Fuy; op; modrm 0b11 ext (Xmm.low3 rm); imm |]
    |]

/// [prefix] [REX] 0F opcode ModRM(mod, xmm, gp) [SIB] [disp] — memory
let private sseMem (prefix: byte) (op: byte) (xmm: Xmm) (base_: Reg) (disp: int) =
    let xmmR = Xmm.rexBit xmm
    let baseB = hi base_
    let rexBytes = sseRex xmmR baseB
    let needSib = lo base_ = 4  // RSP/R12
    if disp = 0 && lo base_ <> 5 then  // RBP/R13 needs disp8=0
        if needSib then
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; op; modrm 0b00 (Xmm.low3 xmm) 4; 0x24uy |] |]
        else
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; op; modrm 0b00 (Xmm.low3 xmm) (lo base_) |] |]
    elif disp >= -128 && disp <= 127 then
        if needSib then
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; op; modrm 0b01 (Xmm.low3 xmm) 4; 0x24uy; byte disp |] |]
        else
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; op; modrm 0b01 (Xmm.low3 xmm) (lo base_); byte disp |] |]
    else
        let d = System.BitConverter.GetBytes(disp)
        if needSib then
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; op; modrm 0b10 (Xmm.low3 xmm) 4; 0x24uy; d.[0]; d.[1]; d.[2]; d.[3] |] |]
        else
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; op; modrm 0b10 (Xmm.low3 xmm) (lo base_); d.[0]; d.[1]; d.[2]; d.[3] |] |]

/// Same as sseMem but with 0F 38 escape
let private sse38Mem (prefix: byte) (op: byte) (xmm: Xmm) (base_: Reg) (disp: int) =
    let xmmR = Xmm.rexBit xmm
    let baseB = hi base_
    let rexBytes = sseRex xmmR baseB
    let needSib = lo base_ = 4
    if disp = 0 && lo base_ <> 5 then
        if needSib then
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; 0x38uy; op; modrm 0b00 (Xmm.low3 xmm) 4; 0x24uy |] |]
        else
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; 0x38uy; op; modrm 0b00 (Xmm.low3 xmm) (lo base_) |] |]
    elif disp >= -128 && disp <= 127 then
        if needSib then
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; 0x38uy; op; modrm 0b01 (Xmm.low3 xmm) 4; 0x24uy; byte disp |] |]
        else
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; 0x38uy; op; modrm 0b01 (Xmm.low3 xmm) (lo base_); byte disp |] |]
    else
        let d = System.BitConverter.GetBytes(disp)
        if needSib then
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; 0x38uy; op; modrm 0b10 (Xmm.low3 xmm) 4; 0x24uy; d.[0]; d.[1]; d.[2]; d.[3] |] |]
        else
            Array.concat [| [| prefix |]; rexBytes; [| 0x0Fuy; 0x38uy; op; modrm 0b10 (Xmm.low3 xmm) (lo base_); d.[0]; d.[1]; d.[2]; d.[3] |] |]

// ============================================================================
// SSE data movement
// ============================================================================

/// MOVDQA xmm, [base+disp] — aligned 128-bit load (66 0F 6F /r)
let movdqa_load (dst: Xmm) (base_: Reg) (disp: int) = sseMem 0x66uy 0x6Fuy dst base_ disp

/// MOVDQA [base+disp], xmm — aligned 128-bit store (66 0F 7F /r)
let movdqa_store (base_: Reg) (disp: int) (src: Xmm) = sseMem 0x66uy 0x7Fuy src base_ disp

/// MOVDQU xmm, [base+disp] — unaligned 128-bit load (F3 0F 6F /r)
let movdqu_load (dst: Xmm) (base_: Reg) (disp: int) = sseMem 0xF3uy 0x6Fuy dst base_ disp

/// MOVDQU [base+disp], xmm — unaligned 128-bit store (F3 0F 7F /r)
let movdqu_store (base_: Reg) (disp: int) (src: Xmm) = sseMem 0xF3uy 0x7Fuy src base_ disp

/// MOVDQA xmm, xmm — register-to-register copy (66 0F 6F /r)
let movdqa_rr (dst: Xmm) (src: Xmm) = sseRR 0x66uy 0x6Fuy dst src

/// MOVD xmm, r32 — GP32 to XMM low (66 0F 6E /r, no REX.W)
let movd_toXmm (dst: Xmm) (src: Reg) =
    Array.concat [|
        [| 0x66uy |]; sseRex (Xmm.rexBit dst) (hi src)
        [| 0x0Fuy; 0x6Euy; modrm 0b11 (Xmm.low3 dst) (lo src) |]
    |]

/// MOVD r32, xmm — XMM low to GP32 (66 0F 7E /r, no REX.W)
let movd_fromXmm (dst: Reg) (src: Xmm) =
    Array.concat [|
        [| 0x66uy |]; sseRex (Xmm.rexBit src) (hi dst)
        [| 0x0Fuy; 0x7Euy; modrm 0b11 (Xmm.low3 src) (lo dst) |]
    |]

// ============================================================================
// SSE integer arithmetic
// ============================================================================

/// PADDD xmm, xmm — packed add 32-bit (66 0F FE /r)
let paddd (dst: Xmm) (src: Xmm) = sseRR 0x66uy 0xFEuy dst src

/// PADDQ xmm, xmm — packed add 64-bit (66 0F D4 /r)
let paddq (dst: Xmm) (src: Xmm) = sseRR 0x66uy 0xD4uy dst src

/// PMULUDQ xmm, xmm — unsigned multiply 32→64 (66 0F F4 /r)
let pmuludq (dst: Xmm) (src: Xmm) = sseRR 0x66uy 0xF4uy dst src

// ============================================================================
// SSE bitwise logic
// ============================================================================

/// PXOR xmm, xmm (66 0F EF /r)
let pxor (dst: Xmm) (src: Xmm) = sseRR 0x66uy 0xEFuy dst src

/// POR xmm, xmm (66 0F EB /r)
let por (dst: Xmm) (src: Xmm) = sseRR 0x66uy 0xEBuy dst src

/// PAND xmm, xmm (66 0F DB /r)
let pand (dst: Xmm) (src: Xmm) = sseRR 0x66uy 0xDBuy dst src

/// PANDN xmm, xmm (66 0F DF /r)
let pandn (dst: Xmm) (src: Xmm) = sseRR 0x66uy 0xDFuy dst src

// ============================================================================
// SSE shifts
// ============================================================================

/// PSLLD xmm, imm8 — shift left dwords (66 0F 72 /6 ib)
let pslld_imm (dst: Xmm) (imm: byte) = sseExtI 0x66uy 0x72uy 6 dst imm

/// PSRLD xmm, imm8 — shift right dwords (66 0F 72 /2 ib)
let psrld_imm (dst: Xmm) (imm: byte) = sseExtI 0x66uy 0x72uy 2 dst imm

/// PSLLQ xmm, imm8 — shift left qwords (66 0F 73 /6 ib)
let psllq_imm (dst: Xmm) (imm: byte) = sseExtI 0x66uy 0x73uy 6 dst imm

/// PSRLQ xmm, imm8 — shift right qwords (66 0F 73 /2 ib)
let psrlq_imm (dst: Xmm) (imm: byte) = sseExtI 0x66uy 0x73uy 2 dst imm

/// PSLLDQ xmm, imm8 — byte shift left 128-bit (66 0F 73 /7 ib)
let pslldq_imm (dst: Xmm) (imm: byte) = sseExtI 0x66uy 0x73uy 7 dst imm

/// PSRLDQ xmm, imm8 — byte shift right 128-bit (66 0F 73 /3 ib)
let psrldq_imm (dst: Xmm) (imm: byte) = sseExtI 0x66uy 0x73uy 3 dst imm

// ============================================================================
// SSE shuffle/interleave
// ============================================================================

/// PSHUFD xmm, xmm, imm8 (66 0F 70 /r ib)
let pshufd (dst: Xmm) (src: Xmm) (imm: byte) = sseRRI 0x66uy 0x70uy dst src imm

/// PSHUFB xmm, xmm — SSSE3 byte shuffle (66 0F 38 00 /r)
let pshufb (dst: Xmm) (src: Xmm) = sse38RR 0x66uy 0x00uy dst src

/// PUNPCKLQDQ xmm, xmm — interleave low qwords (66 0F 6C /r)
let punpcklqdq (dst: Xmm) (src: Xmm) = sseRR 0x66uy 0x6Cuy dst src

/// PUNPCKHQDQ xmm, xmm — interleave high qwords (66 0F 6D /r)
let punpckhqdq (dst: Xmm) (src: Xmm) = sseRR 0x66uy 0x6Duy dst src

// ============================================================================
// AES-NI instructions (all 66 0F 38 XX /r)
// ============================================================================

/// AESENC xmm, xmm (66 0F 38 DC /r)
let aesenc (dst: Xmm) (src: Xmm) = sse38RR 0x66uy 0xDCuy dst src

/// AESENCLAST xmm, xmm (66 0F 38 DD /r)
let aesenclast (dst: Xmm) (src: Xmm) = sse38RR 0x66uy 0xDDuy dst src

/// AESDEC xmm, xmm (66 0F 38 DE /r)
let aesdec (dst: Xmm) (src: Xmm) = sse38RR 0x66uy 0xDEuy dst src

/// AESDECLAST xmm, xmm (66 0F 38 DF /r)
let aesdeclast (dst: Xmm) (src: Xmm) = sse38RR 0x66uy 0xDFuy dst src

/// AESIMC xmm, xmm — inverse mix columns (66 0F 38 DB /r)
let aesimc (dst: Xmm) (src: Xmm) = sse38RR 0x66uy 0xDBuy dst src

/// AESKEYGENASSIST xmm, xmm, imm8 (66 0F 3A DF /r ib)
let aeskeygenassist (dst: Xmm) (src: Xmm) (imm: byte) = sse3ARI 0x66uy 0xDFuy dst src imm

// ============================================================================
// SHA-NI instructions (NP 0F 38 XX /r — no prefix)
// ============================================================================

/// SHA256RNDS2 xmm, xmm — implicit XMM0 (NP 0F 38 CB /r)
let sha256rnds2 (dst: Xmm) (src: Xmm) = sse38RR_NP 0xCBuy dst src

/// SHA256MSG1 xmm, xmm (NP 0F 38 CC /r)
let sha256msg1 (dst: Xmm) (src: Xmm) = sse38RR_NP 0xCCuy dst src

/// SHA256MSG2 xmm, xmm (NP 0F 38 CD /r)
let sha256msg2 (dst: Xmm) (src: Xmm) = sse38RR_NP 0xCDuy dst src

// ============================================================================
// Carry-less multiply
// ============================================================================

/// PCLMULQDQ xmm, xmm, imm8 (66 0F 3A 44 /r ib)
let pclmulqdq (dst: Xmm) (src: Xmm) (imm: byte) = sse3ARI 0x66uy 0x44uy dst src imm

// ============================================================================
// Additional GP instructions
// ============================================================================

/// ROL r64, imm8 (REX.W C1 /0 ib)
let rolImm (dst: Reg) (imm: byte) =
    Array.append (extOp 0xC1uy 0 dst) [| imm |]

/// ROR r64, imm8 (REX.W C1 /1 ib)
let rorImm (dst: Reg) (imm: byte) =
    Array.append (extOp 0xC1uy 1 dst) [| imm |]

/// ROL r32, imm8 ([optREX] C1 /0 ib)
let rolImm32 (dst: Reg) (imm: byte) =
    Array.append (extOp32 0xC1uy 0 dst) [| imm |]

/// ROR r32, imm8 ([optREX] C1 /1 ib)
let rorImm32 (dst: Reg) (imm: byte) =
    Array.append (extOp32 0xC1uy 1 dst) [| imm |]

/// BSWAP r64 (REX.W 0F C8+rd)
let bswap (dst: Reg) =
    Array.append (rexW 0 0 (hi dst)) [| 0x0Fuy; 0xC8uy + byte (lo dst) |]

/// BSWAP r32 ([optREX] 0F C8+rd)
let bswap32 (dst: Reg) =
    let r = optRex (enum 0) (enum 0) dst
    if r <> 0uy then [| r; 0x0Fuy; 0xC8uy + byte (lo dst) |]
    else [| 0x0Fuy; 0xC8uy + byte (lo dst) |]

/// RDRAND r64 (REX.W 0F C7 /6)
let rdrand (dst: Reg) =
    Array.append (rexW 0 0 (hi dst)) [| 0x0Fuy; 0xC7uy; modrm 0b11 6 (lo dst) |]

/// RDSEED r64 (REX.W 0F C7 /7)
let rdseed (dst: Reg) =
    Array.append (rexW 0 0 (hi dst)) [| 0x0Fuy; 0xC7uy; modrm 0b11 7 (lo dst) |]

/// NOT r64 (REX.W F7 /2)
let notReg (dst: Reg) = extOp 0xF7uy 2 dst

/// NOT r32 ([optREX] F7 /2)
let notReg32 (dst: Reg) = extOp32 0xF7uy 2 dst

/// ADD r64, r64 (REX.W 01 /r)
let addRegReg (dst: Reg) (src: Reg) = rrOp 0x01uy dst src

/// ADD r32, r32 (no REX.W)
let addRegReg32 (dst: Reg) (src: Reg) = rrOp32 0x01uy dst src

/// CMP r64, r64 (REX.W 39 /r)
let cmpRegReg (dst: Reg) (src: Reg) = rrOp 0x39uy dst src

/// MOV r64, r64 (REX.W 89 /r)
let movRegReg (dst: Reg) (src: Reg) = rrOp 0x89uy dst src
