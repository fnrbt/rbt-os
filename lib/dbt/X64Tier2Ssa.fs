/// Freestanding pure-F# Tier-2 Hot-Region SSA Optimizer (`Rbt.X64ToArm64.Tier2Ssa`)
/// built directly on `Rbt.Compiler.Core` (`Cfg`, `Dominators`, `Ssa`, `Liveness`, `RegAlloc`)
/// and `Js.Asm.Arm64Asm` + `Arm64Neon`.
///
/// Pipeline per hot loop/region:
///   1. Multi-block x86_64 region discovery (up to 32 blocks) -> `Rbt.Compiler.Core.CfgView`.
///   2. `Dominators.compute` (Lengauer-Tarjan) + `Cfg.naturalLoops` loop discovery.
///   3. Lift `RAX..R15`, `XMM0..15`, `FLAGS_NZV`, `FLAGS_CF`, and loop-invariant stack/rodata
///      candidates into `InstrDefUse` -> `Ssa.construct` (Cytron iterated-DF phis + rename).
///   4. `Liveness.computeBlockLiveness` + `Liveness.computeCfgLiveRanges`:
///        - Cross-block dead-flag elimination (including across branches & loop back-edges).
///        - Exact `ZF`-only flag tracking (lowers 8-bit `test r8, imm` -> `TST` / `TBZ` / `TBNZ`).
///        - Cross-block XMM upper-lane liveness (eliminates scalar `INS` when high 96 bits dead).
///   5. `RegAlloc.colorBitset`:
///        - Promotes loop-invariant `[rip+disp]` `.rodata` loads & `[rsp/rbp+disp]` stack spills
///          into ARM64's free NEON regs (`V19..V31`, 13 regs) and free GPRs (`X21..X26`, 6 regs).
///        - Hoists loop-invariant `[base + disp]` base addresses for SIB loads/stores into `X21..X26`.
///   6. ARM64-idiomatic fusion & codegen:
///        - `MOV + ROL/ROR/SHR/SHL + XOR/ADD` -> single `EOR/ADD d, d, s, ROR/LSR/LSL #k`
///        - `MOV + NOT + AND` -> single `BIC d, x, s`
///        - `MOV + ADD/SUB/AND/OR/XOR/ROR/SHL/SHR` -> single 3-address ARM64 op
///        - `IMUL + ADD` -> single `MADD`
///        - `MOVAPS + SHUFPS(00/55/AA/FF)` -> single `DUP.4S`
///        - `MOVAPS + MULSS/ADDSS/SUBSS` (dead high lanes) -> single 3-address `FMUL/FADD/FSUB`
///        - `TEST r8, #(1<<b); JE/JNE` -> single `TBZ/TBNZ`
///        - `TEST r, r / CMP r, #0; JE/JNE` -> single `CBZ/CBNZ`
///   7. Seamless Tier-1 <-> Tier-2 handoff: pins live-in/out architectural regs to `X0..X15`/`V0..V15`,
///      patches Tier-1 header word in-place to `B tier2Preheader`, internal back-edges branch straight
///      to `tier2Header` (past preheader!).
module Rbt.X64ToArm64.Tier2Ssa

open Rbt.Compiler.Core
open Js.Asm.Arm64Asm
open Rbt.X64ToArm64.Arm64Neon
open Rbt.X64ToArm64.X64Decode
open Rbt.X64ToArm64.Translator

// ============================================================================
// Constants & Dedicated Tier-2 Register Pools
// ============================================================================

[<Literal>]
let MAX_REGION_BLOCKS = 32
[<Literal>]
let MAX_BLOCK_INSNS = 128
[<Literal>]
let MAX_CANDIDATES = 32

// Virtual architectural variable indices for Rbt.Compiler.Core SSA:
//   0..15  : RAX..R15
//   16..31 : XMM0..XMM15
//   32     : FLAGS_NZV
//   33     : FLAGS_CF
//   34..65 : Loop-invariant candidate slots (LICM / spill promotion)
[<Literal>]
let VREG_FLAGS_NZV = 32
[<Literal>]
let VREG_FLAGS_CF  = 33
[<Literal>]
let VREG_CAND_BASE = 34
[<Literal>]
let ARCH_VAR_COUNT = 34

// Dedicated Tier-2 scratch registers (NEVER overlap allocated X21..X26 or V19..V31!)
[<Literal>]
let T2_SCR0 = 16 // X16
[<Literal>]
let T2_SCR1 = 17 // X17
[<Literal>]
let T2_SCR2 = 27 // X27

[<Literal>]
let T2_VSCR0 = 16 // V16
[<Literal>]
let T2_VSCR1 = 17 // V17
[<Literal>]
let T2_VSCR2 = 18 // V18

// Extra free ARM64 physical registers allocated by Rbt.Compiler.Core.RegAlloc.colorBitset
// Class 0 = GPR (X21..X26, 6 regs), Class 1 = NEON (V19..V31, 13 regs)
let private freeGprPool : PhysReg[] =
    [| PhysReg.ofIndex 21; PhysReg.ofIndex 22; PhysReg.ofIndex 23
       PhysReg.ofIndex 24; PhysReg.ofIndex 25; PhysReg.ofIndex 26 |]

let private freeNeonPool : PhysReg[] =
    [| PhysReg.ofIndex 19; PhysReg.ofIndex 20; PhysReg.ofIndex 21
       PhysReg.ofIndex 22; PhysReg.ofIndex 23; PhysReg.ofIndex 24
       PhysReg.ofIndex 25; PhysReg.ofIndex 26; PhysReg.ofIndex 27
       PhysReg.ofIndex 28; PhysReg.ofIndex 29; PhysReg.ofIndex 30
       PhysReg.ofIndex 31 |]

// ============================================================================
// Tier-2 Telemetry & Candidate Types
// ============================================================================

type Tier2Stats =
    { mutable RegionsCompiled: int
      mutable TotalSsaPhis: int
      mutable TotalSsaVRegs: int
      mutable TotalBlocksAnalyzed: int
      mutable TotalLoopsOptimized: int
      mutable TotalCrossBlockFlagsElided: int
      mutable TotalScalarInsElided: int
      mutable TotalFusionsApplied: int
      mutable TotalRodataHoisted: int
      mutable TotalStackSpillsPromoted: int
      mutable TotalBaseAddrsHoisted: int
      mutable TotalTier1HeadersPatched: int }

let createStats () : Tier2Stats =
    { RegionsCompiled = 0
      TotalSsaPhis = 0
      TotalSsaVRegs = 0
      TotalBlocksAnalyzed = 0
      TotalLoopsOptimized = 0
      TotalCrossBlockFlagsElided = 0
      TotalScalarInsElided = 0
      TotalFusionsApplied = 0
      TotalRodataHoisted = 0
      TotalStackSpillsPromoted = 0
      TotalBaseAddrsHoisted = 0
      TotalTier1HeadersPatched = 0 }

[<Literal>]
let CAND_NONE       = 0
[<Literal>]
let CAND_RODATA_FP  = 1  // Loop-invariant [rip + disp] load into NEON reg (4, 8, or 16 bytes)
[<Literal>]
let CAND_STACK_FP   = 2  // Loop-invariant [rsp/rbp + disp] load into NEON reg (4, 8, or 16 bytes)
[<Literal>]
let CAND_STACK_GPR  = 3  // Loop-invariant [rsp/rbp + disp] load into GPR (4 or 8 bytes)
[<Literal>]
let CAND_BASE_ADDR  = 4  // Loop-invariant (base + disp) address for SIB [base + idx*scale + disp] into GPR

[<Struct>]
type HoistCandidate =
    { Kind: int
      Bytes: int         // 4, 8, 16
      BaseReg: int       // REG_RSP/REG_RBP/etc. or REG_NONE for RIP-rel
      DispOrAddr: uint64 // Absolute guest addr for RIP-rel, or int64 disp cast to uint64
      Uses: int
      Score: int
      AssignedPhys: int } // -1 if not allocated

type RegionBlock =
    { StartPc: uint64
      Insns: X64Insn[]
      Count: int
      Succs: int[] } // Indices into region blocks (only internal successors)

type RegionInfo =
    { EntryPc: uint64
      Blocks: RegionBlock[]
      BlockCount: int
      Cfg: CfgView
      Dom: DomInfo
      Loops: NaturalLoop[]
      HasCallOrIndirect: bool }

// ============================================================================
// Phase 1: Multi-Block Hot Region Discovery -> Rbt.Compiler.Core.CfgView
// ============================================================================

let private findBlockByPc (pcs: uint64[]) (count: int) (pc: uint64) : int =
    let mutable idx = -1
    let mutable i = 0
    while idx < 0 && i < count do
        if pcs.[i] = pc then idx <- i
        i <- i + 1
    idx

let discoverRegion (guestCode: byte[]) (guestBase: uint64) (entryPc: uint64) : RegionInfo =
    let guestEnd = guestBase + uint64 guestCode.Length
    let blockPcs = Array.zeroCreate<uint64> MAX_REGION_BLOCKS
    let rawInsns = Array.zeroCreate<X64Insn[]> MAX_REGION_BLOCKS
    let rawCounts = Array.zeroCreate<int> MAX_REGION_BLOCKS
    let rawSuccPcs = Array.zeroCreate<uint64[]> MAX_REGION_BLOCKS
    let mutable blockCount = 0
    let mutable hasCallOrInd = false

    let queue = Array.zeroCreate<uint64> (MAX_REGION_BLOCKS * 2)
    let mutable qHead = 0
    let mutable qTail = 0

    let enqueue (pc: uint64) =
        if pc >= guestBase && pc < guestEnd && findBlockByPc blockPcs blockCount pc < 0 && blockCount < MAX_REGION_BLOCKS then
            blockPcs.[blockCount] <- pc
            blockCount <- blockCount + 1
            queue.[qTail] <- pc
            qTail <- qTail + 1

    enqueue entryPc

    while qHead < qTail do
        let pc = queue.[qHead]
        qHead <- qHead + 1
        let bi = findBlockByPc blockPcs blockCount pc
        let insns, cnt = decodeBasicBlock guestCode guestBase pc MAX_BLOCK_INSNS
        rawInsns.[bi] <- insns
        rawCounts.[bi] <- cnt
        if cnt > 0 then
            let last = insns.[cnt - 1]
            let nextPc = last.Addr + uint64 last.Length
            match last.Kind with
            | IK_JMP_REL ->
                let tgt = uint64 (int64 nextPc + last.Dst.Disp)
                rawSuccPcs.[bi] <- [| tgt |]
                enqueue tgt
            | IK_JCC_REL ->
                let tgt = uint64 (int64 nextPc + last.Dst.Disp)
                rawSuccPcs.[bi] <- [| tgt; nextPc |]
                enqueue tgt
                enqueue nextPc
            | IK_CALL_REL | IK_CALL_RM | IK_JMP_RM | IK_RET | IK_SYSCALL | IK_INT3 | IK_INVALID ->
                hasCallOrInd <- true
                rawSuccPcs.[bi] <- [||]
            | _ ->
                rawSuccPcs.[bi] <- [| nextPc |]
                enqueue nextPc
        else
            rawSuccPcs.[bi] <- [||]

    // Split any block whose interior contains the start PC of another discovered block!
    // (Critical for loops entered by fallthrough from a preceding block.)
    let mutable splitLoop = true
    while splitLoop do
        splitLoop <- false
        let mutable bi = 0
        while bi < blockCount do
            let insns = rawInsns.[bi]
            let cnt = rawCounts.[bi]
            let mutable splitAt = -1
            let mutable i = 1
            while splitAt < 0 && i < cnt do
                if findBlockByPc blockPcs blockCount insns.[i].Addr >= 0 then
                    splitAt <- i
                i <- i + 1
            if splitAt > 0 then
                let splitTargetPc = insns.[splitAt].Addr
                rawCounts.[bi] <- splitAt
                rawSuccPcs.[bi] <- [| splitTargetPc |]
                splitLoop <- true
            bi <- bi + 1

    // Build RegionBlock[] and Rbt.Compiler.Core.CfgView
    let blocks = Array.zeroCreate<RegionBlock> blockCount
    let succMap = DenseMap.createForBlocks blockCount
    for bi = 0 to blockCount - 1 do
        let spcs = rawSuccPcs.[bi]
        let mutable sc = 0
        let tmp = Array.zeroCreate<int> spcs.Length
        for j = 0 to spcs.Length - 1 do
            let si = findBlockByPc blockPcs blockCount spcs.[j]
            if si >= 0 then
                // Avoid duplicate succs
                let mutable dup = false
                for k = 0 to sc - 1 do if tmp.[k] = si then dup <- true
                if not dup then
                    tmp.[sc] <- si
                    sc <- sc + 1
        let internalSuccs = Array.zeroCreate<int> sc
        let succIds = Array.zeroCreate<BlockId> sc
        for k = 0 to sc - 1 do
            internalSuccs.[k] <- tmp.[k]
            succIds.[k] <- BlockId.ofIndex tmp.[k]
        blocks.[bi] <- { StartPc = blockPcs.[bi]; Insns = rawInsns.[bi]; Count = rawCounts.[bi]; Succs = internalSuccs }
        DenseMap.set succMap (BlockId.ofIndex bi) succIds

    let cfg : CfgView =
        { Entry = BlockId.ofIndex 0
          BlockCount = blockCount
          Succs = succMap }
    let dom = Dominators.compute cfg
    let loops = Cfg.naturalLoops cfg dom
    { EntryPc = entryPc; Blocks = blocks; BlockCount = blockCount; Cfg = cfg; Dom = dom; Loops = loops; HasCallOrIndirect = hasCallOrInd }

// ============================================================================
// Phase 2: Def/Use Lifting -> Rbt.Compiler.Core.Ssa & Liveness
// ============================================================================

let inline private gprBase (r: int) = if r >= REG_AH then r - REG_AH else r

let private addUnique (arr: int[]) (cnt: int) (v: int) : int =
    let mutable found = false
    let mutable i = 0
    while not found && i < cnt do
        if arr.[i] = v then found <- true
        i <- i + 1
    if not found && cnt < arr.Length then
        arr.[cnt] <- v
        cnt + 1
    else cnt

let private addMemUses (arr: int[]) (cnt: int) (op: Operand) : int =
    let mutable c = cnt
    if op.Kind = OP_MEM && op.RipRel = 0 then
        if op.Reg <> REG_NONE then c <- addUnique arr c op.Reg
        if op.Index <> REG_NONE then c <- addUnique arr c op.Index
    c

let private addOpUses (arr: int[]) (cnt: int) (op: Operand) : int =
    match op.Kind with
    | OP_REG -> addUnique arr cnt (gprBase op.Reg)
    | OP_XMM -> addUnique arr cnt (16 + op.Reg)
    | OP_MEM -> addMemUses arr cnt op
    | _ -> cnt

let private addOpDefs (arr: int[]) (cnt: int) (op: Operand) : int =
    match op.Kind with
    | OP_REG -> addUnique arr cnt (gprBase op.Reg)
    | OP_XMM -> addUnique arr cnt (16 + op.Reg)
    | _ -> cnt

let inline private condUsesCf (cc: int) = cc = CC_B || cc = CC_AE || cc = CC_BE || cc = CC_A
let inline private condUsesZfOnly (cc: int) = cc = CC_E || cc = CC_NE

let private liftInsnDefUse (instrId: int) (insn: X64Insn) : InstrDefUse =
    let defsBuf = Array.zeroCreate<int> 8
    let usesBuf = Array.zeroCreate<int> 8
    let mutable dc = 0
    let mutable uc = 0

    match insn.Kind with
    | IK_NOP -> ()
    | IK_MOV | IK_MOVZX | IK_MOVSX | IK_LEA | IK_MOVAPS | IK_MOVD | IK_MOVQ ->
        uc <- addOpUses usesBuf uc insn.Src
        if insn.Dst.Kind = OP_MEM then uc <- addMemUses usesBuf uc insn.Dst
        elif insn.Dst.Kind = OP_REG && insn.Dst.Size < 4 then
            uc <- addOpUses usesBuf uc insn.Dst
            dc <- addOpDefs defsBuf dc insn.Dst
        else
            dc <- addOpDefs defsBuf dc insn.Dst
    | IK_MOVSS | IK_MOVSD | IK_MOVLPS | IK_MOVHPS | IK_MOVLHPS | IK_MOVHLPS ->
        uc <- addOpUses usesBuf uc insn.Src
        if insn.Dst.Kind = OP_MEM then uc <- addMemUses usesBuf uc insn.Dst
        else
            if insn.Dst.Kind = OP_XMM && (insn.Src.Kind = OP_XMM || insn.Kind = IK_MOVLPS || insn.Kind = IK_MOVHPS || insn.Kind = IK_MOVLHPS || insn.Kind = IK_MOVHLPS) then
                uc <- addOpUses usesBuf uc insn.Dst
            dc <- addOpDefs defsBuf dc insn.Dst
    | IK_PUSH ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addUnique usesBuf uc REG_RSP
        dc <- addUnique defsBuf dc REG_RSP
    | IK_POP ->
        uc <- addUnique usesBuf uc REG_RSP
        dc <- addUnique defsBuf dc REG_RSP
        if insn.Dst.Kind = OP_MEM then uc <- addMemUses usesBuf uc insn.Dst
        else dc <- addOpDefs defsBuf dc insn.Dst
    | IK_XCHG ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addOpUses usesBuf uc insn.Src
        dc <- addOpDefs defsBuf dc insn.Dst
        dc <- addOpDefs defsBuf dc insn.Src
    | IK_BSWAP | IK_NOT ->
        uc <- addOpUses usesBuf uc insn.Dst
        dc <- addOpDefs defsBuf dc insn.Dst
    | IK_CDQE | IK_CWDE ->
        uc <- addUnique usesBuf uc REG_RAX
        dc <- addUnique defsBuf dc REG_RAX
    | IK_CDQ | IK_CQO ->
        uc <- addUnique usesBuf uc REG_RAX
        dc <- addUnique defsBuf dc REG_RDX
    | IK_ADD | IK_SUB | IK_AND | IK_OR | IK_XOR ->
        let isZeroIdiom = insn.Kind = IK_XOR && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG && insn.Dst.Reg = insn.Src.Reg && insn.OpSize >= 4
        if not isZeroIdiom then
            uc <- addOpUses usesBuf uc insn.Dst
            uc <- addOpUses usesBuf uc insn.Src
        dc <- addOpDefs defsBuf dc insn.Dst
        dc <- addUnique defsBuf dc VREG_FLAGS_NZV
        dc <- addUnique defsBuf dc VREG_FLAGS_CF
    | IK_ADC | IK_SBB ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addOpUses usesBuf uc insn.Src
        uc <- addUnique usesBuf uc VREG_FLAGS_CF
        dc <- addOpDefs defsBuf dc insn.Dst
        dc <- addUnique defsBuf dc VREG_FLAGS_NZV
        dc <- addUnique defsBuf dc VREG_FLAGS_CF
    | IK_INC | IK_DEC ->
        uc <- addOpUses usesBuf uc insn.Dst
        dc <- addOpDefs defsBuf dc insn.Dst
        dc <- addUnique defsBuf dc VREG_FLAGS_NZV
    | IK_NEG ->
        uc <- addOpUses usesBuf uc insn.Dst
        dc <- addOpDefs defsBuf dc insn.Dst
        dc <- addUnique defsBuf dc VREG_FLAGS_NZV
        dc <- addUnique defsBuf dc VREG_FLAGS_CF
    | IK_CMP | IK_TEST | IK_UCOMISS | IK_UCOMISD ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addOpUses usesBuf uc insn.Src
        dc <- addUnique defsBuf dc VREG_FLAGS_NZV
        dc <- addUnique defsBuf dc VREG_FLAGS_CF
    | IK_SHL | IK_SHR | IK_SAR | IK_ROL | IK_ROR ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addOpUses usesBuf uc insn.Src
        dc <- addOpDefs defsBuf dc insn.Dst
        dc <- addUnique defsBuf dc VREG_FLAGS_CF
        if insn.Kind <> IK_ROL && insn.Kind <> IK_ROR then
            dc <- addUnique defsBuf dc VREG_FLAGS_NZV
    | IK_IMUL2 | IK_IMUL3 ->
        if insn.Kind = IK_IMUL2 then uc <- addOpUses usesBuf uc insn.Dst
        uc <- addOpUses usesBuf uc insn.Src
        uc <- addOpUses usesBuf uc insn.Src2
        dc <- addOpDefs defsBuf dc insn.Dst
        dc <- addUnique defsBuf dc VREG_FLAGS_NZV
        dc <- addUnique defsBuf dc VREG_FLAGS_CF
    | IK_IMUL1 | IK_MUL ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addUnique usesBuf uc REG_RAX
        dc <- addUnique defsBuf dc REG_RAX
        dc <- addUnique defsBuf dc REG_RDX
        dc <- addUnique defsBuf dc VREG_FLAGS_NZV
        dc <- addUnique defsBuf dc VREG_FLAGS_CF
    | IK_IDIV | IK_DIV ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addUnique usesBuf uc REG_RAX
        uc <- addUnique usesBuf uc REG_RDX
        dc <- addUnique defsBuf dc REG_RAX
        dc <- addUnique defsBuf dc REG_RDX
    | IK_CMOVCC ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addOpUses usesBuf uc insn.Src
        uc <- addUnique usesBuf uc VREG_FLAGS_NZV
        if condUsesCf insn.Cond then uc <- addUnique usesBuf uc VREG_FLAGS_CF
        dc <- addOpDefs defsBuf dc insn.Dst
    | IK_SETCC ->
        if insn.Dst.Kind = OP_MEM then uc <- addMemUses usesBuf uc insn.Dst
        elif insn.Dst.Kind = OP_REG then uc <- addOpUses usesBuf uc insn.Dst
        uc <- addUnique usesBuf uc VREG_FLAGS_NZV
        if condUsesCf insn.Cond then uc <- addUnique usesBuf uc VREG_FLAGS_CF
        dc <- addOpDefs defsBuf dc insn.Dst
    | IK_BT ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addOpUses usesBuf uc insn.Src
        dc <- addUnique defsBuf dc VREG_FLAGS_CF
    | IK_BSF | IK_BSR ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addOpUses usesBuf uc insn.Src
        dc <- addOpDefs defsBuf dc insn.Dst
        dc <- addUnique defsBuf dc VREG_FLAGS_NZV
    | IK_JCC_REL ->
        uc <- addUnique usesBuf uc VREG_FLAGS_NZV
        if condUsesCf insn.Cond then uc <- addUnique usesBuf uc VREG_FLAGS_CF
    | IK_CALL_REL | IK_CALL_RM | IK_JMP_RM ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addUnique usesBuf uc REG_RSP
        if insn.Kind <> IK_JMP_RM then dc <- addUnique defsBuf dc REG_RSP
    | IK_RET ->
        uc <- addUnique usesBuf uc REG_RSP
        uc <- addUnique usesBuf uc REG_RAX
        dc <- addUnique defsBuf dc REG_RSP
    | IK_XORPS ->
        let isZero = insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM && insn.Dst.Reg = insn.Src.Reg
        if not isZero then
            uc <- addOpUses usesBuf uc insn.Dst
            uc <- addOpUses usesBuf uc insn.Src
        dc <- addOpDefs defsBuf dc insn.Dst
    | IK_SQRTPS | IK_SQRTPD | IK_PSHUFD | IK_CVTTSS2SI | IK_CVTTSD2SI | IK_CVTSS2SI | IK_CVTSD2SI | IK_MOVMSKPS | IK_MOVMSKPD ->
        uc <- addOpUses usesBuf uc insn.Src
        dc <- addOpDefs defsBuf dc insn.Dst
    | IK_SQRTSS | IK_SQRTSD | IK_CVTSI2SS | IK_CVTSI2SD | IK_CVTSS2SD | IK_CVTSD2SS ->
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addOpUses usesBuf uc insn.Src
        dc <- addOpDefs defsBuf dc insn.Dst
    | _ ->
        // Remaining 2-op SSE/SSE2 ops & CMPXCHG/XADD
        uc <- addOpUses usesBuf uc insn.Dst
        uc <- addOpUses usesBuf uc insn.Src
        dc <- addOpDefs defsBuf dc insn.Dst

    let defs = Array.zeroCreate<VRegId> dc
    for i = 0 to dc - 1 do defs.[i] <- VRegId.ofIndex defsBuf.[i]
    let uses = Array.zeroCreate<VRegId> uc
    for i = 0 to uc - 1 do uses.[i] <- VRegId.ofIndex usesBuf.[i]
    { Id = InstrId.ofIndex instrId; Defs = defs; Uses = uses }

// ============================================================================
// Cross-Block Exact Flag Liveness & XMM Upper-96-Bit Deadness Analysis
// ============================================================================

/// Returns `(liveFlagsPerInsn, zfOnlyPerInsn, blockLiveOutGprs)` across the entire region CFG!
let private computeCrossBlockLiveness (region: RegionInfo) (blockDefUses: DenseMap<BlockId, InstrDefUse[]>) =
    let n = region.BlockCount
    // 1. Run Rbt.Compiler.Core.Liveness.computeBlockLiveness for all architectural VRegs (0..33)
    let useMap = DenseMap.createForBlocks n
    let defMap = DenseMap.createForBlocks n
    let emptyDu : InstrDefUse[] = [||]
    for bi = 0 to n - 1 do
        let bid = BlockId.ofIndex bi
        let uSet = DenseBitset.createForVRegs ARCH_VAR_COUNT
        let dSet = DenseBitset.createForVRegs ARCH_VAR_COUNT
        let arr = DenseMap.getOr blockDefUses bid emptyDu
        for i = 0 to arr.Length - 1 do
            let du = arr.[i]
            for j = 0 to du.Uses.Length - 1 do
                if not (DenseBitset.contains dSet du.Uses.[j]) then DenseBitset.add uSet du.Uses.[j]
            for j = 0 to du.Defs.Length - 1 do
                DenseBitset.add dSet du.Defs.[j]
        // Side-exit conservativeness: if block exits the region, architectural GPRs/XMMs are live-out!
        // Flags are ONLY live-out on JMP side-exits (NOT on CALL/RET/SYSCALL/INT3!).
        let blk = region.Blocks.[bi]
        let hasExternalExit =
            if blk.Count = 0 then true
            else
                let last = blk.Insns.[blk.Count - 1]
                match last.Kind with
                | IK_JMP_REL -> blk.Succs.Length = 0
                | IK_JCC_REL -> blk.Succs.Length < 2
                | IK_CALL_REL | IK_CALL_RM | IK_JMP_RM | IK_RET | IK_SYSCALL | IK_INT3 -> true
                | _ -> blk.Succs.Length = 0
        if hasExternalExit then
            for r = 0 to 31 do
                if not (DenseBitset.contains dSet (VRegId.ofIndex r)) then DenseBitset.add uSet (VRegId.ofIndex r)
            let lastKind = if blk.Count > 0 then blk.Insns.[blk.Count - 1].Kind else IK_INVALID
            if lastKind = IK_JMP_REL || lastKind = IK_JMP_RM then
                if not (DenseBitset.contains dSet (VRegId.ofIndex VREG_FLAGS_NZV)) then
                    DenseBitset.add uSet (VRegId.ofIndex VREG_FLAGS_NZV)
                if not (DenseBitset.contains dSet (VRegId.ofIndex VREG_FLAGS_CF)) then
                    DenseBitset.add uSet (VRegId.ofIndex VREG_FLAGS_CF)
        DenseMap.set useMap bid uSet
        DenseMap.set defMap bid dSet

    let blockLive = Liveness.computeBlockLiveness region.Cfg { VRegCount = ARCH_VAR_COUNT; Use = useMap; Def = defMap }

    // 2. Fine-grained per-instruction flag liveness (distinguishing ZF-only vs full NZV vs CF)
    let liveFlags = Array.zeroCreate<int[]> n
    let zfOnly = Array.zeroCreate<bool[]> n
    let emptyV = DenseBitset.createForVRegs ARCH_VAR_COUNT

    let flagsReadBy (insn: X64Insn) : int * bool =
        match insn.Kind with
        | IK_JCC_REL | IK_CMOVCC | IK_SETCC ->
            if condUsesCf insn.Cond then (FL_ALL, false)
            elif condUsesZfOnly insn.Cond then (FL_NZV, true)
            else (FL_NZV, false)
        | IK_ADC | IK_SBB -> (FL_CF, false)
        | _ -> (FL_NONE, false)

    let flagsWrittenBy (insn: X64Insn) : int =
        match insn.Kind with
        | IK_ADD | IK_SUB | IK_ADC | IK_SBB | IK_AND | IK_OR | IK_XOR
        | IK_NEG | IK_CMP | IK_TEST | IK_UCOMISS | IK_UCOMISD
        | IK_SHL | IK_SHR | IK_SAR | IK_IMUL1 | IK_IMUL2 | IK_IMUL3 | IK_MUL
        | IK_BT | IK_BSF | IK_BSR | IK_CMPXCHG | IK_XADD -> FL_ALL
        | IK_INC | IK_DEC -> FL_NZV
        | IK_ROL | IK_ROR -> FL_CF
        | _ -> FL_NONE

    for bi = 0 to n - 1 do
        let blk = region.Blocks.[bi]
        let bid = BlockId.ofIndex bi
        let lf = Array.zeroCreate<int> blk.Count
        let zo = Array.zeroCreate<bool> blk.Count
        let outSet = DenseMap.getOr blockLive.LiveOut bid emptyV
        let mutable curLive = FL_NONE
        if DenseBitset.contains outSet (VRegId.ofIndex VREG_FLAGS_NZV) then curLive <- curLive ||| FL_NZV
        if DenseBitset.contains outSet (VRegId.ofIndex VREG_FLAGS_CF) then curLive <- curLive ||| FL_CF
        // Also conservative on external JMP exit
        if blk.Count > 0 then
            let lk = blk.Insns.[blk.Count - 1].Kind
            if (lk = IK_JMP_REL && blk.Succs.Length = 0) || lk = IK_JMP_RM then
                curLive <- FL_ALL
        let mutable curZfOnly = false
        for i = blk.Count - 1 downto 0 do
            lf.[i] <- curLive
            zo.[i] <- (curLive = FL_NZV && curZfOnly)
            let w = flagsWrittenBy blk.Insns.[i]
            let r, rZf = flagsReadBy blk.Insns.[i]
            let rem = curLive &&& (~~~w)
            let nextLive = rem ||| r
            curZfOnly <-
                if rem = FL_NONE && r = FL_NZV && rZf then true
                elif r = FL_NONE && rem = FL_NZV then curZfOnly
                else false
            curLive <- nextLive
        liveFlags.[bi] <- lf
        zfOnly.[bi] <- zo

    // 3. Cross-block XMM upper-96-bit liveness (16-bit mask per block & instruction)
    // A bit `r` is 1 if bits 32..127 of XMM[r] may be read before being overwritten!
    let xmmHiIn = Array.zeroCreate<int> n
    let xmmHiOut = Array.zeroCreate<int> n
    let xmmHiUse = Array.zeroCreate<int> n
    let xmmHiDef = Array.zeroCreate<int> n

    let insnXmmHiUseDef (insn: X64Insn) : int * int =
        let mutable u = 0
        let mutable d = 0
        let inline bit r = 1 <<< r
        match insn.Kind with
        | IK_MOVSS ->
            // movss xmm, [mem]: zeroes high 96 bits (kills hi!)
            if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then d <- bit insn.Dst.Reg
            // movss xmm, xmm: reads ONLY low 32 of src, preserves high 96 of dst (neither kills nor reads hi unless dst hi is live!)
        | IK_MOVSD ->
            if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then d <- bit insn.Dst.Reg
            elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then u <- bit insn.Src.Reg
            elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then u <- bit insn.Src.Reg
        | IK_MOVD ->
            if insn.Dst.Kind = OP_XMM then d <- bit insn.Dst.Reg
        | IK_MOVQ ->
            if insn.Dst.Kind = OP_XMM then d <- bit insn.Dst.Reg
            if insn.Src.Kind = OP_XMM then u <- bit insn.Src.Reg
        | IK_ADDSS | IK_SUBSS | IK_MULSS | IK_DIVSS | IK_MINSS | IK_MAXSS | IK_SQRTSS
        | IK_UCOMISS | IK_CVTTSS2SI | IK_CVTSS2SI | IK_CVTSS2SD ->
            // Strictly scalar S[0] ops — never read upper 96 bits of src or dst!
            ()
        | IK_XORPS ->
            if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM && insn.Dst.Reg = insn.Src.Reg then
                d <- bit insn.Dst.Reg // xorps x, x zeroes all 128 bits!
            else
                if insn.Dst.Kind = OP_XMM then u <- u ||| bit insn.Dst.Reg; d <- d ||| bit insn.Dst.Reg
                if insn.Src.Kind = OP_XMM then u <- u ||| bit insn.Src.Reg
        | IK_MOVAPS ->
            if insn.Src.Kind = OP_XMM then u <- u ||| bit insn.Src.Reg
            if insn.Dst.Kind = OP_XMM then d <- d ||| bit insn.Dst.Reg
        | IK_SHUFPS ->
            // If imm = 0x00, ONLY reads lane 0 of dst and src (does NOT read upper 96 bits!), writes all 4 lanes!
            if insn.Cond = 0x00 then
                if insn.Dst.Kind = OP_XMM then d <- d ||| bit insn.Dst.Reg
            else
                if insn.Dst.Kind = OP_XMM then u <- u ||| bit insn.Dst.Reg; d <- d ||| bit insn.Dst.Reg
                if insn.Src.Kind = OP_XMM then u <- u ||| bit insn.Src.Reg
        | IK_MOVLHPS ->
            // Moves low 64 of src into high 64 of dst -> reads bits 32..63 of src!
            if insn.Dst.Kind = OP_XMM then u <- u ||| bit insn.Dst.Reg; d <- d ||| bit insn.Dst.Reg
            if insn.Src.Kind = OP_XMM then u <- u ||| bit insn.Src.Reg
        | _ when insn.Kind >= IK_MOVSS ->
            // Conservative for all other packed/double SIMD instructions
            if insn.Dst.Kind = OP_XMM then u <- u ||| bit insn.Dst.Reg; d <- d ||| bit insn.Dst.Reg
            if insn.Src.Kind = OP_XMM then u <- u ||| bit insn.Src.Reg
        | _ -> ()
        (u, d)

    for bi = 0 to n - 1 do
        let blk = region.Blocks.[bi]
        let mutable u = 0
        let mutable d = 0
        for i = 0 to blk.Count - 1 do
            let iu, id = insnXmmHiUseDef blk.Insns.[i]
            u <- u ||| (iu &&& (~~~d))
            d <- d ||| id
        // Conservative on external exit: all XMM upper bits live-out!
        let hasExt =
            if blk.Count = 0 then true
            else
                let lk = blk.Insns.[blk.Count - 1].Kind
                (lk = IK_JMP_REL && blk.Succs.Length = 0) ||
                (lk = IK_JCC_REL && blk.Succs.Length < 2) ||
                lk = IK_CALL_REL || lk = IK_CALL_RM || lk = IK_JMP_RM || lk = IK_RET || lk = IK_SYSCALL || lk = IK_INT3 ||
                blk.Succs.Length = 0
        if hasExt then
            u <- u ||| (0xFFFF &&& (~~~d))
        xmmHiUse.[bi] <- u
        xmmHiDef.[bi] <- d

    let mutable changed = true
    while changed do
        changed <- false
        for bi = n - 1 downto 0 do
            let mutable outM = 0
            let succs = region.Blocks.[bi].Succs
            for j = 0 to succs.Length - 1 do
                outM <- outM ||| xmmHiIn.[succs.[j]]
            let inM = xmmHiUse.[bi] ||| (outM &&& (~~~xmmHiDef.[bi]))
            if outM <> xmmHiOut.[bi] || inM <> xmmHiIn.[bi] then
                xmmHiOut.[bi] <- outM
                xmmHiIn.[bi] <- inM
                changed <- true

    let xmmHiLiveAfter = Array.zeroCreate<int[]> n
    for bi = 0 to n - 1 do
        let blk = region.Blocks.[bi]
        let arr = Array.zeroCreate<int> blk.Count
        let hasExt =
            if blk.Count = 0 then true
            else
                let lk = blk.Insns.[blk.Count - 1].Kind
                (lk = IK_JMP_REL && blk.Succs.Length = 0) ||
                (lk = IK_JCC_REL && blk.Succs.Length < 2) ||
                lk = IK_CALL_REL || lk = IK_CALL_RM || lk = IK_JMP_RM || lk = IK_RET || lk = IK_SYSCALL || lk = IK_INT3 ||
                blk.Succs.Length = 0
        let mutable cur = if hasExt then 0xFFFF else xmmHiOut.[bi]
        for i = blk.Count - 1 downto 0 do
            arr.[i] <- cur
            let iu, id = insnXmmHiUseDef blk.Insns.[i]
            cur <- (cur &&& (~~~id)) ||| iu
        xmmHiLiveAfter.[bi] <- arr

    (blockLive, liveFlags, zfOnly, xmmHiLiveAfter)

// ============================================================================
// Phase 3: LICM + Stack-Spill Promotion via Rbt.Compiler.Core.RegAlloc
// ============================================================================

/// Discover loop-invariant `.rodata` loads, `[rsp/rbp+disp]` stack spills, and SIB `[base+disp]`
/// base addresses inside a natural loop rooted at `Block 0`, and allocate them to ARM64's extra
/// free registers (`X21..X26`, `V19..V31`) using `Rbt.Compiler.Core.RegAlloc.colorBitset`!
let private loopHasCallOrIndirect (region: RegionInfo) (loopBody: DenseBitset<BlockId>) : bool =
    let mutable found = false
    for bi = 0 to region.BlockCount - 1 do
        if not found && DenseBitset.contains loopBody (BlockId.ofIndex bi) then
            let blk = region.Blocks.[bi]
            if blk.Count > 0 then
                let lk = blk.Insns.[blk.Count - 1].Kind
                if lk = IK_CALL_REL || lk = IK_CALL_RM || lk = IK_JMP_RM || lk = IK_RET || lk = IK_SYSCALL || lk = IK_INT3 || lk = IK_INVALID then
                    found <- true
    found

let private planLoopHoisting (region: RegionInfo) (guestBase: uint64) (guestLen: int) (stats: Tier2Stats) : HoistCandidate[] * int =
    let cands = Array.zeroCreate<HoistCandidate> MAX_CANDIDATES
    if region.Loops.Length = 0 then
        (cands, 0)
    else
        // Require that Block 0 is a natural loop header (so Preheader dominates the ENTIRE loop!)
        let mutable loopIdx = -1
        for i = 0 to region.Loops.Length - 1 do
            if BlockId.index region.Loops.[i].Header = 0 then loopIdx <- i
        if loopIdx < 0 || loopHasCallOrIndirect region region.Loops.[loopIdx].Body then (cands, 0)
        else
            let loopBody = region.Loops.[loopIdx].Body
            let guestEnd = guestBase + uint64 guestLen

            // 1. Find which GPRs are modified anywhere in the loop body, and whether any stack stores exist!
            let gprModified = Array.zeroCreate<bool> 16
            let mutable hasAnyRspStore = false
            let mutable hasAnyRbpStore = false
            let mutable hasRipStore = false

            for bi = 0 to region.BlockCount - 1 do
                if DenseBitset.contains loopBody (BlockId.ofIndex bi) then
                    let blk = region.Blocks.[bi]
                    for i = 0 to blk.Count - 1 do
                        let insn = blk.Insns.[i]
                        let du = liftInsnDefUse i insn
                        for j = 0 to du.Defs.Length - 1 do
                            let vi = VRegId.index du.Defs.[j]
                            if vi >= 0 && vi < 16 then gprModified.[vi] <- true
                        // Check memory stores
                        let checkStore (op: Operand) =
                            if op.Kind = OP_MEM then
                                if op.RipRel = 1 then hasRipStore <- true
                                elif op.Reg = REG_RSP then hasAnyRspStore <- true
                                elif op.Reg = REG_RBP then hasAnyRbpStore <- true
                        match insn.Kind with
                        | IK_MOV | IK_ADD | IK_SUB | IK_ADC | IK_SBB | IK_AND | IK_OR | IK_XOR
                        | IK_NOT | IK_NEG | IK_INC | IK_DEC | IK_SHL | IK_SHR | IK_SAR | IK_ROL | IK_ROR
                        | IK_SETCC | IK_POP | IK_CMPXCHG | IK_XADD
                        | IK_MOVSS | IK_MOVSD | IK_MOVAPS | IK_MOVD | IK_MOVQ | IK_MOVLPS | IK_MOVHPS ->
                            checkStore insn.Dst
                        | IK_XCHG ->
                            checkStore insn.Dst
                            checkStore insn.Src
                        | _ -> ()

            let mutable candCount = 0
            let addCandidate (kind: int) (bytes: int) (baseR: int) (dispOrAddr: uint64) (weightPerUse: int) =
                let mutable found = -1
                for k = 0 to candCount - 1 do
                    if cands.[k].Kind = kind && cands.[k].BaseReg = baseR && cands.[k].DispOrAddr = dispOrAddr && cands.[k].Bytes = bytes then
                        found <- k
                if found >= 0 then
                    let c = cands.[found]
                    cands.[found] <- { c with Uses = c.Uses + 1; Score = c.Score + weightPerUse }
                elif candCount < MAX_CANDIDATES then
                    cands.[candCount] <-
                        { Kind = kind; Bytes = bytes; BaseReg = baseR
                          DispOrAddr = dispOrAddr; Uses = 1; Score = weightPerUse; AssignedPhys = -1 }
                    candCount <- candCount + 1

            // 2. Scan loop body for promotable loads & SIB base+disp addresses
            for bi = 0 to region.BlockCount - 1 do
                if DenseBitset.contains loopBody (BlockId.ofIndex bi) then
                    let blk = region.Blocks.[bi]
                    for i = 0 to blk.Count - 1 do
                        let insn = blk.Insns.[i]
                        let nextRip = insn.Addr + uint64 insn.Length
                        let inspectMem (op: Operand) (isFpOp: bool) (isLoad: bool) =
                            if op.Kind = OP_MEM then
                                if isLoad && isFpOp && op.RipRel = 1 && not hasRipStore then
                                    let absAddr = uint64 (int64 nextRip + op.Disp)
                                    if absAddr >= guestBase && absAddr + uint64 op.Size <= guestEnd then
                                        addCandidate CAND_RODATA_FP op.Size REG_NONE absAddr 6
                                elif isLoad && op.RipRel = 0 && op.Index = REG_NONE && (op.Reg = REG_RSP || op.Reg = REG_RBP) then
                                    let baseSafe = (op.Reg = REG_RSP && not gprModified.[REG_RSP] && not hasAnyRspStore) ||
                                                   (op.Reg = REG_RBP && not gprModified.[REG_RBP] && not hasAnyRbpStore)
                                    if baseSafe then
                                        if isFpOp then addCandidate CAND_STACK_FP op.Size op.Reg (uint64 op.Disp) 3
                                        elif op.Size = 4 || op.Size = 8 then addCandidate CAND_STACK_GPR op.Size op.Reg (uint64 op.Disp) 3
                                elif op.RipRel = 0 && op.Reg <> REG_NONE && op.Index <> REG_NONE && op.Disp <> 0L
                                     && (op.Scale = 1 || op.Scale = op.Size) && not gprModified.[op.Reg] then
                                    addCandidate CAND_BASE_ADDR 8 op.Reg (uint64 op.Disp) 3

                        let isFp = insn.Kind >= IK_MOVSS
                        match insn.Kind with
                        | IK_LEA -> ()
                        | IK_MOV | IK_MOVZX | IK_MOVSX | IK_MOVSS | IK_MOVSD | IK_MOVAPS | IK_MOVD | IK_MOVQ | IK_MOVLPS | IK_MOVHPS ->
                            inspectMem insn.Src isFp true
                            inspectMem insn.Dst isFp false
                        | IK_CMP | IK_TEST | IK_UCOMISS | IK_UCOMISD ->
                            inspectMem insn.Dst isFp true
                            inspectMem insn.Src isFp true
                        | _ ->
                            inspectMem insn.Src isFp true
                            if insn.Dst.Kind = OP_MEM then inspectMem insn.Dst isFp false

            // 3. Sort candidates by descending benefit score (insertion sort)
            for i = 1 to candCount - 1 do
                let key = cands.[i]
                let mutable j = i - 1
                while j >= 0 && cands.[j].Score < key.Score do
                    cands.[j + 1] <- cands.[j]
                    j <- j - 1
                cands.[j + 1] <- key

            // 4. Keep top-benefit candidates per register class (fitting budget) and allocate via Rbt.Compiler.Core.RegAlloc.colorBitset!
            if candCount > 0 then
                let selected = Array.zeroCreate<int> candCount
                let mutable gprPicked = 0
                let mutable neonPicked = 0
                let mutable selCount = 0
                for k = 0 to candCount - 1 do
                    let isNeon = cands.[k].Kind = CAND_RODATA_FP || cands.[k].Kind = CAND_STACK_FP
                    if isNeon && neonPicked < freeNeonPool.Length then
                        selected.[selCount] <- k
                        selCount <- selCount + 1
                        neonPicked <- neonPicked + 1
                    elif not isNeon && gprPicked < freeGprPool.Length then
                        selected.[selCount] <- k
                        selCount <- selCount + 1
                        gprPicked <- gprPicked + 1

                let ranges = DenseMap.createForVRegs selCount
                let precolored = DenseMap.createForVRegs selCount
                for si = 0 to selCount - 1 do
                    let k = selected.[si]
                    let cls = if cands.[k].Kind = CAND_RODATA_FP || cands.[k].Kind = CAND_STACK_FP then 1 else 0
                    let vr = VRegId.ofIndex si
                    DenseMap.set ranges vr
                        { VReg = vr
                          Start = InstrId.ofIndex 0
                          End = InstrId.ofIndex 100
                          RegClass = cls }
                let classRegs = [| freeGprPool; freeNeonPool |]
                let allocRes = RegAlloc.colorBitset selCount ranges classRegs precolored
                for si = 0 to selCount - 1 do
                    let k = selected.[si]
                    match DenseMap.tryGet allocRes.Allocations (VRegId.ofIndex si) with
                    | ValueSome (Reg pr) ->
                        let phys = PhysReg.index pr
                        cands.[k] <- { cands.[k] with AssignedPhys = phys }
                        match cands.[k].Kind with
                        | CAND_RODATA_FP -> stats.TotalRodataHoisted <- stats.TotalRodataHoisted + 1
                        | CAND_STACK_FP | CAND_STACK_GPR -> stats.TotalStackSpillsPromoted <- stats.TotalStackSpillsPromoted + 1
                        | CAND_BASE_ADDR -> stats.TotalBaseAddrsHoisted <- stats.TotalBaseAddrsHoisted + 1
                        | _ -> ()
                    | _ -> ()
            (cands, candCount)

let private findPromotedFp (cands: HoistCandidate[]) (candCount: int) (op: Operand) (nextRip: uint64) : int =
    if op.Kind <> OP_MEM then -1
    else
        let mutable res = -1
        if op.RipRel = 1 then
            let absAddr = uint64 (int64 nextRip + op.Disp)
            let mutable i = 0
            while res < 0 && i < candCount do
                let c = cands.[i]
                if c.AssignedPhys >= 0 && c.Kind = CAND_RODATA_FP && c.DispOrAddr = absAddr && c.Bytes = op.Size then
                    res <- c.AssignedPhys
                i <- i + 1
        elif op.Index = REG_NONE && (op.Reg = REG_RSP || op.Reg = REG_RBP) then
            let dispU = uint64 op.Disp
            let mutable i = 0
            while res < 0 && i < candCount do
                let c = cands.[i]
                if c.AssignedPhys >= 0 && c.Kind = CAND_STACK_FP && c.BaseReg = op.Reg && c.DispOrAddr = dispU && c.Bytes = op.Size then
                    res <- c.AssignedPhys
                i <- i + 1
        res

let private findPromotedGpr (cands: HoistCandidate[]) (candCount: int) (op: Operand) : int =
    if op.Kind <> OP_MEM || op.RipRel <> 0 || op.Index <> REG_NONE then -1
    else
        let dispU = uint64 op.Disp
        let mutable res = -1
        let mutable i = 0
        while res < 0 && i < candCount do
            let c = cands.[i]
            if c.AssignedPhys >= 0 && c.Kind = CAND_STACK_GPR && c.BaseReg = op.Reg && c.DispOrAddr = dispU && c.Bytes = op.Size then
                res <- c.AssignedPhys
            i <- i + 1
        res

let private findHoistedBaseAddr (cands: HoistCandidate[]) (candCount: int) (op: Operand) : int =
    if op.Kind <> OP_MEM || op.RipRel <> 0 || op.Reg = REG_NONE || op.Index = REG_NONE || op.Disp = 0L then -1
    elif op.Scale <> 1 && op.Scale <> op.Size then -1
    else
        let dispU = uint64 op.Disp
        let mutable res = -1
        let mutable i = 0
        while res < 0 && i < candCount do
            let c = cands.[i]
            if c.AssignedPhys >= 0 && c.Kind = CAND_BASE_ADDR && c.BaseReg = op.Reg && c.DispOrAddr = dispU then
                res <- c.AssignedPhys
            i <- i + 1
        res

// ============================================================================
// Phase 4: Tier-2 ARM64 Codegen (using ONLY T2_SCR0/1/2 + T2_VSCR0/1/2!)
// ============================================================================

let private x86CondToArm64 (cc: int) : Cond =
    match cc with
    | CC_O  -> Cond.VS | CC_NO -> Cond.VC | CC_B  -> Cond.LO | CC_AE -> Cond.HS
    | CC_E  -> Cond.EQ | CC_NE -> Cond.NE | CC_BE -> Cond.LS | CC_A  -> Cond.HI
    | CC_S  -> Cond.MI | CC_NS -> Cond.PL | CC_P  -> Cond.VS | CC_NP -> Cond.VC
    | CC_L  -> Cond.LT | CC_GE -> Cond.GE | CC_LE -> Cond.LE | CC_G  -> Cond.GT
    | _     -> Cond.AL

let private emitAddrT2 (ctx: JitContext) (dstReg: int) (mem: Operand) (nextRip: uint64) =
    if mem.RipRel = 1 then
        emitMovImm64 ctx dstReg (uint64 (int64 nextRip + mem.Disp))
    else
        let hasBase = mem.Reg <> REG_NONE
        let hasIdx = mem.Index <> REG_NONE
        let scaleShift = match mem.Scale with 2 -> 1 | 4 -> 2 | 8 -> 3 | _ -> 0
        if hasBase && hasIdx then
            emitW ctx (addRegS true dstReg mem.Reg mem.Index Shift.LSL scaleShift)
        elif hasBase then
            if dstReg <> mem.Reg then emitW ctx (movReg true dstReg mem.Reg)
        elif hasIdx then
            if scaleShift > 0 then emitW ctx (lslImm true dstReg mem.Index scaleShift)
            else emitW ctx (movReg true dstReg mem.Index)
        else
            emitW ctx (movz true dstReg 0 0)
        let disp = mem.Disp
        if disp <> 0L then
            if disp > 0L && disp <= 4095L then emitW ctx (addImm true dstReg dstReg (int disp))
            elif disp < 0L && (-disp) <= 4095L then emitW ctx (subImm true dstReg dstReg (int (-disp)))
            else
                let tmp = if dstReg = T2_SCR2 then T2_SCR1 else T2_SCR2
                emitMovImm64 ctx tmp (uint64 disp)
                emitW ctx (addReg true dstReg dstReg tmp)

let private emitLoadMemT2 (ctx: JitContext) (cands: HoistCandidate[]) (candCount: int) (dstReg: int) (mem: Operand) (bytes: int) (signExt64: bool) (nextRip: uint64) =
    let promGpr = findPromotedGpr cands candCount mem
    if promGpr >= 0 then
        if signExt64 && bytes = 4 then emitW ctx (sxtw dstReg promGpr)
        elif dstReg <> promGpr then emitW ctx (movReg (bytes = 8) dstReg promGpr)
    else
        let ldOp = if signExt64 && bytes < 8 then LdSt.LoadSx64 else LdSt.Load
        let hoistedBase = findHoistedBaseAddr cands candCount mem
        if hoistedBase >= 0 then
            emitW ctx (ldstReg ldOp bytes dstReg hoistedBase mem.Index (mem.Scale = bytes && bytes > 1))
        elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
            let disp = mem.Disp
            if disp >= 0L && disp < 65536L && canUImm bytes (int disp) then
                emitW ctx (ldstUImm ldOp bytes dstReg mem.Reg (int disp))
            elif disp >= -256L && disp <= 255L then
                emitW ctx (ldstUnscaled ldOp bytes dstReg mem.Reg (int disp))
            else
                emitAddrT2 ctx T2_SCR2 mem nextRip
                emitW ctx (ldstUImm ldOp bytes dstReg T2_SCR2 0)
        elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
            emitW ctx (ldstReg ldOp bytes dstReg mem.Reg mem.Index (mem.Scale = bytes && bytes > 1))
        else
            emitAddrT2 ctx T2_SCR2 mem nextRip
            emitW ctx (ldstUImm ldOp bytes dstReg T2_SCR2 0)

let private emitStoreMemT2 (ctx: JitContext) (cands: HoistCandidate[]) (candCount: int) (srcReg: int) (mem: Operand) (bytes: int) (nextRip: uint64) =
    let hoistedBase = findHoistedBaseAddr cands candCount mem
    if hoistedBase >= 0 then
        emitW ctx (ldstReg LdSt.Store bytes srcReg hoistedBase mem.Index (mem.Scale = bytes && bytes > 1))
    elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
        let disp = mem.Disp
        if disp >= 0L && disp < 65536L && canUImm bytes (int disp) then
            emitW ctx (ldstUImm LdSt.Store bytes srcReg mem.Reg (int disp))
        elif disp >= -256L && disp <= 255L then
            emitW ctx (ldstUnscaled LdSt.Store bytes srcReg mem.Reg (int disp))
        else
            emitAddrT2 ctx T2_SCR2 mem nextRip
            emitW ctx (ldstUImm LdSt.Store bytes srcReg T2_SCR2 0)
    elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
        emitW ctx (ldstReg LdSt.Store bytes srcReg mem.Reg mem.Index (mem.Scale = bytes && bytes > 1))
    else
        emitAddrT2 ctx T2_SCR2 mem nextRip
        emitW ctx (ldstUImm LdSt.Store bytes srcReg T2_SCR2 0)

let private emitLoadFpMemT2 (ctx: JitContext) (cands: HoistCandidate[]) (candCount: int) (vt: int) (mem: Operand) (bytes: int) (nextRip: uint64) =
    let hoistedBase = findHoistedBaseAddr cands candCount mem
    if hoistedBase >= 0 then
        emitW ctx (ldrFpReg bytes vt hoistedBase mem.Index (mem.Scale = bytes))
    elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
        let disp = mem.Disp
        if disp >= 0L && disp < 65536L && canUImm bytes (int disp) then
            emitW ctx (ldrFpUImm bytes vt mem.Reg (int disp))
        elif disp >= -256L && disp <= 255L then
            emitW ctx (ldurFp bytes vt mem.Reg (int disp))
        else
            emitAddrT2 ctx T2_SCR2 mem nextRip
            emitW ctx (ldrFpUImm bytes vt T2_SCR2 0)
    elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
        emitW ctx (ldrFpReg bytes vt mem.Reg mem.Index (mem.Scale = bytes))
    else
        emitAddrT2 ctx T2_SCR2 mem nextRip
        emitW ctx (ldrFpUImm bytes vt T2_SCR2 0)

let private emitStoreFpMemT2 (ctx: JitContext) (cands: HoistCandidate[]) (candCount: int) (vt: int) (mem: Operand) (bytes: int) (nextRip: uint64) =
    let hoistedBase = findHoistedBaseAddr cands candCount mem
    if hoistedBase >= 0 then
        emitW ctx (strFpReg bytes vt hoistedBase mem.Index (mem.Scale = bytes))
    elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
        let disp = mem.Disp
        if disp >= 0L && disp < 65536L && canUImm bytes (int disp) then
            emitW ctx (strFpUImm bytes vt mem.Reg (int disp))
        elif disp >= -256L && disp <= 255L then
            emitW ctx (sturFp bytes vt mem.Reg (int disp))
        else
            emitAddrT2 ctx T2_SCR2 mem nextRip
            emitW ctx (strFpUImm bytes vt T2_SCR2 0)
    elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
        emitW ctx (strFpReg bytes vt mem.Reg mem.Index (mem.Scale = bytes))
    else
        emitAddrT2 ctx T2_SCR2 mem nextRip
        emitW ctx (strFpUImm bytes vt T2_SCR2 0)

let private emitReadOpT2 (ctx: JitContext) (cands: HoistCandidate[]) (candCount: int) (op: Operand) (scratch: int) (nextRip: uint64) : int =
    match op.Kind with
    | OP_REG ->
        if op.Size = 1 then
            if op.Reg >= REG_AH then emitW ctx (ubfx false scratch (op.Reg - REG_AH) 8 8); scratch
            else emitW ctx (uxtb scratch op.Reg); scratch
        elif op.Size = 2 then emitW ctx (uxth scratch op.Reg); scratch
        else op.Reg
    | OP_IMM ->
        if op.Size = 8 then emitMovImm64 ctx scratch (uint64 op.Disp)
        elif op.Size = 4 then emitMovImm32 ctx scratch (uint32 op.Disp)
        elif op.Size = 2 then emitMovImm32 ctx scratch (uint32 op.Disp &&& 0xFFFFu)
        else emitMovImm32 ctx scratch (uint32 op.Disp &&& 0xFFu)
        scratch
    | OP_MEM ->
        let prom = findPromotedGpr cands candCount op
        if prom >= 0 then prom
        else emitLoadMemT2 ctx cands candCount scratch op op.Size false nextRip; scratch
    | _ -> scratch

let private emitWriteOpT2 (ctx: JitContext) (cands: HoistCandidate[]) (candCount: int) (dst: Operand) (valReg: int) (nextRip: uint64) =
    match dst.Kind with
    | OP_REG ->
        if dst.Size = 1 then
            if dst.Reg >= REG_AH then emitW ctx (bfi true (dst.Reg - REG_AH) valReg 8 8)
            else emitW ctx (bfi true dst.Reg valReg 0 8)
        elif dst.Size = 2 then emitW ctx (bfi true dst.Reg valReg 0 16)
        elif dst.Size = 4 then
            if valReg <> dst.Reg then emitW ctx (movReg false dst.Reg valReg)
            else emitW ctx (uxtw dst.Reg valReg)
        else
            if valReg <> dst.Reg then emitW ctx (movReg true dst.Reg valReg)
    | OP_MEM -> emitStoreMemT2 ctx cands candCount valReg dst dst.Size nextRip
    | _ -> ()

let private emitInvertCarryT2 (ctx: JitContext) =
    emitW ctx (mrsNzcv T2_SCR2)
    emitW ctx (eorImm true T2_SCR2 T2_SCR2 (1UL <<< 29))
    emitW ctx (msrNzcv T2_SCR2)

/// Check if architectural GPR `reg` (0..15) is provably dead immediately AFTER instruction `idx`
/// in block `bi` (using `Rbt.Compiler.Core.Liveness.BlockLiveness`!).
let private isGprDeadAfter (blockLive: BlockLiveness) (bi: int) (insns: X64Insn[]) (cnt: int) (idx: int) (reg: int) : bool =
    let mutable decided = false
    let mutable isDead = false
    let mutable k = idx + 1
    while not decided && k < cnt do
        let du = liftInsnDefUse k insns.[k]
        let mutable used = false
        for j = 0 to du.Uses.Length - 1 do
            if VRegId.index du.Uses.[j] = reg then used <- true
        if used then
            decided <- true
            isDead <- false
        else
            let mutable defd = false
            for j = 0 to du.Defs.Length - 1 do
                if VRegId.index du.Defs.[j] = reg then defd <- true
            if defd then
                decided <- true
                isDead <- true
        k <- k + 1
    if decided then isDead
    else
        let emptyV = DenseBitset.createForVRegs ARCH_VAR_COUNT
        let outSet = DenseMap.getOr blockLive.LiveOut (BlockId.ofIndex bi) emptyV
        not (DenseBitset.contains outSet (VRegId.ofIndex reg))

/// Emit the loop preheader loading all RegAlloc-promoted loop invariants into `X21..X26` and `V19..V31`.
let private emitPreheader (ctx: JitContext) (cands: HoistCandidate[]) (candCount: int) =
    for k = 0 to candCount - 1 do
        let c = cands.[k]
        if c.AssignedPhys >= 0 then
            match c.Kind with
            | CAND_RODATA_FP ->
                emitMovImm64 ctx T2_SCR0 c.DispOrAddr
                emitW ctx (ldrFpUImm c.Bytes c.AssignedPhys T2_SCR0 0)
            | CAND_STACK_FP ->
                let disp = int64 c.DispOrAddr
                if disp >= 0L && disp < 65536L && canUImm c.Bytes (int disp) then
                    emitW ctx (ldrFpUImm c.Bytes c.AssignedPhys c.BaseReg (int disp))
                elif disp >= -256L && disp <= 255L then
                    emitW ctx (ldurFp c.Bytes c.AssignedPhys c.BaseReg (int disp))
                else
                    emitMovImm64 ctx T2_SCR0 c.DispOrAddr
                    emitW ctx (addReg true T2_SCR0 c.BaseReg T2_SCR0)
                    emitW ctx (ldrFpUImm c.Bytes c.AssignedPhys T2_SCR0 0)
            | CAND_STACK_GPR ->
                let disp = int64 c.DispOrAddr
                if disp >= 0L && disp < 65536L && canUImm c.Bytes (int disp) then
                    emitW ctx (ldstUImm LdSt.Load c.Bytes c.AssignedPhys c.BaseReg (int disp))
                elif disp >= -256L && disp <= 255L then
                    emitW ctx (ldstUnscaled LdSt.Load c.Bytes c.AssignedPhys c.BaseReg (int disp))
                else
                    emitMovImm64 ctx T2_SCR0 c.DispOrAddr
                    emitW ctx (addReg true T2_SCR0 c.BaseReg T2_SCR0)
                    emitW ctx (ldstUImm LdSt.Load c.Bytes c.AssignedPhys T2_SCR0 0)
            | CAND_BASE_ADDR ->
                let disp = int64 c.DispOrAddr
                if disp > 0L && disp <= 4095L then
                    emitW ctx (addImm true c.AssignedPhys c.BaseReg (int disp))
                elif disp < 0L && (-disp) <= 4095L then
                    emitW ctx (subImm true c.AssignedPhys c.BaseReg (int (-disp)))
                else
                    emitMovImm64 ctx T2_SCR0 c.DispOrAddr
                    emitW ctx (addReg true c.AssignedPhys c.BaseReg T2_SCR0)
            | _ -> ()

[<Struct>]
type InternalPatch =
    { Pos: int
      TargetBlock: int }

let private emitJumpToPc
    (ctx: JitContext)
    (region: RegionInfo)
    (blockPcs: uint64[])
    (intPatches: InternalPatch[])
    (intPatchCount: int)
    (targetPc: uint64) : int =
    let bi = findBlockByPc blockPcs region.BlockCount targetPc
    if bi >= 0 then
        let pos = ctx.Pos
        emitW ctx (b 0)
        intPatches.[intPatchCount] <- { Pos = pos; TargetBlock = bi }
        intPatchCount + 1
    else
        // Side-exit back into Tier-1!
        let existing = tryFindBlockOffset ctx targetPc
        if existing >= 0 then
            emitW ctx (b (existing - ctx.Pos))
        else
            let patchOff = ctx.Pos
            emitW ctx (b 4)
            addPatchSite ctx patchOff targetPc
            emitMovImm64 ctx SCR0 targetPc
            emitW ctx (strX SCR0 REG_STATE OFF_RIP)
            emitW ctx (movz false SCR1 EXIT_MISS 0)
            emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
            emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
            emitW ctx (br SCR1)
        intPatchCount

let private singleBitIndex (v: int64) : int =
    if v <= 0L || (v &&& (v - 1L)) <> 0L then -1
    else
        let mutable bit = 0
        let mutable x = v
        while (x &&& 1L) = 0L do
            x <- x >>> 1
            bit <- bit + 1
        bit

/// Resolve an FP source operand: returns `(vreg, loaded)` using promoted NEON reg if available (0 insns!).
let private resolveFpSrc (ctx: JitContext) (cands: HoistCandidate[]) (candCount: int) (op: Operand) (bytes: int) (nextRip: uint64) : int =
    if op.Kind = OP_XMM then op.Reg
    else
        let prom = findPromotedFp cands candCount op nextRip
        if prom >= 0 then prom
        else
            emitLoadFpMemT2 ctx cands candCount T2_VSCR1 op bytes nextRip
            T2_VSCR1

// ============================================================================
// Main Tier-2 Region Compiler Entry Point
// ============================================================================

/// Discover, lift into `Rbt.Compiler.Core` SSA, optimize, and emit ARM64 code for a hot
/// x86_64 loop/region rooted at `entryPc`.
/// Patches the existing Tier-1 block header in-place to branch straight into the Tier-2 preheader!
/// Returns the ARM64 byte offset of the compiled Tier-2 entry (or `-1` if region not eligible).
let compileHotRegion
    (ctx: JitContext)
    (guestCode: byte[])
    (guestBase: uint64)
    (entryPc: uint64)
    (stats: Tier2Stats) : int =

    let region = discoverRegion guestCode guestBase entryPc
    if region.BlockCount = 0 || region.Loops.Length = 0 then -1
    else
        // 1. Lift all region blocks to Rbt.Compiler.Core InstrDefUse[] & run Cytron SSA!
        let blockDefUses = DenseMap.createForBlocks region.BlockCount
        let mutable globalInstrId = 0
        for bi = 0 to region.BlockCount - 1 do
            let blk = region.Blocks.[bi]
            let arr = Array.zeroCreate<InstrDefUse> blk.Count
            for i = 0 to blk.Count - 1 do
                arr.[i] <- liftInsnDefUse globalInstrId blk.Insns.[i]
                globalInstrId <- globalInstrId + 1
            DenseMap.set blockDefUses (BlockId.ofIndex bi) arr

        let ssaRes = Ssa.construct region.Cfg region.Dom ARCH_VAR_COUNT blockDefUses
        let emptyPhis : SsaPhi[] = [||]
        let mutable phiCount = 0
        for bi = 0 to region.BlockCount - 1 do
            phiCount <- phiCount + (DenseMap.getOr ssaRes.PhiNodes (BlockId.ofIndex bi) emptyPhis).Length

        stats.TotalSsaPhis <- stats.TotalSsaPhis + phiCount
        stats.TotalSsaVRegs <- stats.TotalSsaVRegs + ssaRes.TotalSsaVRegs
        stats.TotalBlocksAnalyzed <- stats.TotalBlocksAnalyzed + region.BlockCount
        stats.TotalLoopsOptimized <- stats.TotalLoopsOptimized + region.Loops.Length

        // 2. Cross-block liveness (Rbt.Compiler.Core.Liveness) + XMM high-lane deadness!
        let blockLive, liveFlags, zfOnly, xmmHiLive = computeCrossBlockLiveness region blockDefUses

        // 3. Plan loop-invariant hoisting & stack-spill promotion via Rbt.Compiler.Core.RegAlloc!
        let cands, candCount = planLoopHoisting region guestBase guestCode.Length stats

        // 4. Emit Tier-2 Preheader + All Region Blocks with ARM64-Idiomatic Fusion!
        let preheaderOff = ctx.Pos
        emitPreheader ctx cands candCount

        let blockPcs = Array.zeroCreate<uint64> region.BlockCount
        for bi = 0 to region.BlockCount - 1 do blockPcs.[bi] <- region.Blocks.[bi].StartPc

        let blockArmOffs = Array.zeroCreate<int> region.BlockCount
        let intPatches = Array.zeroCreate<InternalPatch> 256
        let mutable intPatchCount = 0

        for bi = 0 to region.BlockCount - 1 do
            let blk = region.Blocks.[bi]
            // Align natural loop headers to 16-byte boundary for optimal Apple M1 8-wide fetch!
            let mutable isLoopHdr = (bi = 0)
            for li = 0 to region.Loops.Length - 1 do
                if BlockId.index region.Loops.[li].Header = bi then isLoopHdr <- true
            if isLoopHdr then
                while (ctx.Pos &&& 15) <> 0 do emitW ctx (nop ())
            blockArmOffs.[bi] <- ctx.Pos
            let insns = blk.Insns
            let cnt = blk.Count
            let lfArr = liveFlags.[bi]
            let zoArr = zfOnly.[bi]
            let hiArr = xmmHiLive.[bi]

            let mutable i = 0
            while i < cnt do
                let insn = insns.[i]
                let nextRip = insn.Addr + uint64 insn.Length
                let is64 = insn.OpSize = 8
                let lf = lfArr.[i]
                let flagsLive = lf <> FL_NONE
                let cfLive = (lf &&& FL_CF) <> 0
                let mutable fused = false

                // ------------------------------------------------------------
                // Fusion 1: MOVAPS Vd, Vs; SHUFPS Vd, Vs, 00/55/AA/FF -> DUP.4S
                // ------------------------------------------------------------
                if not fused && i + 1 < cnt
                   && insn.Kind = IK_MOVAPS && insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM
                   && insns.[i + 1].Kind = IK_SHUFPS && insns.[i + 1].Dst.Kind = OP_XMM && insns.[i + 1].Src.Kind = OP_XMM
                   && insns.[i + 1].Dst.Reg = insn.Dst.Reg && insns.[i + 1].Src.Reg = insn.Src.Reg
                   && (insns.[i + 1].Cond = 0x00 || insns.[i + 1].Cond = 0x55 || insns.[i + 1].Cond = 0xAA || insns.[i + 1].Cond = 0xFF) then
                    emitW ctx (dup4s insn.Dst.Reg insn.Src.Reg (insns.[i + 1].Cond &&& 3))
                    stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                    i <- i + 2
                    fused <- true

                // ------------------------------------------------------------
                // Fusion 1b: XORPS Vd, Vd; SQRTSS/CVTSS2SD Vd, Vs
                //   (Eliminates x86 false-dependency breaker; ARM64 FSQRT/FCVT natively zeroes upper bits!)
                // ------------------------------------------------------------
                if not fused && i + 1 < cnt
                   && insn.Kind = IK_XORPS && insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM && insn.Dst.Reg = insn.Src.Reg
                   && (insns.[i + 1].Kind = IK_SQRTSS || insns.[i + 1].Kind = IK_CVTSS2SD)
                   && insns.[i + 1].Dst.Kind = OP_XMM && insns.[i + 1].Dst.Reg = insn.Dst.Reg then
                    let n2 = insns.[i + 1]
                    let n2NextRip = n2.Addr + uint64 n2.Length
                    let vd = insn.Dst.Reg
                    let vs = resolveFpSrc ctx cands candCount n2.Src 4 n2NextRip
                    if n2.Kind = IK_SQRTSS then emitW ctx (fsqrt false vd vs)
                    else emitW ctx (fcvtStoD vd vs)
                    stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                    stats.TotalScalarInsElided <- stats.TotalScalarInsElided + 1
                    i <- i + 2
                    fused <- true

                // ------------------------------------------------------------
                // Fusion 1c: MOVLHPS Vd, Vs; SHUFPS Vd, Vs, 0xE2
                //   Computes [Vs[0], Vd[0], Vs[2], Vs[3]] in 3 INS instead of 6!
                // ------------------------------------------------------------
                if not fused && i + 1 < cnt
                   && insn.Kind = IK_MOVLHPS && insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM && insn.Dst.Reg <> insn.Src.Reg
                   && insns.[i + 1].Kind = IK_SHUFPS && insns.[i + 1].Dst.Kind = OP_XMM && insns.[i + 1].Src.Kind = OP_XMM
                   && insns.[i + 1].Dst.Reg = insn.Dst.Reg && insns.[i + 1].Src.Reg = insn.Src.Reg
                   && insns.[i + 1].Cond = 0xE2 then
                    let vd = insn.Dst.Reg
                    let vs = insn.Src.Reg
                    emitW ctx (insS vd 1 vd 0)
                    emitW ctx (insS vd 0 vs 0)
                    emitW ctx (insD vd 1 vs 1)
                    stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                    i <- i + 2
                    fused <- true

                // ------------------------------------------------------------
                // Fusion 2: MOVAPS Vd, Vs; MULSS/ADDSS/SUBSS/DIVSS Vd, Vx (dead hi96)
                //        -> SINGLE 3-address FMUL/FADD/FSUB/FDIV Sd, Ss, Sx!
                // ------------------------------------------------------------
                if not fused && i + 1 < cnt
                   && insn.Kind = IK_MOVAPS && insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM
                   && (insns.[i + 1].Kind = IK_MULSS || insns.[i + 1].Kind = IK_ADDSS || insns.[i + 1].Kind = IK_SUBSS || insns.[i + 1].Kind = IK_DIVSS)
                   && insns.[i + 1].Dst.Kind = OP_XMM && insns.[i + 1].Dst.Reg = insn.Dst.Reg
                   && (hiArr.[i + 1] &&& (1 <<< insn.Dst.Reg)) = 0 then
                    let n2 = insns.[i + 1]
                    let n2NextRip = n2.Addr + uint64 n2.Length
                    let vd = insn.Dst.Reg
                    let vs1 = insn.Src.Reg
                    let vs2 =
                        if n2.Src.Kind = OP_XMM && n2.Src.Reg = vd then vs1
                        else resolveFpSrc ctx cands candCount n2.Src 4 n2NextRip
                    match n2.Kind with
                    | IK_MULSS -> emitW ctx (fmul false vd vs1 vs2)
                    | IK_ADDSS -> emitW ctx (fadd false vd vs1 vs2)
                    | IK_SUBSS -> emitW ctx (fsub false vd vs1 vs2)
                    | _        -> emitW ctx (fdiv false vd vs1 vs2)
                    stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                    stats.TotalScalarInsElided <- stats.TotalScalarInsElided + 1
                    i <- i + 2
                    fused <- true

                // ------------------------------------------------------------
                // Fusion 2b: MOVSS Vd, [promoted]; MULSS/ADDSS/SUBSS Vd, Vx (dead hi96)
                //         -> SINGLE 3-address FMUL/FADD/FSUB Sd, S_prom, Sx!
                // ------------------------------------------------------------
                if not fused && i + 1 < cnt
                   && insn.Kind = IK_MOVSS && insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM
                   && (insns.[i + 1].Kind = IK_MULSS || insns.[i + 1].Kind = IK_ADDSS || insns.[i + 1].Kind = IK_SUBSS || insns.[i + 1].Kind = IK_DIVSS)
                   && insns.[i + 1].Dst.Kind = OP_XMM && insns.[i + 1].Dst.Reg = insn.Dst.Reg
                   && (hiArr.[i + 1] &&& (1 <<< insn.Dst.Reg)) = 0 then
                    let prom = findPromotedFp cands candCount insn.Src nextRip
                    if prom >= 0 then
                        let n2 = insns.[i + 1]
                        let n2NextRip = n2.Addr + uint64 n2.Length
                        let vd = insn.Dst.Reg
                        let vs2 =
                            if n2.Src.Kind = OP_XMM && n2.Src.Reg = vd then prom
                            else resolveFpSrc ctx cands candCount n2.Src 4 n2NextRip
                        match n2.Kind with
                        | IK_MULSS -> emitW ctx (fmul false vd prom vs2)
                        | IK_ADDSS -> emitW ctx (fadd false vd prom vs2)
                        | IK_SUBSS -> emitW ctx (fsub false vd prom vs2)
                        | _        -> emitW ctx (fdiv false vd prom vs2)
                        stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                        stats.TotalScalarInsElided <- stats.TotalScalarInsElided + 1
                        i <- i + 2
                        fused <- true

                // ------------------------------------------------------------
                // Fusion 3b: ROL/ROR/SHR/SHL r_d, #k; XOR/ADD r_d, r_x (r_d <> r_x, flags dead)
                //         -> SINGLE EOR/ADD r_d, r_x, r_d, ROR/LSR/LSL #k!
                // ------------------------------------------------------------
                if not fused && i + 1 < cnt
                   && (insn.Kind = IK_ROL || insn.Kind = IK_ROR || insn.Kind = IK_SHR || insn.Kind = IK_SHL)
                   && insn.OpSize >= 4 && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_IMM
                   && (insns.[i + 1].Kind = IK_XOR || insns.[i + 1].Kind = IK_ADD)
                   && insns.[i + 1].OpSize = insn.OpSize && insns.[i + 1].Dst.Kind = OP_REG && insns.[i + 1].Src.Kind = OP_REG
                   && insns.[i + 1].Dst.Reg = insn.Dst.Reg && insns.[i + 1].Src.Reg <> insn.Dst.Reg
                   && lf = FL_NONE && lfArr.[i + 1] = FL_NONE then
                    let w = if is64 then 64 else 32
                    let rawCnt = int insn.Src.Disp &&& (w - 1)
                    let shKind, shAmt, canFuse =
                        match insn.Kind with
                        | IK_ROR -> (Shift.ROR, rawCnt, true)
                        | IK_ROL -> (Shift.ROR, (w - rawCnt) &&& (w - 1), true)
                        | IK_SHR -> (Shift.LSR, rawCnt, true)
                        | IK_SHL -> (Shift.LSL, rawCnt, true)
                        | _ -> (Shift.LSL, 0, false)
                    if canFuse && (insns.[i + 1].Kind = IK_XOR || shKind <> Shift.ROR) then
                        let rd = insn.Dst.Reg
                        let rx = insns.[i + 1].Src.Reg
                        if insns.[i + 1].Kind = IK_XOR then
                            emitW ctx (eorRegS is64 rd rx rd shKind shAmt)
                        else
                            emitW ctx (addRegS is64 rd rx rd shKind shAmt)
                        stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                        stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 2
                        i <- i + 2
                        fused <- true

                // ------------------------------------------------------------
                // Fusion 3 (SHA-256 powerhouse!):
                //   MOV r_t, r_s; ROL/ROR/SHR/SHL r_t, #k; XOR/ADD r_d, r_t
                //   (r_t dead after op, flags dead, 32/64-bit)
                //   -> SINGLE EOR/ADD r_d, r_d, r_s, ROR/LSR/LSL #k!
                // ------------------------------------------------------------
                if not fused && i + 2 < cnt
                   && insn.Kind = IK_MOV && insn.OpSize >= 4 && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG
                   && (insns.[i + 1].Kind = IK_ROL || insns.[i + 1].Kind = IK_ROR || insns.[i + 1].Kind = IK_SHR || insns.[i + 1].Kind = IK_SHL)
                   && insns.[i + 1].OpSize = insn.OpSize && insns.[i + 1].Dst.Kind = OP_REG && insns.[i + 1].Dst.Reg = insn.Dst.Reg
                   && insns.[i + 1].Src.Kind = OP_IMM
                   && (insns.[i + 2].Kind = IK_XOR || insns.[i + 2].Kind = IK_ADD)
                   && insns.[i + 2].OpSize = insn.OpSize && insns.[i + 2].Dst.Kind = OP_REG && insns.[i + 2].Src.Kind = OP_REG
                   && lfArr.[i + 1] = FL_NONE && lfArr.[i + 2] = FL_NONE then
                    let rt = insn.Dst.Reg
                    let rs = insn.Src.Reg
                    let i3 = insns.[i + 2]
                    let rd, otherSrc, okDir =
                        if i3.Src.Reg = rt && i3.Dst.Reg <> rt then (i3.Dst.Reg, i3.Dst.Reg, true)
                        elif i3.Dst.Reg = rt && i3.Src.Reg <> rt then (rt, i3.Src.Reg, true)
                        else (-1, -1, false)
                    if okDir && (rd = rt || isGprDeadAfter blockLive bi insns cnt (i + 2) rt) then
                        let w = if is64 then 64 else 32
                        let rawCnt = int insns.[i + 1].Src.Disp &&& (w - 1)
                        let shKind, shAmt, canFuse =
                            match insns.[i + 1].Kind with
                            | IK_ROR -> (Shift.ROR, rawCnt, true)
                            | IK_ROL -> (Shift.ROR, (w - rawCnt) &&& (w - 1), true)
                            | IK_SHR -> (Shift.LSR, rawCnt, true)
                            | IK_SHL -> (Shift.LSL, rawCnt, true)
                            | _ -> (Shift.LSL, 0, false)
                        // Note: ARM64 ADD shifted-reg supports LSL/LSR/ASR (not ROR); EOR supports all 4 including ROR!
                        if canFuse && (i3.Kind = IK_XOR || shKind <> Shift.ROR) then
                            if i3.Kind = IK_XOR then
                                emitW ctx (eorRegS is64 rd otherSrc rs shKind shAmt)
                            else
                                emitW ctx (addRegS is64 rd otherSrc rs shKind shAmt)
                            stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                            stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 2
                            i <- i + 3
                            fused <- true

                // ------------------------------------------------------------
                // Fusion 4 (SHA-256 `(~e) & g`):
                //   MOV r_d, r_s; NOT r_d; AND r_d, r_x (flags dead, r_d <> r_x)
                //   -> SINGLE BIC r_d, r_x, r_s!
                // ------------------------------------------------------------
                if not fused && i + 2 < cnt
                   && insn.Kind = IK_MOV && insn.OpSize >= 4 && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG
                   && insns.[i + 1].Kind = IK_NOT && insns.[i + 1].OpSize = insn.OpSize && insns.[i + 1].Dst.Kind = OP_REG && insns.[i + 1].Dst.Reg = insn.Dst.Reg
                   && insns.[i + 2].Kind = IK_AND && insns.[i + 2].OpSize = insn.OpSize && insns.[i + 2].Dst.Kind = OP_REG && insns.[i + 2].Dst.Reg = insn.Dst.Reg
                   && insns.[i + 2].Src.Kind = OP_REG && insns.[i + 2].Src.Reg <> insn.Dst.Reg
                   && lfArr.[i + 2] = FL_NONE then
                    emitW ctx (bicReg is64 insn.Dst.Reg insns.[i + 2].Src.Reg insn.Src.Reg)
                    stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                    stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 1
                    i <- i + 3
                    fused <- true

                // ------------------------------------------------------------
                // Fusion 5: IMUL r_t, r_a, r_b; ADD r_d, r_t -> MADD r_d, r_a, r_b, r_d
                // ------------------------------------------------------------
                if not fused && i + 1 < cnt
                   && (insn.Kind = IK_IMUL2 || insn.Kind = IK_IMUL3) && insn.OpSize >= 4 && insn.Dst.Kind = OP_REG
                   && insns.[i + 1].Kind = IK_ADD && insns.[i + 1].OpSize = insn.OpSize
                   && insns.[i + 1].Dst.Kind = OP_REG && insns.[i + 1].Src.Kind = OP_REG
                   && insns.[i + 1].Src.Reg = insn.Dst.Reg && insns.[i + 1].Dst.Reg <> insn.Dst.Reg
                   && lf = FL_NONE && lfArr.[i + 1] = FL_NONE
                   && isGprDeadAfter blockLive bi insns cnt (i + 1) insn.Dst.Reg then
                    let rd = insns.[i + 1].Dst.Reg
                    if insn.Kind = IK_IMUL2 then
                        let s = emitReadOpT2 ctx cands candCount insn.Src T2_SCR0 nextRip
                        emitW ctx (madd is64 rd insn.Dst.Reg s rd)
                    else
                        let s1 = emitReadOpT2 ctx cands candCount insn.Src T2_SCR0 nextRip
                        let s2 = emitReadOpT2 ctx cands candCount insn.Src2 T2_SCR1 nextRip
                        emitW ctx (madd is64 rd s1 s2 rd)
                    stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                    stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 2
                    i <- i + 2
                    fused <- true

                // ------------------------------------------------------------
                // Fusion 6: MOV r_d, r_s; ROL/ROR/SHL/SHR r_d, #k (flags dead)
                //        -> SINGLE 3-address ROR/LSL/LSR r_d, r_s, #k!
                // ------------------------------------------------------------
                if not fused && i + 1 < cnt
                   && insn.Kind = IK_MOV && insn.OpSize >= 4 && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG
                   && (insns.[i + 1].Kind = IK_ROL || insns.[i + 1].Kind = IK_ROR || insns.[i + 1].Kind = IK_SHL || insns.[i + 1].Kind = IK_SHR || insns.[i + 1].Kind = IK_SAR)
                   && insns.[i + 1].OpSize = insn.OpSize && insns.[i + 1].Dst.Kind = OP_REG && insns.[i + 1].Dst.Reg = insn.Dst.Reg
                   && insns.[i + 1].Src.Kind = OP_IMM && lfArr.[i + 1] = FL_NONE then
                    let w = if is64 then 64 else 32
                    let sh = int insns.[i + 1].Src.Disp &&& (w - 1)
                    if sh > 0 then
                        match insns.[i + 1].Kind with
                        | IK_ROL -> emitW ctx (rorImm is64 insn.Dst.Reg insn.Src.Reg (w - sh))
                        | IK_ROR -> emitW ctx (rorImm is64 insn.Dst.Reg insn.Src.Reg sh)
                        | IK_SHL -> emitW ctx (lslImm is64 insn.Dst.Reg insn.Src.Reg sh)
                        | IK_SHR -> emitW ctx (lsrImm is64 insn.Dst.Reg insn.Src.Reg sh)
                        | _      -> emitW ctx (asrImm is64 insn.Dst.Reg insn.Src.Reg sh)
                        stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                        stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 1
                        i <- i + 2
                        fused <- true

                // ------------------------------------------------------------
                // Fusion 7: MOV r_d, r_s; ADD/SUB/AND/OR/XOR r_d, r_x (r_d <> r_x, flags dead)
                //        -> SINGLE 3-address ADD/SUB/AND/ORR/EOR r_d, r_s, r_x!
                // ------------------------------------------------------------
                if not fused && i + 1 < cnt
                   && insn.Kind = IK_MOV && insn.OpSize >= 4 && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG
                   && (insns.[i + 1].Kind = IK_ADD || insns.[i + 1].Kind = IK_SUB || insns.[i + 1].Kind = IK_AND || insns.[i + 1].Kind = IK_OR || insns.[i + 1].Kind = IK_XOR)
                   && insns.[i + 1].OpSize = insn.OpSize && insns.[i + 1].Dst.Kind = OP_REG && insns.[i + 1].Dst.Reg = insn.Dst.Reg
                   && insns.[i + 1].Src.Kind = OP_REG && insns.[i + 1].Src.Reg <> insn.Dst.Reg
                   && lfArr.[i + 1] = FL_NONE then
                    let rd = insn.Dst.Reg
                    let rs = insn.Src.Reg
                    let rx = insns.[i + 1].Src.Reg
                    match insns.[i + 1].Kind with
                    | IK_ADD -> emitW ctx (addReg is64 rd rs rx)
                    | IK_SUB -> emitW ctx (subReg is64 rd rs rx)
                    | IK_AND -> emitW ctx (andReg is64 rd rs rx)
                    | IK_OR  -> emitW ctx (orrReg is64 rd rs rx)
                    | _      -> emitW ctx (eorReg is64 rd rs rx)
                    stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                    stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 1
                    i <- i + 2
                    fused <- true

                // ------------------------------------------------------------
                // Fusion 8: TEST r8/r32/r64, #(1<<b); JE/JNE target -> TBZ/TBNZ!
                // ------------------------------------------------------------
                if not fused && i + 1 < cnt
                   && insn.Kind = IK_TEST && insn.Dst.Kind = OP_REG && insn.Dst.Reg < REG_AH
                   && insn.Src.Kind = OP_IMM && insns.[i + 1].Kind = IK_JCC_REL
                   && (insns.[i + 1].Cond = CC_E || insns.[i + 1].Cond = CC_NE)
                   && lfArr.[i + 1] = FL_NONE then
                    let bit = singleBitIndex insn.Src.Disp
                    let maxBit = insn.OpSize * 8
                    if bit >= 0 && bit < maxBit then
                        let jcc = insns.[i + 1]
                        let jccNext = jcc.Addr + uint64 jcc.Length
                        let targetPc = uint64 (int64 jccNext + jcc.Dst.Disp)
                        let tgtBi = findBlockByPc blockPcs region.BlockCount targetPc
                        if tgtBi >= 0 then
                            let pos = ctx.Pos
                            emitW ctx (if jcc.Cond = CC_E then tbz insn.Dst.Reg bit 0 else tbnz insn.Dst.Reg bit 0)
                            intPatches.[intPatchCount] <- { Pos = pos; TargetBlock = tgtBi }
                            intPatchCount <- intPatchCount + 1
                            intPatchCount <- emitJumpToPc ctx region blockPcs intPatches intPatchCount jccNext
                            stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                            i <- i + 2
                            fused <- true

                // ------------------------------------------------------------
                // Fusion 9: TEST r, r / CMP r, #0; JE/JNE target -> CBZ/CBNZ!
                // ------------------------------------------------------------
                if not fused && i + 1 < cnt
                   && insn.OpSize >= 4 && insn.Dst.Kind = OP_REG
                   && ((insn.Kind = IK_TEST && insn.Src.Kind = OP_REG && insn.Src.Reg = insn.Dst.Reg) ||
                       (insn.Kind = IK_CMP && insn.Src.Kind = OP_IMM && insn.Src.Disp = 0L))
                   && insns.[i + 1].Kind = IK_JCC_REL
                   && (insns.[i + 1].Cond = CC_E || insns.[i + 1].Cond = CC_NE)
                   && lfArr.[i + 1] = FL_NONE then
                    let jcc = insns.[i + 1]
                    let jccNext = jcc.Addr + uint64 jcc.Length
                    let targetPc = uint64 (int64 jccNext + jcc.Dst.Disp)
                    let tgtBi = findBlockByPc blockPcs region.BlockCount targetPc
                    if tgtBi >= 0 then
                        let pos = ctx.Pos
                        emitW ctx (if jcc.Cond = CC_E then cbz is64 insn.Dst.Reg 0 else cbnz is64 insn.Dst.Reg 0)
                        intPatches.[intPatchCount] <- { Pos = pos; TargetBlock = tgtBi }
                        intPatchCount <- intPatchCount + 1
                        intPatchCount <- emitJumpToPc ctx region blockPcs intPatches intPatchCount jccNext
                        stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                        i <- i + 2
                        fused <- true

                // ------------------------------------------------------------
                // Standard Tier-2 Instruction Emission (with LICM, Dead-Flag, & Dead-High-Lane!)
                // ------------------------------------------------------------
                if not fused then
                    match insn.Kind with
                    | IK_NOP -> ()

                    | IK_MOV ->
                        if insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_IMM then
                            if insn.Dst.Size = 8 then emitMovImm64 ctx insn.Dst.Reg (uint64 insn.Src.Disp)
                            else emitMovImm32 ctx insn.Dst.Reg (uint32 insn.Src.Disp)
                        elif insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_MEM then
                            emitLoadMemT2 ctx cands candCount insn.Dst.Reg insn.Src insn.Dst.Size false nextRip
                        elif insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_REG then
                            if insn.Dst.Reg <> insn.Src.Reg || insn.Dst.Size = 4 then
                                emitW ctx (movReg (insn.Dst.Size = 8) insn.Dst.Reg insn.Src.Reg)
                        else
                            let s = emitReadOpT2 ctx cands candCount insn.Src T2_SCR0 nextRip
                            emitWriteOpT2 ctx cands candCount insn.Dst s nextRip

                    | IK_MOVZX ->
                        let d = insn.Dst.Reg
                        if insn.Src.Kind = OP_MEM then emitLoadMemT2 ctx cands candCount d insn.Src insn.Src.Size false nextRip
                        else
                            let s = emitReadOpT2 ctx cands candCount insn.Src T2_SCR0 nextRip
                            if insn.Dst.Size = 2 then emitW ctx (bfi true d s 0 16)
                            elif s <> d then emitW ctx (movReg false d s)

                    | IK_MOVSX ->
                        let d = insn.Dst.Reg
                        if insn.Src.Kind = OP_MEM then
                            emitLoadMemT2 ctx cands candCount d insn.Src insn.Src.Size true nextRip
                            if insn.Dst.Size = 4 then emitW ctx (uxtw d d)
                            elif insn.Dst.Size = 2 then emitW ctx (bfi true d d 0 16)
                        else
                            let s = emitReadOpT2 ctx cands candCount insn.Src T2_SCR0 nextRip
                            let to64 = insn.Dst.Size = 8
                            if insn.Src.Size = 1 then emitW ctx (sxtb to64 d s)
                            elif insn.Src.Size = 2 then emitW ctx (sxth to64 d s)
                            else emitW ctx (sxtw d s)

                    | IK_LEA ->
                        let d = insn.Dst.Reg
                        emitAddrT2 ctx d insn.Src nextRip
                        if insn.Dst.Size = 4 then emitW ctx (uxtw d d)

                    | IK_PUSH ->
                        let s = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                        emitW ctx (ldstPre LdSt.Store 8 s REG_RSP (-8))

                    | IK_POP ->
                        if insn.Dst.Kind = OP_REG then emitW ctx (ldstPost LdSt.Load 8 insn.Dst.Reg REG_RSP 8)
                        else
                            emitW ctx (ldstPost LdSt.Load 8 T2_SCR0 REG_RSP 8)
                            emitStoreMemT2 ctx cands candCount T2_SCR0 insn.Dst 8 nextRip

                    | IK_XCHG ->
                        if not (insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG && insn.Dst.Reg = insn.Src.Reg) then
                            let a = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                            let b = emitReadOpT2 ctx cands candCount insn.Src T2_SCR1 nextRip
                            emitW ctx (movReg true T2_SCR2 a)
                            emitWriteOpT2 ctx cands candCount insn.Dst b nextRip
                            emitWriteOpT2 ctx cands candCount insn.Src T2_SCR2 nextRip

                    | IK_BSWAP -> emitW ctx (rev is64 insn.Dst.Reg insn.Dst.Reg)
                    | IK_CDQE  -> emitW ctx (sxtw REG_RAX REG_RAX)
                    | IK_CWDE  -> emitW ctx (sxth false REG_RAX REG_RAX)
                    | IK_CDQ   -> emitW ctx (asrImm false REG_RDX REG_RAX 31)
                    | IK_CQO   -> emitW ctx (asrImm true REG_RDX REG_RAX 63)

                    | IK_ADD | IK_SUB ->
                        let isAdd = insn.Kind = IK_ADD
                        if not flagsLive then stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 1
                        if insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_IMM && insn.Src.Disp >= 0L && insn.Src.Disp <= 4095L then
                            let r = insn.Dst.Reg
                            let imm = int insn.Src.Disp
                            if isAdd then
                                emitW ctx (if flagsLive then addsImm is64 r r imm else addImm is64 r r imm)
                                if cfLive then emitInvertCarryT2 ctx
                            else
                                emitW ctx (if flagsLive then subsImm is64 r r imm else subImm is64 r r imm)
                        elif insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_IMM && insn.Src.Disp < 0L && (-insn.Src.Disp) <= 4095L && not flagsLive then
                            let r = insn.Dst.Reg
                            let imm = int (-insn.Src.Disp)
                            emitW ctx (if isAdd then subImm is64 r r imm else addImm is64 r r imm)
                        elif insn.OpSize >= 4 then
                            let lhs = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                            let rhs = emitReadOpT2 ctx cands candCount insn.Src T2_SCR1 nextRip
                            let outR = if insn.Dst.Kind = OP_REG then insn.Dst.Reg else T2_SCR0
                            if isAdd then
                                emitW ctx (if flagsLive then addsReg is64 outR lhs rhs else addReg is64 outR lhs rhs)
                                if cfLive then emitInvertCarryT2 ctx
                            else
                                emitW ctx (if flagsLive then subsReg is64 outR lhs rhs else subReg is64 outR lhs rhs)
                            if insn.Dst.Kind = OP_MEM then emitWriteOpT2 ctx cands candCount insn.Dst outR nextRip
                        else
                            let sh = if insn.OpSize = 1 then 24 else 16
                            let lhs = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                            let rhs = emitReadOpT2 ctx cands candCount insn.Src T2_SCR1 nextRip
                            if flagsLive then
                                emitW ctx (lslImm false T2_SCR0 lhs sh)
                                emitW ctx (lslImm false T2_SCR1 rhs sh)
                                if isAdd then
                                    emitW ctx (addsReg false T2_SCR0 T2_SCR0 T2_SCR1)
                                    if cfLive then emitInvertCarryT2 ctx
                                else
                                    emitW ctx (subsReg false T2_SCR0 T2_SCR0 T2_SCR1)
                                emitW ctx (lsrImm false T2_SCR0 T2_SCR0 sh)
                            else
                                emitW ctx (if isAdd then addReg false T2_SCR0 lhs rhs else subReg false T2_SCR0 lhs rhs)
                            emitWriteOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip

                    | IK_ADC | IK_SBB ->
                        if not flagsLive then stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 1
                        let lhs = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                        let rhs = emitReadOpT2 ctx cands candCount insn.Src T2_SCR1 nextRip
                        let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else T2_SCR0
                        if insn.Kind = IK_SBB then
                            emitW ctx (if flagsLive then sbcs is64 outR lhs rhs else sbc is64 outR lhs rhs)
                        else
                            emitInvertCarryT2 ctx
                            emitW ctx (if flagsLive then adcs is64 outR lhs rhs else adc is64 outR lhs rhs)
                            if cfLive then emitInvertCarryT2 ctx
                        if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then emitWriteOpT2 ctx cands candCount insn.Dst outR nextRip

                    | IK_INC | IK_DEC ->
                        let isInc = insn.Kind = IK_INC
                        if not flagsLive then stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 1
                        if cfLive then emitW ctx (mrsNzcv T2_SCR2)
                        if insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 then
                            let r = insn.Dst.Reg
                            if isInc then emitW ctx (if flagsLive then addsImm is64 r r 1 else addImm is64 r r 1)
                            else emitW ctx (if flagsLive then subsImm is64 r r 1 else subImm is64 r r 1)
                        else
                            let lhs = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                            if flagsLive && insn.OpSize < 4 then
                                let sh = if insn.OpSize = 1 then 24 else 16
                                emitW ctx (lslImm false T2_SCR0 lhs sh)
                                emitMovImm32 ctx T2_SCR1 (1u <<< sh)
                                emitW ctx (if isInc then addsReg false T2_SCR0 T2_SCR0 T2_SCR1 else subsReg false T2_SCR0 T2_SCR0 T2_SCR1)
                                emitW ctx (lsrImm false T2_SCR0 T2_SCR0 sh)
                            else
                                emitW ctx (if isInc then (if flagsLive then addsImm is64 T2_SCR0 lhs 1 else addImm is64 T2_SCR0 lhs 1)
                                           else (if flagsLive then subsImm is64 T2_SCR0 lhs 1 else subImm is64 T2_SCR0 lhs 1))
                            emitWriteOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                        if cfLive then
                            emitW ctx (mrsNzcv T2_SCR1)
                            emitW ctx (andImm true T2_SCR2 T2_SCR2 (1UL <<< 29))
                            emitW ctx (andImm true T2_SCR1 T2_SCR1 (~~~(1UL <<< 29)))
                            emitW ctx (orrReg true T2_SCR1 T2_SCR1 T2_SCR2)
                            emitW ctx (msrNzcv T2_SCR1)

                    | IK_AND | IK_OR | IK_XOR ->
                        if not flagsLive then stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 1
                        if insn.Kind = IK_XOR && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG && insn.Dst.Reg = insn.Src.Reg && insn.OpSize >= 4 then
                            emitW ctx (movz is64 insn.Dst.Reg 0 0)
                            if flagsLive then emitW ctx (cmpImm is64 insn.Dst.Reg 0)
                        elif insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_IMM && tryEncodeBitmask is64 (uint64 insn.Src.Disp) |> Option.isSome then
                            let r = insn.Dst.Reg
                            let v = uint64 insn.Src.Disp
                            match insn.Kind with
                            | IK_AND ->
                                if flagsLive && not cfLive then emitW ctx (andsImm is64 r r v)
                                else emitW ctx (andImm is64 r r v); if flagsLive then emitW ctx (cmpImm is64 r 0)
                            | IK_OR -> emitW ctx (orrImm is64 r r v); if flagsLive then emitW ctx (cmpImm is64 r 0)
                            | _     -> emitW ctx (eorImm is64 r r v); if flagsLive then emitW ctx (cmpImm is64 r 0)
                        else
                            let lhs = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                            let rhs = emitReadOpT2 ctx cands candCount insn.Src T2_SCR1 nextRip
                            let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else T2_SCR0
                            match insn.Kind with
                            | IK_AND ->
                                if flagsLive && not cfLive && insn.OpSize >= 4 then emitW ctx (andsReg is64 outR lhs rhs)
                                else emitW ctx (andReg is64 outR lhs rhs)
                            | IK_OR  -> emitW ctx (orrReg is64 outR lhs rhs)
                            | _      -> emitW ctx (eorReg is64 outR lhs rhs)
                            if flagsLive && not (insn.Kind = IK_AND && not cfLive && insn.OpSize >= 4) then
                                if insn.OpSize < 4 then
                                    let sh = if insn.OpSize = 1 then 24 else 16
                                    emitW ctx (lslImm false T2_SCR1 outR sh)
                                    emitW ctx (cmpImm false T2_SCR1 0)
                                else emitW ctx (cmpImm is64 outR 0)
                            if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then emitWriteOpT2 ctx cands candCount insn.Dst outR nextRip

                    | IK_NOT ->
                        let v = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                        let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else T2_SCR0
                        emitW ctx (mvnReg is64 outR v)
                        if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then emitWriteOpT2 ctx cands candCount insn.Dst outR nextRip

                    | IK_NEG ->
                        if not flagsLive then stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 1
                        let v = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                        let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else T2_SCR0
                        if insn.OpSize >= 4 then emitW ctx (if flagsLive then negsReg is64 outR v else negReg is64 outR v)
                        else
                            let sh = if insn.OpSize = 1 then 24 else 16
                            emitW ctx (lslImm false T2_SCR0 v sh)
                            emitW ctx (if flagsLive then negsReg false T2_SCR0 T2_SCR0 else negReg false T2_SCR0 T2_SCR0)
                            emitW ctx (lsrImm false T2_SCR0 T2_SCR0 sh)
                        if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then emitWriteOpT2 ctx cands candCount insn.Dst outR nextRip

                    | IK_CMP ->
                        if insn.OpSize >= 4 && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_IMM && insn.Src.Disp >= 0L && insn.Src.Disp <= 4095L then
                            emitW ctx (cmpImm is64 insn.Dst.Reg (int insn.Src.Disp))
                        elif insn.OpSize >= 4 && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG then
                            emitW ctx (cmpReg is64 insn.Dst.Reg insn.Src.Reg)
                        else
                            let lhs = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                            let rhs = emitReadOpT2 ctx cands candCount insn.Src T2_SCR1 nextRip
                            if insn.OpSize >= 4 then emitW ctx (cmpReg is64 lhs rhs)
                            else
                                let sh = if insn.OpSize = 1 then 24 else 16
                                emitW ctx (lslImm false T2_SCR0 lhs sh)
                                emitW ctx (lslImm false T2_SCR1 rhs sh)
                                emitW ctx (cmpReg false T2_SCR0 T2_SCR1)

                    | IK_TEST ->
                        // Fast ZF-only 8-bit `test r8, imm8` -> SINGLE `TST Wreg, #imm8` (1 insn instead of 5!)
                        if insn.OpSize = 1 && zoArr.[i] && insn.Dst.Kind = OP_REG && insn.Dst.Reg < REG_AH
                           && insn.Src.Kind = OP_IMM && (insn.Src.Disp &&& 0xFFL) > 0L
                           && tryEncodeBitmask false (uint64 (insn.Src.Disp &&& 0xFFL)) |> Option.isSome then
                            emitW ctx (tstImm false insn.Dst.Reg (uint64 (insn.Src.Disp &&& 0xFFL)))
                            stats.TotalFusionsApplied <- stats.TotalFusionsApplied + 1
                        else
                            let lhs = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                            let rhs = emitReadOpT2 ctx cands candCount insn.Src T2_SCR1 nextRip
                            if insn.OpSize >= 4 then
                                if not cfLive then emitW ctx (tstReg is64 lhs rhs)
                                else emitW ctx (andReg is64 T2_SCR0 lhs rhs); emitW ctx (cmpImm is64 T2_SCR0 0)
                            else
                                let sh = if insn.OpSize = 1 then 24 else 16
                                emitW ctx (andReg false T2_SCR0 lhs rhs)
                                emitW ctx (lslImm false T2_SCR0 T2_SCR0 sh)
                                emitW ctx (cmpImm false T2_SCR0 0)

                    | IK_SHL | IK_SHR | IK_SAR | IK_ROL | IK_ROR ->
                        if not flagsLive then stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 1
                        let lhs = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                        let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else T2_SCR0
                        let w = if is64 then 64 else 32
                        if insn.Src.Kind = OP_IMM then
                            let c = int insn.Src.Disp &&& (w - 1)
                            if c = 0 then
                                if outR <> lhs then emitW ctx (movReg is64 outR lhs)
                            else
                                match insn.Kind with
                                | IK_SHL -> emitW ctx (lslImm is64 outR lhs c)
                                | IK_SHR -> emitW ctx (lsrImm is64 outR lhs c)
                                | IK_SAR ->
                                    if insn.OpSize = 1 then emitW ctx (sxtb false T2_SCR1 lhs); emitW ctx (asrImm false outR T2_SCR1 c)
                                    elif insn.OpSize = 2 then emitW ctx (sxth false T2_SCR1 lhs); emitW ctx (asrImm false outR T2_SCR1 c)
                                    else emitW ctx (asrImm is64 outR lhs c)
                                | IK_ROR -> emitW ctx (rorImm is64 outR lhs c)
                                | _      -> emitW ctx (rorImm is64 outR lhs (w - c))
                        else
                            match insn.Kind with
                            | IK_SHL -> emitW ctx (lslv is64 outR lhs REG_RCX)
                            | IK_SHR -> emitW ctx (lsrv is64 outR lhs REG_RCX)
                            | IK_SAR -> emitW ctx (asrv is64 outR lhs REG_RCX)
                            | IK_ROR -> emitW ctx (rorv is64 outR lhs REG_RCX)
                            | _      -> emitW ctx (negReg is64 T2_SCR1 REG_RCX); emitW ctx (rorv is64 outR lhs T2_SCR1)
                        if flagsLive && insn.Kind <> IK_ROL && insn.Kind <> IK_ROR then
                            if insn.OpSize < 4 then
                                let sh = if insn.OpSize = 1 then 24 else 16
                                emitW ctx (lslImm false T2_SCR1 outR sh)
                                emitW ctx (cmpImm false T2_SCR1 0)
                            else emitW ctx (cmpImm is64 outR 0)
                        if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then emitWriteOpT2 ctx cands candCount insn.Dst outR nextRip

                    | IK_IMUL2 ->
                        if not flagsLive then stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 1
                        let s = emitReadOpT2 ctx cands candCount insn.Src T2_SCR0 nextRip
                        emitW ctx (mul is64 insn.Dst.Reg insn.Dst.Reg s)

                    | IK_IMUL3 ->
                        if not flagsLive then stats.TotalCrossBlockFlagsElided <- stats.TotalCrossBlockFlagsElided + 1
                        let s1 = emitReadOpT2 ctx cands candCount insn.Src T2_SCR0 nextRip
                        let s2 = emitReadOpT2 ctx cands candCount insn.Src2 T2_SCR1 nextRip
                        emitW ctx (mul is64 insn.Dst.Reg s1 s2)

                    | IK_IMUL1 ->
                        let s = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                        if is64 then
                            emitW ctx (smulh T2_SCR1 REG_RAX s)
                            emitW ctx (mul true REG_RAX REG_RAX s)
                            emitW ctx (movReg true REG_RDX T2_SCR1)
                        else
                            emitW ctx (smull T2_SCR1 REG_RAX s)
                            emitW ctx (uxtw REG_RAX T2_SCR1)
                            emitW ctx (lsrImm true REG_RDX T2_SCR1 32)

                    | IK_MUL ->
                        let s = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                        if is64 then
                            emitW ctx (umulh T2_SCR1 REG_RAX s)
                            emitW ctx (mul true REG_RAX REG_RAX s)
                            emitW ctx (movReg true REG_RDX T2_SCR1)
                        else
                            emitW ctx (umull T2_SCR1 REG_RAX s)
                            emitW ctx (uxtw REG_RAX T2_SCR1)
                            emitW ctx (lsrImm true REG_RDX T2_SCR1 32)

                    | IK_IDIV ->
                        let dv = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                        if is64 then
                            emitW ctx (sdiv true T2_SCR1 REG_RAX dv)
                            emitW ctx (msub true REG_RDX T2_SCR1 dv REG_RAX)
                            emitW ctx (movReg true REG_RAX T2_SCR1)
                        else
                            emitW ctx (uxtw T2_SCR1 REG_RAX)
                            emitW ctx (orrRegS true T2_SCR1 T2_SCR1 REG_RDX Shift.LSL 32)
                            emitW ctx (sxtw T2_SCR2 dv)
                            emitW ctx (sdiv true T2_SCR0 T2_SCR1 T2_SCR2)
                            emitW ctx (msub true T2_SCR2 T2_SCR0 T2_SCR2 T2_SCR1)
                            emitW ctx (uxtw REG_RAX T2_SCR0)
                            emitW ctx (uxtw REG_RDX T2_SCR2)

                    | IK_DIV ->
                        let dv = emitReadOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip
                        if is64 then
                            emitW ctx (udiv true T2_SCR1 REG_RAX dv)
                            emitW ctx (msub true REG_RDX T2_SCR1 dv REG_RAX)
                            emitW ctx (movReg true REG_RAX T2_SCR1)
                        else
                            emitW ctx (uxtw T2_SCR1 REG_RAX)
                            emitW ctx (orrRegS true T2_SCR1 T2_SCR1 REG_RDX Shift.LSL 32)
                            emitW ctx (uxtw T2_SCR2 dv)
                            emitW ctx (udiv true T2_SCR0 T2_SCR1 T2_SCR2)
                            emitW ctx (msub true T2_SCR2 T2_SCR0 T2_SCR2 T2_SCR1)
                            emitW ctx (uxtw REG_RAX T2_SCR0)
                            emitW ctx (uxtw REG_RDX T2_SCR2)

                    | IK_CMOVCC ->
                        let cond = x86CondToArm64 insn.Cond
                        let s = emitReadOpT2 ctx cands candCount insn.Src T2_SCR0 nextRip
                        emitW ctx (csel is64 insn.Dst.Reg s insn.Dst.Reg cond)

                    | IK_SETCC ->
                        emitW ctx (cset false T2_SCR0 (x86CondToArm64 insn.Cond))
                        emitWriteOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip

                    | IK_JMP_REL ->
                        let tgt = uint64 (int64 nextRip + insn.Dst.Disp)
                        intPatchCount <- emitJumpToPc ctx region blockPcs intPatches intPatchCount tgt

                    | IK_JCC_REL ->
                        let tgt = uint64 (int64 nextRip + insn.Dst.Disp)
                        let armCond = x86CondToArm64 insn.Cond
                        let tgtBi = findBlockByPc blockPcs region.BlockCount tgt
                        if tgtBi >= 0 then
                            let pos = ctx.Pos
                            emitW ctx (bcond armCond 0)
                            intPatches.[intPatchCount] <- { Pos = pos; TargetBlock = tgtBi }
                            intPatchCount <- intPatchCount + 1
                            intPatchCount <- emitJumpToPc ctx region blockPcs intPatches intPatchCount nextRip
                        else
                            let bInvPos = ctx.Pos
                            emitW ctx (bcond (Cond.invert armCond) 0)
                            intPatchCount <- emitJumpToPc ctx region blockPcs intPatches intPatchCount tgt
                            let fallPos = ctx.Pos
                            patchPcRel ctx.Code bInvPos (fallPos - bInvPos)
                            intPatchCount <- emitJumpToPc ctx region blockPcs intPatches intPatchCount nextRip

                    | IK_CALL_REL ->
                        let tgt = uint64 (int64 nextRip + insn.Dst.Disp)
                        emitMovImm64 ctx SCR0 nextRip
                        emitW ctx (ldstPre LdSt.Store 8 SCR0 REG_RSP (-8))
                        intPatchCount <- emitJumpToPc ctx region blockPcs intPatches intPatchCount tgt

                    | IK_CALL_RM ->
                        let targetR = emitReadOpT2 ctx cands candCount insn.Dst SCR0 nextRip
                        if targetR <> SCR0 then emitW ctx (movReg true SCR0 targetR)
                        emitMovImm64 ctx SCR1 nextRip
                        emitW ctx (ldstPre LdSt.Store 8 SCR1 REG_RSP (-8))
                        emitIndirectDispatch ctx

                    | IK_JMP_RM ->
                        let targetR = emitReadOpT2 ctx cands candCount insn.Dst SCR0 nextRip
                        if targetR <> SCR0 then emitW ctx (movReg true SCR0 targetR)
                        emitIndirectDispatch ctx

                    | IK_RET ->
                        let imm16 = int insn.Dst.Disp
                        emitW ctx (ldstPost LdSt.Load 8 SCR0 REG_RSP 8)
                        if imm16 > 0 then emitW ctx (addImm true REG_RSP REG_RSP imm16)
                        emitIndirectDispatch ctx

                    // --------------------------------------------------------
                    // SSE / SSE2 with Promoted Constants & Dead-High-Lane Optimization!
                    // --------------------------------------------------------
                    | IK_MOVSS ->
                        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then
                            if (hiArr.[i] &&& (1 <<< insn.Dst.Reg)) = 0 then
                                emitW ctx (fmovReg false insn.Dst.Reg insn.Src.Reg)
                                stats.TotalScalarInsElided <- stats.TotalScalarInsElided + 1
                            else
                                emitW ctx (insS insn.Dst.Reg 0 insn.Src.Reg 0)
                        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
                            let prom = findPromotedFp cands candCount insn.Src nextRip
                            if prom >= 0 then emitW ctx (fmovReg false insn.Dst.Reg prom)
                            else emitLoadFpMemT2 ctx cands candCount insn.Dst.Reg insn.Src 4 nextRip
                        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
                            emitStoreFpMemT2 ctx cands candCount insn.Src.Reg insn.Dst 4 nextRip

                    | IK_MOVSD ->
                        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then
                            emitW ctx (insD insn.Dst.Reg 0 insn.Src.Reg 0)
                        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
                            let prom = findPromotedFp cands candCount insn.Src nextRip
                            if prom >= 0 then emitW ctx (fmovReg true insn.Dst.Reg prom)
                            else emitLoadFpMemT2 ctx cands candCount insn.Dst.Reg insn.Src 8 nextRip
                        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
                            emitStoreFpMemT2 ctx cands candCount insn.Src.Reg insn.Dst 8 nextRip

                    | IK_MOVAPS ->
                        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then
                            if insn.Dst.Reg <> insn.Src.Reg then emitW ctx (movV16 insn.Dst.Reg insn.Src.Reg)
                        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
                            let prom = findPromotedFp cands candCount insn.Src nextRip
                            if prom >= 0 then emitW ctx (movV16 insn.Dst.Reg prom)
                            else emitLoadFpMemT2 ctx cands candCount insn.Dst.Reg insn.Src 16 nextRip
                        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
                            emitStoreFpMemT2 ctx cands candCount insn.Src.Reg insn.Dst 16 nextRip

                    | IK_MOVD ->
                        if insn.Dst.Kind = OP_XMM then
                            let s = emitReadOpT2 ctx cands candCount insn.Src T2_SCR0 nextRip
                            emitW ctx (fmovToFp false insn.Dst.Reg s)
                        else
                            emitW ctx (fmovFromFp false T2_SCR0 insn.Src.Reg)
                            emitWriteOpT2 ctx cands candCount insn.Dst T2_SCR0 nextRip

                    | IK_MOVQ ->
                        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then emitW ctx (fmovReg true insn.Dst.Reg insn.Src.Reg)
                        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
                            let prom = findPromotedFp cands candCount insn.Src nextRip
                            if prom >= 0 then emitW ctx (fmovReg true insn.Dst.Reg prom)
                            else emitLoadFpMemT2 ctx cands candCount insn.Dst.Reg insn.Src 8 nextRip
                        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_REG then emitW ctx (fmovToFp true insn.Dst.Reg insn.Src.Reg)
                        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then emitStoreFpMemT2 ctx cands candCount insn.Src.Reg insn.Dst 8 nextRip
                        elif insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_XMM then emitW ctx (fmovFromFp true insn.Dst.Reg insn.Src.Reg)

                    | IK_MOVLPS ->
                        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
                            let vs = resolveFpSrc ctx cands candCount insn.Src 8 nextRip
                            emitW ctx (insD insn.Dst.Reg 0 vs 0)
                        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
                            emitStoreFpMemT2 ctx cands candCount insn.Src.Reg insn.Dst 8 nextRip

                    | IK_MOVHPS ->
                        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
                            let vs = resolveFpSrc ctx cands candCount insn.Src 8 nextRip
                            emitW ctx (insD insn.Dst.Reg 1 vs 0)
                        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
                            emitW ctx (insD T2_VSCR0 0 insn.Src.Reg 1)
                            emitStoreFpMemT2 ctx cands candCount T2_VSCR0 insn.Dst 8 nextRip

                    | IK_MOVLHPS -> emitW ctx (insD insn.Dst.Reg 1 insn.Src.Reg 0)
                    | IK_MOVHLPS -> emitW ctx (insD insn.Dst.Reg 0 insn.Src.Reg 1)

                    | IK_ADDSS | IK_SUBSS | IK_MULSS | IK_DIVSS | IK_MINSS | IK_MAXSS | IK_SQRTSS ->
                        let vd = insn.Dst.Reg
                        let vs = resolveFpSrc ctx cands candCount insn.Src 4 nextRip
                        let hiDead = (hiArr.[i] &&& (1 <<< vd)) = 0
                        let outV = if hiDead then vd else T2_VSCR0
                        match insn.Kind with
                        | IK_ADDSS -> emitW ctx (fadd false outV vd vs)
                        | IK_SUBSS -> emitW ctx (fsub false outV vd vs)
                        | IK_MULSS -> emitW ctx (fmul false outV vd vs)
                        | IK_DIVSS -> emitW ctx (fdiv false outV vd vs)
                        | IK_MINSS -> emitW ctx (fmin false outV vd vs)
                        | IK_MAXSS -> emitW ctx (fmax false outV vd vs)
                        | _        -> emitW ctx (fsqrt false outV vs)
                        if hiDead then stats.TotalScalarInsElided <- stats.TotalScalarInsElided + 1
                        else emitW ctx (insS vd 0 T2_VSCR0 0)

                    | IK_ADDSD | IK_SUBSD | IK_MULSD | IK_DIVSD | IK_MINSD | IK_MAXSD | IK_SQRTSD ->
                        let vd = insn.Dst.Reg
                        let vs = resolveFpSrc ctx cands candCount insn.Src 8 nextRip
                        match insn.Kind with
                        | IK_ADDSD -> emitW ctx (fadd true T2_VSCR0 vd vs)
                        | IK_SUBSD -> emitW ctx (fsub true T2_VSCR0 vd vs)
                        | IK_MULSD -> emitW ctx (fmul true T2_VSCR0 vd vs)
                        | IK_DIVSD -> emitW ctx (fdiv true T2_VSCR0 vd vs)
                        | IK_MINSD -> emitW ctx (fmin true T2_VSCR0 vd vs)
                        | IK_MAXSD -> emitW ctx (fmax true T2_VSCR0 vd vs)
                        | _        -> emitW ctx (fsqrt true T2_VSCR0 vs)
                        emitW ctx (insD vd 0 T2_VSCR0 0)

                    | IK_UCOMISS | IK_UCOMISD ->
                        let dbl = insn.Kind = IK_UCOMISD
                        let vs = resolveFpSrc ctx cands candCount insn.Src (if dbl then 8 else 4) nextRip
                        emitW ctx (fcmp dbl insn.Dst.Reg vs)

                    | IK_ADDPS | IK_SUBPS | IK_MULPS | IK_DIVPS | IK_MINPS | IK_MAXPS | IK_SQRTPS ->
                        let vd = insn.Dst.Reg
                        let vs = resolveFpSrc ctx cands candCount insn.Src 16 nextRip
                        match insn.Kind with
                        | IK_ADDPS -> emitW ctx (vfadd4s vd vd vs)
                        | IK_SUBPS -> emitW ctx (vfsub4s vd vd vs)
                        | IK_MULPS -> emitW ctx (vfmul4s vd vd vs)
                        | IK_DIVPS -> emitW ctx (vfdiv4s vd vd vs)
                        | IK_MINPS -> emitW ctx (vfmin4s vd vd vs)
                        | IK_MAXPS -> emitW ctx (vfmax4s vd vd vs)
                        | _        -> emitW ctx (vfsqrt4s vd vs)

                    | IK_ADDPD | IK_SUBPD | IK_MULPD | IK_DIVPD | IK_MINPD | IK_MAXPD | IK_SQRTPD ->
                        let vd = insn.Dst.Reg
                        let vs = resolveFpSrc ctx cands candCount insn.Src 16 nextRip
                        match insn.Kind with
                        | IK_ADDPD -> emitW ctx (vfadd2d vd vd vs)
                        | IK_SUBPD -> emitW ctx (vfsub2d vd vd vs)
                        | IK_MULPD -> emitW ctx (vfmul2d vd vd vs)
                        | IK_DIVPD -> emitW ctx (vfdiv2d vd vd vs)
                        | IK_MINPD -> emitW ctx (vfmin2d vd vd vs)
                        | IK_MAXPD -> emitW ctx (vfmax2d vd vd vs)
                        | _        -> emitW ctx (vfsqrt2d vd vs)

                    | IK_CMPPS | IK_CMPPD ->
                        let isPd = insn.Kind = IK_CMPPD
                        let vd = insn.Dst.Reg
                        let vs = resolveFpSrc ctx cands candCount insn.Src 16 nextRip
                        let pred = insn.Cond &&& 7
                        if not isPd then
                            match pred with
                            | 0 -> emitW ctx (vfcmeq4s vd vd vs)
                            | 1 -> emitW ctx (vfcmgt4s vd vs vd)
                            | 2 -> emitW ctx (vfcmge4s vd vs vd)
                            | 3 -> emitW ctx (vfcmeq4s T2_VSCR0 vd vd); emitW ctx (vfcmeq4s T2_VSCR2 vs vs); emitW ctx (vand16b T2_VSCR0 T2_VSCR0 T2_VSCR2); emitW ctx (vmvn16b vd T2_VSCR0)
                            | 4 -> emitW ctx (vfcmeq4s T2_VSCR0 vd vs); emitW ctx (vmvn16b vd T2_VSCR0)
                            | 5 -> emitW ctx (vfcmgt4s T2_VSCR0 vs vd); emitW ctx (vmvn16b vd T2_VSCR0)
                            | 6 -> emitW ctx (vfcmge4s T2_VSCR0 vs vd); emitW ctx (vmvn16b vd T2_VSCR0)
                            | _ -> emitW ctx (vfcmeq4s T2_VSCR0 vd vd); emitW ctx (vfcmeq4s T2_VSCR2 vs vs); emitW ctx (vand16b vd T2_VSCR0 T2_VSCR2)
                        else
                            match pred with
                            | 0 -> emitW ctx (vfcmeq2d vd vd vs)
                            | 1 -> emitW ctx (vfcmgt2d vd vs vd)
                            | 2 -> emitW ctx (vfcmge2d vd vs vd)
                            | _ -> emitW ctx (vfcmeq2d T2_VSCR0 vd vs); emitW ctx (vmvn16b vd T2_VSCR0)

                    | IK_XORPS ->
                        let vd = insn.Dst.Reg
                        if insn.Src.Kind = OP_XMM && insn.Src.Reg = vd then emitW ctx (moviZeroQ vd)
                        else
                            let vs = resolveFpSrc ctx cands candCount insn.Src 16 nextRip
                            emitW ctx (veor16b vd vd vs)

                    | IK_ANDPS | IK_ORPS | IK_ANDNPS | IK_PADDD | IK_PSUBD | IK_PMULLD | IK_PCMPEQD | IK_PCMPGTD
                    | IK_UNPCKLPS | IK_UNPCKHPS | IK_UNPCKLPD | IK_UNPCKHPD ->
                        let vd = insn.Dst.Reg
                        let vs = resolveFpSrc ctx cands candCount insn.Src 16 nextRip
                        match insn.Kind with
                        | IK_ANDPS    -> emitW ctx (vand16b vd vd vs)
                        | IK_ORPS     -> emitW ctx (vorr16b vd vd vs)
                        | IK_ANDNPS   -> emitW ctx (vbic16b vd vs vd)
                        | IK_PADDD    -> emitW ctx (vadd4s vd vd vs)
                        | IK_PSUBD    -> emitW ctx (vsub4s vd vd vs)
                        | IK_PMULLD   -> emitW ctx (vmul4s vd vd vs)
                        | IK_PCMPEQD  -> emitW ctx (vcmeq4s vd vd vs)
                        | IK_PCMPGTD  -> emitW ctx (vcmgt4s vd vd vs)
                        | IK_UNPCKLPS -> emitW ctx (vzip1_4s vd vd vs)
                        | IK_UNPCKHPS -> emitW ctx (vzip2_4s vd vd vs)
                        | IK_UNPCKLPD -> emitW ctx (vzip1_2d vd vd vs)
                        | _           -> emitW ctx (vzip2_2d vd vd vs)

                    | IK_PSHUFD ->
                        let vd = insn.Dst.Reg
                        let vs = resolveFpSrc ctx cands candCount insn.Src 16 nextRip
                        let imm = insn.Cond
                        if imm = 0x00 then emitW ctx (dup4s vd vs 0)
                        elif imm = 0x55 then emitW ctx (dup4s vd vs 1)
                        elif imm = 0xAA then emitW ctx (dup4s vd vs 2)
                        elif imm = 0xFF then emitW ctx (dup4s vd vs 3)
                        else
                            emitW ctx (insS T2_VSCR2 0 vs (imm &&& 3))
                            emitW ctx (insS T2_VSCR2 1 vs ((imm >>> 2) &&& 3))
                            emitW ctx (insS T2_VSCR2 2 vs ((imm >>> 4) &&& 3))
                            emitW ctx (insS T2_VSCR2 3 vs ((imm >>> 6) &&& 3))
                            emitW ctx (movV16 vd T2_VSCR2)

                    | IK_SHUFPS ->
                        let vd = insn.Dst.Reg
                        let vs = resolveFpSrc ctx cands candCount insn.Src 16 nextRip
                        let imm = insn.Cond
                        if vd = vs && imm = 0x00 then emitW ctx (dup4s vd vd 0)
                        elif vd = vs && imm = 0x55 then emitW ctx (dup4s vd vd 1)
                        elif vd = vs && imm = 0xAA then emitW ctx (dup4s vd vd 2)
                        elif vd = vs && imm = 0xFF then emitW ctx (dup4s vd vd 3)
                        else
                            emitW ctx (insS T2_VSCR2 0 vd (imm &&& 3))
                            emitW ctx (insS T2_VSCR2 1 vd ((imm >>> 2) &&& 3))
                            emitW ctx (insS T2_VSCR2 2 vs ((imm >>> 4) &&& 3))
                            emitW ctx (insS T2_VSCR2 3 vs ((imm >>> 6) &&& 3))
                            emitW ctx (movV16 vd T2_VSCR2)

                    | IK_SHUFPD ->
                        let vd = insn.Dst.Reg
                        let vs = resolveFpSrc ctx cands candCount insn.Src 16 nextRip
                        let imm = insn.Cond
                        emitW ctx (insD T2_VSCR2 0 vd (imm &&& 1))
                        emitW ctx (insD T2_VSCR2 1 vs ((imm >>> 1) &&& 1))
                        emitW ctx (movV16 vd T2_VSCR2)

                    | IK_MOVMSKPD ->
                        let rd = insn.Dst.Reg
                        let vs = insn.Src.Reg
                        emitW ctx (umovD T2_SCR0 vs 0)
                        emitW ctx (lsrImm true T2_SCR0 T2_SCR0 63)
                        emitW ctx (umovD T2_SCR1 vs 1)
                        emitW ctx (lsrImm true T2_SCR1 T2_SCR1 63)
                        emitW ctx (orrRegS false rd T2_SCR0 T2_SCR1 Shift.LSL 1)

                    | IK_MOVMSKPS ->
                        let rd = insn.Dst.Reg
                        let vs = insn.Src.Reg
                        emitW ctx (umovS T2_SCR0 vs 0)
                        emitW ctx (lsrImm false T2_SCR0 T2_SCR0 31)
                        emitW ctx (umovS T2_SCR1 vs 1)
                        emitW ctx (lsrImm false T2_SCR1 T2_SCR1 31)
                        emitW ctx (orrRegS false T2_SCR0 T2_SCR0 T2_SCR1 Shift.LSL 1)
                        emitW ctx (umovS T2_SCR1 vs 2)
                        emitW ctx (lsrImm false T2_SCR1 T2_SCR1 31)
                        emitW ctx (orrRegS false T2_SCR0 T2_SCR0 T2_SCR1 Shift.LSL 2)
                        emitW ctx (umovS T2_SCR1 vs 3)
                        emitW ctx (lsrImm false T2_SCR1 T2_SCR1 31)
                        emitW ctx (orrRegS false rd T2_SCR0 T2_SCR1 Shift.LSL 3)

                    | IK_CVTSI2SS | IK_CVTSI2SD ->
                        let dbl = insn.Kind = IK_CVTSI2SD
                        let vd = insn.Dst.Reg
                        let s = emitReadOpT2 ctx cands candCount insn.Src T2_SCR0 nextRip
                        emitW ctx (scvtf (insn.OpSize = 8) dbl T2_VSCR0 s)
                        if dbl then emitW ctx (insD vd 0 T2_VSCR0 0) else emitW ctx (insS vd 0 T2_VSCR0 0)

                    | IK_CVTTSS2SI | IK_CVTTSD2SI ->
                        let dbl = insn.Kind = IK_CVTTSD2SI
                        let vs = resolveFpSrc ctx cands candCount insn.Src (if dbl then 8 else 4) nextRip
                        emitW ctx (fcvtzs (insn.OpSize = 8) dbl insn.Dst.Reg vs)

                    | IK_CVTSS2SI | IK_CVTSD2SI ->
                        let dbl = insn.Kind = IK_CVTSD2SI
                        let vs = resolveFpSrc ctx cands candCount insn.Src (if dbl then 8 else 4) nextRip
                        emitW ctx (fcvtns (insn.OpSize = 8) dbl insn.Dst.Reg vs)

                    | IK_CVTSS2SD ->
                        let vd = insn.Dst.Reg
                        let vs = resolveFpSrc ctx cands candCount insn.Src 4 nextRip
                        emitW ctx (fcvtStoD T2_VSCR0 vs)
                        emitW ctx (insD vd 0 T2_VSCR0 0)

                    | IK_CVTSD2SS ->
                        let vd = insn.Dst.Reg
                        let vs = resolveFpSrc ctx cands candCount insn.Src 8 nextRip
                        emitW ctx (fcvtDtoS T2_VSCR0 vs)
                        emitW ctx (insS vd 0 T2_VSCR0 0)

                    | _ ->
                        emitMovImm64 ctx SCR0 insn.Addr
                        emitW ctx (strX SCR0 REG_STATE OFF_RIP)
                        emitW ctx (movz false SCR1 EXIT_INVALID 0)
                        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
                        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
                        emitW ctx (br SCR1)

                    i <- i + 1

            // If block had no explicit terminator (e.g., split fallthrough), emit jump to next block!
            if cnt > 0 && not (isBlockTerminator insns.[cnt - 1].Kind) then
                let last = insns.[cnt - 1]
                let fallPc = last.Addr + uint64 last.Length
                intPatchCount <- emitJumpToPc ctx region blockPcs intPatches intPatchCount fallPc

        // 5. Backpatch all internal region branches (back-edges to Block 0 jump to blockArmOffs.[0], AFTER preheader!)
        for p = 0 to intPatchCount - 1 do
            let pt = intPatches.[p]
            let targetOff = blockArmOffs.[pt.TargetBlock]
            patchPcRel ctx.Code pt.Pos (targetOff - pt.Pos)

        // 6. Seamless Tier-1 <-> Tier-2 Handoff!
        // Patch the old Tier-1 block header word (if present) straight to `B tier2Preheader`!
        let oldTier1Off = tryFindBlockOffset ctx entryPc
        if oldTier1Off >= 0 then
            writeWord ctx.Code oldTier1Off (b (preheaderOff - oldTier1Off))
            stats.TotalTier1HeadersPatched <- stats.TotalTier1HeadersPatched + 1

        // Update block map & any pending direct branches to point to Tier-2 preheader!
        registerBlock ctx entryPc preheaderOff region.BlockCount 0
        patchDirectBranchesFor ctx entryPc preheaderOff |> ignore
        stats.RegionsCompiled <- stats.RegionsCompiled + 1
        preheaderOff

/// Automatically discover and Tier-2 optimize ALL hot natural loop headers reachable inside
/// `ctx`'s Tier-1 translated blocks (zero hardcoded addresses!).
/// Returns an array of `(guestPc, tier2Arm64Offset)` pairs to refresh in the inline hash table.
let optimizeHotLoops
    (ctx: JitContext)
    (guestCode: byte[])
    (guestBase: uint64)
    (stats: Tier2Stats) : (uint64 * int)[] =
    let guestEnd = guestBase + uint64 guestCode.Length
    let loopHeaders = Array.zeroCreate<uint64> 64
    let mutable hdrCount = 0

    let addHdr (pc: uint64) =
        if pc >= guestBase && pc < guestEnd && findBlockByPc loopHeaders hdrCount pc < 0 && hdrCount < 64 then
            loopHeaders.[hdrCount] <- pc
            hdrCount <- hdrCount + 1

    // Scan Tier-1 blocks for backward branch targets (natural loop headers!)
    let snapCount = ctx.BlockCount
    for b = 0 to snapCount - 1 do
        let pc = ctx.Blocks.[b].GuestPc
        if pc >= guestBase && pc < guestEnd then
            let insns, cnt = decodeBasicBlock guestCode guestBase pc MAX_BLOCK_INSNS
            if cnt > 0 then
                let last = insns.[cnt - 1]
                let nextRip = last.Addr + uint64 last.Length
                if last.Kind = IK_JCC_REL || last.Kind = IK_JMP_REL then
                    let tgt = uint64 (int64 nextRip + last.Dst.Disp)
                    if tgt <= last.Addr then
                        // Check if tgt is an actual natural loop header (via Rbt.Compiler.Core!)
                        // Prefer the block that dominates the loop (e.g., if tgt is 0x760 in w4a, check if its pred header dominates!)
                        addHdr tgt

    // Also inspect each Tier-1 entry block with discoverRegion + Cfg.naturalLoops so loops
    // whose external entry header is above the back-edge target (like w4a `0x82f`!) are found cleanly!
    let candidateHeaders = Array.zeroCreate<uint64> 64
    let mutable candCount = 0
    let addCand (pc: uint64) =
        if pc >= guestBase && pc < guestEnd && findBlockByPc candidateHeaders candCount pc < 0 && candCount < 64 then
            candidateHeaders.[candCount] <- pc
            candCount <- candCount + 1

    for b = 0 to snapCount - 1 do
        let pc = ctx.Blocks.[b].GuestPc
        if pc >= guestBase && pc < guestEnd then
            let reg = discoverRegion guestCode guestBase pc
            for li = 0 to reg.Loops.Length - 1 do
                let hi = BlockId.index reg.Loops.[li].Header
                if hi >= 0 && hi < reg.BlockCount then
                    addCand reg.Blocks.[hi].StartPc

    for i = 0 to hdrCount - 1 do
        let h = loopHeaders.[i]
        // Only add backward-target directly if it isn't already strictly inside a larger discovered natural loop body
        let mutable insideExisting = false
        for j = 0 to candCount - 1 do
            if candidateHeaders.[j] = h then insideExisting <- true
        if not insideExisting then addCand h

    // Filter: prefer innermost leaf loops (no calls/indirects) first, and skip a candidate if
    // it is strictly contained inside an already-compiled Tier-2 loop!
    let optimized = Array.zeroCreate<uint64 * int> candCount
    let mutable optCount = 0
    let coveredBlocks = Array.zeroCreate<uint64> 256
    let mutable coveredCount = 0

    let isCovered (pc: uint64) = findBlockByPc coveredBlocks coveredCount pc >= 0
    let markCovered (reg: RegionInfo) =
        for bi = 0 to reg.BlockCount - 1 do
            let p = reg.Blocks.[bi].StartPc
            if not (isCovered p) && coveredCount < coveredBlocks.Length then
                coveredBlocks.[coveredCount] <- p
                coveredCount <- coveredCount + 1

    // Pass 1: Leaf natural loops (zero calls/indirects INSIDE loop body — full LICM + stack-spill RegAlloc!)
    for i = 0 to candCount - 1 do
        let h = candidateHeaders.[i]
        if not (isCovered h) then
            let reg = discoverRegion guestCode guestBase h
            let mutable hdrLoop = -1
            for li = 0 to reg.Loops.Length - 1 do
                if BlockId.index reg.Loops.[li].Header = 0 then hdrLoop <- li
            if hdrLoop >= 0 && not (loopHasCallOrIndirect reg reg.Loops.[hdrLoop].Body) then
                let off = compileHotRegion ctx guestCode guestBase h stats
                if off >= 0 then
                    optimized.[optCount] <- (h, off)
                    optCount <- optCount + 1
                    markCovered reg

    // Pass 2: Loops containing calls/indirects inside loop body (SSA dead-flag + CBZ/CBNZ/TBZ/TBNZ fusion!)
    for i = 0 to candCount - 1 do
        let h = candidateHeaders.[i]
        if not (isCovered h) then
            let reg = discoverRegion guestCode guestBase h
            let mutable hdrLoop = -1
            for li = 0 to reg.Loops.Length - 1 do
                if BlockId.index reg.Loops.[li].Header = 0 then hdrLoop <- li
            if hdrLoop >= 0 && loopHasCallOrIndirect reg reg.Loops.[hdrLoop].Body then
                let off = compileHotRegion ctx guestCode guestBase h stats
                if off >= 0 then
                    optimized.[optCount] <- (h, off)
                    optCount <- optCount + 1
                    markCovered reg

    let res = Array.zeroCreate<uint64 * int> optCount
    for i = 0 to optCount - 1 do res.[i] <- optimized.[i]
    res
