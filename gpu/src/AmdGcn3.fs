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
    /// VOP2 v_add_f32 e32 (op=0x01). f32 addition.
    | VAddF32 of vdst:int * src0:Operand * vsrc1:int
    /// VOP2 v_mul_f32 e32 (op=0x05). f32 multiply.
    | VMulF32 of vdst:int * src0:Operand * vsrc1:int
    /// VOP2 v_sub_u32 e32 (op=0x1A). vdst = src0 - vsrc1; writes carry to VCC.
    | VSubU32 of vdst:int * src0:Operand * vsrc1:int
    /// VOP2 v_max_i32 e32 (op=0x0D on gfx8). vdst = max(src0, vsrc1) signed.
    | VMaxI32 of vdst:int * src0:Operand * vsrc1:int
    /// VOP2 v_max_f32 e32 (op=0x0B on gfx8). IEEE-style max with NaN handling.
    | VMaxF32 of vdst:int * src0:Operand * vsrc1:int
    /// VOP2 v_min_f32 e32 (op=0x0A on gfx8).
    | VMinF32 of vdst:int * src0:Operand * vsrc1:int
    /// VOPC v_cmp_gt_i32_e32 (op=0xC4). vcc.lane = (src0 > vsrc1) per lane.
    /// gfx8: v_cmp_lt_i32=0xC1, eq=0xC2, le=0xC3, gt=0xC4, ne=0xC5, ge=0xC6.
    | VCmpGtI32 of src0:Operand * vsrc1:int
    | VCmpLtI32 of src0:Operand * vsrc1:int
    | VCmpEqI32 of src0:Operand * vsrc1:int
    /// SOP1 s_and_saveexec_b64 (op=0x20). sdst = EXEC; EXEC = ssrc0 & EXEC.
    /// sdst is the *base* of the SGPR pair (the actual write hits sdst and sdst+1).
    | SAndSaveExecB64 of sdst:int * ssrc0:int
    /// SOP1 s_andn2_saveexec_b64 (op=0x23). sdst = EXEC; EXEC = ssrc0 & ~EXEC.
    | SAndn2SaveExecB64 of sdst:int * ssrc0:int
    /// SOP1 s_or_saveexec_b64 (op=0x22). sdst = EXEC; EXEC = ssrc0 | EXEC.
    | SOrSaveExecB64 of sdst:int * ssrc0:int
    /// SOP2 s_xor_b64 (op=0x09 on gfx8). sdst = ssrc0 ^ ssrc1.
    | SXorB64 of sdst:int * ssrc0:int * ssrc1:int
    /// SOP2 s_or_b64 (op=0x07 on gfx8).
    | SOrB64  of sdst:int * ssrc0:int * ssrc1:int
    /// SOP2 s_and_b64 (op=0x05 on gfx8).
    | SAndB64 of sdst:int * ssrc0:int * ssrc1:int
    /// SOPP s_cbranch_execz (op=0x08). if EXEC==0, PC += simm16*4 + 4.
    /// We store the resolved target byte offset within the program for the
    /// emulator's convenience; encode re-derives simm16 from current pc.
    | SCBranchExecz  of simm16:int16
    | SCBranchExecnz of simm16:int16
    /// SOPP s_branch (op=0x02). Unconditional relative branch.
    | SBranch of simm16:int16
    /// SOP1 s_mov_b32 (op=0x00). sdst = ssrc0. Often emitted to set
    /// m0 = -1 before LDS ops on gfx8 (which uses m0 for LDS size).
    | SMovB32 of sdst:int * ssrc0:Operand
    /// SOPP s_barrier (op=0x0A). Wavefront barrier within a workgroup.
    | SBarrier
    /// DS ds_write_b32 (op=0x0D). LDS[addr+offset] = data. addr is a VGPR
    /// holding a per-lane byte offset within LDS; data is a VGPR holding
    /// the per-lane value to write.
    | DsWriteB32 of addr:int * data:int * offset:int
    /// DS ds_read_b32 (op=0x36). vdst = LDS[addr+offset], per lane.
    | DsReadB32 of vdst:int * addr:int * offset:int
    /// VOPC v_cmp_eq_u32 e32 (op=0xCA). VCC.lane = (src0 == vsrc1) per lane.
    | VCmpEqU32 of src0:Operand * vsrc1:int
    /// SOP2 s_add_i32 (op=0x02). sdst = ssrc0 + ssrc1; SCC = carry-out.
    | SAddI32 of sdst:int * ssrc0:Operand * ssrc1:Operand
    /// SOPK s_cmpk_lg_i32 (op=0x03). SCC = (sdst != sext(simm16)).
    | SCmpkLgI32 of sdst:int * simm16:int16
    /// SOPK s_movk_i32 (op=0x00). sdst = sext(simm16).
    | SMovkI32 of sdst:int * simm16:int16
    /// SOPP s_cbranch_scc0 (op=0x04). if SCC==0 branch.
    | SCBranchScc0 of simm16:int16
    /// SOPP s_cbranch_scc1 (op=0x05). if SCC==1 branch.
    | SCBranchScc1 of simm16:int16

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
        // simm16 is a signed 16-bit field for branches.
        let s16 = int16 (uint16 simm16)
        match op with
        | 0x01 -> Instr.SEndpgm, 1
        | 0x02 -> Instr.SBranch s16, 1
        | 0x04 -> Instr.SCBranchScc0 s16, 1
        | 0x05 -> Instr.SCBranchScc1 s16, 1
        | 0x08 -> Instr.SCBranchExecz  s16, 1
        | 0x09 -> Instr.SCBranchExecnz s16, 1
        | 0x0A -> Instr.SBarrier, 1
        | 0x0C ->
            let vmcnt    = simm16 &&& 0xF
            let expcnt   = (simm16 >>> 4) &&& 0x7
            let lgkmcnt  = (simm16 >>> 8) &&& 0xF
            Instr.SWaitcnt(vmcnt, expcnt, lgkmcnt), 1
        | _ -> failwithf "SOPP op 0x%x at +0x%x not implemented" op (i*4)
    elif int (w0 >>> 28) = 0xB && top9 <> 0x17D && top9 <> 0x17E && top9 <> 0x17F then
        // SOPK: bits 31..28 = 1011, op[27:23], sdst[22:16], simm16[15:0].
        // Make sure we don't shadow SOP1 (0x17D), SOPC (0x17E), or SOPP
        // (0x17F) — those have bits 31..23 = 101111_1{01,10,11}, all of
        // which fall under the bits 31..28 = 1011 prefix.
        let op    = bits w0 27 23
        let sdst  = bits w0 22 16
        let s16   = int16 (uint16 (bits w0 15 0))
        match op with
        | 0x00 -> Instr.SMovkI32(sdst, s16), 1
        | 0x03 -> Instr.SCmpkLgI32(sdst, s16), 1
        | _    -> failwithf "SOPK op 0x%x at +0x%x not implemented" op (i*4)
    elif top9 = 0x17D then
        // SOP1: enc[31:23]=0x17D, sdst[22:16], op[15:8], ssrc0[7:0]
        let sdst   = bits w0 22 16
        let op     = bits w0 15 8
        let ssrc0  = bits w0 7 0
        match op with
        | 0x00 ->
            // s_mov_b32 — ssrc0 is the 8-bit src field, same mapping as the
            // 9-bit VOP field minus the VGPR range. Reuse decodeSrc9, which
            // gracefully handles 0..207 + 240..247 + 255 (literal).
            let lit () =
                let v = next ()
                v
            let src = decodeSrc9 ssrc0 lit
            let consumed = if ssrc0 = 255 then 2 else 1
            Instr.SMovB32(sdst, src), consumed
        | 0x20 -> Instr.SAndSaveExecB64(sdst, ssrc0), 1
        | 0x21 -> Instr.SOrSaveExecB64(sdst, ssrc0), 1
        | 0x23 -> Instr.SAndn2SaveExecB64(sdst, ssrc0), 1
        | _    -> failwithf "SOP1 op 0x%x at +0x%x not implemented" op (i*4)
    elif int (w0 >>> 30) = 0x2 then
        // SOP2: bits[31:30]=10, op[29:23], sdst[22:16], ssrc1[15:8], ssrc0[7:0]
        let op    = bits w0 29 23
        let sdst  = bits w0 22 16
        let ssrc1 = bits w0 15 8
        let ssrc0 = bits w0 7 0
        // SOP2 sources can also be inline constants / literals. Reuse the
        // 9-bit decoder; the 8-bit field can't address VGPRs but everything
        // else is the same.
        let lit () =
            // SOP2 with two literal sources is illegal; consume one if needed.
            if ssrc0 = 255 then next () else next ()
        let s0op = decodeSrc9 ssrc0 lit
        let s1op = decodeSrc9 ssrc1 lit
        let consumed = if ssrc0 = 255 || ssrc1 = 255 then 2 else 1
        match op with
        | 0x02 -> Instr.SAddI32(sdst, s0op, s1op), consumed
        | 0x0D -> Instr.SAndB64(sdst, ssrc0, ssrc1), 1
        | 0x0F -> Instr.SOrB64 (sdst, ssrc0, ssrc1), 1
        | 0x11 -> Instr.SXorB64(sdst, ssrc0, ssrc1), 1
        | _    -> failwithf "SOP2 op 0x%x at +0x%x not implemented" op (i*4)
    elif int (w0 >>> 25) = 0x3E then
        // VOPC: enc[31:25]=0x3E, op[24:17], vsrc1[16:9], src0[8:0]
        let op    = bits w0 24 17
        let vsrc1 = bits w0 16 9
        let src0f = bits w0 8 0
        let src0  = decodeSrc9 src0f next
        let consumed = if src0f = 255 then 2 else 1
        match op with
        | 0xC1 -> Instr.VCmpLtI32(src0, vsrc1), consumed
        | 0xC2 -> Instr.VCmpEqI32(src0, vsrc1), consumed
        | 0xC4 -> Instr.VCmpGtI32(src0, vsrc1), consumed
        | 0xCA -> Instr.VCmpEqU32(src0, vsrc1), consumed
        | _    -> failwithf "VOPC op 0x%x at +0x%x not implemented" op (i*4)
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
    elif top6 = 0x36 then
        // DS encoding (gfx8): bits 31..26 = 110110 (0x36); bit 25 = gds;
        // bits 24..17 = op (8 bits); bits 15..0 = offset0/1 (use 16-bit
        // offset for plain ds_write_b32 / ds_read_b32 — not split).
        // Word 1: addr[7:0], data0[15:8], data1[23:16], vdst[31:24].
        let _gds = bits w0 25 25 <> 0
        let op    = bits w0 24 17
        let offset = bits w0 15 0
        let w1    = next ()
        let addr  = int (w1 &&& 0xFFu)
        let data0 = int ((w1 >>> 8) &&& 0xFFu)
        let _data1 = int ((w1 >>> 16) &&& 0xFFu)
        let vdst  = int ((w1 >>> 24) &&& 0xFFu)
        match op with
        | 0x0D -> Instr.DsWriteB32(addr, data0, offset), 2
        | 0x36 -> Instr.DsReadB32(vdst, addr, offset), 2
        | _    -> failwithf "DS op 0x%x at +0x%x not implemented" op (i*4)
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
        | 0x01 -> Instr.VAddF32(vdst, src0, vsrc1), consumed
        | 0x05 -> Instr.VMulF32(vdst, src0, vsrc1), consumed
        | 0x0A -> Instr.VMinF32(vdst, src0, vsrc1), consumed
        | 0x0B -> Instr.VMaxF32(vdst, src0, vsrc1), consumed
        | 0x0D -> Instr.VMaxI32(vdst, src0, vsrc1), consumed
        | 0x12 -> Instr.VLshlRevB32(vdst, src0, vsrc1), consumed
        | 0x19 -> Instr.VAddU32(vdst, src0, vsrc1), consumed
        | 0x1A -> Instr.VSubU32(vdst, src0, vsrc1), consumed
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
    | OpInlineFloat f   ->
        // Format with a decimal point so it matches LLVM's disasm
        // ("1.0", not "1").
        let s = sprintf "%g" f
        if s.Contains "." || s.Contains "e" then s else s + ".0"
    | OpLiteral u       -> sprintf "0x%x" u
    | OpVgpr v          -> sprintf "v%d" v

let private srange (lo: int) (n: int) =
    if n = 1 then sprintf "s%d" lo
    else sprintf "s[%d:%d]" lo (lo + n - 1)

/// Stringify a 64-bit SGPR-pair / EXEC / VCC field (the form used by
/// SOP1/SOP2 .._b64 operands).
let private sgprStr (f: int) : string =
    match f with
    | 106 -> "vcc"
    | 107 -> "vcc_hi"
    | 124 -> "m0"
    | 126 -> "exec"
    | 127 -> "exec_hi"
    | n when n >= 0 && n <= 101 ->
        if n % 2 = 0 then sprintf "s[%d:%d]" n (n+1) else sprintf "s%d" n
    | n -> sprintf "s%d" n

/// Stringify a single 32-bit SGPR destination.
let private sgpr32Str (f: int) : string =
    match f with
    | 106 -> "vcc_lo"
    | 107 -> "vcc_hi"
    | 124 -> "m0"
    | 126 -> "exec_lo"
    | 127 -> "exec_hi"
    | n   -> sprintf "s%d" n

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
    | Instr.VAddF32(d, s0, v1)   -> sprintf "v_add_f32_e32 v%d, %s, v%d" d (opStr s0) v1
    | Instr.VMulF32(d, s0, v1)   -> sprintf "v_mul_f32_e32 v%d, %s, v%d" d (opStr s0) v1
    | Instr.VSubU32(d, s0, v1)   -> sprintf "v_sub_u32_e32 v%d, vcc, %s, v%d" d (opStr s0) v1
    | Instr.VMaxI32(d, s0, v1)   -> sprintf "v_max_i32_e32 v%d, %s, v%d" d (opStr s0) v1
    | Instr.VMaxF32(d, s0, v1)   -> sprintf "v_max_f32_e32 v%d, %s, v%d" d (opStr s0) v1
    | Instr.VMinF32(d, s0, v1)   -> sprintf "v_min_f32_e32 v%d, %s, v%d" d (opStr s0) v1
    | Instr.VCmpGtI32(s0, v1)    -> sprintf "v_cmp_gt_i32_e32 vcc, %s, v%d" (opStr s0) v1
    | Instr.VCmpLtI32(s0, v1)    -> sprintf "v_cmp_lt_i32_e32 vcc, %s, v%d" (opStr s0) v1
    | Instr.VCmpEqI32(s0, v1)    -> sprintf "v_cmp_eq_i32_e32 vcc, %s, v%d" (opStr s0) v1
    | Instr.SAndSaveExecB64(d, s0)     -> sprintf "s_and_saveexec_b64 s[%d:%d], %s" d (d+1) (sgprStr s0)
    | Instr.SOrSaveExecB64(d, s0)      -> sprintf "s_or_saveexec_b64 s[%d:%d], %s"  d (d+1) (sgprStr s0)
    | Instr.SAndn2SaveExecB64(d, s0)   -> sprintf "s_andn2_saveexec_b64 s[%d:%d], %s" d (d+1) (sgprStr s0)
    | Instr.SXorB64(d, s0, s1)         -> sprintf "s_xor_b64 s[%d:%d], %s, %s" d (d+1) (sgprStr s0) (sgprStr s1)
    | Instr.SOrB64 (d, s0, s1)         -> sprintf "s_or_b64 s[%d:%d], %s, %s"  d (d+1) (sgprStr s0) (sgprStr s1)
    | Instr.SAndB64(d, s0, s1)         -> sprintf "s_and_b64 s[%d:%d], %s, %s" d (d+1) (sgprStr s0) (sgprStr s1)
    | Instr.SBranch s            -> sprintf "s_branch %d" (int s)
    | Instr.SCBranchExecz  s     -> sprintf "s_cbranch_execz %d"  (int (uint16 s))
    | Instr.SCBranchExecnz s     -> sprintf "s_cbranch_execnz %d" (int (uint16 s))
    | Instr.SMovB32(d, s)        -> sprintf "s_mov_b32 %s, %s" (sgpr32Str d) (opStr s)
    | Instr.SBarrier             -> "s_barrier"
    | Instr.DsWriteB32(a, d, off) ->
        let suf = if off = 0 then "" else sprintf " offset:%d" off
        sprintf "ds_write_b32 v%d, v%d%s" a d suf
    | Instr.DsReadB32(vd, a, off) ->
        let suf = if off = 0 then "" else sprintf " offset:%d" off
        sprintf "ds_read_b32 v%d, v%d%s" vd a suf
    | Instr.VCmpEqU32(s0, v1)     -> sprintf "v_cmp_eq_u32_e32 vcc, %s, v%d" (opStr s0) v1
    | Instr.SAddI32(d, s0, s1)    -> sprintf "s_add_i32 %s, %s, %s" (sgpr32Str d) (opStr s0) (opStr s1)
    | Instr.SMovkI32(d, s)        -> sprintf "s_movk_i32 %s, 0x%x" (sgpr32Str d) (int s &&& 0xFFFF)
    | Instr.SCmpkLgI32(d, s)      -> sprintf "s_cmpk_lg_i32 %s, 0x%x" (sgpr32Str d) (int s &&& 0xFFFF)
    | Instr.SCBranchScc0 s        -> sprintf "s_cbranch_scc0 %d" (int (uint16 s))
    | Instr.SCBranchScc1 s        -> sprintf "s_cbranch_scc1 %d" (int (uint16 s))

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
    let mkVopc (op: uint32) (s0: Operand) (vsrc1: int) =
        let sf, lit = encodeOperand s0
        // VOPC: enc[31:25]=0x3E (0b0111110), op[24:17], vsrc1[16:9], src0[8:0].
        let w = (0x3Eu <<< 25)
                ||| (op <<< 17)
                ||| (uint32 (vsrc1 &&& 0xFF) <<< 9)
                ||| uint32 sf
        match lit with Some l -> [w; l] | None -> [w]
    let mkSop1 (op: uint32) (sdst: int) (ssrc0: int) =
        // SOP1: enc[31:23]=0x17D, sdst[22:16], op[15:8], ssrc0[7:0]
        let w = (0x17Du <<< 23)
                ||| (uint32 (sdst &&& 0x7F) <<< 16)
                ||| (op <<< 8)
                ||| uint32 (ssrc0 &&& 0xFF)
        [w]
    let mkSop2 (op: uint32) (sdst: int) (ssrc0: int) (ssrc1: int) =
        // SOP2: enc[31:30]=10, op[29:23], sdst[22:16], ssrc1[15:8], ssrc0[7:0]
        let w = (0x2u <<< 30)
                ||| (op <<< 23)
                ||| (uint32 (sdst &&& 0x7F) <<< 16)
                ||| (uint32 (ssrc1 &&& 0xFF) <<< 8)
                ||| uint32 (ssrc0 &&& 0xFF)
        [w]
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
    | Instr.VAddF32(d, s0, v1)           -> mkVop2 0x01u d v1 s0
    | Instr.VMulF32(d, s0, v1)           -> mkVop2 0x05u d v1 s0
    | Instr.VMaxI32(d, s0, v1)           -> mkVop2 0x0Du d v1 s0
    | Instr.VMaxF32(d, s0, v1)           -> mkVop2 0x0Bu d v1 s0
    | Instr.VMinF32(d, s0, v1)           -> mkVop2 0x0Au d v1 s0
    | Instr.VSubU32(d, s0, v1)           -> mkVop2 0x1Au d v1 s0
    | Instr.VCmpLtI32(s0, v1)            -> mkVopc 0xC1u s0 v1
    | Instr.VCmpEqI32(s0, v1)            -> mkVopc 0xC2u s0 v1
    | Instr.VCmpGtI32(s0, v1)            -> mkVopc 0xC4u s0 v1
    | Instr.SAndSaveExecB64(d, s0)       -> mkSop1 0x20u d s0
    | Instr.SOrSaveExecB64(d, s0)        -> mkSop1 0x21u d s0
    | Instr.SAndn2SaveExecB64(d, s0)     -> mkSop1 0x23u d s0
    | Instr.SAndB64(d, s0, s1)           -> mkSop2 0x0Du d s0 s1
    | Instr.SOrB64 (d, s0, s1)           -> mkSop2 0x0Fu d s0 s1
    | Instr.SXorB64(d, s0, s1)           -> mkSop2 0x11u d s0 s1
    | Instr.SBranch s                    -> mkSopp 0x02u (uint32 (uint16 s))
    | Instr.SCBranchExecz  s             -> mkSopp 0x08u (uint32 (uint16 s))
    | Instr.SCBranchExecnz s             -> mkSopp 0x09u (uint32 (uint16 s))
    | Instr.SBarrier                     -> mkSopp 0x0Au 0u
    | Instr.SMovB32(d, s) ->
        let sf, lit = encodeOperand s
        // SOP1: enc[31:23]=0x17D, sdst[22:16], op[15:8], ssrc0[7:0]. The
        // ssrc0 field is 8 bits, so we can encode only the 8-bit-friendly
        // operands. (The 9-bit OpVgpr range isn't legal here anyway.)
        if sf > 255 then
            failwithf "SMovB32: source field 0x%x exceeds 8 bits" sf
        let w = (0x17Du <<< 23)
                ||| (uint32 (d &&& 0x7F) <<< 16)
                ||| (0x00u <<< 8)            // op = 0
                ||| uint32 (sf &&& 0xFF)
        match lit with Some l -> [w; l] | None -> [w]
    | Instr.DsWriteB32(addr, data, off) ->
        // DS: enc[31:26]=0x36, op[24:17], gds[25]=0, offset[15:0].
        // Word1: vdst[31:24]=0, data1[23:16]=0, data0[15:8]=data, addr[7:0].
        let w0 = (0x36u <<< 26)
                 ||| (0x0Du <<< 17)
                 ||| (uint32 (off &&& 0xFFFF))
        let w1 = (uint32 (data &&& 0xFF) <<< 8) ||| uint32 (addr &&& 0xFF)
        [w0; w1]
    | Instr.DsReadB32(vdst, addr, off) ->
        let w0 = (0x36u <<< 26)
                 ||| (0x36u <<< 17)
                 ||| (uint32 (off &&& 0xFFFF))
        let w1 = (uint32 (vdst &&& 0xFF) <<< 24) ||| uint32 (addr &&& 0xFF)
        [w0; w1]
    | Instr.VCmpEqU32(s0, v1)            -> mkVopc 0xCAu s0 v1
    | Instr.SAddI32(d, s0, s1) ->
        let sf0, lit0 = encodeOperand s0
        let sf1, lit1 = encodeOperand s1
        if sf0 > 255 || sf1 > 255 then failwith "SOP2 src out of range"
        // SOP2: bits[31:30]=10, op[29:23], sdst[22:16], ssrc1[15:8], ssrc0[7:0]
        let w = (0x2u <<< 30)
                ||| (0x02u <<< 23)
                ||| (uint32 (d &&& 0x7F) <<< 16)
                ||| (uint32 (sf1 &&& 0xFF) <<< 8)
                ||| uint32 (sf0 &&& 0xFF)
        match lit0, lit1 with
        | None, None       -> [w]
        | Some l, None
        | None,   Some l   -> [w; l]
        | Some _, Some _   -> failwith "SOP2 with two literals not allowed"
    | Instr.SMovkI32(d, s) ->
        // SOPK: bits[31:28]=1011, op[27:23], sdst[22:16], simm16[15:0]
        let w = (0xBu <<< 28)
                ||| (0x00u <<< 23)
                ||| (uint32 (d &&& 0x7F) <<< 16)
                ||| (uint32 (uint16 s) &&& 0xFFFFu)
        [w]
    | Instr.SCmpkLgI32(d, s) ->
        let w = (0xBu <<< 28)
                ||| (0x03u <<< 23)
                ||| (uint32 (d &&& 0x7F) <<< 16)
                ||| (uint32 (uint16 s) &&& 0xFFFFu)
        [w]
    | Instr.SCBranchScc0 s               -> mkSopp 0x04u (uint32 (uint16 s))
    | Instr.SCBranchScc1 s               -> mkSopp 0x05u (uint32 (uint16 s))

/// Encode a whole sequence of instructions into a contiguous word array.
let encode (instrs: Instr seq) : uint32 [] =
    instrs
    |> Seq.collect encodeInstr
    |> Array.ofSeq
