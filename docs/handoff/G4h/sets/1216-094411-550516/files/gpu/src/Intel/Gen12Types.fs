module Gpu.Intel.Gen12Types

// Intel Gen12 (Xe-LP: TGL, RKL, ADL-S/ADL-P, DG1) EU instruction model.
//
// This mirrors Mesa's `gen_inst` / `gen_operand` (src/intel/compiler/gen,
// Mesa 26.3), which is our oracle: the decoder fills the same fields Mesa's
// decoder fills, and the printer reproduces Mesa's disassembly text
// byte-for-byte. Keep field semantics identical to Mesa's so that porting
// fixes across stays mechanical.
//
// NativeAOT note: no reflection, no printf-style formatting with value-type
// holes anywhere in this library.

[<RequireQualifiedAccess>]
type Format =
    | OneSrc = 0
    | TwoSrc = 1
    | ThreeSrc = 2
    | Dpas = 3
    | Send = 4
    | Branch1 = 5
    | Branch2 = 6
    | Illegal = 7
    | Nop = 8

/// One row of Mesa's gen_opcodes.py.
type OpInfo = {
    Name: string
    Format: Format
    /// Hardware opcode in the Xe (Gfx12) encoding, -1 if absent.
    HwXe: int
    NumSrcs: int
    /// 1=HAS_JIP 2=HAS_UIP 4=BRANCH_CTRL 8=NO_DST
    Props: int
}

/// Register files (gen_file).
module File =
    let [<Literal>] Bad = 0
    let [<Literal>] Grf = 1
    let [<Literal>] Arf = 2
    let [<Literal>] Imm = 3

/// Register types (gen_reg_type). Bits 1:0 = log2(bytes), 3:2 = base type,
/// bit 4 = vector immediate.
module Ty =
    let [<Literal>] UB = 0b00000
    let [<Literal>] UW = 0b00001
    let [<Literal>] UD = 0b00010
    let [<Literal>] UQ = 0b00011
    let [<Literal>] B  = 0b00100
    let [<Literal>] W  = 0b00101
    let [<Literal>] D  = 0b00110
    let [<Literal>] Q  = 0b00111
    let [<Literal>] HF8 = 0b01000
    let [<Literal>] HF = 0b01001
    let [<Literal>] F  = 0b01010
    let [<Literal>] DF = 0b01011
    let [<Literal>] BF8 = 0b01100
    let [<Literal>] BF = 0b01101
    let [<Literal>] UV = 0b10001
    let [<Literal>] V  = 0b10101
    let [<Literal>] VF = 0b11010
    /// NF: Gfx11/12 native float, the accumulator's 66-bit format (1 sign,
    /// 10 exponent, 56 fraction bits; ICL PRM Vol 9). Only in 3-src
    /// (mad) dst / src0 on the accumulator; occupies 8 bytes per channel.
    let [<Literal>] NF = 0b11011
    let [<Literal>] Invalid = 0b11111

    let isFloat t = (t &&& 0b01100) = 0b01000
    let isBFloat t = (t &&& 0b01100) = 0b01100
    let isFloatOrBFloat t = isFloat t || isBFloat t
    let isUInt t = (t &&& 0b01100) = 0
    let isSInt t = (t &&& 0b01100) = 0b00100
    let isInt t = isUInt t || isSInt t
    let isVectorImm t = (t &&& 0b10000) <> 0 && t <> NF
    let sizeBits t = 8 <<< (t &&& 3)
    let sizeBytes t = sizeBits t / 8

    let name (t: int) : string =
        match t with
        | UB -> "ub" | B -> "b" | UW -> "uw" | W -> "w" | UD -> "ud" | D -> "d"
        | UQ -> "uq" | Q -> "q" | HF -> "hf" | BF -> "bf" | F -> "f" | DF -> "df"
        | V -> "v" | VF -> "vf" | UV -> "uv" | NF -> "nf"
        | _ -> null

/// Condition modifiers (gen_condition).
module Cond =
    let [<Literal>] None = 0
    let [<Literal>] Z = 1
    let [<Literal>] NZ = 2
    let [<Literal>] G = 3
    let [<Literal>] GE = 4
    let [<Literal>] L = 5
    let [<Literal>] LE = 6
    let [<Literal>] O = 8
    let [<Literal>] U = 9

/// ARF register numbers (upper nibble selects the file).
module Arf =
    let [<Literal>] Null = 0x00
    let [<Literal>] Address = 0x10
    let [<Literal>] Accumulator = 0x20
    let [<Literal>] Flag = 0x30
    let [<Literal>] Mask = 0x40
    let [<Literal>] Scalar = 0x60
    let [<Literal>] State = 0x70
    let [<Literal>] Control = 0x80
    let [<Literal>] NotificationCount = 0x90
    let [<Literal>] Ip = 0xA0
    let [<Literal>] Tdr = 0xB0
    let [<Literal>] Timestamp = 0xC0

/// Shared function IDs.
module Sfid =
    let [<Literal>] Null = 0
    let [<Literal>] Sampler = 2
    let [<Literal>] Gateway = 3
    let [<Literal>] Hdc2 = 4
    let [<Literal>] RenderCache = 5
    let [<Literal>] Urb = 6
    let [<Literal>] ThreadSpawner = 7
    let [<Literal>] RtAccel = 8
    let [<Literal>] HdcReadOnly = 9
    let [<Literal>] Hdc0 = 10
    let [<Literal>] PixelInterp = 11
    let [<Literal>] Hdc1 = 12
    let [<Literal>] Tgm = 13
    let [<Literal>] Slm = 14
    let [<Literal>] Ugm = 15

module Pipe =
    let [<Literal>] None = 0
    let [<Literal>] Float = 1
    let [<Literal>] Int = 2
    let [<Literal>] Long = 3
    let [<Literal>] Math = 4
    let [<Literal>] Scalar = 5
    let [<Literal>] All = 6

module SbidMode =
    let [<Literal>] Null = 0
    let [<Literal>] Src = 1
    let [<Literal>] Dst = 2
    let [<Literal>] Set = 4

/// VSTRIDE value meaning "VxH" (1-dimensional indirect).
let [<Literal>] VStrideOneDim = 0xFF

[<AllowNullLiteral>]
type Operand() =
    member val File = File.Bad with get, set
    member val Type = Ty.UB with get, set
    member val Indirect = false with get, set
    member val Negate = false with get, set
    member val Abs = false with get, set
    member val VStride = 0 with get, set
    member val Width = 0 with get, set
    member val HStride = 0 with get, set
    /// Byte sub-register offset.
    member val SubNr = 0 with get, set
    /// Physical register number (GRF or ARF code).
    member val Nr = 0 with get, set
    /// Indirect address immediate (signed).
    member val AddrImm = 0 with get, set
    member val Imm = 0UL with get, set
    member o.Clone() =
        let c = Operand()
        c.File <- o.File; c.Type <- o.Type; c.Indirect <- o.Indirect
        c.Negate <- o.Negate; c.Abs <- o.Abs; c.VStride <- o.VStride
        c.Width <- o.Width; c.HStride <- o.HStride; c.SubNr <- o.SubNr
        c.Nr <- o.Nr; c.AddrImm <- o.AddrImm; c.Imm <- o.Imm
        c

[<Struct>]
type Swsb = { RegDist: int; Pipe: int; Sbid: int; Mode: int }

/// A decoded Gen12 instruction (mirrors gen_inst for the Xe encoding).
[<AllowNullLiteral>]
type Inst() =
    /// Index into Gen12Tables.opcodes.
    member val Op = 0 with get, set
    member val ExecSize = 0 with get, set
    member val Cmod = 0 with get, set
    member val PredControl = 0 with get, set
    member val ChanOffset = 0 with get, set
    member val FlagSubNr = 0 with get, set
    member val FlagNr = 0 with get, set
    member val BfnCtrl = 0 with get, set
    member val PredInv = false with get, set
    member val Saturate = false with get, set
    member val NoMask = false with get, set
    member val BranchControl = false with get, set
    member val AtomicControl = false with get, set
    member val DebugControl = false with get, set
    member val FusionControl = false with get, set
    member val AccWrControl = false with get, set
    member val Swsb = { RegDist = 0; Pipe = 0; Sbid = 0; Mode = 0 } with get, set
    member val MathFunc = 0 with get, set
    member val SyncFunc = 0 with get, set
    member val DpasSDepth = 0 with get, set
    member val DpasRCount = 0 with get, set
    member val DpasSrc1SubByte = 0 with get, set
    member val DpasSrc2SubByte = 0 with get, set
    // send
    member val DescIsReg = false with get, set
    member val ExDescIsReg = false with get, set
    member val ExBso = false with get, set
    member val Eot = false with get, set
    member val ExDescSubNr = 0 with get, set
    member val SendSfid = 0 with get, set
    member val Src1Len = 0 with get, set
    member val DescImm = 0u with get, set
    member val ExDescImm = 0u with get, set
    member val Dst = Operand() with get, set
    member val Src0 = Operand() with get, set
    member val Src1 = Operand() with get, set
    member val Src2 = Operand() with get, set
    member i.Src (n: int) : Operand =
        match n with 0 -> i.Src0 | 1 -> i.Src1 | _ -> i.Src2
    /// Raw encoded form, if known (16 bytes, uncompacted).
    member val Raw0 = 0UL with get, set
    member val Raw1 = 0UL with get, set

/// Device parameters that influence decoding/printing (Gfx12.0 only here).
type DevInfo = {
    /// 120 for TGL/RKL/ADL/DG1.
    Verx10: int
    Has64BitFloat: bool
    Has64BitInt: bool
}

/// ADL-S GT1 (8086:4680) and every other Gfx12.0 part.
let gfx12 = { Verx10 = 120; Has64BitFloat = false; Has64BitInt = false }

/// DG2 / Arc A-series (8086:56A5 ...), Gfx12.5 (Xe-HPG): per-pipe SWSB
/// RegDist (I@/F@/L@/A@), its own compaction tables, LSC dataport.
let gfx125 = { Verx10 = 125; Has64BitFloat = false; Has64BitInt = false }
