/// AMD GCN gfx8 (GCN3, gfx803) / gfx9 (Vega, gfx902 / gfx90c) machine code:
/// table-driven decode, encode and an LLVM-identical disassembler.
///
/// The opcode tables (AmdTables.fs) are derived from LLVM itself by
/// gpu/tools/amd/gen_tables.py.  The bit layouts below follow LLVM's
/// lib/Target/AMDGPU/*Instructions.td (VI / GFX9 real encodings).
/// Oracle: tools/amd/fuzz_isa.sh (random words, LLVM decides validity,
/// our text and re-encoded bytes must be identical) and
/// tools/amd/roundtrip.sh (LLVM-compiled kernels).
///
/// NativeAOT-safe: no printf-family formatting, no reflection.
module Gpu.Amd.AmdIsa

open System
open System.Collections.Generic

type Gen =
    | Gfx8 = 8
    | Gfx9 = 9

/// Encoding kinds. FLAT segments and the SDWA / DPP / VOP3B forms are
/// separate kinds because their operand templates differ.
type Kind =
    | SOP2 = 0 | SOPK = 1 | SOP1 = 2 | SOPC = 3 | SOPP = 4 | SMEM = 5
    | VOP2 = 6 | VOP1 = 7 | VOPC = 8 | VOP3 = 9 | VOP3B = 10 | VOP3P = 11
    | VOP2_SDWA = 12 | VOP1_SDWA = 13 | VOPC_SDWA = 14 | VOP2_DPP = 15 | VOP1_DPP = 16
    | DS = 17 | FLAT = 18 | SCRATCH = 19 | SCRATCH_S = 20 | GLOBAL = 21 | GLOBAL_S = 22
    | MUBUF = 23

let kindOfName (s: string) : Kind =
    match s with
    | "SOP2" -> Kind.SOP2 | "SOPK" -> Kind.SOPK | "SOP1" -> Kind.SOP1 | "SOPC" -> Kind.SOPC
    | "SOPP" -> Kind.SOPP | "SMEM" -> Kind.SMEM | "VOP2" -> Kind.VOP2 | "VOP1" -> Kind.VOP1
    | "VOPC" -> Kind.VOPC | "VOP3" -> Kind.VOP3 | "VOP3B" -> Kind.VOP3B | "VOP3P" -> Kind.VOP3P
    | "VOP2_SDWA" -> Kind.VOP2_SDWA | "VOP1_SDWA" -> Kind.VOP1_SDWA | "VOPC_SDWA" -> Kind.VOPC_SDWA
    | "VOP2_DPP" -> Kind.VOP2_DPP | "VOP1_DPP" -> Kind.VOP1_DPP | "DS" -> Kind.DS | "FLAT" -> Kind.FLAT
    | "SCRATCH" -> Kind.SCRATCH | "SCRATCH_S" -> Kind.SCRATCH_S | "GLOBAL" -> Kind.GLOBAL
    | "GLOBAL_S" -> Kind.GLOBAL_S | "MUBUF" -> Kind.MUBUF
    | _ -> failwith ("unknown kind " + s)

/// One template element: literal text or a field placeholder.
type Tok =
    | Text of string
    /// role, file ('v' VGPR field, 's' SGPR field, 'x' unified source), width (dwords)
    | Field of role: string * file: char * width: int
    /// simm16, 'h' hex / 'd' decimal, optional (printed only when nonzero)
    | Simm of fmt: char * optional: bool
    | Lit

type OpInfo = {
    Gen: Gen
    Kind: Kind
    Op: int
    Mnemonic: string
    Template: Tok list
}

let private parseTemplate (t: string) : Tok list =
    if t = "" then [] else
    let t = t.Replace("hwreg(52, 8, 3)", "{simm16:h}").Replace("vmcnt(4) expcnt(3) lgkmcnt(2)", "{simm16:h}")
    [ for part in t.Split([| ", " |], StringSplitOptions.None) do
        if part.StartsWith "{" && part.EndsWith "}" then
            let body = part.Substring(1, part.Length - 2)
            if body = "lit" then yield Lit
            else
                let i = body.IndexOf ':'
                let role = body.Substring(0, i)
                let spec = body.Substring(i + 1)
                if role = "simm16" then yield Simm(spec.[0], spec.EndsWith "?")
                else yield Field(role, spec.[0], int (spec.Substring 1))
        else yield Text part ]

let private table : Dictionary<struct (int * Kind * int), OpInfo> =
    let d = Dictionary<struct (int * Kind * int), OpInfo>()
    for (g, k, op, mn, t) in AmdTables.rows do
        let kind = kindOfName k
        d.[struct (g, kind, op)] <- { Gen = enum<Gen> g; Kind = kind; Op = op; Mnemonic = mn; Template = parseTemplate t }
    d

let private byMnemonic : Dictionary<struct (int * string), OpInfo> =
    let d = Dictionary<struct (int * string), OpInfo>()
    for KeyValue(_, info) in table do
        d.[struct (int info.Gen, info.Mnemonic)] <- info
    d

let tryInfo (g: Gen) (k: Kind) (op: int) : OpInfo option =
    match table.TryGetValue(struct (int g, k, op)) with
    | true, i -> Some i
    | _ -> None

/// Look up an opcode by LLVM mnemonic (including the _e32/_e64/_sdwa/_dpp suffix).
let infoOf (g: Gen) (mnemonic: string) : OpInfo =
    match byMnemonic.TryGetValue(struct (int g, mnemonic)) with
    | true, i -> i
    | _ -> failwith ("no opcode for " + mnemonic + " on gfx" + string (int g))

// --- decoded instruction ----------------------------------------------------

/// A decoded instruction: its table entry plus the raw words (1..3).
/// The words are the canonical form; every field accessor reads them.
type Inst = {
    Info: OpInfo
    Words: uint32 []
} with
    member x.Kind = x.Info.Kind
    member x.Op = x.Info.Op
    member x.Mnemonic = x.Info.Mnemonic
    member x.W0 = x.Words.[0]
    member x.W1 = if x.Words.Length > 1 then x.Words.[1] else 0u
    member x.Size = x.Words.Length * 4

let inline bits (w: uint32) (hi: int) (lo: int) : int =
    int ((w >>> lo) &&& ((1u <<< (hi - lo + 1)) - 1u))

let inline private put (v: int) (hi: int) (lo: int) : uint32 =
    (uint32 v &&& ((1u <<< (hi - lo + 1)) - 1u)) <<< lo

// --- generic field record ---------------------------------------------------

/// Every field of every encoding (unused ones stay 0).  Register fields hold
/// the raw encoded field value (VGPR fields: VGPR number; source fields:
/// the 9-bit / 8-bit unified selector).
type Fields = {
    Op: int
    Vdst: int; Sdst: int; Src0: int; Src1: int; Src2: int; Vsrc1: int
    Simm16: int; Lit: uint32 option
    // VOP3 / VOP3P
    Abs: int; Neg: int; Clamp: int; Omod: int; OpSel: int; OpSelHi: int; NegHi: int
    // SMEM
    Imm: int; Glc: int; Nv: int; Soe: int; Offset: int; Soffset: int
    // DS
    Offset0: int; Offset1: int; Gds: int; Addr: int; Data0: int; Data1: int
    // FLAT / MUBUF
    Seg: int; Lds: int; Slc: int; Saddr: int; Data: int
    Offen: int; Idxen: int; Tfe: int; Srsrc: int
    /// SDWA or DPP extra dword (raw)
    Ext: uint32
}

let zeroFields = {
    Op = 0; Vdst = 0; Sdst = 0; Src0 = 0; Src1 = 0; Src2 = 0; Vsrc1 = 0; Simm16 = 0; Lit = None
    Abs = 0; Neg = 0; Clamp = 0; Omod = 0; OpSel = 0; OpSelHi = 0; NegHi = 0
    Imm = 0; Glc = 0; Nv = 0; Soe = 0; Offset = 0; Soffset = 0
    Offset0 = 0; Offset1 = 0; Gds = 0; Addr = 0; Data0 = 0; Data1 = 0
    Seg = 0; Lds = 0; Slc = 0; Saddr = 0; Data = 0; Offen = 0; Idxen = 0; Tfe = 0; Srsrc = 0
    Ext = 0u }

let private litOf (ws: uint32 []) (n: int) = if ws.Length > n then Some ws.[n] else None

/// Split an instruction's words into fields.
let fields (i: Inst) : Fields =
    let w0 = i.W0
    let w1 = i.W1
    let g9 = i.Info.Gen = Gen.Gfx9
    let z = { zeroFields with Op = i.Op }
    match i.Kind with
    | Kind.SOP2 -> { z with Src0 = bits w0 7 0; Src1 = bits w0 15 8; Sdst = bits w0 22 16; Lit = litOf i.Words 1 }
    | Kind.SOPK -> { z with Simm16 = bits w0 15 0; Sdst = bits w0 22 16; Lit = litOf i.Words 1 }
    | Kind.SOP1 -> { z with Src0 = bits w0 7 0; Sdst = bits w0 22 16; Lit = litOf i.Words 1 }
    | Kind.SOPC -> { z with Src0 = bits w0 7 0; Src1 = bits w0 15 8; Lit = litOf i.Words 1 }
    | Kind.SOPP -> { z with Simm16 = bits w0 15 0 }
    | Kind.SMEM ->
        { z with Src0 = bits w0 5 0; Sdst = bits w0 12 6; Soe = bits w0 14 14; Nv = bits w0 15 15
                 Glc = bits w0 16 16; Imm = bits w0 17 17
                 Offset = (if g9 then bits w1 20 0 else bits w1 19 0)
                 Soffset = (if g9 then bits w1 31 25 else 0)
                 Ext = w1 }
    | Kind.VOP2 | Kind.VOP1 | Kind.VOPC ->
        { z with Src0 = bits w0 8 0; Vsrc1 = bits w0 16 9; Vdst = bits w0 24 17; Lit = litOf i.Words 1 }
    | Kind.VOP2_SDWA | Kind.VOP1_SDWA | Kind.VOPC_SDWA | Kind.VOP2_DPP | Kind.VOP1_DPP ->
        { z with Src0 = bits w0 8 0; Vsrc1 = bits w0 16 9; Vdst = bits w0 24 17; Ext = w1 }
    | Kind.VOP3 | Kind.VOP3B ->
        { z with Vdst = bits w0 7 0; Abs = bits w0 10 8; OpSel = bits w0 14 11; Sdst = bits w0 14 8
                 Clamp = bits w0 15 15; Src0 = bits w1 8 0; Src1 = bits w1 17 9; Src2 = bits w1 26 18
                 Omod = bits w1 28 27; Neg = bits w1 31 29 }
    | Kind.VOP3P ->
        { z with Vdst = bits w0 7 0; NegHi = bits w0 10 8; OpSel = bits w0 13 11
                 OpSelHi = (bits w0 14 14 <<< 2) ||| bits w1 28 27; Clamp = bits w0 15 15
                 Src0 = bits w1 8 0; Src1 = bits w1 17 9; Src2 = bits w1 26 18; Neg = bits w1 31 29 }
    | Kind.DS ->
        { z with Offset0 = bits w0 7 0; Offset1 = bits w0 15 8; Gds = bits w0 16 16
                 Addr = bits w1 7 0; Data0 = bits w1 15 8; Data1 = bits w1 23 16; Vdst = bits w1 31 24
                 Ext = w0 &&& 0x02000000u }
    | Kind.FLAT | Kind.SCRATCH | Kind.SCRATCH_S | Kind.GLOBAL | Kind.GLOBAL_S ->
        { z with Offset = (if g9 then bits w0 12 0 else bits w0 15 0); Lds = (if g9 then bits w0 13 13 else 0)
                 Seg = (if g9 then bits w0 15 14 else 0); Glc = bits w0 16 16; Slc = bits w0 17 17
                 Addr = bits w1 7 0; Data = bits w1 15 8; Saddr = (if g9 then bits w1 22 16 else bits w1 22 16)
                 Nv = bits w1 23 23; Vdst = bits w1 31 24; Ext = w0 &&& 0x02000000u }
    | Kind.MUBUF ->
        { z with Offset = bits w0 11 0; Offen = bits w0 12 12; Idxen = bits w0 13 13; Glc = bits w0 14 14
                 Imm = bits w0 15 15; Lds = bits w0 16 16; Slc = bits w0 17 17
                 Addr = bits w1 7 0; Data = bits w1 15 8; Srsrc = bits w1 20 16; Nv = bits w1 22 21
                 Tfe = bits w1 23 23; Soffset = bits w1 31 24; Ext = w0 &&& 0x02000000u }
    | k -> failwith ("fields: kind " + string k)

/// Build the words of an instruction from fields (the inverse of `fields`).
let encodeFields (info: OpInfo) (f: Fields) : uint32 [] =
    let op = info.Op
    let g9 = info.Gen = Gen.Gfx9
    let lit (w: uint32) = match f.Lit with Some l -> [| w; l |] | None -> [| w |]
    match info.Kind with
    | Kind.SOP2 -> lit (put 2 31 30 ||| put op 29 23 ||| put f.Sdst 22 16 ||| put f.Src1 15 8 ||| put f.Src0 7 0)
    | Kind.SOPK -> lit (put 0xB 31 28 ||| put op 27 23 ||| put f.Sdst 22 16 ||| put f.Simm16 15 0)
    | Kind.SOP1 -> lit (put 0x17D 31 23 ||| put f.Sdst 22 16 ||| put op 15 8 ||| put f.Src0 7 0)
    | Kind.SOPC -> lit (put 0x17E 31 23 ||| put op 22 16 ||| put f.Src1 15 8 ||| put f.Src0 7 0)
    | Kind.SOPP -> [| put 0x17F 31 23 ||| put op 22 16 ||| put f.Simm16 15 0 |]
    | Kind.SMEM ->
        let w0 = put 0x30 31 26 ||| put op 25 18 ||| put f.Imm 17 17 ||| put f.Glc 16 16 ||| put f.Nv 15 15
                 ||| put f.Soe 14 14 ||| put f.Sdst 12 6 ||| put f.Src0 5 0
        [| w0; f.Ext |]
    | Kind.VOP2 -> lit (put op 30 25 ||| put f.Vdst 24 17 ||| put f.Vsrc1 16 9 ||| put f.Src0 8 0)
    | Kind.VOP1 -> lit (put 0x3F 31 25 ||| put f.Vdst 24 17 ||| put op 16 9 ||| put f.Src0 8 0)
    | Kind.VOPC -> lit (put 0x3E 31 25 ||| put op 24 17 ||| put f.Vsrc1 16 9 ||| put f.Src0 8 0)
    | Kind.VOP2_SDWA | Kind.VOP2_DPP ->
        [| put op 30 25 ||| put f.Vdst 24 17 ||| put f.Vsrc1 16 9 ||| put f.Src0 8 0; f.Ext |]
    | Kind.VOP1_SDWA | Kind.VOP1_DPP ->
        [| put 0x3F 31 25 ||| put f.Vdst 24 17 ||| put op 16 9 ||| put f.Src0 8 0; f.Ext |]
    | Kind.VOPC_SDWA -> [| put 0x3E 31 25 ||| put op 24 17 ||| put f.Vsrc1 16 9 ||| put f.Src0 8 0; f.Ext |]
    | Kind.VOP3 | Kind.VOP3B ->
        let mid = if info.Kind = Kind.VOP3B then put f.Sdst 14 8 else put f.OpSel 14 11 ||| put f.Abs 10 8
        [| put 0x34 31 26 ||| put op 25 16 ||| put f.Clamp 15 15 ||| mid ||| put f.Vdst 7 0
           put f.Neg 31 29 ||| put f.Omod 28 27 ||| put f.Src2 26 18 ||| put f.Src1 17 9 ||| put f.Src0 8 0 |]
    | Kind.VOP3P ->
        [| put 0x1A7 31 23 ||| put op 22 16 ||| put f.Clamp 15 15 ||| put (f.OpSelHi >>> 2) 14 14
           ||| put f.OpSel 13 11 ||| put f.NegHi 10 8 ||| put f.Vdst 7 0
           put f.Neg 31 29 ||| put f.OpSelHi 28 27 ||| put f.Src2 26 18 ||| put f.Src1 17 9 ||| put f.Src0 8 0 |]
    | Kind.DS ->
        [| put 0x36 31 26 ||| f.Ext ||| put op 24 17 ||| put f.Gds 16 16 ||| put f.Offset1 15 8 ||| put f.Offset0 7 0
           put f.Vdst 31 24 ||| put f.Data1 23 16 ||| put f.Data0 15 8 ||| put f.Addr 7 0 |]
    | Kind.FLAT | Kind.SCRATCH | Kind.SCRATCH_S | Kind.GLOBAL | Kind.GLOBAL_S ->
        let lo = if g9 then put f.Seg 15 14 ||| put f.Lds 13 13 ||| put f.Offset 12 0 else put f.Offset 15 0
        [| put 0x37 31 26 ||| f.Ext ||| put op 24 18 ||| put f.Slc 17 17 ||| put f.Glc 16 16 ||| lo
           put f.Vdst 31 24 ||| put f.Nv 23 23 ||| put f.Saddr 22 16 ||| put f.Data 15 8 ||| put f.Addr 7 0 |]
    | Kind.MUBUF ->
        [| put 0x38 31 26 ||| f.Ext ||| put op 24 18 ||| put f.Slc 17 17 ||| put f.Lds 16 16 ||| put f.Imm 15 15
           ||| put f.Glc 14 14 ||| put f.Idxen 13 13 ||| put f.Offen 12 12 ||| put f.Offset 11 0
           put f.Soffset 31 24 ||| put f.Tfe 23 23 ||| put f.Nv 22 21 ||| put f.Srsrc 20 16 ||| put f.Data 15 8 ||| put f.Addr 7 0 |]
    | k -> failwith ("encodeFields: kind " + string k)

let encode (i: Inst) : uint32 [] = encodeFields i.Info (fields i)

/// Make an instruction from a mnemonic and fields (for code generators).
let make (g: Gen) (mnemonic: string) (f: Fields) : Inst =
    let info = infoOf g mnemonic
    { Info = info; Words = encodeFields info { f with Op = info.Op } }

// --- decoder ----------------------------------------------------------------

exception DecodeError of string

let private hex (x: int) = "0x" + x.ToString("x")
let private hexu (x: uint32) = "0x" + x.ToString("x")

/// Does a 9-bit (or 8-bit scalar) source field select the literal?
let inline private isLit (f: int) = f = 255

/// Ops whose encoding carries a 32-bit literal regardless of source fields.
let private alwaysLiteral (info: OpInfo) =
    info.Template |> List.exists (fun t -> t = Lit)

/// Decode one instruction at word index i.  Returns None for words that
/// are not a modelled instruction (the caller prints them as .long).
let tryDecodeOne (g: Gen) (ws: uint32 []) (i: int) : Inst option =
    let w0 = ws.[i]
    let avail = ws.Length - i
    let take n = if avail >= n then Some (Array.sub ws i n) else None
    let mk kind op n =
        match tryInfo g kind op with
        | Some info -> take n |> Option.map (fun words -> { Info = info; Words = words })
        | None -> None
    let top9 = int (w0 >>> 23)
    let top6 = int (w0 >>> 26)
    let top7 = int (w0 >>> 25)
    if top9 = 0x17F then mk Kind.SOPP (bits w0 22 16) 1
    elif top9 = 0x17E then
        let op = bits w0 22 16
        mk Kind.SOPC op (if isLit (bits w0 7 0) || isLit (bits w0 15 8) then 2 else 1)
    elif top9 = 0x17D then
        mk Kind.SOP1 (bits w0 15 8) (if isLit (bits w0 7 0) then 2 else 1)
    elif (w0 >>> 28) = 0xBu then
        let op = bits w0 27 23
        match tryInfo g Kind.SOPK op with
        | Some info -> take (if alwaysLiteral info then 2 else 1) |> Option.map (fun w -> { Info = info; Words = w })
        | None -> None
    elif (w0 >>> 30) = 2u then
        mk Kind.SOP2 (bits w0 29 23) (if isLit (bits w0 7 0) || isLit (bits w0 15 8) then 2 else 1)
    elif top6 = 0x30 then mk Kind.SMEM (bits w0 25 18) 2
    elif g = Gen.Gfx9 && top9 = 0x1A7 then mk Kind.VOP3P (bits w0 22 16) 2
    elif top6 = 0x34 then
        let op = bits w0 25 16
        match tryInfo g Kind.VOP3B op with
        | Some _ -> mk Kind.VOP3B op 2
        | None -> mk Kind.VOP3 op 2
    elif g = Gen.Gfx9 && top9 = 0x1A7 then mk Kind.VOP3P (bits w0 22 16) 2
    elif top6 = 0x36 then mk Kind.DS (bits w0 24 17) 2
    elif top6 = 0x37 then
        let op = bits w0 24 18
        if g = Gen.Gfx9 then
            let saddr = if avail >= 2 then bits ws.[i + 1] 22 16 else 0
            match bits w0 15 14 with
            | 0 -> mk Kind.FLAT op 2
            | 1 -> mk (if saddr = 0x7F then Kind.SCRATCH else Kind.SCRATCH_S) op 2
            | 2 -> mk (if saddr = 0x7F then Kind.GLOBAL else Kind.GLOBAL_S) op 2
            | _ -> None
        else mk Kind.FLAT op 2
    elif top6 = 0x38 then mk Kind.MUBUF (bits w0 24 18) 2
    elif top7 = 0x3F || top7 = 0x3E || (w0 >>> 31) = 0u then
        let src0 = bits w0 8 0
        let baseKind, op =
            if top7 = 0x3F then Kind.VOP1, bits w0 16 9
            elif top7 = 0x3E then Kind.VOPC, bits w0 24 17
            else Kind.VOP2, bits w0 30 25
        if src0 = 0xF9 then
            let k = match baseKind with Kind.VOP1 -> Kind.VOP1_SDWA | Kind.VOPC -> Kind.VOPC_SDWA | _ -> Kind.VOP2_SDWA
            mk k op 2
        elif src0 = 0xFA then
            match baseKind with
            | Kind.VOP1 -> mk Kind.VOP1_DPP op 2
            | Kind.VOP2 -> mk Kind.VOP2_DPP op 2
            | _ -> None
        else
            match tryInfo g baseKind op with
            | Some info ->
                let n = if isLit src0 || alwaysLiteral info then 2 else 1
                take n |> Option.map (fun w -> { Info = info; Words = w })
            | None -> None
    else None

// --- operand printing -------------------------------------------------------

/// Operand value class, for printing immediates the way LLVM does.
type ImmTy =
    | I32 = 0
    | F32 = 1
    | I16 = 2
    | F16 = 3
    | I64 = 4
    | F64 = 5

let private floatName (bitsv: uint32) : string option =
    match bitsv with
    | 0x3f000000u -> Some "0.5" | 0xbf000000u -> Some "-0.5"
    | 0x3f800000u -> Some "1.0" | 0xbf800000u -> Some "-1.0"
    | 0x40000000u -> Some "2.0" | 0xc0000000u -> Some "-2.0"
    | 0x40800000u -> Some "4.0" | 0xc0800000u -> Some "-4.0"
    | 0x3e22f983u -> Some "0.15915494"
    | _ -> None

/// f16 bit patterns of the float inline constants 240..248.
let private f16Inline (f: int) =
    match f with
    | 240 -> 0x3800 | 241 -> 0xb800 | 242 -> 0x3c00 | 243 -> 0xbc00 | 244 -> 0x4000 | 245 -> 0xc000
    | 246 -> 0x4400 | 247 -> 0xc400 | _ -> 0x3118

let private f16Name (h: int) =
    match h with
    | 0x3800 -> Some "0.5" | 0xb800 -> Some "-0.5" | 0x3c00 -> Some "1.0" | 0xbc00 -> Some "-1.0"
    | 0x4000 -> Some "2.0" | 0xc000 -> Some "-2.0" | 0x4400 -> Some "4.0" | 0xc400 -> Some "-4.0"
    | 0x3118 -> Some "0.15915494" | _ -> None

/// Inline constant text for source selectors 128..248.
let private inlineText (f: int) : string =
    if f >= 128 && f <= 192 then string (f - 128)
    elif f >= 193 && f <= 208 then string (192 - f)
    else
        match f with
        | 240 -> "0.5" | 241 -> "-0.5" | 242 -> "1.0" | 243 -> "-1.0"
        | 244 -> "2.0" | 245 -> "-2.0" | 246 -> "4.0" | 247 -> "-4.0"
        | 248 -> "0.15915494"
        | _ -> "?"

let private regRange (prefix: string) (lo: int) (w: int) =
    if w = 1 then prefix + string lo else prefix + "[" + string lo + ":" + string (lo + w - 1) + "]"

/// Print a literal the way AMDGPUInstPrinter::printImmediate32 does.
let private litText (ty: ImmTy) (v: uint32) : string =
    let iv = int v
    match ty with
    | ImmTy.I16 ->
        let s16 = int16 (uint16 (v &&& 0xFFFFu))
        if s16 >= -16s && s16 <= 64s && (v &&& 0xFFFF0000u) = 0u then string s16
        else
            match floatName v with
            | Some n -> n
            | None -> hexu (v &&& 0xFFFFu)
    | ImmTy.F16 ->
        let s16 = int16 (uint16 (v &&& 0xFFFFu))
        if s16 >= -16s && s16 <= 64s then string s16
        else
            match f16Name (int (v &&& 0xFFFFu)) with
            | Some n -> n
            | None -> hexu (v &&& 0xFFFFu)
    | ImmTy.F64 -> hexu v
    | _ ->
        if iv >= -16 && iv <= 64 then string iv
        else
            match floatName v with
            | Some n when ty = ImmTy.F32 || ty = ImmTy.I32 -> n
            | _ -> hexu v

/// A unified 9-bit selector as LLVM prints it, `w` dwords wide.
let srcText (g: Gen) (ty: ImmTy) (lit: uint32 option) (f: int) (w: int) : string =
    // LLVM's decoder aligns multi-dword SGPR / TTMP operands down
    let al (r: int) = if w = 2 then r &&& ~~~1 elif w >= 4 then r &&& ~~~3 else r
    if f >= 256 then regRange "v" (f - 256) w
    elif f <= 101 then regRange "s" (al f) w
    elif (f >= 128 && f <= 208) || (f >= 240 && f <= 248) then
        if f >= 240 && (ty = ImmTy.I16) then hex (f16Inline f)
        elif f = 248 && (w = 2 || ty = ImmTy.F64) then "0.15915494309189532"
        else inlineText f
    else
        let ttmpBase = if g = Gen.Gfx9 then 108 else 112
        if f >= ttmpBase && f <= 123 then regRange "ttmp" (al (f - ttmpBase)) w
        else
            match f with
            | 102 | 103 when w = 2 -> "flat_scratch"
            | 104 | 105 when w = 2 -> "xnack_mask"
            | 106 | 107 when w = 2 -> "vcc"
            | 126 | 127 when w = 2 -> "exec"
            | 102 -> "flat_scratch_lo"
            | 103 -> "flat_scratch_hi"
            | 104 -> if w = 2 then "xnack_mask" else "xnack_mask_lo"
            | 105 -> "xnack_mask_hi"
            | 106 -> if w = 2 then "vcc" else "vcc_lo"
            | 107 -> "vcc_hi"
            | 108 | 109 when w = 2 -> "tba"
            | 110 | 111 when w = 2 -> "tma"
            | 108 -> "tba_lo" | 109 -> "tba_hi" | 110 -> "tma_lo" | 111 -> "tma_hi"   // gfx8 trap regs
            | 125 -> "null"
            | 124 -> "m0"
            | 126 -> if w = 2 then "exec" else "exec_lo"
            | 127 -> "exec_hi"
            | 235 -> "src_shared_base"
            | 236 -> "src_shared_limit"
            | 237 -> "src_private_base"
            | 238 -> "src_private_limit"
            | 239 -> "src_pops_exiting_wave_id"
            | 251 -> "src_vccz"
            | 252 -> "src_execz"
            | 253 -> "src_scc"
            | 254 -> "src_lds_direct"
            | 255 ->
                match lit with
                | Some v when w = 2 -> hexu v      // 64-bit operand: literal printed raw
                | Some v -> litText ty v
                | None -> "<missing literal>"
            | _ -> "<bad src " + string f + ">"

/// Immediate type of an op's sources, from its mnemonic.
let immTyOf (mn: string) : ImmTy =
    let bare = mn.Replace("_e32", "").Replace("_e64", "").Replace("_sdwa", "").Replace("_dpp", "")
    let mn = if bare.StartsWith "v_cvt_" then bare.Substring(bare.LastIndexOf '_') + "_" else mn
    let has (s: string) = mn.Contains s
    if mn.StartsWith "s_" then ImmTy.I32 else
    if has "_f16" || has "_pk_" then ImmTy.F16
    elif has "_i16" || has "_u16" || has "_b16" then ImmTy.I16
    elif has "_f64" then ImmTy.F64
    elif has "_f32" then ImmTy.F32
    else ImmTy.I32

let private waitcntText (g: Gen) (s: int) : string =
    let vm = if g = Gen.Gfx9 then (s &&& 0xF) ||| (((s >>> 14) &&& 3) <<< 4) else s &&& 0xF
    let vmMax = if g = Gen.Gfx9 then 63 else 15
    let ex = (s >>> 4) &&& 7
    let lg = (s >>> 8) &&& 15
    let all = vm = vmMax && ex = 7 && lg = 15
    let parts = ResizeArray<string>()
    if vm <> vmMax || all then parts.Add("vmcnt(" + string vm + ")")
    if ex <> 7 || all then parts.Add("expcnt(" + string ex + ")")
    if lg <> 15 || all then parts.Add("lgkmcnt(" + string lg + ")")
    String.Join(" ", parts)

let private hwregName (g: Gen) (id: int) : string option =
    match id with
    | 1 -> Some "HW_REG_MODE" | 2 -> Some "HW_REG_STATUS" | 3 -> Some "HW_REG_TRAPSTS"
    | 4 -> Some "HW_REG_HW_ID" | 5 -> Some "HW_REG_GPR_ALLOC" | 6 -> Some "HW_REG_LDS_ALLOC"
    | 7 -> Some "HW_REG_IB_STS"
    | 15 when g = Gen.Gfx9 -> Some "HW_REG_SH_MEM_BASES"
    | _ -> None

let private hwregText (g: Gen) (s: int) : string =
    let id = s &&& 63
    let off = (s >>> 6) &&& 31
    let size = ((s >>> 11) &&& 31) + 1
    let name = match hwregName g id with Some n -> n | None -> string id
    if off = 0 && size = 32 then "hwreg(" + name + ")"
    else "hwreg(" + name + ", " + string off + ", " + string size + ")"

let private sdwaSel (s: int) =
    match s with
    | 0 -> "BYTE_0" | 1 -> "BYTE_1" | 2 -> "BYTE_2" | 3 -> "BYTE_3"
    | 4 -> "WORD_0" | 5 -> "WORD_1" | 6 -> "DWORD" | _ -> "?"

let private sdwaUnused (s: int) =
    match s with
    | 0 -> "UNUSED_PAD" | 1 -> "UNUSED_SEXT" | 2 -> "UNUSED_PRESERVE" | _ -> "?"

let private dppCtrlText (c: int) : string =
    if c <= 0xFF then
        "quad_perm:[" + string (c &&& 3) + "," + string ((c >>> 2) &&& 3) + "," + string ((c >>> 4) &&& 3) + "," + string ((c >>> 6) &&& 3) + "]"
    elif c >= 0x101 && c <= 0x10F then "row_shl:" + string (c - 0x100)
    elif c >= 0x111 && c <= 0x11F then "row_shr:" + string (c - 0x110)
    elif c >= 0x121 && c <= 0x12F then "row_ror:" + string (c - 0x120)
    else
        match c with
        | 0x130 -> "wave_shl:1" | 0x134 -> "wave_rol:1" | 0x138 -> "wave_shr:1" | 0x13C -> "wave_ror:1"
        | 0x140 -> "row_mirror" | 0x141 -> "row_half_mirror" | 0x142 -> "row_bcast:15" | 0x143 -> "row_bcast:31"
        | _ -> "<bad dpp ctrl>"

/// Apply VOP3/SDWA/DPP source modifiers (neg / abs / sext) to an operand text.
let private srcMods (txt: string) (neg: bool) (abs: bool) (sext: bool) =
    let t = if abs then "|" + txt + "|" else txt
    let t = if sext then "sext(" + t + ")" else t
    // LLVM: 'neg(...)' for immediates without abs, so -1 and neg(1) differ
    let isImm = not abs && txt.Length > 0 && (Char.IsDigit txt.[0] || txt.[0] = '-' || txt.StartsWith "0x")
    if neg && isImm then "neg(" + t + ")" elif neg then "-" + t else t

let private isFloatOp (mn: string) =
    mn.Contains "_f16" || mn.Contains "_f32" || mn.Contains "_f64" || mn.StartsWith "v_cvt" || mn.Contains "_legacy"
    || mn.StartsWith "v_mad_mix" || mn.StartsWith "v_div_" || mn.StartsWith "v_frexp" || mn.StartsWith "v_rcp"
    || mn.StartsWith "v_rsq" || mn.StartsWith "v_sqrt" || mn.StartsWith "v_sin" || mn.StartsWith "v_cos"
    || mn.StartsWith "v_exp" || mn.StartsWith "v_log" || mn.StartsWith "v_fract" || mn.StartsWith "v_trunc"
    || mn.StartsWith "v_ceil" || mn.StartsWith "v_rndne" || mn.StartsWith "v_floor" || mn.StartsWith "v_ldexp"

/// gfx9 VOP3 opcodes that carry op_sel (llvm-objdump 21 prints it only for these).
let private vop3OpSel =
    HashSet<string>([ "v_alignbit_b32"; "v_alignbyte_b32"; "v_div_fixup_f16"; "v_fma_f16"; "v_mad_f16"; "v_mad_i16"
                      "v_mad_i32_i16"; "v_mad_u16"; "v_mad_u32_u16"; "v_max3_f16"; "v_max3_i16"; "v_max3_u16"
                      "v_med3_f16"; "v_med3_i16"; "v_med3_u16"; "v_min3_f16"; "v_min3_i16"; "v_min3_u16" ])

/// Disassemble one instruction exactly as llvm-objdump prints it.
let print (i: Inst) : string =
    let g = i.Info.Gen
    let mn = i.Mnemonic
    let f = fields i
    let ty = immTyOf mn
    let k = i.Kind
    let isSdwa = k = Kind.VOP1_SDWA || k = Kind.VOP2_SDWA || k = Kind.VOPC_SDWA
    let isDpp = k = Kind.VOP1_DPP || k = Kind.VOP2_DPP
    let ext = f.Ext
    // unified selector value of each role
    let srcVal (role: string) : int =
        match role with
        | "src0" ->
            if isSdwa then (if g = Gen.Gfx9 && bits ext 23 23 = 1 then bits ext 7 0 else 256 + bits ext 7 0)
            elif isDpp then 256 + bits ext 7 0
            else f.Src0
        | "src1" -> f.Src1
        | "src2" -> f.Src2
        | "ssrc0" -> f.Src0
        | "ssrc1" -> f.Src1
        | "vsrc1" ->
            if isSdwa && g = Gen.Gfx9 && bits ext 31 31 = 1 then f.Vsrc1 else 256 + f.Vsrc1
        | "vdst" ->
            if k = Kind.VOP3 || k = Kind.VOP3B || k = Kind.VOP3P then f.Vdst
            elif k = Kind.DS || k = Kind.FLAT || k = Kind.SCRATCH || k = Kind.SCRATCH_S || k = Kind.GLOBAL || k = Kind.GLOBAL_S then 256 + f.Vdst
            else 256 + f.Vdst
        | "sdst" -> f.Sdst
        | "sdata" -> f.Sdst
        | "sbase" -> f.Src0 * 2
        | "addr" -> 256 + f.Addr
        | "data0" -> 256 + f.Data0
        | "data1" -> 256 + f.Data1
        | "data" -> 256 + f.Data
        | "saddr" -> f.Saddr
        | "vaddr" -> 256 + f.Addr
        | "vdata" -> 256 + f.Data
        | "srsrc" -> f.Srsrc * 4
        | "soffset" -> f.Soffset
        | r -> failwith ("role " + r)
    let fieldText (role: string) (file: char) (w: int) =
        let v = srcVal role
        // 's'-file roles hold SGPR numbers / specials; 'v' roles VGPRs (already +256)
        let v = if file = 'v' && v < 256 && (role = "vdst") then v + 256 else v
        let v = if file = 's' && v >= 256 then v - 256 else v
        // operands whose type differs from the opcode's
        let ty =
            if role = "src2" && (mn = "v_mad_u32_u16" || mn = "v_mad_i32_i16" || mn = "v_cvt_pk_u8_f32") then ImmTy.I32 else ty
        let txt = srcText g ty f.Lit v w
        match role with
        | "src0" | "src1" | "src2" when k = Kind.VOP3 || k = Kind.VOP3B || k = Kind.VOP3P ->
            let n = match role with "src0" -> 0 | "src1" -> 1 | _ -> 2
            if mn = "v_cvt_pk_u8_f32" && n = 2 then txt
            elif k = Kind.VOP3P then
                if mn.StartsWith "v_mad_mix" then srcMods txt ((f.Neg >>> n) &&& 1 = 1) ((f.NegHi >>> n) &&& 1 = 1) false
                else txt
            else
                srcMods txt ((f.Neg >>> n) &&& 1 = 1) (k = Kind.VOP3 && (f.Abs >>> n) &&& 1 = 1) false
        | "src0" when isSdwa ->
            srcMods txt (bits ext 20 20 = 1) (bits ext 21 21 = 1) (bits ext 19 19 = 1)
        | "vsrc1" when isSdwa ->
            srcMods txt (bits ext 28 28 = 1) (bits ext 29 29 = 1) (bits ext 27 27 = 1)
        | "src0" when isDpp -> srcMods txt (bits ext 20 20 = 1) (bits ext 21 21 = 1) false
        | "vsrc1" when isDpp && mn.StartsWith "v_ldexp" -> txt
        | "vsrc1" when isDpp -> srcMods txt (bits ext 22 22 = 1) (bits ext 23 23 = 1) false
        | _ -> txt
    let ops = ResizeArray<string>()
    for t in i.Info.Template do
        match t with
        | Text s ->
            // VOPC SDWA on gfx9 may write an SGPR pair instead of vcc
            if isSdwa && k = Kind.VOPC_SDWA && s = "vcc" && g = Gen.Gfx9 && bits ext 15 15 = 1 then
                ops.Add(srcText g ty None (bits ext 14 8) 2)
            elif k = Kind.MUBUF && s = "off" then ops.Add s
            else ops.Add s
        | Field(role, file, w) ->
            if k = Kind.MUBUF && role = "vaddr" then
                if f.Offen = 1 && f.Idxen = 1 then ops.Add(regRange "v" f.Addr 2)
                elif f.Offen = 1 || f.Idxen = 1 then ops.Add(regRange "v" f.Addr 1)
                else ops.Add "off"
            else ops.Add(fieldText role file w)
        | Simm(fmt, optional) ->
            let s = f.Simm16
            if k = Kind.SMEM then
                // gfx9: imm=1 21-bit signed byte offset (with soe: soffset SGPR + offset:);
                // imm=0: SGPR in soffset (soe=1) or in offset[7:0]
                let soff = srcText g ty None f.Soffset 1
                let imm = if g = Gen.Gfx9 then (f.Offset <<< 11) >>> 11 else f.Offset
                let immTxt = if imm < 0 then "-" + hex (-imm) else hex imm
                if f.Imm = 1 && f.Soe = 1 && g = Gen.Gfx9 then ops.Add(soff + " offset:" + immTxt)
                elif f.Imm = 1 then ops.Add immTxt
                elif f.Soe = 1 && g = Gen.Gfx9 then ops.Add soff
                else ops.Add(srcText g ty None (f.Offset &&& 0x7F) 1)
            elif mn = "s_sendmsg" || mn = "s_sendmsghalt" then
                if s >>> 10 = 0 && (s &&& 0xF) = 0 then
                    ops.Add("sendmsg(" + string (s &&& 0xF) + ", " + string ((s >>> 4) &&& 7) + ", " + string ((s >>> 8) &&& 3) + ")")
                else ops.Add(string s)
            elif mn = "s_set_gpr_idx_mode" then
                ops.Add(if s > 15 then hex s
                        else "gpr_idx(" + String.Join(",", [ for (b, n) in [ (1, "SRC0"); (2, "SRC1"); (4, "SRC2"); (8, "DST") ] do if s &&& b <> 0 then yield n ]) + ")")
            elif mn = "s_waitcnt" then ops.Add(waitcntText g s)
            elif mn.StartsWith "s_getreg" || mn.StartsWith "s_setreg" then ops.Add(hwregText g s)
            elif optional && s = 0 then ()
            elif k = Kind.SOPP && fmt = 'h' then ops.Add(if s <= 64 then string s else hex s)
            elif fmt = 'd' then
                if mn.StartsWith "s_branch" || mn.StartsWith "s_cbranch" || mn = "s_call_b64" then ops.Add(string (uint16 s))
                else ops.Add(string s)
            else ops.Add(hex s)
        | Lit ->
            ops.Add(match f.Lit with
                    | Some v when k = Kind.VOP2 -> hexu v   // madmk/madak K: always hex
                    | Some v -> litText ty v
                    | None -> "<missing literal>")
    // operands whose probe value got baked into the template
    if mn = "s_atc_probe" || mn = "s_atc_probe_buffer" then ops.[0] <- (if f.Sdst <= 64 then string f.Sdst else hex f.Sdst)
    if mn = "s_set_gpr_idx_on" && ops.Count > 1 then
        let m = f.Src1
        ops.[1] <-
            if m > 15 then hex m
            else "gpr_idx(" + String.Join(",", [ for (b, n) in [ (1, "SRC0"); (2, "SRC1"); (4, "SRC2"); (8, "DST") ] do if m &&& b <> 0 then yield n ]) + ")"
    // FLAT-family atomics with glc return the old value: vdst comes first
    if (k = Kind.FLAT || k = Kind.GLOBAL || k = Kind.GLOBAL_S || k = Kind.SCRATCH || k = Kind.SCRATCH_S)
       && mn.Contains "_atomic_" && f.Glc = 1 then
        ops.Insert(0, regRange "v" f.Vdst (if mn.EndsWith "_x2" && not (mn.Contains "cmpswap_x2") then 2 elif mn.Contains "cmpswap_x2" then 2 else 1))
    // loads into LDS (lds bit) have no VGPR destination
    if f.Lds = 1 && ops.Count > 0 && (mn.Contains "_load_") then
        if k = Kind.MUBUF || k = Kind.FLAT || k = Kind.GLOBAL || k = Kind.GLOBAL_S || k = Kind.SCRATCH || k = Kind.SCRATCH_S then
            ops.RemoveAt 0
    // tfe: one extra status dword in vdata
    if k = Kind.MUBUF && f.Tfe = 1 && ops.Count > 0 && ops.[0].StartsWith "v" then
        let t = ops.[0]
        let lo, n =
            if t.StartsWith "v[" then
                let a = t.Substring(2, t.Length - 3).Split(':') in int a.[0], int a.[1] - int a.[0] + 1
            else int (t.Substring 1), 1
        ops.[0] <- regRange "v" lo (n + 1)
    let opsText =
        let fixedOps =
            [ for o in ops ->
                if o.StartsWith "hwreg(" && (mn.StartsWith "s_getreg" || mn.StartsWith "s_setreg") then hwregText g f.Simm16
                elif o.StartsWith "vmcnt(" && mn = "s_waitcnt" then waitcntText g f.Simm16
                else o ]
        String.Join(", ", fixedOps |> List.filter (fun s -> s <> ""))
    // trailing modifiers
    let mods = ResizeArray<string>()
    match k with
    | Kind.SMEM ->
        if f.Glc = 1 && (mn.Contains "_load" || mn.Contains "_store" || mn.Contains "_atomic") then mods.Add "glc"
    | Kind.VOP3 | Kind.VOP3B ->
        if k = Kind.VOP3 && g = Gen.Gfx9 && f.OpSel <> 0 && vop3OpSel.Contains mn then
            let n = (i.Info.Template |> List.filter (function Field(r, _, _) -> r.StartsWith "src" | _ -> false) |> List.length)
            let bitsTxt = [ for j in 0 .. n - 1 -> string ((f.OpSel >>> j) &&& 1) ] @ [ string ((f.OpSel >>> 3) &&& 1) ]
            mods.Add("op_sel:[" + String.Join(",", bitsTxt) + "]")
        if f.Clamp = 1 then mods.Add "clamp"
        match f.Omod with
        | 1 -> mods.Add "mul:2" | 2 -> mods.Add "mul:4" | 3 -> mods.Add "div:2" | _ -> ()
    | Kind.VOP3P ->
        let n = (i.Info.Template |> List.filter (function Field(r, _, _) -> r.StartsWith "src" | _ -> false) |> List.length)
        let arr (v: int) = "[" + String.Join(",", [ for j in 0 .. n - 1 -> string ((v >>> j) &&& 1) ]) + "]"
        let full = (1 <<< n) - 1
        if f.OpSel &&& full <> 0 then mods.Add("op_sel:" + arr f.OpSel)
        if mn.StartsWith "v_mad_mix" then
            if f.OpSelHi &&& full <> 0 then mods.Add("op_sel_hi:" + arr f.OpSelHi)
        else
            if f.OpSelHi &&& full <> full then mods.Add("op_sel_hi:" + arr f.OpSelHi)
            if f.Neg &&& full <> 0 then mods.Add("neg_lo:" + arr f.Neg)
            if f.NegHi &&& full <> 0 then mods.Add("neg_hi:" + arr f.NegHi)
        if f.Clamp = 1 then mods.Add "clamp"
    | Kind.VOP1_SDWA | Kind.VOP2_SDWA | Kind.VOPC_SDWA ->
        if bits ext 13 13 = 1 && not (g = Gen.Gfx9 && k = Kind.VOPC_SDWA) then mods.Add "clamp"
        if g = Gen.Gfx9 then
            match bits ext 15 14 with
            | 1 when k <> Kind.VOPC_SDWA -> mods.Add "mul:2"
            | 2 when k <> Kind.VOPC_SDWA -> mods.Add "mul:4"
            | 3 when k <> Kind.VOPC_SDWA -> mods.Add "div:2"
            | _ -> ()
        if k <> Kind.VOPC_SDWA then
            mods.Add("dst_sel:" + sdwaSel (bits ext 10 8))
            mods.Add("dst_unused:" + sdwaUnused (bits ext 12 11))
        mods.Add("src0_sel:" + sdwaSel (bits ext 18 16))
        if k <> Kind.VOP1_SDWA then mods.Add("src1_sel:" + sdwaSel (bits ext 26 24))
    | Kind.VOP1_DPP | Kind.VOP2_DPP ->
        mods.Add(dppCtrlText (bits ext 16 8))
        mods.Add("row_mask:" + hex (bits ext 31 28))
        mods.Add("bank_mask:" + hex (bits ext 27 24))
        if bits ext 19 19 = 1 then mods.Add "bound_ctrl:1"
    | Kind.DS ->
        let two = mn.Contains "2" && (mn.Contains "write2" || mn.Contains "read2" || mn.Contains "xchg2")
        if two then
            if f.Offset0 <> 0 then mods.Add("offset0:" + string f.Offset0)
            if f.Offset1 <> 0 then mods.Add("offset1:" + string f.Offset1)
        else
            let o = f.Offset0 ||| (f.Offset1 <<< 8)
            if o <> 0 then mods.Add("offset:" + string o)
        if f.Gds = 1 then mods.Add "gds"
    | Kind.FLAT | Kind.SCRATCH | Kind.SCRATCH_S | Kind.GLOBAL | Kind.GLOBAL_S ->
        if g = Gen.Gfx9 then
            let o =
                if k = Kind.FLAT then f.Offset &&& 0x1FFF
                else (f.Offset <<< 19) >>> 19
            if o <> 0 then mods.Add("offset:" + string o)
        if f.Glc = 1 then mods.Add "glc"
        if f.Slc = 1 then mods.Add "slc"
        if f.Lds = 1 then mods.Add "lds"
        if f.Nv = 1 then mods.Add "nv"
    | Kind.MUBUF ->
        if f.Idxen = 1 then mods.Add "idxen"
        if f.Offen = 1 then mods.Add "offen"
        if f.Offset <> 0 then mods.Add("offset:" + string f.Offset)
        if f.Glc = 1 then mods.Add "glc"
        if f.Slc = 1 then mods.Add "slc"
        if f.Lds = 1 then mods.Add "lds"
        if f.Tfe = 1 then mods.Add "tfe"
    | _ -> ()
    let body = if opsText = "" then mn else mn + " " + opsText
    if mods.Count = 0 then body else body + " " + String.Join(" ", mods)

/// Decode a whole .text; undecodable words become None entries of one word.
let decodeAll (g: Gen) (ws: uint32 []) : (int * Inst option * uint32 []) list =
    let out = ResizeArray<int * Inst option * uint32 []>()
    let mutable i = 0
    while i < ws.Length do
        match (try tryDecodeOne g ws i with _ -> None) with
        | Some inst ->
            out.Add((i * 4, Some inst, inst.Words))
            i <- i + inst.Words.Length
        | None ->
            out.Add((i * 4, None, [| ws.[i] |]))
            i <- i + 1
    List.ofSeq out

/// Disassembly listing: "<text>  // <offset>: <WORDS>" like llvm-objdump.
let disassemble (g: Gen) (ws: uint32 []) : string =
    let sb = Text.StringBuilder()
    for (off, inst, words) in decodeAll g ws do
        let text =
            match inst with
            | Some i -> (try print i with e -> "<print error " + e.Message + ">")
            | None -> ".long " + hexu words.[0]
        let hexWords = String.Join(" ", words |> Array.map (fun w -> w.ToString("X8")))
        sb.Append('\t').Append(text.PadRight(59)).Append("// ").Append(off.ToString("X12")).Append(": ").Append(hexWords).Append('\n') |> ignore
    sb.ToString()
