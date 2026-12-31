/// Raw AArch64 (A64) instruction encoders.
///
/// Pure functions: registers are plain ints 0..31 (31 = XZR or SP depending on
/// the instruction, exactly as in the ARM ARM), results are 32-bit instruction
/// words. Used only by the AArch64 backend (Arm64Masm.fs); see docs/BACKENDS.md.
///
/// Encodings were checked against clang/objdump (test-cps/Arm64EncodingTests.fs).
module Js.Asm.Arm64Asm

open System
#if !RBT
open System.Buffers.Binary
#endif

// ============================================================================
// Registers
// ============================================================================

module Regs =
    [<Literal>]
    let XZR = 31
    [<Literal>]
    let SP = 31
    /// Intra-procedure-call scratch registers, reserved for encoder sequences.
    /// No x64 `Reg` maps to them; emitters never name them.
    [<Literal>]
    let IP0 = 16
    [<Literal>]
    let IP1 = 17
    /// Third / fourth encoder scratch (also unmapped).
    [<Literal>]
    let TMP2 = 15
    [<Literal>]
    let TMP3 = 14
    /// Frame pointer (x64 RBP maps here) and link register.
    [<Literal>]
    let FP = 29
    [<Literal>]
    let LR = 30
    /// x18 is the platform register on macOS/Windows: never touched.
    [<Literal>]
    let Platform = 18

    /// Abstract register (Machine.Reg, 0..15) -> AArch64 register number.
    ///   R0→x8  R1→x3  R2→x2  R3→x19 SP→sp(31) FP→x29 R6→x1  R7→x0
    ///   R8→x4  R9→x5  R10→x9 R11→x10 R12→x20 R13→x21 R14→x22 R15→x23
    /// Caller-saved abstract registers map to AAPCS64 caller-saved registers and
    /// callee-saved to callee-saved (see Abi.fs). 31 means SP here: encoders
    /// must use the SP-capable instruction forms for it (add/sub imm or
    /// extended register, load/store base), never a form where 31 is XZR.
    let abstractMap = [| 8; 3; 2; 19; 31; 29; 1; 0; 4; 5; 9; 10; 20; 21; 22; 23 |]
    let inline ofAbstract (r: int) = abstractMap.[r]

    /// Abstract FReg n -> Vn (n = 0..15). Backend FP scratch: V16, V17.
    let inline ofFReg (f: int) = f
    [<Literal>]
    let VTMP0 = 16
    [<Literal>]
    let VTMP1 = 17

// ============================================================================
// Conditions
// ============================================================================

type Cond =
    | EQ = 0 | NE = 1 | HS = 2 | LO = 3 | MI = 4 | PL = 5 | VS = 6 | VC = 7
    | HI = 8 | LS = 9 | GE = 10 | LT = 11 | GT = 12 | LE = 13 | AL = 14

module Cond =
    let inline invert (c: Cond) : Cond = enum (int c ^^^ 1)

// ============================================================================
// Word helpers
// ============================================================================

let inline private u (x: int) = uint32 x
let inline private r5 (x: int) = uint32 (x &&& 31)

let toBytesArray (ws: uint32[]) : byte[] =
    let arr = Array.zeroCreate<byte> (ws.Length * 4)
    for i in 0 .. ws.Length - 1 do
        let w = ws.[i]
        let p = i * 4
        arr.[p] <- byte w
        arr.[p + 1] <- byte (w >>> 8)
        arr.[p + 2] <- byte (w >>> 16)
        arr.[p + 3] <- byte (w >>> 24)
    arr

let toBytes (words: uint32 seq) : byte[] =
    toBytesArray (Seq.toArray words)

let inline word (w: uint32) : byte[] =
    [| byte w; byte (w >>> 8); byte (w >>> 16); byte (w >>> 24) |]

let readWord (code: byte[]) (pos: int) : uint32 =
    uint32 code.[pos]
    ||| (uint32 code.[pos + 1] <<< 8)
    ||| (uint32 code.[pos + 2] <<< 16)
    ||| (uint32 code.[pos + 3] <<< 24)

let writeWord (code: byte[]) (pos: int) (w: uint32) =
    code.[pos] <- byte w
    code.[pos + 1] <- byte (w >>> 8)
    code.[pos + 2] <- byte (w >>> 16)
    code.[pos + 3] <- byte (w >>> 24)

let private popCount64 (x: uint64) : int =
#if RBT
    let mutable v = x
    v <- v - ((v >>> 1) &&& 0x5555555555555555UL)
    v <- (v &&& 0x3333333333333333UL) + ((v >>> 2) &&& 0x3333333333333333UL)
    int ((((v + (v >>> 4)) &&& 0x0F0F0F0F0F0F0F0FUL) * 0x0101010101010101UL) >>> 56)
#else
    System.Numerics.BitOperations.PopCount x
#endif

let inline private sfBit (is64: bool) = if is64 then 0x80000000u else 0u

let inline fitsSigned (bits: int) (v: int64) =
    let lim = 1L <<< (bits - 1)
    v >= -lim && v < lim

// ============================================================================
// Data processing: immediates
// ============================================================================

/// ADD/ADDS/SUB/SUBS (immediate). imm 0..4095, optionally shifted left 12.
/// Rd/Rn = 31 means SP for ADD/SUB (and Rn for ADDS/SUBS); Rd = 31 is XZR for ADDS/SUBS.
let private addSubImm (base64: uint32) (is64: bool) (rd: int) (rn: int) (imm: int) (shift12: bool) =
    if imm < 0 || imm > 4095 then invalidArg "imm" (sprintf "add/sub immediate out of range: %d" imm)
    let b = if is64 then base64 else base64 &&& 0x7FFFFFFFu
    b ||| (if shift12 then 1u <<< 22 else 0u) ||| (u imm <<< 10) ||| (r5 rn <<< 5) ||| r5 rd

let addImm is64 rd rn imm = addSubImm 0x91000000u is64 rd rn imm false
let addsImm is64 rd rn imm = addSubImm 0xB1000000u is64 rd rn imm false
let subImm is64 rd rn imm = addSubImm 0xD1000000u is64 rd rn imm false
let subsImm is64 rd rn imm = addSubImm 0xF1000000u is64 rd rn imm false
let addImmLsl12 is64 rd rn imm = addSubImm 0x91000000u is64 rd rn imm true
let subImmLsl12 is64 rd rn imm = addSubImm 0xD1000000u is64 rd rn imm true
let cmpImm is64 rn imm = subsImm is64 31 rn imm
let cmnImm is64 rn imm = addsImm is64 31 rn imm
/// MOV between SP and a GPR (ADD #0). Use for any move where either side is SP.
let movSp rd rn = addImm true rd rn 0

/// True when `imm` is encodable as an add/sub immediate (0..4095, or a multiple
/// of 4096 up to 4095<<12).
let isAddSubImm (imm: int64) =
    (imm >= 0L && imm <= 4095L) || (imm &&& 0xFFFL = 0L && imm >= 0L && (imm >>> 12) <= 4095L)

/// MOVZ / MOVK / MOVN. hw = halfword index (0..3 for 64-bit, 0..1 for 32-bit).
let movz is64 rd (imm16: int) hw = sfBit is64 ||| 0x52800000u ||| (u hw <<< 21) ||| (u (imm16 &&& 0xFFFF) <<< 5) ||| r5 rd
let movk is64 rd (imm16: int) hw = sfBit is64 ||| 0x72800000u ||| (u hw <<< 21) ||| (u (imm16 &&& 0xFFFF) <<< 5) ||| r5 rd
let movn is64 rd (imm16: int) hw = sfBit is64 ||| 0x12800000u ||| (u hw <<< 21) ||| (u (imm16 &&& 0xFFFF) <<< 5) ||| r5 rd

/// Fixed-length (4 instructions, 16 bytes) load of a 64-bit immediate:
/// MOVZ hw0; MOVK hw1; MOVK hw2; MOVK hw3. Always this length so the value can
/// be patched in place (`patchMovImm64Fixed`). The x64 `movabs` equivalent.
let movImm64Fixed (rd: int) (value: uint64) : uint32[] =
    [| movz true rd (int (value &&& 0xFFFFUL)) 0
       movk true rd (int ((value >>> 16) &&& 0xFFFFUL)) 1
       movk true rd (int ((value >>> 32) &&& 0xFFFFUL)) 2
       movk true rd (int ((value >>> 48) &&& 0xFFFFUL)) 3 |]

[<Literal>]
let MovImm64FixedSize = 16

/// Rewrite the value loaded by a `movImm64Fixed` sequence starting at `pos`.
let patchMovImm64Fixed (code: byte[]) (pos: int) (value: uint64) =
    for hw in 0 .. 3 do
        let p = pos + hw * 4
        let w = readWord code p
        let imm = uint32 ((value >>> (16 * hw)) &&& 0xFFFFUL)
        writeWord code p ((w &&& ~~~(0xFFFFu <<< 5)) ||| (imm <<< 5))

/// Read back the value of a `movImm64Fixed` sequence at `pos`.
let readMovImm64Fixed (code: byte[]) (pos: int) : uint64 =
    let mutable v = 0UL
    for hw in 0 .. 3 do
        let w = readWord code (pos + hw * 4)
        v <- v ||| (uint64 ((w >>> 5) &&& 0xFFFFu) <<< (16 * hw))
    v

/// Logical (bitmask) immediate: Some(N, immr, imms) when `value` is encodable.
let tryEncodeBitmask (is64: bool) (value: uint64) : (int * int * int) option =
    let width = if is64 then 64 else 32
    let value = if is64 then value else value &&& 0xFFFFFFFFUL
    let allOnes = if is64 then UInt64.MaxValue else 0xFFFFFFFFUL
    if value = 0UL || value = allOnes then None
    else
        // Find the smallest element size e (2..width) such that value is a
        // repetition of an e-bit pattern.
        let mutable size = width
        let mutable searching = true
        while searching && size > 2 do
            let half = size / 2
            let mask = (1UL <<< half) - 1UL
            if (value &&& mask) = ((value >>> half) &&& mask) then size <- half
            else searching <- false
        let emask = if size = 64 then UInt64.MaxValue else (1UL <<< size) - 1UL
        let elt = value &&& emask
        // elt must be a rotated run of ones.
        let rotr (x: uint64) (n: int) =
            if n = 0 then x else ((x >>> n) ||| (x <<< (size - n))) &&& emask
        let mutable result = None
        let mutable r = 0
        while result.IsNone && r < size do
            // Rotating left by r gives a value of the form 0..01..1 (ones at the bottom)?
            let candidate = rotr elt ((size - r) % size)   // rotate left by r
            let ones = popCount64 candidate
            if ones > 0 && ones < size && candidate = ((1UL <<< ones) - 1UL) then
                // elt = ROR(ones-run, r)
                let immr = r
                let nbit = if size = 64 then 1 else 0
                let sizeBits =
                    // imms high bits encode element size: 0b0xxxxx(32) 0b10xxxx(16) ...
                    match size with
                    | 64 -> 0
                    | 32 -> 0b000000
                    | 16 -> 0b100000
                    | 8 -> 0b110000
                    | 4 -> 0b111000
                    | _ -> 0b111100
                let imms = sizeBits ||| (ones - 1)
                result <- Some(nbit, immr, imms)
            r <- r + 1
        result

let private logicalImm (opc: uint32) (is64: bool) rd rn (value: uint64) =
    match tryEncodeBitmask is64 value with
    | Some(n, immr, imms) ->
        sfBit is64 ||| (opc <<< 29) ||| 0x12000000u ||| (u n <<< 22) ||| (u immr <<< 16) ||| (u imms <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
    | None -> invalidArg "value" (sprintf "not a logical immediate: 0x%X" value)

/// AND/ORR/EOR/ANDS (immediate). Throws if the value is not a bitmask
/// immediate: check `tryEncodeBitmask` first.
let andImm is64 rd rn value = logicalImm 0u is64 rd rn value
let orrImm is64 rd rn value = logicalImm 1u is64 rd rn value
let eorImm is64 rd rn value = logicalImm 2u is64 rd rn value
let andsImm is64 rd rn value = logicalImm 3u is64 rd rn value
let tstImm is64 rn value = andsImm is64 31 rn value

/// Shortest sequence loading `value` into rd (MOVZ/MOVN + MOVKs, or ORR
/// bitmask). Not patchable: use `movImm64Fixed` for patch sites.
let movImm (is64: bool) (rd: int) (value: uint64) : uint32[] =
    let value = if is64 then value else value &&& 0xFFFFFFFFUL
    let halves = if is64 then 4 else 2
    let hw i = int ((value >>> (16 * i)) &&& 0xFFFFUL)
    if value = 0UL then [| movz is64 rd 0 0 |]
    else
        let mutable zeroCount = 0
        let mutable onesCount = 0
        for i = 0 to halves - 1 do
            let h = hw i
            if h = 0 then zeroCount <- zeroCount + 1
            if h = 0xFFFF then onesCount <- onesCount + 1
        let viaMov =
            if onesCount > zeroCount then
                let mutable first = 0
                let mutable found = false
                for i = 0 to halves - 1 do
                    if not found && hw i <> 0xFFFF then
                        first <- i
                        found <- true
                let out = ResizeArray<uint32>(halves)
                out.Add(movn is64 rd (~~~(hw first) &&& 0xFFFF) first)
                for i = 0 to halves - 1 do
                    if i <> first && hw i <> 0xFFFF then out.Add(movk is64 rd (hw i) i)
                out.ToArray()
            else
                let mutable first = 0
                let mutable found = false
                for i = 0 to halves - 1 do
                    if not found && hw i <> 0 then
                        first <- i
                        found <- true
                let out = ResizeArray<uint32>(halves)
                out.Add(movz is64 rd (hw first) first)
                for i = 0 to halves - 1 do
                    if i <> first && hw i <> 0 then out.Add(movk is64 rd (hw i) i)
                out.ToArray()
        if viaMov.Length > 1 then
            match tryEncodeBitmask is64 value with
            | Some _ -> [| orrImm is64 rd 31 value |]
            | None -> viaMov
        else viaMov

// ============================================================================
// Data processing: registers
// ============================================================================

type Shift =
    | LSL = 0 | LSR = 1 | ASR = 2 | ROR = 3

let private addSubReg (base64: uint32) (is64: bool) rd rn rm (shift: Shift) (amount: int) =
    let b = if is64 then base64 else base64 &&& 0x7FFFFFFFu
    b ||| (u (int shift) <<< 22) ||| (r5 rm <<< 16) ||| (u amount <<< 10) ||| (r5 rn <<< 5) ||| r5 rd

/// ADD/ADDS/SUB/SUBS (shifted register). Register 31 is XZR here, never SP.
let addRegS is64 rd rn rm shift amount = addSubReg 0x8B000000u is64 rd rn rm shift amount
let addsRegS is64 rd rn rm shift amount = addSubReg 0xAB000000u is64 rd rn rm shift amount
let subRegS is64 rd rn rm shift amount = addSubReg 0xCB000000u is64 rd rn rm shift amount
let subsRegS is64 rd rn rm shift amount = addSubReg 0xEB000000u is64 rd rn rm shift amount
let addReg is64 rd rn rm = addRegS is64 rd rn rm Shift.LSL 0
let addsReg is64 rd rn rm = addsRegS is64 rd rn rm Shift.LSL 0
let subReg is64 rd rn rm = subRegS is64 rd rn rm Shift.LSL 0
let subsReg is64 rd rn rm = subsRegS is64 rd rn rm Shift.LSL 0
let cmpReg is64 rn rm = subsReg is64 31 rn rm
let cmnReg is64 rn rm = addsReg is64 31 rn rm
let negReg is64 rd rm = subReg is64 rd 31 rm
let negsReg is64 rd rm = subsReg is64 rd 31 rm

/// ADD/SUB with carry (ADC/ADCS/SBC/SBCS). Register 31 is XZR, never SP.
let adc is64 rd rn rm = sfBit is64 ||| 0x1A000000u ||| (r5 rm <<< 16) ||| (r5 rn <<< 5) ||| r5 rd
let adcs is64 rd rn rm = sfBit is64 ||| 0x3A000000u ||| (r5 rm <<< 16) ||| (r5 rn <<< 5) ||| r5 rd
let sbc is64 rd rn rm = sfBit is64 ||| 0x5A000000u ||| (r5 rm <<< 16) ||| (r5 rn <<< 5) ||| r5 rd
let sbcs is64 rd rn rm = sfBit is64 ||| 0x7A000000u ||| (r5 rm <<< 16) ||| (r5 rn <<< 5) ||| r5 rd

/// ADD/SUB (extended register, UXTX #amount): the forms that accept SP as Rd/Rn.
let addRegExtSp rd rn rm (amount: int) = 0x8B200000u ||| (r5 rm <<< 16) ||| (3u <<< 13) ||| (u amount <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
let subRegExtSp rd rn rm (amount: int) = 0xCB200000u ||| (r5 rm <<< 16) ||| (3u <<< 13) ||| (u amount <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
/// CMP Rn|SP, Rm (SUBS XZR, Rn|SP, Rm, UXTX).
let cmpRegExtSp rn rm = 0xEB200000u ||| (r5 rm <<< 16) ||| (3u <<< 13) ||| (r5 rn <<< 5) ||| 31u
/// ADD Xd, Xn, Wm, SXTW #amount
let addRegSxtw rd rn rm (amount: int) = 0x8B200000u ||| (r5 rm <<< 16) ||| (6u <<< 13) ||| (u amount <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
/// ADD Xd, Xn, Wm, UXTW #amount
let addRegUxtw rd rn rm (amount: int) = 0x8B200000u ||| (r5 rm <<< 16) ||| (2u <<< 13) ||| (u amount <<< 10) ||| (r5 rn <<< 5) ||| r5 rd

let private logicalReg (opcN: uint32) (is64: bool) rd rn rm (shift: Shift) (amount: int) =
    // opcN: bits 30:29 opc, bit 21 N, pre-shifted
    sfBit is64 ||| 0x0A000000u ||| opcN ||| (u (int shift) <<< 22) ||| (r5 rm <<< 16) ||| (u amount <<< 10) ||| (r5 rn <<< 5) ||| r5 rd

let andRegS is64 rd rn rm shift amount = logicalReg 0x00000000u is64 rd rn rm shift amount
let bicRegS is64 rd rn rm shift amount = logicalReg 0x00200000u is64 rd rn rm shift amount
let orrRegS is64 rd rn rm shift amount = logicalReg 0x20000000u is64 rd rn rm shift amount
let ornRegS is64 rd rn rm shift amount = logicalReg 0x20200000u is64 rd rn rm shift amount
let eorRegS is64 rd rn rm shift amount = logicalReg 0x40000000u is64 rd rn rm shift amount
let eonRegS is64 rd rn rm shift amount = logicalReg 0x40200000u is64 rd rn rm shift amount
let andsRegS is64 rd rn rm shift amount = logicalReg 0x60000000u is64 rd rn rm shift amount
let bicsRegS is64 rd rn rm shift amount = logicalReg 0x60200000u is64 rd rn rm shift amount
let andReg is64 rd rn rm = andRegS is64 rd rn rm Shift.LSL 0
let bicReg is64 rd rn rm = bicRegS is64 rd rn rm Shift.LSL 0
let orrReg is64 rd rn rm = orrRegS is64 rd rn rm Shift.LSL 0
let eorReg is64 rd rn rm = eorRegS is64 rd rn rm Shift.LSL 0
let andsReg is64 rd rn rm = andsRegS is64 rd rn rm Shift.LSL 0
let tstReg is64 rn rm = andsReg is64 31 rn rm
let mvnReg is64 rd rm = ornRegS is64 rd 31 rm Shift.LSL 0
/// MOV Xd, Xm (ORR Xd, XZR, Xm). Neither may be SP: use `movSp` for that.
let movReg is64 rd rm = orrReg is64 rd 31 rm

/// MADD/MSUB/SMADDL/UMADDL/SMULH/UMULH
let madd is64 rd rn rm ra = sfBit is64 ||| 0x1B000000u ||| (r5 rm <<< 16) ||| (r5 ra <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
let msub is64 rd rn rm ra = sfBit is64 ||| 0x1B008000u ||| (r5 rm <<< 16) ||| (r5 ra <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
let mul is64 rd rn rm = madd is64 rd rn rm 31
/// SMULL Xd, Wn, Wm (signed 32x32 -> 64)
let smull rd rn rm = 0x9B200000u ||| (r5 rm <<< 16) ||| (31u <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
/// UMULL Xd, Wn, Wm (unsigned 32x32 -> 64)
let umull rd rn rm = 0x9BA00000u ||| (r5 rm <<< 16) ||| (31u <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
let smulh rd rn rm = 0x9B400000u ||| (r5 rm <<< 16) ||| (31u <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
let umulh rd rn rm = 0x9BC00000u ||| (r5 rm <<< 16) ||| (31u <<< 10) ||| (r5 rn <<< 5) ||| r5 rd

let private dp2 (opc: uint32) (is64: bool) rd rn rm =
    sfBit is64 ||| 0x1AC00000u ||| (r5 rm <<< 16) ||| (opc <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
let udiv is64 rd rn rm = dp2 0b000010u is64 rd rn rm
let sdiv is64 rd rn rm = dp2 0b000011u is64 rd rn rm
let lslv is64 rd rn rm = dp2 0b001000u is64 rd rn rm
let lsrv is64 rd rn rm = dp2 0b001001u is64 rd rn rm
let asrv is64 rd rn rm = dp2 0b001010u is64 rd rn rm
let rorv is64 rd rn rm = dp2 0b001011u is64 rd rn rm

/// UBFM / SBFM / BFM
let ubfm is64 rd rn immr imms =
    (if is64 then 0xD3400000u else 0x53000000u) ||| (u immr <<< 16) ||| (u imms <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
let sbfm is64 rd rn immr imms =
    (if is64 then 0x93400000u else 0x13000000u) ||| (u immr <<< 16) ||| (u imms <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
let bfm is64 rd rn immr imms =
    (if is64 then 0xB3400000u else 0x33000000u) ||| (u immr <<< 16) ||| (u imms <<< 10) ||| (r5 rn <<< 5) ||| r5 rd

let lslImm is64 rd rn (s: int) =
    let w = if is64 then 64 else 32
    let s = s &&& (w - 1)
    ubfm is64 rd rn ((w - s) % w) (w - 1 - s)
let lsrImm is64 rd rn (s: int) = let w = if is64 then 64 else 32 in ubfm is64 rd rn (s &&& (w - 1)) (w - 1)
let asrImm is64 rd rn (s: int) = let w = if is64 then 64 else 32 in sbfm is64 rd rn (s &&& (w - 1)) (w - 1)
/// EXTR / ROR (immediate)
let extr is64 rd rn rm (lsb: int) =
    (if is64 then 0x93C00000u else 0x13800000u) ||| (r5 rm <<< 16) ||| (u lsb <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
let rorImm is64 rd rn (s: int) = extr is64 rd rn rn (s &&& (if is64 then 63 else 31))
/// UBFX / SBFX (extract `width` bits at `lsb`)
let ubfx is64 rd rn lsb width = ubfm is64 rd rn lsb (lsb + width - 1)
let sbfx is64 rd rn lsb width = sbfm is64 rd rn lsb (lsb + width - 1)
/// BFI (insert low `width` bits of rn at `lsb` of rd)
let bfi is64 rd rn lsb width =
    let w = if is64 then 64 else 32
    bfm is64 rd rn ((w - lsb) % w) (width - 1)
let sxtb is64 rd rn = sbfm is64 rd rn 0 7
let sxth is64 rd rn = sbfm is64 rd rn 0 15
let sxtw rd rn = sbfm true rd rn 0 31
let uxtb rd rn = ubfm false rd rn 0 7
let uxth rd rn = ubfm false rd rn 0 15
/// 32-bit MOV Wd, Wn: zero-extends Wn into Xd.
let uxtw rd rn = movReg false rd rn

let private dp1 (opc: uint32) (is64: bool) rd rn = sfBit is64 ||| 0x5AC00000u ||| (opc <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
let rbit is64 rd rn = dp1 0b000000u is64 rd rn
let rev16 is64 rd rn = dp1 0b000001u is64 rd rn
/// REV (64-bit: whole register; 32-bit: whole W register)
let rev is64 rd rn = dp1 (if is64 then 0b000011u else 0b000010u) is64 rd rn
/// REV32 Xd, Xn (reverse bytes in each 32-bit word)
let rev32 rd rn = dp1 0b000010u true rd rn
let clz is64 rd rn = dp1 0b000100u is64 rd rn
let cls is64 rd rn = dp1 0b000101u is64 rd rn

// ----------------------------------------------------------------------------
// Conditional select / compare
// ----------------------------------------------------------------------------

let private csx (opBase: uint32) is64 rd rn rm (c: Cond) =
    sfBit is64 ||| opBase ||| (r5 rm <<< 16) ||| (u (int c) <<< 12) ||| (r5 rn <<< 5) ||| r5 rd
let csel is64 rd rn rm c = csx 0x1A800000u is64 rd rn rm c
let csinc is64 rd rn rm c = csx 0x1A800400u is64 rd rn rm c
let csinv is64 rd rn rm c = csx 0x5A800000u is64 rd rn rm c
let csneg is64 rd rn rm c = csx 0x5A800400u is64 rd rn rm c
/// CSET Rd, c  (Rd = c ? 1 : 0)
let cset is64 rd (c: Cond) = csinc is64 rd 31 31 (Cond.invert c)
/// CSETM Rd, c (Rd = c ? -1 : 0)
let csetm is64 rd (c: Cond) = csinv is64 rd 31 31 (Cond.invert c)

/// CCMP Rn, #imm5, #nzcv, c : if c then flags = Rn - imm5 else flags = nzcv.
let ccmpImm is64 rn (imm5: int) (nzcv: int) (c: Cond) =
    sfBit is64 ||| 0x7A400800u ||| (u (imm5 &&& 31) <<< 16) ||| (u (int c) <<< 12) ||| (r5 rn <<< 5) ||| u (nzcv &&& 15)
let ccmpReg is64 rn rm (nzcv: int) (c: Cond) =
    sfBit is64 ||| 0x7A400000u ||| (r5 rm <<< 16) ||| (u (int c) <<< 12) ||| (r5 rn <<< 5) ||| u (nzcv &&& 15)
let ccmnImm is64 rn (imm5: int) (nzcv: int) (c: Cond) =
    sfBit is64 ||| 0x3A400800u ||| (u (imm5 &&& 31) <<< 16) ||| (u (int c) <<< 12) ||| (r5 rn <<< 5) ||| u (nzcv &&& 15)

/// NZCV nibble values for CCMP/FCCMP.
module Nzcv =
    [<Literal>]
    let N = 8
    [<Literal>]
    let Z = 4
    [<Literal>]
    let C = 2
    [<Literal>]
    let V = 1

/// MRS/MSR NZCV (read/write the flags as a GPR: N=bit31 Z=30 C=29 V=28).
let mrsNzcv rt = 0xD53B4200u ||| r5 rt
let msrNzcv rt = 0xD51B4200u ||| r5 rt

// ============================================================================
// Loads and stores
// ============================================================================

/// Access size in bytes: 1, 2, 4, 8.
let private sizeBits (bytes: int) =
    match bytes with
    | 1 -> 0u
    | 2 -> 1u
    | 4 -> 2u
    | 8 -> 3u
    | _ -> invalidArg "bytes" (sprintf "access size %d" bytes)

let private log2Size (bytes: int) = int (sizeBits bytes)

/// opc for integer loads/stores: 0 = store, 1 = zero-extending load,
/// 2 = sign-extending load to 64 bits, 3 = sign-extending load to 32 bits.
type LdSt =
    | Store = 0
    | Load = 1
    | LoadSx64 = 2
    | LoadSx32 = 3

/// LDR/STR (unsigned scaled offset). `offset` in bytes, must be a
/// non-negative multiple of `bytes` below 4096*bytes. Rn = 31 is SP.
let ldstUImm (op: LdSt) (bytes: int) rt rn (offset: int) =
    let scale = log2Size bytes
    if offset < 0 || offset &&& (bytes - 1) <> 0 || (offset >>> scale) > 4095 then
        invalidArg "offset" (sprintf "unsigned-offset ld/st out of range: %d (size %d)" offset bytes)
    (sizeBits bytes <<< 30) ||| 0x39000000u ||| (u (int op) <<< 22) ||| (u (offset >>> scale) <<< 10) ||| (r5 rn <<< 5) ||| r5 rt

let canUImm (bytes: int) (offset: int) =
    let scale =
        match bytes with
        | 1 -> 0 | 2 -> 1 | 4 -> 2 | 8 -> 3 | 16 -> 4
        | _ -> invalidArg "bytes" (sprintf "access size %d" bytes)
    offset >= 0 && offset &&& (bytes - 1) = 0 && (offset >>> scale) <= 4095

/// LDUR/STUR (unscaled signed 9-bit offset), -256..255.
let ldstUnscaled (op: LdSt) (bytes: int) rt rn (offset: int) =
    if offset < -256 || offset > 255 then invalidArg "offset" (sprintf "unscaled ld/st out of range: %d" offset)
    (sizeBits bytes <<< 30) ||| 0x38000000u ||| (u (int op) <<< 22) ||| (u (offset &&& 0x1FF) <<< 12) ||| (r5 rn <<< 5) ||| r5 rt

/// Pre-index ([Rn, #off]!) and post-index ([Rn], #off), -256..255.
let ldstPre (op: LdSt) (bytes: int) rt rn (offset: int) =
    if offset < -256 || offset > 255 then invalidArg "offset" "pre-index out of range"
    (sizeBits bytes <<< 30) ||| 0x38000C00u ||| (u (int op) <<< 22) ||| (u (offset &&& 0x1FF) <<< 12) ||| (r5 rn <<< 5) ||| r5 rt
let ldstPost (op: LdSt) (bytes: int) rt rn (offset: int) =
    if offset < -256 || offset > 255 then invalidArg "offset" "post-index out of range"
    (sizeBits bytes <<< 30) ||| 0x38000400u ||| (u (int op) <<< 22) ||| (u (offset &&& 0x1FF) <<< 12) ||| (r5 rn <<< 5) ||| r5 rt

/// LDR/STR (register offset): [Rn, Xm] or [Rn, Xm, LSL #log2(bytes)] when `scaled`.
let ldstReg (op: LdSt) (bytes: int) rt rn rm (scaled: bool) =
    (sizeBits bytes <<< 30) ||| 0x38200800u ||| (u (int op) <<< 22) ||| (r5 rm <<< 16) ||| (3u <<< 13)
    ||| (if scaled then 1u <<< 12 else 0u) ||| (r5 rn <<< 5) ||| r5 rt

let ldrX rt rn off = ldstUImm LdSt.Load 8 rt rn off
let strX rt rn off = ldstUImm LdSt.Store 8 rt rn off
let ldrW rt rn off = ldstUImm LdSt.Load 4 rt rn off
let strW rt rn off = ldstUImm LdSt.Store 4 rt rn off

/// LDP/STP 64-bit GPR. offset multiple of 8 in -512..504. Rn = 31 is SP.
type PairMode =
    | Offset = 0
    | Pre = 1
    | Post = 2

let private pairBase (mode: PairMode) (load: bool) (fp: bool) =
    let m =
        match mode with
        | PairMode.Post -> 0x00800000u
        | PairMode.Pre -> 0x01800000u
        | _ -> 0x01000000u
    let l = if load then 0x00400000u else 0u
    let opcV = if fp then 0x6C000000u else 0xA8000000u
    opcV ||| m ||| l

let ldpX (mode: PairMode) rt1 rt2 rn (offset: int) =
    if offset % 8 <> 0 || offset < -512 || offset > 504 then invalidArg "offset" "ldp offset"
    pairBase mode true false ||| (u ((offset / 8) &&& 0x7F) <<< 15) ||| (r5 rt2 <<< 10) ||| (r5 rn <<< 5) ||| r5 rt1
let stpX (mode: PairMode) rt1 rt2 rn (offset: int) =
    if offset % 8 <> 0 || offset < -512 || offset > 504 then invalidArg "offset" "stp offset"
    pairBase mode false false ||| (u ((offset / 8) &&& 0x7F) <<< 15) ||| (r5 rt2 <<< 10) ||| (r5 rn <<< 5) ||| r5 rt1
let ldpD (mode: PairMode) rt1 rt2 rn (offset: int) =
    if offset % 8 <> 0 || offset < -512 || offset > 504 then invalidArg "offset" "ldp offset"
    pairBase mode true true ||| (u ((offset / 8) &&& 0x7F) <<< 15) ||| (r5 rt2 <<< 10) ||| (r5 rn <<< 5) ||| r5 rt1
let stpD (mode: PairMode) rt1 rt2 rn (offset: int) =
    if offset % 8 <> 0 || offset < -512 || offset > 504 then invalidArg "offset" "stp offset"
    pairBase mode false true ||| (u ((offset / 8) &&& 0x7F) <<< 15) ||| (r5 rt2 <<< 10) ||| (r5 rn <<< 5) ||| r5 rt1

/// FP/SIMD scalar loads and stores (bytes = 4 for S, 8 for D, 16 for Q).
let private fpSize (bytes: int) =
    match bytes with
    | 4 -> 0xBC000000u, 2
    | 8 -> 0xFC000000u, 3
    | 16 -> 0x3C800000u, 4
    | _ -> invalidArg "bytes" "fp access size"
let ldrFpUImm (bytes: int) vt rn (offset: int) =
    let b, scale = fpSize bytes
    if offset < 0 || offset &&& (bytes - 1) <> 0 || (offset >>> scale) > 4095 then invalidArg "offset" "fp ldr offset"
    b ||| 0x01400000u ||| (u (offset >>> scale) <<< 10) ||| (r5 rn <<< 5) ||| r5 vt
let strFpUImm (bytes: int) vt rn (offset: int) =
    let b, scale = fpSize bytes
    if offset < 0 || offset &&& (bytes - 1) <> 0 || (offset >>> scale) > 4095 then invalidArg "offset" "fp str offset"
    b ||| 0x01000000u ||| (u (offset >>> scale) <<< 10) ||| (r5 rn <<< 5) ||| r5 vt
let ldurFp (bytes: int) vt rn (offset: int) =
    let b, _ = fpSize bytes
    if offset < -256 || offset > 255 then invalidArg "offset" "fp ldur offset"
    b ||| 0x00400000u ||| (u (offset &&& 0x1FF) <<< 12) ||| (r5 rn <<< 5) ||| r5 vt
let sturFp (bytes: int) vt rn (offset: int) =
    let b, _ = fpSize bytes
    if offset < -256 || offset > 255 then invalidArg "offset" "fp stur offset"
    b ||| (u (offset &&& 0x1FF) <<< 12) ||| (r5 rn <<< 5) ||| r5 vt
let ldrFpReg (bytes: int) vt rn rm (scaled: bool) =
    let b, _ = fpSize bytes
    b ||| 0x00600800u ||| (r5 rm <<< 16) ||| (3u <<< 13) ||| (if scaled then 1u <<< 12 else 0u) ||| (r5 rn <<< 5) ||| r5 vt
let strFpReg (bytes: int) vt rn rm (scaled: bool) =
    let b, _ = fpSize bytes
    b ||| 0x00200800u ||| (r5 rm <<< 16) ||| (3u <<< 13) ||| (if scaled then 1u <<< 12 else 0u) ||| (r5 rn <<< 5) ||| r5 vt

// ----------------------------------------------------------------------------
// Atomics (acquire/release, exclusive, ARMv8.1 LSE)
// ----------------------------------------------------------------------------

let ldar (bytes: int) rt rn = (sizeBits bytes <<< 30) ||| 0x08DFFC00u ||| (r5 rn <<< 5) ||| r5 rt
let stlr (bytes: int) rt rn = (sizeBits bytes <<< 30) ||| 0x089FFC00u ||| (r5 rn <<< 5) ||| r5 rt
let ldaxr (bytes: int) rt rn = (sizeBits bytes <<< 30) ||| 0x085FFC00u ||| (r5 rn <<< 5) ||| r5 rt
/// STLXR Ws, Rt, [Rn] : Ws = 0 on success.
let stlxr (bytes: int) rs rt rn = (sizeBits bytes <<< 30) ||| 0x0800FC00u ||| (r5 rs <<< 16) ||| (r5 rn <<< 5) ||| r5 rt
/// CASAL Rs, Rt, [Rn]: compare [Rn] with Rs, store Rt if equal; Rs receives the old value.
let casal (bytes: int) rs rt rn = (sizeBits bytes <<< 30) ||| 0x08E0FC00u ||| (r5 rs <<< 16) ||| (r5 rn <<< 5) ||| r5 rt
let private lseOp (opc: uint32) (bytes: int) rs rt rn =
    (sizeBits bytes <<< 30) ||| 0x38E00000u ||| (r5 rs <<< 16) ||| (opc <<< 12) ||| (r5 rn <<< 5) ||| r5 rt
/// LDADDAL Rs, Rt, [Rn]: Rt = old [Rn]; [Rn] += Rs.
let ldaddal bytes rs rt rn = lseOp 0u bytes rs rt rn
let ldclral bytes rs rt rn = lseOp 1u bytes rs rt rn
let ldeoral bytes rs rt rn = lseOp 2u bytes rs rt rn
let ldsetal bytes rs rt rn = lseOp 3u bytes rs rt rn
/// SWPAL Rs, Rt, [Rn]: Rt = old [Rn]; [Rn] = Rs.
let swpal (bytes: int) rs rt rn = (sizeBits bytes <<< 30) ||| 0x38E08000u ||| (r5 rs <<< 16) ||| (r5 rn <<< 5) ||| r5 rt

// ============================================================================
// Branches
// ============================================================================

let inline private checkAligned (off: int64) =
    if off &&& 3L <> 0L then invalidArg "offset" (sprintf "branch offset %d not a multiple of 4" off)

/// Offsets are in bytes, relative to the address of the branch instruction itself.
let b (off: int) =
    checkAligned (int64 off)
    if not (fitsSigned 28 (int64 off)) then invalidArg "off" (sprintf "B offset out of range: %d" off)
    0x14000000u ||| (u (off >>> 2) &&& 0x03FFFFFFu)
let bl (off: int) =
    checkAligned (int64 off)
    if not (fitsSigned 28 (int64 off)) then invalidArg "off" (sprintf "BL offset out of range: %d" off)
    0x94000000u ||| (u (off >>> 2) &&& 0x03FFFFFFu)
let bcond (c: Cond) (off: int) =
    checkAligned (int64 off)
    if not (fitsSigned 21 (int64 off)) then invalidArg "off" (sprintf "B.cond offset out of range: %d" off)
    0x54000000u ||| ((u (off >>> 2) &&& 0x7FFFFu) <<< 5) ||| u (int c)
let cbz is64 rt (off: int) =
    checkAligned (int64 off)
    if not (fitsSigned 21 (int64 off)) then invalidArg "off" "CBZ offset out of range"
    sfBit is64 ||| 0x34000000u ||| ((u (off >>> 2) &&& 0x7FFFFu) <<< 5) ||| r5 rt
let cbnz is64 rt (off: int) =
    checkAligned (int64 off)
    if not (fitsSigned 21 (int64 off)) then invalidArg "off" "CBNZ offset out of range"
    sfBit is64 ||| 0x35000000u ||| ((u (off >>> 2) &&& 0x7FFFFu) <<< 5) ||| r5 rt
let tbz rt (bit: int) (off: int) =
    checkAligned (int64 off)
    if not (fitsSigned 16 (int64 off)) then invalidArg "off" "TBZ offset out of range"
    (u (bit >>> 5) <<< 31) ||| 0x36000000u ||| (u (bit &&& 31) <<< 19) ||| ((u (off >>> 2) &&& 0x3FFFu) <<< 5) ||| r5 rt
let tbnz rt (bit: int) (off: int) =
    checkAligned (int64 off)
    if not (fitsSigned 16 (int64 off)) then invalidArg "off" "TBNZ offset out of range"
    (u (bit >>> 5) <<< 31) ||| 0x37000000u ||| (u (bit &&& 31) <<< 19) ||| ((u (off >>> 2) &&& 0x3FFFu) <<< 5) ||| r5 rt
let br rn = 0xD61F0000u ||| (r5 rn <<< 5)
let blr rn = 0xD63F0000u ||| (r5 rn <<< 5)
let retReg rn = 0xD65F0000u ||| (r5 rn <<< 5)
let ret () = retReg Regs.LR
/// ADR Rd, #off (±1 MiB, relative to this instruction).
let adr rd (off: int) =
    if not (fitsSigned 21 (int64 off)) then invalidArg "off" "ADR offset out of range"
    let v = u off
    0x10000000u ||| ((v &&& 3u) <<< 29) ||| (((v >>> 2) &&& 0x7FFFFu) <<< 5) ||| r5 rd

/// Kinds of PC-relative instruction `setPcRelOffset` can retarget.
type PcRel =
    | B
    | BL
    | BCond
    | CompareBranch
    | TestBranch
    | Adr
    | NotPcRel

let classifyPcRel (w: uint32) : PcRel =
    if w &&& 0xFC000000u = 0x14000000u then B
    elif w &&& 0xFC000000u = 0x94000000u then BL
    elif w &&& 0xFF000010u = 0x54000000u then BCond
    elif w &&& 0x7E000000u = 0x34000000u then CompareBranch
    elif w &&& 0x7E000000u = 0x36000000u then TestBranch
    elif w &&& 0x9F000000u = 0x10000000u then Adr
    else NotPcRel

/// Byte offset encoded in a PC-relative instruction word (relative to itself).
let getPcRelOffset (w: uint32) : int =
    let sext (v: uint32) bits = (int (v <<< (32 - bits))) >>> (32 - bits)
    match classifyPcRel w with
    | B | BL -> sext (w &&& 0x03FFFFFFu) 26 <<< 2
    | BCond | CompareBranch -> sext ((w >>> 5) &&& 0x7FFFFu) 19 <<< 2
    | TestBranch -> sext ((w >>> 5) &&& 0x3FFFu) 14 <<< 2
    | Adr -> sext ((((w >>> 5) &&& 0x7FFFFu) <<< 2) ||| ((w >>> 29) &&& 3u)) 21
    | NotPcRel -> invalidArg "w" (sprintf "0x%08X is not a PC-relative instruction" w)

/// Return `w` with its PC-relative offset replaced by `off` (bytes, relative
/// to the instruction). Throws when `off` is out of the instruction's range.
let setPcRelOffset (w: uint32) (off: int) : uint32 =
    match classifyPcRel w with
    | B -> b off
    | BL -> bl off
    | BCond -> bcond (enum (int (w &&& 15u))) off
    | CompareBranch ->
        checkAligned (int64 off)
        if not (fitsSigned 21 (int64 off)) then invalidArg "off" "CBZ/CBNZ offset out of range"
        (w &&& ~~~(0x7FFFFu <<< 5)) ||| ((u (off >>> 2) &&& 0x7FFFFu) <<< 5)
    | TestBranch ->
        checkAligned (int64 off)
        if not (fitsSigned 16 (int64 off)) then invalidArg "off" "TBZ/TBNZ offset out of range"
        (w &&& ~~~(0x3FFFu <<< 5)) ||| ((u (off >>> 2) &&& 0x3FFFu) <<< 5)
    | Adr -> adr (int (w &&& 31u)) off
    | NotPcRel -> invalidArg "w" (sprintf "0x%08X is not a PC-relative instruction" w)

/// Retarget the PC-relative instruction at `pos` in `code` to `off`.
let patchPcRel (code: byte[]) (pos: int) (off: int) =
    writeWord code pos (setPcRelOffset (readWord code pos) off)

// ============================================================================
// System
// ============================================================================

let nop () = 0xD503201Fu
let brk (imm16: int) = 0xD4200000u ||| (u (imm16 &&& 0xFFFF) <<< 5)
let udf (imm16: int) = u (imm16 &&& 0xFFFF)
let dmbIsh () = 0xD5033BBFu
let dmbIshLd () = 0xD50339BFu
let dmbIshSt () = 0xD5033ABFu
let isb () = 0xD5033FDFu
/// YIELD: the x64 PAUSE equivalent.
let yieldHint () = 0xD503203Fu
/// MRS Xt, CNTVCT_EL0 (virtual counter: the RDTSC equivalent).
let mrsCntvct rt = 0xD53BE040u ||| r5 rt
/// MRS Xt, CNTFRQ_EL0
let mrsCntfrq rt = 0xD53BE000u ||| r5 rt

// ============================================================================
// Floating point (scalar). `dbl` = true for D (double), false for S (single).
// ============================================================================

let inline private ftype (dbl: bool) = if dbl then 0x00400000u else 0u

let private fp2 (opcode: uint32) dbl rd rn rm =
    0x1E200800u ||| ftype dbl ||| (r5 rm <<< 16) ||| (opcode <<< 12) ||| (r5 rn <<< 5) ||| r5 rd
let fmul dbl rd rn rm = fp2 0b0000u dbl rd rn rm
let fdiv dbl rd rn rm = fp2 0b0001u dbl rd rn rm
let fadd dbl rd rn rm = fp2 0b0010u dbl rd rn rm
let fsub dbl rd rn rm = fp2 0b0011u dbl rd rn rm
let fmax dbl rd rn rm = fp2 0b0100u dbl rd rn rm
let fmin dbl rd rn rm = fp2 0b0101u dbl rd rn rm
let fmaxnm dbl rd rn rm = fp2 0b0110u dbl rd rn rm
let fminnm dbl rd rn rm = fp2 0b0111u dbl rd rn rm

let private fp1 (opcode: uint32) dbl rd rn =
    0x1E204000u ||| ftype dbl ||| (opcode <<< 15) ||| (r5 rn <<< 5) ||| r5 rd
let fmovReg dbl rd rn = fp1 0b000000u dbl rd rn
let fabs dbl rd rn = fp1 0b000001u dbl rd rn
let fneg dbl rd rn = fp1 0b000010u dbl rd rn
let fsqrt dbl rd rn = fp1 0b000011u dbl rd rn
/// FCVT: double -> single (dbl=true source) or single -> double.
let fcvtDtoS rd rn = fp1 0b000100u true rd rn
let fcvtStoD rd rn = fp1 0b000101u false rd rn
let frintn dbl rd rn = fp1 0b001000u dbl rd rn
let frintp dbl rd rn = fp1 0b001001u dbl rd rn
let frintm dbl rd rn = fp1 0b001010u dbl rd rn
let frintz dbl rd rn = fp1 0b001011u dbl rd rn
let frinta dbl rd rn = fp1 0b001100u dbl rd rn
let frintx dbl rd rn = fp1 0b001110u dbl rd rn
let frinti dbl rd rn = fp1 0b001111u dbl rd rn

/// FCMP Vn, Vm  /  FCMP Vn, #0.0
let fcmp dbl rn rm = 0x1E202000u ||| ftype dbl ||| (r5 rm <<< 16) ||| (r5 rn <<< 5)
let fcmpZero dbl rn = 0x1E202008u ||| ftype dbl ||| (r5 rn <<< 5)
/// FCCMP Vn, Vm, #nzcv, c
let fccmp dbl rn rm (nzcv: int) (c: Cond) =
    0x1E200400u ||| ftype dbl ||| (r5 rm <<< 16) ||| (u (int c) <<< 12) ||| (r5 rn <<< 5) ||| u (nzcv &&& 15)
let fcsel dbl rd rn rm (c: Cond) =
    0x1E200C00u ||| ftype dbl ||| (r5 rm <<< 16) ||| (u (int c) <<< 12) ||| (r5 rn <<< 5) ||| r5 rd

/// GPR <-> FP moves and conversions. `x64` = 64-bit GPR (X), else W.
let private fpInt (rmode: uint32) (opcode: uint32) (x64: bool) (dbl: bool) rd rn =
    sfBit x64 ||| 0x1E200000u ||| ftype dbl ||| (rmode <<< 19) ||| (opcode <<< 16) ||| (r5 rn <<< 5) ||| r5 rd
/// FMOV Dd, Xn / FMOV Sd, Wn (bit copy)
let fmovToFp (x64: bool) vd rn = fpInt 0u 0b111u x64 x64 vd rn
/// FMOV Xd, Dn / FMOV Wd, Sn (bit copy)
let fmovFromFp (x64: bool) rd vn = fpInt 0u 0b110u x64 x64 rd vn
let scvtf (x64: bool) (dbl: bool) vd rn = fpInt 0u 0b010u x64 dbl vd rn
let ucvtf (x64: bool) (dbl: bool) vd rn = fpInt 0u 0b011u x64 dbl vd rn
/// FCVTZS / FCVTZU: truncate toward zero; saturates, NaN -> 0 (NOT x64 semantics).
let fcvtzs (x64: bool) (dbl: bool) rd vn = fpInt 3u 0b000u x64 dbl rd vn
let fcvtzu (x64: bool) (dbl: bool) rd vn = fpInt 3u 0b001u x64 dbl rd vn
/// FCVTNS (nearest, ties even) / FCVTMS (toward -inf) / FCVTPS (toward +inf)
let fcvtns (x64: bool) (dbl: bool) rd vn = fpInt 0u 0b000u x64 dbl rd vn
let fcvtms (x64: bool) (dbl: bool) rd vn = fpInt 2u 0b000u x64 dbl rd vn
let fcvtps (x64: bool) (dbl: bool) rd vn = fpInt 1u 0b000u x64 dbl rd vn

/// FMOV Dd|Sd, #imm when `value` is one of the 8-bit-encodable constants
/// (±(16..31)/16 × 2^(-3..4), e.g. 1.0, 0.5, 2.0, -1.5).
let tryFmovImm (dbl: bool) (vd: int) (value: float) : uint32 option =
    if Double.IsNaN value || Double.IsInfinity value || value = 0.0 then None
    elif not dbl && float (float32 value) <> value then None
    else
        let bits = BitConverter.DoubleToInt64Bits value |> uint64
        let a = int (bits >>> 63)
        let expBits = (bits >>> 52) &&& 0x7FFUL
        let frac = bits &&& 0xFFFFFFFFFFFFFUL
        // Double layout of an FMOV immediate: exp = NOT(b):b:b:b:b:b:b:b:b:c:d,
        // frac = efgh followed by 48 zero bits.
        let bb = int ((expBits >>> 9) &&& 1UL)
        let top = int ((expBits >>> 10) &&& 1UL)
        let mid = (expBits >>> 2) &&& 0xFFUL
        let okExp = top = (bb ^^^ 1) && mid = (if bb = 1 then 0xFFUL else 0UL)
        if not okExp || (frac &&& 0xFFFFFFFFFFFFUL) <> 0UL then None
        else
            let cd = int (expBits &&& 3UL)
            let efgh = int (frac >>> 48)
            let imm8 = (a <<< 7) ||| (bb <<< 6) ||| (cd <<< 4) ||| efgh
            Some(0x1E201000u ||| ftype dbl ||| (u imm8 <<< 13) ||| r5 vd)

/// SIMD helpers used to emulate x64 instructions.
/// CNT Vd.8B, Vn.8B (per-byte popcount)
let cnt8b vd vn = 0x0E205800u ||| (r5 vn <<< 5) ||| r5 vd
/// ADDV Bd, Vn.8B (sum of bytes)
let addv8b vd vn = 0x0E31B800u ||| (r5 vn <<< 5) ||| r5 vd
/// MOV Vd.16B, Vn.16B (ORR vector)
let movV16 vd vn = 0x4EA01C00u ||| (r5 vn <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// FMOV Xd, Vn.D[1] (high 64 bits)
let fmovFromHighD rd vn = 0x9EAE0000u ||| (r5 vn <<< 5) ||| r5 rd
/// FMOV Vd.D[1], Xn
let fmovToHighD vd rn = 0x9EAF0000u ||| (r5 rn <<< 5) ||| r5 vd

// ----------------------------------------------------------------------------
// 128-bit NEON vector primitives (V0.16B / V0.8H / V0.4S / V0.2D)
// ----------------------------------------------------------------------------

/// EOR Vd.16B, Vn.16B, Vm.16B
let veor16b vd vn vm = 0x6E201C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// AND Vd.16B, Vn.16B, Vm.16B
let vand16b vd vn vm = 0x4E201C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// ORR Vd.16B, Vn.16B, Vm.16B
let vorr16b vd vn vm = 0x4EA01C00u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// ADD Vd.4S, Vn.4S, Vm.4S
let vadd4s vd vn vm = 0x4EA08400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// ADD Vd.2D, Vn.2D, Vm.2D
let vadd2d vd vn vm = 0x4EE08400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// SUB Vd.4S, Vn.4S, Vm.4S
let vsub4s vd vn vm = 0x6EA08400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// SUB Vd.2D, Vn.2D, Vm.2D
let vsub2d vd vn vm = 0x6EE08400u ||| (r5 vm <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// SHL Vd.16B, Vn.16B, #shift (0..7)
let vshl16b vd vn (shift: int) =
    if shift < 0 || shift > 7 then invalidArg "shift" (sprintf "vshl16b shift out of range: %d" shift)
    0x4F005400u ||| (u (8 + shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// SHL Vd.8H, Vn.8H, #shift (0..15)
let vshl8h vd vn (shift: int) =
    if shift < 0 || shift > 15 then invalidArg "shift" (sprintf "vshl8h shift out of range: %d" shift)
    0x4F005400u ||| (u (16 + shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// SHL Vd.4S, Vn.4S, #shift (0..31)
let vshl4s vd vn (shift: int) =
    if shift < 0 || shift > 31 then invalidArg "shift" (sprintf "vshl4s shift out of range: %d" shift)
    0x4F005400u ||| (u (32 + shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// SHL Vd.2D, Vn.2D, #shift (0..63)
let vshl2d vd vn (shift: int) =
    if shift < 0 || shift > 63 then invalidArg "shift" (sprintf "vshl2d shift out of range: %d" shift)
    0x4F005400u ||| (u (64 + shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// USHR Vd.16B, Vn.16B, #shift (1..8)
let vushr16b vd vn (shift: int) =
    if shift < 1 || shift > 8 then invalidArg "shift" (sprintf "vushr16b shift out of range: %d" shift)
    0x6F000400u ||| (u (16 - shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// USHR Vd.8H, Vn.8H, #shift (1..16)
let vushr8h vd vn (shift: int) =
    if shift < 1 || shift > 16 then invalidArg "shift" (sprintf "vushr8h shift out of range: %d" shift)
    0x6F000400u ||| (u (32 - shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// USHR Vd.4S, Vn.4S, #shift (1..32)
let vushr4s vd vn (shift: int) =
    if shift < 1 || shift > 32 then invalidArg "shift" (sprintf "vushr4s shift out of range: %d" shift)
    0x6F000400u ||| (u (64 - shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd
/// USHR Vd.2D, Vn.2D, #shift (1..64)
let vushr2d vd vn (shift: int) =
    if shift < 1 || shift > 64 then invalidArg "shift" (sprintf "vushr2d shift out of range: %d" shift)
    0x6F000400u ||| (u (128 - shift) <<< 16) ||| (r5 vn <<< 5) ||| r5 vd

// ============================================================================
// Agent extension sections. Each agent appends raw encoders it needs ONLY
// directly above its own marker (Edit anchored on the marker line), so
// parallel edits never touch the same text. Keep encoders pure and add a
// clang-verified case to test-cps/Arm64EncodingTests.fs.
// ============================================================================

// --- section: isa ---

/// Extend option of the extended-register ADD/SUB forms.
type Extend =
    | UXTB = 0 | UXTH = 1 | UXTW = 2 | UXTX = 3 | SXTB = 4 | SXTH = 5 | SXTW = 6 | SXTX = 7

let private addSubExt (base64: uint32) (is64: bool) rd rn rm (ext: Extend) (amount: int) =
    let b = if is64 then base64 else base64 &&& 0x7FFFFFFFu
    b ||| (r5 rm <<< 16) ||| (u (int ext) <<< 13) ||| (u (amount &&& 7) <<< 10) ||| (r5 rn <<< 5) ||| r5 rd
/// ADDS/SUBS (extended register): Rd = 31 is XZR, Rn = 31 is SP.
let addsRegExt is64 rd rn rm ext amount = addSubExt 0xAB200000u is64 rd rn rm ext amount
let subsRegExt is64 rd rn rm ext amount = addSubExt 0xEB200000u is64 rd rn rm ext amount
/// CMP Rn, Rm, <ext> (e.g. `cmp x16, w16, sxtw`: does x16 fit in int32?)
let cmpRegExt is64 rn rm ext = subsRegExt is64 31 rn rm ext 0

// --- end section: isa ---
// --- section: runtime ---
// --- end section: runtime ---
// --- section: lowcodegen ---
// --- end section: lowcodegen ---
// --- section: fsharp ---
// --- end section: fsharp ---
// --- section: jscompile ---
/// PRFM PLDL1KEEP, [Xn] (the x64 PREFETCHT0 equivalent; a hint, never faults).
let prfmPldl1keep rn = 0xF9800000u ||| (r5 rn <<< 5)
// --- end section: jscompile ---
// --- section: baselinev4 ---
// --- end section: baselinev4 ---
// --- section: wasm ---
// --- end section: wasm ---
