/// x86-64 instruction encoding
module Fsc.Asm.Encoding

open Fsc.Asm.BinaryWriter

/// x64 registers
type Reg =
    | RAX = 0  | RCX = 1  | RDX = 2  | RBX = 3
    | RSP = 4  | RBP = 5  | RSI = 6  | RDI = 7
    | R8  = 8  | R9  = 9  | R10 = 10 | R11 = 11
    | R12 = 12 | R13 = 13 | R14 = 14 | R15 = 15

module Reg =
    let inline code (r: Reg) = int r
    let inline low3 (r: Reg) = (int r) &&& 0x7
    let inline rexBit (r: Reg) = if int r >= 8 then 1 else 0

/// Target architecture: true = x86-64, false = x86 (32-bit protected mode).
/// On x86 the same opcodes without a REX prefix are the 32-bit forms, so
/// encoders consult this flag instead of having a parallel codec.
let mutable arch64 = true

/// REX prefix builder
let inline rex w r x b =
    byte (0x40 ||| (w <<< 3) ||| (r <<< 2) ||| (x <<< 1) ||| b)

/// REX.W prefix as bytes: [| 0x48|bits |] on x64, empty on x86 where the
/// unprefixed opcode is already the full-width (32-bit) form.
let rexW r x b : byte[] =
    if arch64 then [| rex 1 r x b |]
    elif (r ||| x ||| b) <> 0 then failwith "x86: R8-R15 not available"
    else [||]

/// ModR/M byte builder
let inline modrm md reg rm =
    byte ((md <<< 6) ||| ((reg &&& 0x7) <<< 3) ||| (rm &&& 0x7))

/// x64 instruction encodings
module X64 =
    /// MOV r64, imm64 (movabs). On x86: MOV r32, imm32 (immediate truncated).
    let movImm64 (dst: Reg) (imm: uint64) =
        if arch64 then
            let arr = Array.zeroCreate 10
            arr.[0] <- rex 1 0 0 (Reg.rexBit dst)
            arr.[1] <- byte (0xB8 + Reg.low3 dst)
            arr.[2] <- byte imm
            arr.[3] <- byte (imm >>> 8)
            arr.[4] <- byte (imm >>> 16)
            arr.[5] <- byte (imm >>> 24)
            arr.[6] <- byte (imm >>> 32)
            arr.[7] <- byte (imm >>> 40)
            arr.[8] <- byte (imm >>> 48)
            arr.[9] <- byte (imm >>> 56)
            arr
        else
            [| byte (0xB8 + Reg.low3 dst)
               byte imm; byte (imm >>> 8); byte (imm >>> 16); byte (imm >>> 24) |]

    /// MOV r64, r64
    let movRegReg (dst: Reg) (src: Reg) =
        Array.append (rexW (Reg.rexBit src) 0 (Reg.rexBit dst))
                     [| 0x89uy; modrm 0b11 (Reg.low3 src) (Reg.low3 dst) |]

    /// MOV r32, imm32 (zero-extends to r64)
    let movImm32 (dst: Reg) (imm: uint32) =
        bytes (fun b ->
            if Reg.rexBit dst = 1 then
                b.WriteByte(rex 0 0 0 1)
            b.WriteByte(byte (0xB8 + Reg.low3 dst))
            b.WriteUInt32LE(imm))

    /// ADD r64, r64
    let addRegReg (dst: Reg) (src: Reg) =
        bytes (fun b ->
            b.WriteBytes(rexW (Reg.rexBit src) 0 (Reg.rexBit dst))
            b.WriteByte(0x01uy)
            b.WriteByte(modrm 0b11 (Reg.low3 src) (Reg.low3 dst)))

    /// ADD r32, r32 (32-bit, no REX.W)
    let addRegReg32 (dst: Reg) (src: Reg) =
        bytes (fun b ->
            let needsRex = Reg.rexBit src = 1 || Reg.rexBit dst = 1
            if needsRex then
                b.WriteByte(rex 0 (Reg.rexBit src) 0 (Reg.rexBit dst))
            b.WriteByte(0x01uy)
            b.WriteByte(modrm 0b11 (Reg.low3 src) (Reg.low3 dst)))

    /// ADD r32, imm32 (32-bit, no REX.W)
    let addImm32_32 (dst: Reg) (imm: int32) =
        bytes (fun b ->
            if Reg.rexBit dst = 1 then
                b.WriteByte(rex 0 0 0 1)
            b.WriteByte(0x81uy)
            b.WriteByte(modrm 0b11 0 (Reg.low3 dst))
            b.WriteInt32LE(imm))

    /// SUB r64, imm32
    let subImm32 (dst: Reg) (imm: int32) =
        bytes (fun b ->
            b.WriteBytes(rexW 0 0 (Reg.rexBit dst))
            b.WriteByte(0x81uy)
            b.WriteByte(modrm 0b11 5 (Reg.low3 dst))
            b.WriteInt32LE(imm))

    /// ADD r64, imm32
    let addImm32 (dst: Reg) (imm: int32) =
        bytes (fun b ->
            b.WriteBytes(rexW 0 0 (Reg.rexBit dst))
            b.WriteByte(0x81uy)
            b.WriteByte(modrm 0b11 0 (Reg.low3 dst))
            b.WriteInt32LE(imm))

    /// XOR r64, r64 (useful for zeroing)
    let xorRegReg (dst: Reg) (src: Reg) =
        bytes (fun b ->
            b.WriteBytes(rexW (Reg.rexBit src) 0 (Reg.rexBit dst))
            b.WriteByte(0x31uy)
            b.WriteByte(modrm 0b11 (Reg.low3 src) (Reg.low3 dst)))

    /// RET
    let ret () = [| 0xC3uy |]

    /// CALL r64 (indirect call through register)
    let callReg (r: Reg) =
        bytes (fun b ->
            if Reg.rexBit r = 1 then
                b.WriteByte(0x41uy)
            b.WriteByte(0xFFuy)
            b.WriteByte(modrm 0b11 0b010 (Reg.low3 r)))

    /// PUSH r64
    let push (r: Reg) =
        bytes (fun b ->
            if Reg.rexBit r = 1 then
                b.WriteByte(rex 0 0 0 1)
            b.WriteByte(byte (0x50 + Reg.low3 r)))

    /// POP r64
    let pop (r: Reg) =
        bytes (fun b ->
            if Reg.rexBit r = 1 then
                b.WriteByte(rex 0 0 0 1)
            b.WriteByte(byte (0x58 + Reg.low3 r)))

    /// CALL rel32
    let callRel32 (offset: int32) =
        bytes (fun b ->
            b.WriteByte(0xE8uy)
            b.WriteInt32LE(offset))

    /// JMP rel32
    let jmpRel32 (offset: int32) =
        bytes (fun b ->
            b.WriteByte(0xE9uy)
            b.WriteInt32LE(offset))

    /// JMP rel8 (short)
    let jmpRel8 (offset: int8) =
        [| 0xEBuy; byte offset |]

    /// CMP r64, r64
    let cmpRegReg (a: Reg) (b: Reg) =
        bytes (fun bb ->
            bb.WriteBytes(rexW (Reg.rexBit b) 0 (Reg.rexBit a))
            bb.WriteByte(0x39uy)
            bb.WriteByte(modrm 0b11 (Reg.low3 b) (Reg.low3 a)))

    /// TEST r64, r64
    let testRegReg (a: Reg) (b: Reg) =
        bytes (fun bb ->
            bb.WriteBytes(rexW (Reg.rexBit b) 0 (Reg.rexBit a))
            bb.WriteByte(0x85uy)
            bb.WriteByte(modrm 0b11 (Reg.low3 b) (Reg.low3 a)))

    /// JE rel32 (jump if equal)
    let jeRel32 (offset: int32) =
        bytes (fun b ->
            b.WriteByte(0x0Fuy)
            b.WriteByte(0x84uy)
            b.WriteInt32LE(offset))

    /// JNE rel32 (jump if not equal)
    let jneRel32 (offset: int32) =
        bytes (fun b ->
            b.WriteByte(0x0Fuy)
            b.WriteByte(0x85uy)
            b.WriteInt32LE(offset))

    /// JLE rel32 (jump if less or equal, signed)
    let jleRel32 (offset: int32) =
        bytes (fun b ->
            b.WriteByte(0x0Fuy)
            b.WriteByte(0x8Euy)
            b.WriteInt32LE(offset))

    /// IMUL r64, r64
    let imulRegReg (dst: Reg) (src: Reg) =
        bytes (fun b ->
            b.WriteBytes(rexW (Reg.rexBit dst) 0 (Reg.rexBit src))
            b.WriteByte(0x0Fuy)
            b.WriteByte(0xAFuy)
            b.WriteByte(modrm 0b11 (Reg.low3 dst) (Reg.low3 src)))

    /// NOP
    let nop () = [| 0x90uy |]

    /// INT3 (breakpoint)
    let int3 () = [| 0xCCuy |]

    /// SHR r64, imm8 (shift right by immediate)
    let shrImm (dst: Reg) (imm: int) =
        bytes (fun b ->
            b.WriteBytes(rexW 0 0 (Reg.rexBit dst))
            b.WriteByte(0xC1uy)
            b.WriteByte(modrm 0b11 5 (Reg.low3 dst))
            b.WriteByte(byte imm))

    /// SHL r64, imm8 (shift left by immediate)
    let shlImm (dst: Reg) (imm: int) =
        bytes (fun b ->
            b.WriteBytes(rexW 0 0 (Reg.rexBit dst))
            b.WriteByte(0xC1uy)
            b.WriteByte(modrm 0b11 4 (Reg.low3 dst))
            b.WriteByte(byte imm))

    /// OR r64, imm32
    let orImm32 (dst: Reg) (imm: int32) =
        bytes (fun b ->
            b.WriteBytes(rexW 0 0 (Reg.rexBit dst))
            b.WriteByte(0x81uy)
            b.WriteByte(modrm 0b11 1 (Reg.low3 dst))
            b.WriteInt32LE(imm))

    /// CMP r64, imm32
    let cmpImm32 (dst: Reg) (imm: int32) =
        bytes (fun b ->
            b.WriteBytes(rexW 0 0 (Reg.rexBit dst))
            b.WriteByte(0x81uy)
            b.WriteByte(modrm 0b11 7 (Reg.low3 dst))
            b.WriteInt32LE(imm))

    /// CMOVE r64, r64 (conditional move if equal/zero)
    let cmove (dst: Reg) (src: Reg) =
        bytes (fun b ->
            b.WriteBytes(rexW (Reg.rexBit dst) 0 (Reg.rexBit src))
            b.WriteByte(0x0Fuy)
            b.WriteByte(0x44uy)
            b.WriteByte(modrm 0b11 (Reg.low3 dst) (Reg.low3 src)))

    /// CMOVNE r64, r64 (conditional move if not equal/not zero)
    let cmovne (dst: Reg) (src: Reg) =
        bytes (fun b ->
            b.WriteBytes(rexW (Reg.rexBit dst) 0 (Reg.rexBit src))
            b.WriteByte(0x0Fuy)
            b.WriteByte(0x45uy)
            b.WriteByte(modrm 0b11 (Reg.low3 dst) (Reg.low3 src)))

    /// CMOVL r64, r64 (conditional move if less, signed)
    let cmovl (dst: Reg) (src: Reg) =
        bytes (fun b ->
            b.WriteBytes(rexW (Reg.rexBit dst) 0 (Reg.rexBit src))
            b.WriteByte(0x0Fuy)
            b.WriteByte(0x4Cuy)
            b.WriteByte(modrm 0b11 (Reg.low3 dst) (Reg.low3 src)))

    /// CMOVGE r64, r64 (conditional move if greater or equal, signed)
    let cmovge (dst: Reg) (src: Reg) =
        bytes (fun b ->
            b.WriteBytes(rexW (Reg.rexBit dst) 0 (Reg.rexBit src))
            b.WriteByte(0x0Fuy)
            b.WriteByte(0x4Duy)
            b.WriteByte(modrm 0b11 (Reg.low3 dst) (Reg.low3 src)))

/// Code buffer for building functions
type CodeBuffer() =
    let buffer = ResizeArray<byte>()

    member _.Emit(bytes: byte[]) = buffer.AddRange(bytes)
    member _.Position = buffer.Count
    member _.ToArray() = buffer.ToArray()

    /// Patch bytes at a specific offset
    member _.PatchInt32(offset: int, value: int32) =
        let bytes = System.BitConverter.GetBytes(value)
        buffer.[offset] <- bytes.[0]
        buffer.[offset + 1] <- bytes.[1]
        buffer.[offset + 2] <- bytes.[2]
        buffer.[offset + 3] <- bytes.[3]

    // Convenience emitters
    member this.MovImm64(dst, imm) = this.Emit(X64.movImm64 dst imm)
    member this.MovImm32(dst, imm) = this.Emit(X64.movImm32 dst imm)
    member this.MovRegReg(dst, src) = this.Emit(X64.movRegReg dst src)
    member this.AddRegReg(dst, src) = this.Emit(X64.addRegReg dst src)
    member this.AddImm32(dst, imm) = this.Emit(X64.addImm32 dst imm)
    member this.SubImm32(dst, imm) = this.Emit(X64.subImm32 dst imm)
    member this.XorRegReg(dst, src) = this.Emit(X64.xorRegReg dst src)
    member this.Ret() = this.Emit(X64.ret())
    member this.Push(r) = this.Emit(X64.push r)
    member this.Pop(r) = this.Emit(X64.pop r)
