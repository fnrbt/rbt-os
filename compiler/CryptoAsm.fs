/// Mini x86-64 assembler for the crypto routines (Crypto*.fs).
///
/// Self-contained: labels (always rel32), rip-relative data, and external
/// calls to other crypto routines (relocated by Compiler.compileModule, or by
/// the test harness). Kept separate from StructuredAsm because the routines
/// need rip-relative constant tables and full addressing modes, and must
/// never embed `mov r64, imm64` constants (Main.fs rewrites those that look
/// like string-literal addresses in UEFI images).
module Fsc.Asm.CryptoAsm

open System.Collections.Generic

// Register numbers (same numbering as Encoding.Reg)
let rax = 0
let rcx = 1
let rdx = 2
let rbx = 3
let rsp = 4
let rbp = 5
let rsi = 6
let rdi = 7
let r8 = 8
let r9 = 9
let r10 = 10
let r11 = 11
let r12 = 12
let r13 = 13
let r14 = 14
let r15 = 15

/// SysV argument registers in order
let argRegs = [| rdi; rsi; rdx; rcx; r8; r9 |]

/// Memory operand. Base = -1: none (absolute disp32); Index = -1: none.
/// Rip = Some label: rip-relative reference to a label (+ Disp).
type Mem = { Base: int; Index: int; Scale: int; Disp: int; Rip: string option }

let m (b: int) (d: int) = { Base = b; Index = -1; Scale = 1; Disp = d; Rip = None }
let mx (b: int) (i: int) (s: int) (d: int) = { Base = b; Index = i; Scale = s; Disp = d; Rip = None }
let rip (label: string) = { Base = -1; Index = -1; Scale = 1; Disp = 0; Rip = Some label }
let ripd (label: string) (d: int) = { Base = -1; Index = -1; Scale = 1; Disp = d; Rip = Some label }

type RM =
    | RR of int
    | RMm of Mem

// Condition codes
let cO = 0x0
let cNO = 0x1
let cB = 0x2     // below (unsigned <), carry
let cAE = 0x3    // above or equal (unsigned >=), no carry
let cE = 0x4     // equal / zero
let cNE = 0x5
let cBE = 0x6
let cA = 0x7
let cS = 0x8
let cNS = 0x9
let cL = 0xC
let cGE = 0xD
let cLE = 0xE
let cG = 0xF

let private labelCounter = ref 0

type Asm(name: string) =
    let code = ResizeArray<byte>()
    let labels = Dictionary<string, int>()
    // (pos of rel32 field, end of instruction, label)
    let fixups = ResizeArray<int * int * string>()
    // (pos of rel32 field, routine name)
    let extCalls = ResizeArray<int * string>()
    // data items: label, bytes, alignment
    let data = ResizeArray<string * byte[] * int>()

    member _.Name = name
    member _.Pos = code.Count
    member _.Byte(b: byte) = code.Add b
    member _.Bytes(bs: byte seq) = code.AddRange bs
    member _.Int32(v: int) =
        code.Add(byte v); code.Add(byte (v >>> 8)); code.Add(byte (v >>> 16)); code.Add(byte (v >>> 24))

    /// Fresh unique label
    member _.L(prefix: string) =
        labelCounter.Value <- labelCounter.Value + 1
        sprintf ".%s%d" prefix labelCounter.Value

    member _.Label(l: string) =
        if labels.ContainsKey l then failwithf "%s: duplicate label %s" name l
        labels.[l] <- code.Count

    member _.AddFixup(pos: int, endPos: int, label: string) = fixups.Add((pos, endPos, label))
    member _.AddExtCall(pos: int, target: string) = extCalls.Add((pos, target))

    /// Constant data (placed after the code). Labels must be unique.
    member _.Data(label: string, bytes: byte[], align: int) = data.Add((label, bytes, align))
    member this.Data(label: string, bytes: byte[]) = this.Data(label, bytes, 16)

    /// Finish: lay out data, resolve label fixups. Returns
    /// (code bytes, external calls as (pos of rel32, routine name)).
    member _.Finish() : byte[] * (int * string) list =
        // pad code to 16 and append data
        while code.Count % 16 <> 0 do code.Add 0xCCuy
        for (l, bs, al) in data do
            while code.Count % al <> 0 do code.Add 0uy
            if labels.ContainsKey l then failwithf "%s: duplicate data label %s" name l
            labels.[l] <- code.Count
            code.AddRange bs
        let arr = code.ToArray()
        for (pos, endPos, l) in fixups do
            match labels.TryGetValue l with
            | true, tgt ->
                let rel = tgt - endPos + (System.BitConverter.ToInt32(arr, pos))
                let b = System.BitConverter.GetBytes(int32 rel)
                System.Array.Copy(b, 0, arr, pos, 4)
            | _ -> failwithf "%s: undefined label %s" name l
        (arr, List.ofSeq extCalls)

// ============================================================================
// Encoding core
// ============================================================================

/// Emit an instruction: [prefixes][REX][opcode][ModRM][SIB][disp][imm]
/// reg = ModRM.reg field value (0..15, register or /digit).
/// byteRegs: operands are 8-bit registers (need REX for SPL/BPL/SIL/DIL).
let private emitRM (a: Asm) (prefixes: byte list) (w: bool) (opcode: byte list) (reg: int) (rm: RM) (imm: byte[]) (byteRegs: bool) =
    for p in prefixes do a.Byte p
    let rexR = (reg >>> 3) &&& 1
    let (rexX, rexB) =
        match rm with
        | RR r -> (0, (r >>> 3) &&& 1)
        | RMm mm ->
            let x = if mm.Index >= 0 then (mm.Index >>> 3) &&& 1 else 0
            let b = if mm.Base >= 0 then (mm.Base >>> 3) &&& 1 else 0
            (x, b)
    let needRexForByte =
        byteRegs && ((reg >= 4 && reg <= 7) || (match rm with RR r -> r >= 4 && r <= 7 | _ -> false))
    if w || rexR <> 0 || rexX <> 0 || rexB <> 0 || needRexForByte then
        a.Byte(byte (0x40 ||| ((if w then 1 else 0) <<< 3) ||| (rexR <<< 2) ||| (rexX <<< 1) ||| rexB))
    for o in opcode do a.Byte o
    let regBits = reg &&& 7
    match rm with
    | RR r ->
        a.Byte(byte (0xC0 ||| (regBits <<< 3) ||| (r &&& 7)))
        a.Bytes imm
    | RMm mm ->
        match mm.Rip with
        | Some l ->
            a.Byte(byte ((regBits <<< 3) ||| 5))
            let pos = a.Pos
            a.Int32 mm.Disp
            a.Bytes imm
            a.AddFixup(pos, a.Pos, l)
        | None ->
            let disp = mm.Disp
            if mm.Base < 0 then
                // [index*scale + disp32] or [disp32] via SIB with no base
                let idx = if mm.Index >= 0 then mm.Index &&& 7 else 4
                let ss = match mm.Scale with 1 -> 0 | 2 -> 1 | 4 -> 2 | 8 -> 3 | _ -> failwith "scale"
                a.Byte(byte ((regBits <<< 3) ||| 4))
                a.Byte(byte ((ss <<< 6) ||| (idx <<< 3) ||| 5))
                a.Int32 disp
            else
                let baseLo = mm.Base &&& 7
                let md =
                    if disp = 0 && baseLo <> 5 then 0
                    elif disp >= -128 && disp <= 127 then 1
                    else 2
                let needSib = mm.Index >= 0 || baseLo = 4
                if needSib then
                    if mm.Index = 4 then failwith "rsp cannot be an index"
                    let idx = if mm.Index >= 0 then mm.Index &&& 7 else 4
                    let ss = match mm.Scale with 1 -> 0 | 2 -> 1 | 4 -> 2 | 8 -> 3 | _ -> failwith "scale"
                    a.Byte(byte ((md <<< 6) ||| (regBits <<< 3) ||| 4))
                    a.Byte(byte ((ss <<< 6) ||| (idx <<< 3) ||| baseLo))
                else
                    a.Byte(byte ((md <<< 6) ||| (regBits <<< 3) ||| baseLo))
                if md = 1 then a.Byte(byte (sbyte disp))
                elif md = 2 then a.Int32 disp
            a.Bytes imm

let private i32 (v: int) = System.BitConverter.GetBytes(int32 v)

// ============================================================================
// Integer instructions (q = 64-bit, d = 32-bit)
// ============================================================================

type Asm with
    // --- moves ---
    member a.mov(dst: int, src: int) = emitRM a [] true [0x89uy] src (RR dst) [||] false
    member a.mov32(dst: int, src: int) = emitRM a [] false [0x89uy] src (RR dst) [||] false
    member a.ld(dst: int, src: Mem) = emitRM a [] true [0x8Buy] dst (RMm src) [||] false
    member a.st(dst: Mem, src: int) = emitRM a [] true [0x89uy] src (RMm dst) [||] false
    member a.ld32(dst: int, src: Mem) = emitRM a [] false [0x8Buy] dst (RMm src) [||] false
    member a.st32(dst: Mem, src: int) = emitRM a [] false [0x89uy] src (RMm dst) [||] false
    member a.st16(dst: Mem, src: int) = emitRM a [0x66uy] false [0x89uy] src (RMm dst) [||] false
    member a.st8(dst: Mem, src: int) = emitRM a [] false [0x88uy] src (RMm dst) [||] true
    member a.ld8(dst: int, src: Mem) = emitRM a [] false [0x0Fuy; 0xB6uy] dst (RMm src) [||] false   // movzx r32, byte
    member a.ld16(dst: int, src: Mem) = emitRM a [] false [0x0Fuy; 0xB7uy] dst (RMm src) [||] false  // movzx r32, word
    member a.movzx8(dst: int, src: int) = emitRM a [] false [0x0Fuy; 0xB6uy] dst (RR src) [||] true
    /// mov r32, imm32 (zero-extends). Use for any constant < 2^32.
    member a.movi(dst: int, imm: int) =
        if dst >= 8 then a.Byte 0x41uy
        a.Byte(byte (0xB8 + (dst &&& 7)))
        a.Int32 imm
    /// mov r64, sign-extended imm32
    member a.movsi(dst: int, imm: int) = emitRM a [] true [0xC7uy] 0 (RR dst) (i32 imm) false
    member a.sti(dst: Mem, imm: int) = emitRM a [] true [0xC7uy] 0 (RMm dst) (i32 imm) false   // qword, sign-extended
    member a.sti32(dst: Mem, imm: int) = emitRM a [] false [0xC7uy] 0 (RMm dst) (i32 imm) false
    member a.sti8(dst: Mem, imm: int) = emitRM a [] false [0xC6uy] 0 (RMm dst) [| byte imm |] false
    member a.lea(dst: int, src: Mem) = emitRM a [] true [0x8Duy] dst (RMm src) [||] false
    member a.cmov(cc: int, dst: int, src: int) = emitRM a [] true [0x0Fuy; byte (0x40 + cc)] dst (RR src) [||] false
    member a.cmov32(cc: int, dst: int, src: int) = emitRM a [] false [0x0Fuy; byte (0x40 + cc)] dst (RR src) [||] false
    member a.setcc(cc: int, dst: int) = emitRM a [] false [0x0Fuy; byte (0x90 + cc)] 0 (RR dst) [||] true
    member a.push(r: int) =
        if r >= 8 then a.Byte 0x41uy
        a.Byte(byte (0x50 + (r &&& 7)))
    member a.pop(r: int) =
        if r >= 8 then a.Byte 0x41uy
        a.Byte(byte (0x58 + (r &&& 7)))
    member a.ret() = a.Byte 0xC3uy
    member a.bswap(r: int) = (if true then a.Byte(byte (0x48 ||| ((r >>> 3) &&& 1)))); a.Byte 0x0Fuy; a.Byte(byte (0xC8 + (r &&& 7)))
    member a.bswap32(r: int) = (if r >= 8 then a.Byte 0x41uy); a.Byte 0x0Fuy; a.Byte(byte (0xC8 + (r &&& 7)))

    // --- ALU: op index /n for 0x81 group: add0 or1 adc2 sbb3 and4 sub5 xor6 cmp7 ---
    member private a.alu(n: int, w: bool, dst: int, src: int) = emitRM a [] w [byte (n * 8 + 1)] src (RR dst) [||] false
    member private a.aluM(n: int, w: bool, dst: int, src: Mem) = emitRM a [] w [byte (n * 8 + 3)] dst (RMm src) [||] false
    member private a.aluMR(n: int, w: bool, dst: Mem, src: int) = emitRM a [] w [byte (n * 8 + 1)] src (RMm dst) [||] false
    member private a.aluI(n: int, w: bool, dst: int, imm: int) =
        if imm >= -128 && imm <= 127 then emitRM a [] w [0x83uy] n (RR dst) [| byte (sbyte imm) |] false
        else emitRM a [] w [0x81uy] n (RR dst) (i32 imm) false
    member private a.aluMI(n: int, w: bool, dst: Mem, imm: int) =
        if imm >= -128 && imm <= 127 then emitRM a [] w [0x83uy] n (RMm dst) [| byte (sbyte imm) |] false
        else emitRM a [] w [0x81uy] n (RMm dst) (i32 imm) false

    member a.add(d: int, s: int) = a.alu(0, true, d, s)
    member a.or_(d: int, s: int) = a.alu(1, true, d, s)
    member a.adc(d: int, s: int) = a.alu(2, true, d, s)
    member a.sbb(d: int, s: int) = a.alu(3, true, d, s)
    member a.and_(d: int, s: int) = a.alu(4, true, d, s)
    member a.sub(d: int, s: int) = a.alu(5, true, d, s)
    member a.xor(d: int, s: int) = a.alu(6, true, d, s)
    member a.cmp(d: int, s: int) = a.alu(7, true, d, s)
    member a.add32(d: int, s: int) = a.alu(0, false, d, s)
    member a.or32(d: int, s: int) = a.alu(1, false, d, s)
    member a.and32(d: int, s: int) = a.alu(4, false, d, s)
    member a.sub32(d: int, s: int) = a.alu(5, false, d, s)
    member a.xor32(d: int, s: int) = a.alu(6, false, d, s)
    member a.cmp32(d: int, s: int) = a.alu(7, false, d, s)

    member a.addm(d: int, s: Mem) = a.aluM(0, true, d, s)
    member a.orm(d: int, s: Mem) = a.aluM(1, true, d, s)
    member a.adcm(d: int, s: Mem) = a.aluM(2, true, d, s)
    member a.sbbm(d: int, s: Mem) = a.aluM(3, true, d, s)
    member a.andm(d: int, s: Mem) = a.aluM(4, true, d, s)
    member a.subm(d: int, s: Mem) = a.aluM(5, true, d, s)
    member a.xorm(d: int, s: Mem) = a.aluM(6, true, d, s)
    member a.cmpm(d: int, s: Mem) = a.aluM(7, true, d, s)
    member a.add32m(d: int, s: Mem) = a.aluM(0, false, d, s)
    member a.xor32m(d: int, s: Mem) = a.aluM(6, false, d, s)
    member a.and32m(d: int, s: Mem) = a.aluM(4, false, d, s)

    member a.addmr(d: Mem, s: int) = a.aluMR(0, true, d, s)
    member a.ormr(d: Mem, s: int) = a.aluMR(1, true, d, s)
    member a.adcmr(d: Mem, s: int) = a.aluMR(2, true, d, s)
    member a.andmr(d: Mem, s: int) = a.aluMR(4, true, d, s)
    member a.submr(d: Mem, s: int) = a.aluMR(5, true, d, s)
    member a.xormr(d: Mem, s: int) = a.aluMR(6, true, d, s)
    member a.add32mr(d: Mem, s: int) = a.aluMR(0, false, d, s)
    member a.xor32mr(d: Mem, s: int) = a.aluMR(6, false, d, s)

    member a.addi(d: int, i: int) = a.aluI(0, true, d, i)
    member a.ori(d: int, i: int) = a.aluI(1, true, d, i)
    member a.adci(d: int, i: int) = a.aluI(2, true, d, i)
    member a.sbbi(d: int, i: int) = a.aluI(3, true, d, i)
    member a.andi(d: int, i: int) = a.aluI(4, true, d, i)
    member a.subi(d: int, i: int) = a.aluI(5, true, d, i)
    member a.xori(d: int, i: int) = a.aluI(6, true, d, i)
    member a.cmpi(d: int, i: int) = a.aluI(7, true, d, i)
    member a.addi32(d: int, i: int) = a.aluI(0, false, d, i)
    member a.andi32(d: int, i: int) = a.aluI(4, false, d, i)
    member a.xori32(d: int, i: int) = a.aluI(6, false, d, i)
    member a.cmpi32(d: int, i: int) = a.aluI(7, false, d, i)
    member a.addmi(d: Mem, i: int) = a.aluMI(0, true, d, i)
    member a.cmpmi(d: Mem, i: int) = a.aluMI(7, true, d, i)
    member a.addmi32(d: Mem, i: int) = a.aluMI(0, false, d, i)

    member a.test(d: int, s: int) = emitRM a [] true [0x85uy] s (RR d) [||] false
    member a.test32(d: int, s: int) = emitRM a [] false [0x85uy] s (RR d) [||] false
    member a.testi(d: int, imm: int) = emitRM a [] true [0xF7uy] 0 (RR d) (i32 imm) false

    // --- unary: F7 /2 not, /3 neg, /4 mul, /5 imul ---
    member a.not_(r: int) = emitRM a [] true [0xF7uy] 2 (RR r) [||] false
    member a.neg(r: int) = emitRM a [] true [0xF7uy] 3 (RR r) [||] false
    member a.not32(r: int) = emitRM a [] false [0xF7uy] 2 (RR r) [||] false
    /// rdx:rax = rax * r (unsigned)
    member a.mul(r: int) = emitRM a [] true [0xF7uy] 4 (RR r) [||] false
    member a.mulm(s: Mem) = emitRM a [] true [0xF7uy] 4 (RMm s) [||] false
    member a.imul(d: int, s: int) = emitRM a [] true [0x0Fuy; 0xAFuy] d (RR s) [||] false
    member a.imul32(d: int, s: int) = emitRM a [] false [0x0Fuy; 0xAFuy] d (RR s) [||] false
    member a.imuli(d: int, s: int, imm: int) = emitRM a [] true [0x69uy] d (RR s) (i32 imm) false
    member a.inc(r: int) = emitRM a [] true [0xFFuy] 0 (RR r) [||] false
    member a.dec(r: int) = emitRM a [] true [0xFFuy] 1 (RR r) [||] false

    // --- shifts: C1 /n imm8: rol0 ror1 shl4 shr5 sar7 ---
    member private a.sh(n: int, w: bool, r: int, imm: int) = emitRM a [] w [0xC1uy] n (RR r) [| byte imm |] false
    member a.rol(r: int, i: int) = a.sh(0, true, r, i)
    member a.ror(r: int, i: int) = a.sh(1, true, r, i)
    member a.shl(r: int, i: int) = a.sh(4, true, r, i)
    member a.shr(r: int, i: int) = a.sh(5, true, r, i)
    member a.sar(r: int, i: int) = a.sh(7, true, r, i)
    member a.rol32(r: int, i: int) = a.sh(0, false, r, i)
    member a.ror32(r: int, i: int) = a.sh(1, false, r, i)
    member a.shl32(r: int, i: int) = a.sh(4, false, r, i)
    member a.shr32(r: int, i: int) = a.sh(5, false, r, i)
    member a.sar32(r: int, i: int) = a.sh(7, false, r, i)
    /// shifts by CL
    member a.shlcl(r: int) = emitRM a [] true [0xD3uy] 4 (RR r) [||] false
    member a.shrcl(r: int) = emitRM a [] true [0xD3uy] 5 (RR r) [||] false
    member a.sarcl(r: int) = emitRM a [] true [0xD3uy] 7 (RR r) [||] false
    /// shld dst, src, imm / shrd dst, src, imm
    member a.shld(d: int, s: int, i: int) = emitRM a [] true [0x0Fuy; 0xA4uy] s (RR d) [| byte i |] false
    member a.shrd(d: int, s: int, i: int) = emitRM a [] true [0x0Fuy; 0xACuy] s (RR d) [| byte i |] false
    /// bt r, imm -> CF
    member a.bti(r: int, i: int) = emitRM a [] true [0x0Fuy; 0xBAuy] 4 (RR r) [| byte i |] false

    // --- control flow ---
    member a.jmp(l: string) =
        a.Byte 0xE9uy
        let pos = a.Pos
        a.Int32 0
        a.AddFixup(pos, a.Pos, l)
    member a.jcc(cc: int, l: string) =
        a.Byte 0x0Fuy; a.Byte(byte (0x80 + cc))
        let pos = a.Pos
        a.Int32 0
        a.AddFixup(pos, a.Pos, l)
    /// call a local label
    member a.callL(l: string) =
        a.Byte 0xE8uy
        let pos = a.Pos
        a.Int32 0
        a.AddFixup(pos, a.Pos, l)
    /// call another crypto routine by name (linker relocation)
    member a.call(routine: string) =
        a.Byte 0xE8uy
        let pos = a.Pos
        a.Int32 0
        a.AddExtCall(pos, routine)
    /// tail-jump to another crypto routine by name
    member a.jmpExt(routine: string) =
        a.Byte 0xE9uy
        let pos = a.Pos
        a.Int32 0
        a.AddExtCall(pos, routine)
    member a.cpuid() = a.Bytes [0x0Fuy; 0xA2uy]
    member a.rdrand(r: int) = emitRM a [] true [0x0Fuy; 0xC7uy] 6 (RR r) [||] false
    member a.rdseed(r: int) = emitRM a [] true [0x0Fuy; 0xC7uy] 7 (RR r) [||] false
    member a.lfence() = a.Bytes [0x0Fuy; 0xAEuy; 0xE8uy]
    member a.xgetbv() = a.Bytes [0x0Fuy; 0x01uy; 0xD0uy]
    member a.repStosb() = a.Bytes [0xF3uy; 0xAAuy]
    member a.repMovsb() = a.Bytes [0xF3uy; 0xA4uy]

// ============================================================================
// SSE / AES-NI / PCLMUL / SHA-NI (legacy SSE encoding; xmm 0..15)
// ============================================================================

type Asm with
    member private a.sse(pfx: byte list, opc: byte list, d: int, s: RM, imm: byte[]) =
        emitRM a pfx false opc d s imm false
    member a.movdqu(d: int, s: Mem) = a.sse([0xF3uy], [0x0Fuy; 0x6Fuy], d, RMm s, [||])
    member a.movdqus(d: Mem, s: int) = a.sse([0xF3uy], [0x0Fuy; 0x7Fuy], s, RMm d, [||])
    member a.movdqa(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0x6Fuy], d, RR s, [||])
    member a.movdqam(d: int, s: Mem) = a.sse([0x66uy], [0x0Fuy; 0x6Fuy], d, RMm s, [||])   // aligned load
    member a.movdqams(d: Mem, s: int) = a.sse([0x66uy], [0x0Fuy; 0x7Fuy], s, RMm d, [||])  // aligned store
    /// movq xmm, r64 / movq r64, xmm
    member a.movqx(x: int, r: int) = emitRM a [0x66uy] true [0x0Fuy; 0x6Euy] x (RR r) [||] false
    member a.movqr(r: int, x: int) = emitRM a [0x66uy] true [0x0Fuy; 0x7Euy] x (RR r) [||] false
    member a.movdx(x: int, r: int) = emitRM a [0x66uy] false [0x0Fuy; 0x6Euy] x (RR r) [||] false
    member a.movdr(r: int, x: int) = emitRM a [0x66uy] false [0x0Fuy; 0x7Euy] x (RR r) [||] false
    member a.movqxm(x: int, s: Mem) = a.sse([0xF3uy], [0x0Fuy; 0x7Euy], x, RMm s, [||])   // movq xmm, m64
    member a.movqmx(d: Mem, x: int) = a.sse([0x66uy], [0x0Fuy; 0xD6uy], x, RMm d, [||])   // movq m64, xmm
    member a.pxor(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0xEFuy], d, RR s, [||])
    member a.pxorm(d: int, s: Mem) = a.sse([0x66uy], [0x0Fuy; 0xEFuy], d, RMm s, [||])
    member a.pand(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0xDBuy], d, RR s, [||])
    member a.pandm(d: int, s: Mem) = a.sse([0x66uy], [0x0Fuy; 0xDBuy], d, RMm s, [||])
    member a.pandn(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0xDFuy], d, RR s, [||])
    member a.por(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0xEBuy], d, RR s, [||])
    member a.paddd(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0xFEuy], d, RR s, [||])
    member a.padddm(d: int, s: Mem) = a.sse([0x66uy], [0x0Fuy; 0xFEuy], d, RMm s, [||])
    member a.paddq(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0xD4uy], d, RR s, [||])
    member a.psubd(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0xFAuy], d, RR s, [||])
    member a.pcmpeqd(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0x76uy], d, RR s, [||])
    member a.pshufd(d: int, s: int, imm: int) = a.sse([0x66uy], [0x0Fuy; 0x70uy], d, RR s, [| byte imm |])
    member a.pshufb(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0x38uy; 0x00uy], d, RR s, [||])
    member a.pshufbm(d: int, s: Mem) = a.sse([0x66uy], [0x0Fuy; 0x38uy; 0x00uy], d, RMm s, [||])
    member a.palignr(d: int, s: int, imm: int) = a.sse([0x66uy], [0x0Fuy; 0x3Auy; 0x0Fuy], d, RR s, [| byte imm |])
    member a.punpcklqdq(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0x6Cuy], d, RR s, [||])
    member a.punpckhqdq(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0x6Duy], d, RR s, [||])
    member a.pslld(d: int, imm: int) = a.sse([0x66uy], [0x0Fuy; 0x72uy], 6, RR d, [| byte imm |])
    member a.psrld(d: int, imm: int) = a.sse([0x66uy], [0x0Fuy; 0x72uy], 2, RR d, [| byte imm |])
    member a.psrad(d: int, imm: int) = a.sse([0x66uy], [0x0Fuy; 0x72uy], 4, RR d, [| byte imm |])
    member a.psllq(d: int, imm: int) = a.sse([0x66uy], [0x0Fuy; 0x73uy], 6, RR d, [| byte imm |])
    member a.psrlq(d: int, imm: int) = a.sse([0x66uy], [0x0Fuy; 0x73uy], 2, RR d, [| byte imm |])
    member a.pslldq(d: int, imm: int) = a.sse([0x66uy], [0x0Fuy; 0x73uy], 7, RR d, [| byte imm |])
    member a.psrldq(d: int, imm: int) = a.sse([0x66uy], [0x0Fuy; 0x73uy], 3, RR d, [| byte imm |])
    member a.pinsrd(d: int, r: int, imm: int) = emitRM a [0x66uy] false [0x0Fuy; 0x3Auy; 0x22uy] d (RR r) [| byte imm |] false
    member a.pextrd(r: int, x: int, imm: int) = emitRM a [0x66uy] false [0x0Fuy; 0x3Auy; 0x16uy] x (RR r) [| byte imm |] false
    member a.aesenc(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0x38uy; 0xDCuy], d, RR s, [||])
    member a.aesencm(d: int, s: Mem) = a.sse([0x66uy], [0x0Fuy; 0x38uy; 0xDCuy], d, RMm s, [||])
    member a.aesenclast(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0x38uy; 0xDDuy], d, RR s, [||])
    member a.aesenclastm(d: int, s: Mem) = a.sse([0x66uy], [0x0Fuy; 0x38uy; 0xDDuy], d, RMm s, [||])
    member a.aesdec(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0x38uy; 0xDEuy], d, RR s, [||])
    member a.aesdecm(d: int, s: Mem) = a.sse([0x66uy], [0x0Fuy; 0x38uy; 0xDEuy], d, RMm s, [||])
    member a.aesdeclast(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0x38uy; 0xDFuy], d, RR s, [||])
    member a.aesdeclastm(d: int, s: Mem) = a.sse([0x66uy], [0x0Fuy; 0x38uy; 0xDFuy], d, RMm s, [||])
    member a.aesimc(d: int, s: int) = a.sse([0x66uy], [0x0Fuy; 0x38uy; 0xDBuy], d, RR s, [||])
    member a.aeskeygenassist(d: int, s: int, imm: int) = a.sse([0x66uy], [0x0Fuy; 0x3Auy; 0xDFuy], d, RR s, [| byte imm |])
    member a.pclmulqdq(d: int, s: int, imm: int) = a.sse([0x66uy], [0x0Fuy; 0x3Auy; 0x44uy], d, RR s, [| byte imm |])
    member a.shufps(d: int, s: int, imm: int) = a.sse([], [0x0Fuy; 0xC6uy], d, RR s, [| byte imm |])
    member a.sha1rnds4(d: int, s: int, imm: int) = a.sse([], [0x0Fuy; 0x3Auy; 0xCCuy], d, RR s, [| byte imm |])
    member a.sha1nexte(d: int, s: int) = a.sse([], [0x0Fuy; 0x38uy; 0xC8uy], d, RR s, [||])
    member a.sha1msg1(d: int, s: int) = a.sse([], [0x0Fuy; 0x38uy; 0xC9uy], d, RR s, [||])
    member a.sha1msg2(d: int, s: int) = a.sse([], [0x0Fuy; 0x38uy; 0xCAuy], d, RR s, [||])
    member a.sha256rnds2(d: int, s: int) = a.sse([], [0x0Fuy; 0x38uy; 0xCBuy], d, RR s, [||])   // implicit xmm0
    member a.sha256msg1(d: int, s: int) = a.sse([], [0x0Fuy; 0x38uy; 0xCCuy], d, RR s, [||])
    member a.sha256msg2(d: int, s: int) = a.sse([], [0x0Fuy; 0x38uy; 0xCDuy], d, RR s, [||])

// ============================================================================
// Routine scaffolding
// ============================================================================

/// Standard frame: push rbp; mov rbp,rsp; push <saved>; sub rsp, frame; and rsp,-64.
/// Locals are addressed from rsp (64-byte aligned). Stack arguments (7th+)
/// are at [rbp + 16 + 8*k].
type Frame = { Saved: int list; Size: int }

let prologue (a: Asm) (saved: int list) (frame: int) : Frame =
    a.push rbp
    a.mov(rbp, rsp)
    for r in saved do a.push r
    let sz = (frame + 63) &&& ~~~63
    if sz > 0 then
        a.subi(rsp, sz)
        a.andi(rsp, -64)
    { Saved = saved; Size = sz }

let epilogue (a: Asm) (f: Frame) =
    a.lea(rsp, m rbp (-8 * f.Saved.Length))
    for r in List.rev f.Saved do a.pop r
    a.pop rbp
    a.ret()

/// Address of the k-th stack argument (k = 0 for the 7th argument) after prologue
let stackArg (k: int) = m rbp (16 + 8 * k)

/// Callee-saved registers in SysV
let calleeSaved = [ rbx; r12; r13; r14; r15 ]

/// Simple counted loop helper: body runs while reg <> 0 (tested at top).
let loopWhileNZ (a: Asm) (reg: int) (body: unit -> unit) =
    let top = a.L "lp"
    let exit = a.L "lx"
    a.Label top
    a.test(reg, reg)
    a.jcc(cE, exit)
    body ()
    a.jmp top
    a.Label exit

/// Constant-time secure zero of n bytes at [ptr] (n constant). Clobbers rax.
let zeroBytes (a: Asm) (ptr: int) (off: int) (n: int) =
    a.xor32(rax, rax)
    let mutable i = 0
    while i + 8 <= n do
        a.st(m ptr (off + i), rax); i <- i + 8
    while i < n do
        a.st8(m ptr (off + i), rax); i <- i + 1

let u32le (v: uint32) = System.BitConverter.GetBytes v
let u64le (v: uint64) = System.BitConverter.GetBytes v
let u32arr (vs: uint32[]) = vs |> Array.collect u32le
let u64arr (vs: uint64[]) = vs |> Array.collect u64le

// ============================================================================
// Straight-line 64-bit code generator with a simple register allocator.
// Used for bit-sliced circuits (soft AES): values are virtual, operations are
// recorded, then registers are assigned by liveness (rax is the scratch, the
// pool is given by the caller, values that don't fit go to stack slots).
// All operations are data-independent (no branches, no table lookups).
// ============================================================================

type GV = int

type private GOp =
    | GLoad of GV * Mem
    | GLoad32 of GV * Mem
    | GStore of Mem * GV
    | GStore32 of Mem * GV
    | GBin of GV * int * GV * GV       // 0 xor, 1 and, 2 or, 3 sub, 4 add
    | GNot of GV * GV
    | GSh of GV * int * GV * int       // 0 shl, 1 shr, 2 rol, 3 ror
    | GAndC of GV * GV * string        // and with rip constant
    | GCopy of GV * GV

type Gen(a: Asm, pool: int list, slotBase: Mem) =
    let ops = ResizeArray<GOp>()
    let mutable next = 0
    let consts = System.Collections.Generic.Dictionary<uint64, string>()
    let fresh () = let v = next in next <- next + 1; v
    member _.Load(mm: Mem) = let v = fresh () in ops.Add(GLoad(v, mm)); v
    member _.Store(mm: Mem, v: GV) = ops.Add(GStore(mm, v))
    member _.Load32(mm: Mem) = let v = fresh () in ops.Add(GLoad32(v, mm)); v
    member _.Store32(mm: Mem, v: GV) = ops.Add(GStore32(mm, v))
    member _.Xor(x: GV, y: GV) = let v = fresh () in ops.Add(GBin(v, 0, x, y)); v
    member _.And(x: GV, y: GV) = let v = fresh () in ops.Add(GBin(v, 1, x, y)); v
    member _.Or(x: GV, y: GV) = let v = fresh () in ops.Add(GBin(v, 2, x, y)); v
    member _.Sub(x: GV, y: GV) = let v = fresh () in ops.Add(GBin(v, 3, x, y)); v
    member _.Not(x: GV) = let v = fresh () in ops.Add(GNot(v, x)); v
    member _.Shl(x: GV, n: int) = let v = fresh () in ops.Add(GSh(v, 0, x, n)); v
    member _.Shr(x: GV, n: int) = let v = fresh () in ops.Add(GSh(v, 1, x, n)); v
    member _.Rol(x: GV, n: int) = let v = fresh () in ops.Add(GSh(v, 2, x, n)); v
    member _.Ror(x: GV, n: int) = let v = fresh () in ops.Add(GSh(v, 3, x, n)); v
    member _.AndC(x: GV, c: uint64) =
        let l =
            match consts.TryGetValue c with
            | true, l -> l
            | _ ->
                let l = a.L "gc"
                a.Data(l, u64le c, 8)
                consts.[c] <- l
                l
        let v = fresh ()
        ops.Add(GAndC(v, x, l))
        v
    member g.XorN(xs: GV list) = xs |> List.reduce (fun x y -> g.Xor(x, y))

    /// Number of stack slots needed is returned; slots are 8 bytes at slotBase.
    member _.Emit() : int =
        // last use of each value
        let lastUse = Array.create next -1
        let uses (op: GOp) =
            match op with
            | GLoad _ | GLoad32 _ -> []
            | GStore(_, v) | GStore32(_, v) -> [ v ]
            | GBin(_, _, x, y) -> [ x; y ]
            | GNot(_, x) | GSh(_, _, x, _) | GAndC(_, x, _) | GCopy(_, x) -> [ x ]
        ops |> Seq.iteri (fun i op -> for u in uses op do lastUse.[u] <- i)
        // location: >= 0 register, < 0 slot (-1 - k)
        let loc = Array.create next System.Int32.MinValue
        let deadLoc = System.Int32.MinValue + 1
        let free = System.Collections.Generic.Stack<int>(List.rev pool)
        let freeSlots = System.Collections.Generic.Stack<int>()
        let mutable nslots = 0
        let regOwner = System.Collections.Generic.Dictionary<int, int>()
        let memOf (l: int) = { slotBase with Disp = slotBase.Disp + 8 * (-1 - l) }
        let alloc () =
            if free.Count > 0 then free.Pop()
            elif freeSlots.Count > 0 then -1 - freeSlots.Pop()
            else
                let k = nslots
                nslots <- nslots + 1
                -1 - k
        let release (l: int) =
            if l >= 0 then free.Push l else freeSlots.Push(-1 - l)
        for i in 0 .. ops.Count - 1 do
            let op = ops.[i]
            let dying = uses op |> List.filter (fun u -> lastUse.[u] = i) |> List.distinct
            // define dst; may reuse the first operand's location when it dies here
            let defineReuse (dst: GV) (first: GV) =
                if lastUse.[dst] < 0 then deadLoc   // dead value: compute into rax and drop
                elif lastUse.[first] = i && loc.[first] >= 0 then loc.[first]
                else alloc ()
            let emitDst (dst: GV) (l: int) (compute: int -> unit) =
                // compute into register r then place
                if l = deadLoc then compute rax
                elif l >= 0 then compute l
                else
                    compute rax
                    a.st(memOf l, rax)
                if l <> deadLoc then loc.[dst] <- l
            let srcInto (r: int) (v: GV) =
                let l = loc.[v]
                if l >= 0 then (if l <> r then a.mov(r, l)) else a.ld(r, memOf l)
            match op with
            | GLoad(v, mm) ->
                let l = alloc ()
                if l >= 0 then a.ld(l, mm) else (a.ld(rax, mm); a.st(memOf l, rax))
                loc.[v] <- l
            | GLoad32(v, mm) ->
                let l = alloc ()
                if l >= 0 then a.ld32(l, mm) else (a.ld32(rax, mm); a.st(memOf l, rax))
                loc.[v] <- l
            | GStore(mm, v) ->
                let l = loc.[v]
                if l >= 0 then a.st(mm, l) else (a.ld(rax, memOf l); a.st(mm, rax))
            | GStore32(mm, v) ->
                let l = loc.[v]
                if l >= 0 then a.st32(mm, l) else (a.ld(rax, memOf l); a.st32(mm, rax))
            | GBin(v, kind, x, y) ->
                let l = defineReuse v x
                let applyOp (r: int) =
                    srcInto r x
                    let ly = loc.[y]
                    if ly >= 0 then
                        match kind with
                        | 0 -> a.xor(r, ly) | 1 -> a.and_(r, ly) | 2 -> a.or_(r, ly) | 3 -> a.sub(r, ly) | _ -> a.add(r, ly)
                    else
                        let mm = memOf ly
                        match kind with
                        | 0 -> a.xorm(r, mm) | 1 -> a.andm(r, mm) | 2 -> a.orm(r, mm) | 3 -> a.subm(r, mm) | _ -> a.addm(r, mm)
                // if y lives in the register we compute into (and x is different), use rax
                if l >= 0 && loc.[y] = l && x <> y then
                    applyOp rax
                    a.mov(l, rax)
                    loc.[v] <- l
                else emitDst v l applyOp
            | GNot(v, x) ->
                let l = defineReuse v x
                emitDst v l (fun r -> srcInto r x; a.not_ r)
            | GSh(v, kind, x, n) ->
                let l = defineReuse v x
                emitDst v l (fun r ->
                    srcInto r x
                    match kind with
                    | 0 -> a.shl(r, n) | 1 -> a.shr(r, n) | 2 -> a.rol(r, n) | _ -> a.ror(r, n))
            | GAndC(v, x, lab) ->
                let l = defineReuse v x
                emitDst v l (fun r -> srcInto r x; a.andm(r, rip lab))
            | GCopy(v, x) ->
                let l = defineReuse v x
                emitDst v l (fun r -> srcInto r x)
            // release dying operands (unless their location was taken over by the result)
            let resLoc =
                match op with
                | GBin(v, _, _, _) | GNot(v, _) | GSh(v, _, _, _) | GAndC(v, _, _) | GCopy(v, _) | GLoad(v, _) | GLoad32(v, _) ->
                    if v < loc.Length && loc.[v] <> System.Int32.MinValue then Some loc.[v] else None
                | _ -> None
            for u in dying do
                if Some loc.[u] <> resLoc then release loc.[u]
            ignore regOwner
        ops.Clear()
        nslots
