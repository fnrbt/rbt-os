module Gpu.AmdGcn3

// AMD GCN3 / GFX8 (Polaris) ISA: decode, encode, and a textual
// pretty-printer that matches the LLVM disassembler.
//
// Encoding source: AMD GCN3 ISA Reference Guide + LLVM AMDGPU backend.
// Cross-check oracle: `llvm-objdump -d --mcpu=gfx803` against tests/vadd_gfx803.o.
//
// This is the "level-zero" decoder: it handles exactly the instruction
// families our first test kernel (vector add) uses. As we add kernels we
// extend the tables here, not rewrite the structure.

[<Struct>]
type Sgpr = Sgpr of int        // 0..101 (102..127 are special SGPR aliases)

[<Struct>]
type Vgpr = Vgpr of int        // 0..255

/// 9-bit unified source/destination selector used by V-ops.
/// Spans SGPRs, special regs, inline constants, literal sentinel, VGPRs.
[<Struct>]
type Operand =
    | OpSgpr of sg:int          // 0..101
    | OpVcc                     // vcc as a 64-bit pair (lo at 106)
    | OpVccHi
    | OpExec                    // exec_lo at 126
    | OpExecHi
    | OpM0
    | OpInlineInt of i:int      // -16..64 inline constants
    | OpInlineFloat of f:float32 // 0.5, -0.5, 1.0, ...
    | OpLiteral of u:uint32     // appended 32-bit literal
    | OpVgpr of v:int           // 0..255

/// One decoded GCN3 instruction. Mnemonics map 1:1 with LLVM/AMD docs.
[<RequireQualifiedAccess>]
type Instr =
    /// SOPP s_waitcnt (op=0x0C). simm16 packs vmcnt[3:0], expcnt[6:4], lgkmcnt[11:8].
    | SWaitcnt of vmcnt:int * expcnt:int * lgkmcnt:int
    /// SOPP s_endpgm (op=0x01).
    | SEndpgm
    /// SMEM s_load_dwordX  (op=0,1,2,3,4 for 1,2,4,8,16 dwords). sbase is the s-pair index (sbase*2).
    | SLoadDword of nDwords:int * sdst:int * sbase:int * offset:int * glc:bool
    /// VOP1 v_mov_b32 (op=0x01).
    | VMovB32 of vdst:int * src:Operand
    /// VOP2 v_add_u32 e32 (op=0x19). Implicit VCC dest.
    | VAddU32 of vdst:int * src0:Operand * vsrc1:int
    /// VOP2 v_addc_u32 e32 (op=0x1C). Implicit VCC dest, implicit VCC src carry-in.
    | VAddcU32 of vdst:int * src0:Operand * vsrc1:int
    /// VOP2 v_lshlrev_b32 e32 (op=0x18). dst = src1 << src0[4:0].
    | VLshlRevB32 of vdst:int * src0:Operand * vsrc1:int
    /// FLAT flat_load_dword (op=0x14). addr is VGPR pair (v[addr:addr+1]).
    | FlatLoadDword of vdst:int * addr:int
    /// FLAT flat_store_dword (op=0x1C).
    | FlatStoreDword of addr:int * data:int
    /// VOP3a v_mul_lo_u32 (op=0x285). 32-bit unsigned multiply, low 32 bits.
    /// src0/src1 take the full 9-bit unified source map.
    | VMulLoU32 of vdst:int * src0:Operand * src1:Operand

/// Decoded instruction stream: parallel arrays so we can map back to byte
/// offsets when comparing against the disassembler.
type Program = {
    Instrs:  Instr []
    /// Byte offset of each instruction within the original .text.
    Offsets: int []
    /// Original 32-bit word stream, kept for round-trip validation.
    Words:   uint32 []
}

// --- operand-field decoding -------------------------------------------------

/// 9-bit source field used by VOP/SOP encodings. Pass the field value plus
/// a function that returns the next literal dword if `OpLiteral` is needed.
let decodeSrc9 (f: int) (literal: unit -> uint32) : Operand =
    if f <= 101 then OpSgpr f
    elif f = 106 then OpVcc
    elif f = 107 then OpVccHi
    elif f = 124 then OpM0
    elif f = 126 then OpExec
    elif f = 127 then OpExecHi
    elif f >= 128 && f <= 192 then OpInlineInt (f - 128)              // 0..64
    elif f >= 193 && f <= 208 then OpInlineInt (192 - f)              // -1..-16
    elif f = 240 then OpInlineFloat 0.5f
    elif f = 241 then OpInlineFloat -0.5f
    elif f = 242 then OpInlineFloat 1.0f
    elif f = 243 then OpInlineFloat -1.0f
    elif f = 244 then OpInlineFloat 2.0f
    elif f = 245 then OpInlineFloat -2.0f
    elif f = 246 then OpInlineFloat 4.0f
    elif f = 247 then OpInlineFloat -4.0f
    elif f = 255 then OpLiteral (literal ())
    elif f >= 256 && f < 512 then OpVgpr (f - 256)
    else failwithf "decodeSrc9: unsupported field 0x%x" f

let private bits (w: uint32) (hi: int) (lo: int) : int =
    let mask = (1u <<< (hi - lo + 1)) - 1u
    int ((w >>> lo) &&& mask)

// --- decoder ----------------------------------------------------------------

/// Decode a single instruction starting at words.[i]. Returns the decoded
/// `Instr` and the number of 32-bit words it consumed (1 or 2 for our
/// supported subset; SMEM/FLAT are 2; SOPP/VOP1/VOP2 are 1 unless they
/// reference a literal).
let decodeOne (words: uint32 []) (i: int) : Instr * int =
    let w0 = words.[i]
    let next () = words.[i + 1]
    // SOPP: bits 31..23 = 101111111  -> top 9 bits = 0x17F  -> w0 >>> 23 = 0x17F
    // SOP1: bits 31..23 = 101111101  -> 0x17D
    // SOPC: bits 31..23 = 101111110  -> 0x17E
    // SOP2: bits 31..30 = 10
    // SOPK: bits 31..28 = 1011
    // SMEM: bits 31..26 = 110000     -> w0 >>> 26 = 0x30
    // VOP3: bits 31..26 = 110100     -> 0x34
    // FLAT: bits 31..26 = 110111     -> 0x37
    // VOP1: bits 31..25 = 0111111    -> 0x3F
    // VOPC: bits 31..25 = 0111110    -> 0x3E
    // VOP2: bit  31     = 0
    let top9 = int (w0 >>> 23)
    let top6 = int (w0 >>> 26)
    let top7 = int (w0 >>> 25)
    let top1 = int (w0 >>> 31)
    if top9 = 0x17F then
        let op = bits w0 22 16
        let simm16 = bits w0 15 0
        match op with
        | 0x01 -> Instr.SEndpgm, 1
        | 0x0C ->
            let vmcnt    = simm16 &&& 0xF
            let expcnt   = (simm16 >>> 4) &&& 0x7
            let lgkmcnt  = (simm16 >>> 8) &&& 0xF
            Instr.SWaitcnt(vmcnt, expcnt, lgkmcnt), 1
        | _ -> failwithf "SOPP op 0x%x at +0x%x not implemented" op (i*4)
    elif top6 = 0x30 then
        // SMEM (gfx8): sbase[5:0], sdata[12:6], glc=16, imm=17, op[25:18]
        let sbase = bits w0 5 0
        let sdata = bits w0 12 6
        let glc   = bits w0 16 16 <> 0
        let imm   = bits w0 17 17 <> 0
        let op    = bits w0 25 18
        let offset =
            if imm then int (next () &&& 0xFFFFFu)
            else failwithf "SMEM with imm=0 (sgpr offset) not implemented"
        let nDwords =
            match op with
            | 0 -> 1
            | 1 -> 2
            | 2 -> 4
            | 3 -> 8
            | 4 -> 16
            | _ -> failwithf "SMEM op 0x%x not s_load_dword*" op
        Instr.SLoadDword(nDwords, sdata, sbase, offset, glc), 2
    elif top6 = 0x34 then
        // VOP3a (gfx8): vdst[7:0], abs[10:8], clamp[15], op[25:16], enc[31:26]=0x34
        //               word 1: src0[8:0], src1[17:9], src2[26:18], omod[28:27], neg[31:29]
        let vdst = bits w0 7 0
        let op   = bits w0 25 16
        let w1   = next ()
        // Decode the three 9-bit source fields. Literals are theoretically
        // possible in VOP3 too, but practically rare and not produced by the
        // LLVM 20 codegen for our test kernels — we fail loudly if seen.
        let s0f = bits w1 8 0
        let s1f = bits w1 17 9
        let lit () = failwithf "VOP3 literal source not implemented at +0x%x" (i*4)
        let s0 = decodeSrc9 s0f lit
        let s1 = decodeSrc9 s1f lit
        match op with
        | 0x285 -> Instr.VMulLoU32(vdst, s0, s1), 2
        | _     -> failwithf "VOP3 op 0x%x at +0x%x not implemented" op (i*4)
    elif top6 = 0x37 then
        // FLAT (gfx8). Word 0: op[24:18], glc=16, slc=17. Word 1: addr[7:0], data[15:8], vdst[31:24].
        let op    = bits w0 24 18
        let w1    = next ()
        let addr  = int (w1 &&& 0xFFu)
        let data  = int ((w1 >>> 8) &&& 0xFFu)
        let vdst  = int ((w1 >>> 24) &&& 0xFFu)
        match op with
        | 0x14 -> Instr.FlatLoadDword(vdst, addr), 2
        | 0x1C -> Instr.FlatStoreDword(addr, data), 2
        | _    -> failwithf "FLAT op 0x%x at +0x%x not implemented" op (i*4)
    elif top7 = 0x3F then
        // VOP1: src0[8:0], op[16:9], vdst[24:17]
        let src0f = bits w0 8 0
        let op    = bits w0 16 9
        let vdst  = bits w0 24 17
        let src0  = decodeSrc9 src0f next
        let consumed = if src0f = 255 then 2 else 1
        match op with
        | 0x01 -> Instr.VMovB32(vdst, src0), consumed
        | _    -> failwithf "VOP1 op 0x%x at +0x%x not implemented" op (i*4)
    elif top1 = 0 then
        // VOP2: src0[8:0], vsrc1[16:9], vdst[24:17], op[30:25]
        let src0f = bits w0 8 0
        let vsrc1 = bits w0 16 9
        let vdst  = bits w0 24 17
        let op    = bits w0 30 25
        let src0  = decodeSrc9 src0f next
        let consumed = if src0f = 255 then 2 else 1
        match op with
        // gfx8 VOP2 opcodes; see LLVM lib/Target/AMDGPU/VOP2Instructions.td
        // (v_lshlrev_b32 is 0x12 on gfx8/9, but renumbered on gfx10+; v_add_u32
        // is 0x19 on gfx8, renumbered on gfx9+).
        | 0x12 -> Instr.VLshlRevB32(vdst, src0, vsrc1), consumed
        | 0x19 -> Instr.VAddU32(vdst, src0, vsrc1), consumed
        | 0x1C -> Instr.VAddcU32(vdst, src0, vsrc1), consumed
        | _    -> failwithf "VOP2 op 0x%x at +0x%x not implemented" op (i*4)
    else
        failwithf "unrecognised encoding at +0x%x: w0=0x%08x" (i*4) w0

/// Decode a whole program.
let decode (words: uint32 []) : Program =
    let instrs  = System.Collections.Generic.List<Instr>()
    let offsets = System.Collections.Generic.List<int>()
    let mutable i = 0
    while i < words.Length do
        let off = i * 4
        let (instr, used) = decodeOne words i
        instrs.Add(instr)
        offsets.Add(off)
        i <- i + used
    { Instrs = instrs.ToArray(); Offsets = offsets.ToArray(); Words = words }

// --- pretty-print -----------------------------------------------------------

let private opStr =
    function
    | OpSgpr s          -> sprintf "s%d" s
    | OpVcc             -> "vcc"
    | OpVccHi           -> "vcc_hi"
    | OpExec            -> "exec_lo"
    | OpExecHi          -> "exec_hi"
    | OpM0              -> "m0"
    | OpInlineInt i     -> sprintf "%d" i
    | OpInlineFloat f   -> sprintf "%g" f
    | OpLiteral u       -> sprintf "0x%x" u
    | OpVgpr v          -> sprintf "v%d" v

let private srange (lo: int) (n: int) =
    if n = 1 then sprintf "s%d" lo
    else sprintf "s[%d:%d]" lo (lo + n - 1)

let printInstr (i: Instr) : string =
    match i with
    | Instr.SEndpgm ->
        "s_endpgm"
    | Instr.SWaitcnt(vm, ex, lg) ->
        let parts = [
            if vm <> 0xF then yield sprintf "vmcnt(%d)" vm
            if ex <> 0x7 then yield sprintf "expcnt(%d)" ex
            if lg <> 0xF then yield sprintf "lgkmcnt(%d)" lg
        ]
        match parts with
        | [] -> "s_waitcnt"
        | _  -> "s_waitcnt " + String.concat " " parts
    | Instr.SLoadDword(n, sdst, sbase, off, glc) ->
        let mnem =
            match n with
            | 1 -> "s_load_dword"
            | 2 -> "s_load_dwordx2"
            | 4 -> "s_load_dwordx4"
            | 8 -> "s_load_dwordx8"
            | 16 -> "s_load_dwordx16"
            | _ -> failwithf "bad n=%d" n
        sprintf "%s %s, %s, 0x%x%s"
            mnem
            (srange sdst n)
            (srange (sbase*2) 2)
            off
            (if glc then " glc" else "")
    | Instr.VMovB32(d, s) -> sprintf "v_mov_b32_e32 v%d, %s" d (opStr s)
    | Instr.VAddU32(d, s0, v1) -> sprintf "v_add_u32_e32 v%d, vcc, %s, v%d" d (opStr s0) v1
    | Instr.VAddcU32(d, s0, v1) -> sprintf "v_addc_u32_e32 v%d, vcc, %s, v%d, vcc" d (opStr s0) v1
    | Instr.VLshlRevB32(d, s0, v1) -> sprintf "v_lshlrev_b32_e32 v%d, %s, v%d" d (opStr s0) v1
    | Instr.FlatLoadDword(d, a) -> sprintf "flat_load_dword v%d, v[%d:%d]" d a (a+1)
    | Instr.FlatStoreDword(a, x) -> sprintf "flat_store_dword v[%d:%d], v%d" a (a+1) x
    | Instr.VMulLoU32(d, s0, s1) -> sprintf "v_mul_lo_u32 v%d, %s, %s" d (opStr s0) (opStr s1)

let disassemble (p: Program) : string =
    let sb = System.Text.StringBuilder()
    for k in 0 .. p.Instrs.Length - 1 do
        sb.AppendLine(sprintf "%04x: %s" p.Offsets.[k] (printInstr p.Instrs.[k])) |> ignore
    sb.ToString()

// --- encoder ----------------------------------------------------------------

/// Encode a 9-bit unified source field. Returns the field value and an
/// optional 32-bit literal that must be appended to the instruction.
let private encodeOperand (o: Operand) : int * uint32 option =
    match o with
    | OpSgpr s when s >= 0 && s <= 101 -> s, None
    | OpVcc       -> 106, None
    | OpVccHi     -> 107, None
    | OpM0        -> 124, None
    | OpExec      -> 126, None
    | OpExecHi    -> 127, None
    | OpInlineInt i when i >= 0  && i <= 64  -> 128 + i, None
    | OpInlineInt i when i >= -16 && i <  0  -> 192 - i, None
    | OpInlineFloat f when f =  0.5f -> 240, None
    | OpInlineFloat f when f = -0.5f -> 241, None
    | OpInlineFloat f when f =  1.0f -> 242, None
    | OpInlineFloat f when f = -1.0f -> 243, None
    | OpInlineFloat f when f =  2.0f -> 244, None
    | OpInlineFloat f when f = -2.0f -> 245, None
    | OpInlineFloat f when f =  4.0f -> 246, None
    | OpInlineFloat f when f = -4.0f -> 247, None
    | OpLiteral u -> 255, Some u
    | OpVgpr v when v >= 0 && v <= 255 -> 256 + v, None
    | _ -> failwithf "encodeOperand: cannot encode %A" o

/// Encode one decoded instruction back to its 1- or 2-word native form.
let encodeInstr (instr: Instr) : uint32 list =
    let mkVop2 (op: uint32) (vdst: int) (vsrc1: int) (s0: Operand) =
        let sf, lit = encodeOperand s0
        let w = (op <<< 25)
                ||| (uint32 (vdst &&& 0xFF) <<< 17)
                ||| (uint32 (vsrc1 &&& 0xFF) <<< 9)
                ||| uint32 sf
        match lit with Some l -> [w; l] | None -> [w]
    let mkVop1 (op: uint32) (vdst: int) (s0: Operand) =
        let sf, lit = encodeOperand s0
        let w = (0x3Fu <<< 25)
                ||| (uint32 (vdst &&& 0xFF) <<< 17)
                ||| (op <<< 9)
                ||| uint32 sf
        match lit with Some l -> [w; l] | None -> [w]
    let mkSopp (op: uint32) (simm16: uint32) =
        [(0x17Fu <<< 23) ||| (op <<< 16) ||| (simm16 &&& 0xFFFFu)]
    let mkSmem (op: uint32) (sdst: int) (sbase: int) (off: int) (glc: bool) =
        let w0 = (0x30u <<< 26)
                 ||| (op <<< 18)
                 ||| (1u <<< 17)                                  // IMM=1
                 ||| ((if glc then 1u else 0u) <<< 16)
                 ||| (uint32 (sdst &&& 0x7F) <<< 6)
                 ||| uint32 (sbase &&& 0x3F)
        let w1 = uint32 (off &&& 0xFFFFF)
        [w0; w1]
    let mkFlat (op: uint32) (vdst: int) (addr: int) (data: int) =
        let w0 = (0x37u <<< 26) ||| (op <<< 18)
        let w1 = (uint32 (vdst &&& 0xFF) <<< 24)
                 ||| (uint32 (data &&& 0xFF) <<< 8)
                 ||| uint32 (addr &&& 0xFF)
        [w0; w1]
    let mkVop3_2src (op: uint32) (vdst: int) (s0: Operand) (s1: Operand) =
        let sf0, lit0 = encodeOperand s0
        let sf1, lit1 = encodeOperand s1
        if lit0.IsSome || lit1.IsSome then
            failwith "VOP3 literal sources not supported"
        let w0 = (0x34u <<< 26) ||| (op <<< 16) ||| uint32 (vdst &&& 0xFF)
        let w1 = uint32 sf0 ||| (uint32 sf1 <<< 9)
        [w0; w1]

    match instr with
    | Instr.SEndpgm ->
        mkSopp 0x01u 0u
    | Instr.SWaitcnt(vm, ex, lg) ->
        let simm = uint32 ((vm &&& 0xF) ||| ((ex &&& 0x7) <<< 4) ||| ((lg &&& 0xF) <<< 8))
        mkSopp 0x0Cu simm
    | Instr.SLoadDword(n, sdst, sbase, off, glc) ->
        let op =
            match n with
            | 1  -> 0u | 2 -> 1u | 4 -> 2u | 8 -> 3u | 16 -> 4u
            | _  -> failwithf "SLoadDword bad n=%d" n
        mkSmem op sdst sbase off glc
    | Instr.VMovB32(d, s)                -> mkVop1 0x01u d s
    | Instr.VAddU32(d, s0, v1)           -> mkVop2 0x19u d v1 s0
    | Instr.VAddcU32(d, s0, v1)          -> mkVop2 0x1Cu d v1 s0
    | Instr.VLshlRevB32(d, s0, v1)       -> mkVop2 0x12u d v1 s0
    | Instr.FlatLoadDword(d, a)          -> mkFlat 0x14u d a 0
    | Instr.FlatStoreDword(a, data)      -> mkFlat 0x1Cu 0 a data
    | Instr.VMulLoU32(d, s0, s1)         -> mkVop3_2src 0x285u d s0 s1

/// Encode a whole sequence of instructions into a contiguous word array.
let encode (instrs: Instr seq) : uint32 [] =
    instrs
    |> Seq.collect encodeInstr
    |> Array.ofSeq
