/// Freestanding pure-F# Tier-1 Basic-Block x86_64 -> ARM64 Dynamic Binary Translator
/// (`Rbt.X64ToArm64.Translator`), built directly on `Js.Asm.Arm64Asm` + `Arm64Neon`.
///
/// Architecture:
///   - Static 1-to-1 GPR map: x86_64 RAX..R15 -> ARM64 X0..X15 (guest RSP = X4).
///   - Static 1-to-1 XMM map: x86_64 XMM0..15 -> ARM64 V0..V15.
///   - X16/X17/X21..X27 scratch; X18 NEVER touched (Apple Darwin platform reg);
///     X19 = CpuState*; X20 = direct-mapped code-cache hash table ptr; X28 = saved host SP.
///   - Backward dead-flag elision per basic block (emits ADD/SUB/AND instead of ADDS/SUBS/ANDS).
///   - Direct branch block chaining (1-insn ARM64 B / B.cond patched in-place).
///   - 7-insn inline direct-mapped hash table lookup for indirect JMP/CALL/RET & thunks.
///   - Zero-emulation Native ARM64 Import/Thunk Hook for SysV & Win64 (ms_abi) calls.
module Rbt.X64ToArm64.Translator

open Js.Asm.Arm64Asm
open Rbt.X64ToArm64.Arm64Neon
open Rbt.X64ToArm64.X64Decode

// ============================================================================
// Constants & CpuState layout
// ============================================================================

[<Literal>]
let SCR0 = 16
[<Literal>]
let SCR1 = 17
[<Literal>]
let REG_STATE = 19
[<Literal>]
let REG_HTAB  = 20
[<Literal>]
let SCR2 = 21
[<Literal>]
let SCR3 = 22
[<Literal>]
let SCR4 = 23
[<Literal>]
let SCR5 = 24
[<Literal>]
let SCR6 = 25
[<Literal>]
let SCR7 = 26
[<Literal>]
let REG_HOST_SP = 28

[<Literal>]
let VSCR0 = 16
[<Literal>]
let VSCR1 = 17
[<Literal>]
let VSCR2 = 18

// CpuState byte offsets (512-byte struct)
[<Literal>]
let OFF_GPR          = 0     // 16 * 8 = 128 bytes
[<Literal>]
let OFF_XMM          = 128   // 16 * 16 = 256 bytes
[<Literal>]
let OFF_RIP          = 384   // uint64
[<Literal>]
let OFF_EXIT_REASON  = 392   // uint64
[<Literal>]
let OFF_HTAB_PTR     = 400   // uint64
[<Literal>]
let OFF_HTAB_MASK    = 408   // uint64
[<Literal>]
let OFF_EXIT_TRAMP   = 416   // uint64
[<Literal>]
let OFF_SENTINEL_RET = 424   // uint64
[<Literal>]
let CPU_STATE_SIZE   = 512

[<Literal>]
let EXIT_NONE     = 0
[<Literal>]
let EXIT_HALT     = 1
[<Literal>]
let EXIT_MISS     = 2
[<Literal>]
let EXIT_SYSCALL  = 3
[<Literal>]
let EXIT_INT3     = 4
[<Literal>]
let EXIT_INVALID  = 5

[<Literal>]
let HTAB_BITS = 14
[<Literal>]
let HTAB_SIZE = 16384        // 1 << 14 entries (16 bytes each = 256 KiB)
[<Literal>]
let HTAB_MASK = 0x3FFFUL

[<Literal>]
let ABI_SYSV  = 0
[<Literal>]
let ABI_WIN64 = 1

// ============================================================================
// Pure-F# flat code emitter & JIT block/patch metadata (zero BCL deps!)
// ============================================================================

[<Struct>]
type PatchSite =
    { CodeOffset: int       // Byte offset in JIT code cache of the B instruction to patch
      TargetGuestPc: uint64 }

[<Struct>]
type BlockEntry =
    { GuestPc: uint64
      Arm64Offset: int
      InsnCount: int
      ElidedFlagOps: int }

type JitContext =
    { Code: byte[]
      mutable Pos: int
      mutable EntryTrampOffset: int
      mutable ExitTrampOffset: int
      mutable HaltStubOffset: int
      Blocks: BlockEntry[]
      mutable BlockCount: int
      Patches: PatchSite[]
      mutable PatchCount: int
      // Open-addressed hash map: GuestPc -> BlockEntry index + 1 (0 = empty)
      BlockMapKeys: uint64[]
      BlockMapVals: int[]
      BlockMapMask: int
      mutable TotalX64Insns: int
      mutable TotalArm64Insns: int
      mutable TotalDeadFlagsElided: int
      mutable TotalDirectPatches: int
      mutable TotalThunksRegistered: int }

let createContext (codeCapacity: int) : JitContext =
    let mapSize = 16384
    { Code = Array.zeroCreate<byte> codeCapacity
      Pos = 0
      EntryTrampOffset = 0
      ExitTrampOffset = 0
      HaltStubOffset = 0
      Blocks = Array.zeroCreate<BlockEntry> 4096
      BlockCount = 0
      Patches = Array.zeroCreate<PatchSite> 8192
      PatchCount = 0
      BlockMapKeys = Array.zeroCreate<uint64> mapSize
      BlockMapVals = Array.zeroCreate<int> mapSize
      BlockMapMask = mapSize - 1
      TotalX64Insns = 0
      TotalArm64Insns = 0
      TotalDeadFlagsElided = 0
      TotalDirectPatches = 0
      TotalThunksRegistered = 0 }

let inline emitW (ctx: JitContext) (w: uint32) =
    writeWord ctx.Code ctx.Pos w
    ctx.Pos <- ctx.Pos + 4

let emitWords (ctx: JitContext) (ws: uint32[]) =
    for i = 0 to ws.Length - 1 do
        emitW ctx ws.[i]

let emitMovImm64 (ctx: JitContext) (rd: int) (v: uint64) =
    emitWords ctx (movImm true rd v)

let emitMovImm32 (ctx: JitContext) (rd: int) (v: uint32) =
    emitWords ctx (movImm false rd (uint64 v))

let tryFindBlockOffset (ctx: JitContext) (guestPc: uint64) : int =
    let mutable idx = int ((guestPc >>> 1) ^^^ (guestPc >>> 15)) &&& ctx.BlockMapMask
    let mutable found = -1
    let mutable scanning = true
    while scanning do
        let v = ctx.BlockMapVals.[idx]
        if v = 0 then
            scanning <- false
        elif ctx.BlockMapKeys.[idx] = guestPc then
            found <- ctx.Blocks.[v - 1].Arm64Offset
            scanning <- false
        else
            idx <- (idx + 1) &&& ctx.BlockMapMask
    found

let registerBlock (ctx: JitContext) (guestPc: uint64) (arm64Off: int) (insnCount: int) (elidedFlags: int) =
    let blockIdx = ctx.BlockCount
    ctx.Blocks.[blockIdx] <- { GuestPc = guestPc; Arm64Offset = arm64Off; InsnCount = insnCount; ElidedFlagOps = elidedFlags }
    ctx.BlockCount <- blockIdx + 1
    let mutable idx = int ((guestPc >>> 1) ^^^ (guestPc >>> 15)) &&& ctx.BlockMapMask
    while ctx.BlockMapVals.[idx] <> 0 && ctx.BlockMapKeys.[idx] <> guestPc do
        idx <- (idx + 1) &&& ctx.BlockMapMask
    ctx.BlockMapKeys.[idx] <- guestPc
    ctx.BlockMapVals.[idx] <- blockIdx + 1

let addPatchSite (ctx: JitContext) (codeOff: int) (targetGuestPc: uint64) =
    let n = ctx.PatchCount
    if n < ctx.Patches.Length then
        ctx.Patches.[n] <- { CodeOffset = codeOff; TargetGuestPc = targetGuestPc }
        ctx.PatchCount <- n + 1

/// Patch any pending direct branches targeting `guestPc` directly to `targetArm64Off` (1-insn B!).
/// Returns number of sites patched.
let patchDirectBranchesFor (ctx: JitContext) (guestPc: uint64) (targetArm64Off: int) : int =
    let mutable patched = 0
    let mutable writeIdx = 0
    for i = 0 to ctx.PatchCount - 1 do
        let site = ctx.Patches.[i]
        if site.TargetGuestPc = guestPc then
            let rel = targetArm64Off - site.CodeOffset
            writeWord ctx.Code site.CodeOffset (b rel)
            patched <- patched + 1
            ctx.TotalDirectPatches <- ctx.TotalDirectPatches + 1
        else
            ctx.Patches.[writeIdx] <- site
            writeIdx <- writeIdx + 1
    ctx.PatchCount <- writeIdx
    patched

// ============================================================================
// Entry / Exit / Halt Trampolines & Native Import Thunk Stubs
// ============================================================================

/// Emit inline 7-instruction direct-mapped hash table dispatch for target guest PC in `SCR0` (X16).
let emitIndirectDispatch (ctx: JitContext) =
    // X16 = target guest_pc
    emitW ctx (lsrImm true SCR1 SCR0 1)                          // X17 = guest_pc >> 1
    emitW ctx (andImm true SCR1 SCR1 HTAB_MASK)                  // X17 &= HTAB_MASK
    emitW ctx (addRegS true SCR1 REG_HTAB SCR1 Shift.LSL 4)      // X17 = htab + idx * 16
    emitW ctx (ldpX PairMode.Offset SCR2 SCR3 SCR1 0)            // X21 = entry.pc, X22 = entry.arm64
    emitW ctx (cmpReg true SCR2 SCR0)                            // entry.pc == target?
    let bnePos = ctx.Pos
    emitW ctx (bcond Cond.NE 8)                                  // miss -> +8 bytes (past BR)
    emitW ctx (br SCR3)                                          // HIT -> jump to translated block!
    // Miss path:
    let missPos = ctx.Pos
    patchPcRel ctx.Code bnePos (missPos - bnePos)
    emitW ctx (strX SCR0 REG_STATE OFF_RIP)
    emitW ctx (movz false SCR1 EXIT_MISS 0)
    emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
    emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
    emitW ctx (br SCR1)

/// Emit entry trampoline (`void entry(CpuState* state, void* arm64_block)` in X0, X1),
/// exit trampoline, and halt stub (for clean RET to host sentinel!).
let emitTrampolines (ctx: JitContext) =
    // 1. Entry trampoline: AAPCS64 signature: void enter(CpuState* X0, void* target_block X1)
    ctx.EntryTrampOffset <- ctx.Pos
    // Save host callee-saved GPRs X19..X30 (12 regs = 96 bytes) + D8..D15 (8 regs = 64 bytes) = 160 bytes
    emitW ctx (stpX PairMode.Pre 29 30 Regs.SP (-160))
    emitW ctx (movSp 29 Regs.SP)
    emitW ctx (stpX PairMode.Offset 19 20 Regs.SP 16)
    emitW ctx (stpX PairMode.Offset 21 22 Regs.SP 32)
    emitW ctx (stpX PairMode.Offset 23 24 Regs.SP 48)
    emitW ctx (stpX PairMode.Offset 25 26 Regs.SP 64)
    emitW ctx (stpX PairMode.Offset 27 28 Regs.SP 80)
    emitW ctx (stpD PairMode.Offset 8 9 Regs.SP 96)
    emitW ctx (stpD PairMode.Offset 10 11 Regs.SP 112)
    emitW ctx (stpD PairMode.Offset 12 13 Regs.SP 128)
    emitW ctx (stpD PairMode.Offset 14 15 Regs.SP 144)

    // Setup translator state registers
    emitW ctx (movReg true REG_STATE 0)                          // X19 = CpuState*
    emitW ctx (movReg true SCR0 1)                               // X16 = target ARM64 entry
    emitW ctx (movSp REG_HOST_SP Regs.SP)                        // X28 = saved host SP
    emitW ctx (ldrX REG_HTAB REG_STATE OFF_HTAB_PTR)             // X20 = hash table ptr

    // Load all 16 guest XMM0..15 -> V0..V15
    for i = 0 to 7 do
        emitW ctx (ldpQ PairMode.Offset (i * 2) (i * 2 + 1) REG_STATE (OFF_XMM + i * 32))
    // Load all 16 guest GPRs RAX..R15 -> X0..X15
    for i = 0 to 7 do
        emitW ctx (ldpX PairMode.Offset (i * 2) (i * 2 + 1) REG_STATE (OFF_GPR + i * 16))
    // Jump into guest block!
    emitW ctx (br SCR0)

    // 2. Exit trampoline: saves guest X0..X15, V0..V15 back to CpuState* (X19), restores host regs, returns!
    ctx.ExitTrampOffset <- ctx.Pos
    for i = 0 to 7 do
        emitW ctx (stpX PairMode.Offset (i * 2) (i * 2 + 1) REG_STATE (OFF_GPR + i * 16))
    for i = 0 to 7 do
        emitW ctx (stpQ PairMode.Offset (i * 2) (i * 2 + 1) REG_STATE (OFF_XMM + i * 32))
    emitW ctx (movSp Regs.SP REG_HOST_SP)
    emitW ctx (ldpD PairMode.Offset 8 9 Regs.SP 96)
    emitW ctx (ldpD PairMode.Offset 10 11 Regs.SP 112)
    emitW ctx (ldpD PairMode.Offset 12 13 Regs.SP 128)
    emitW ctx (ldpD PairMode.Offset 14 15 Regs.SP 144)
    emitW ctx (ldpX PairMode.Offset 19 20 Regs.SP 16)
    emitW ctx (ldpX PairMode.Offset 21 22 Regs.SP 32)
    emitW ctx (ldpX PairMode.Offset 23 24 Regs.SP 48)
    emitW ctx (ldpX PairMode.Offset 25 26 Regs.SP 64)
    emitW ctx (ldpX PairMode.Offset 27 28 Regs.SP 80)
    emitW ctx (ldpX PairMode.Post 29 30 Regs.SP 160)
    emitW ctx (ret ())

    // 3. Halt stub: registered at SENTINEL_RET so guest `RET` cleanly exits back to host!
    ctx.HaltStubOffset <- ctx.Pos
    emitW ctx (ldrX SCR0 REG_STATE OFF_SENTINEL_RET)
    emitW ctx (strX SCR0 REG_STATE OFF_RIP)
    emitW ctx (movz false SCR1 EXIT_HALT 0)
    emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
    let exitRel = ctx.ExitTrampOffset - ctx.Pos
    emitW ctx (b exitRel)

/// Emit a zero-emulation Native ARM64 Import/Thunk Hook stub for `guestThunkPc` -> `nativeArm64FnPtr`.
/// Supports both SysV (`ABI_SYSV`: RDI,RSI,RDX,RCX,R8,R9,XMM0..7) and Win64 (`ABI_WIN64`: RCX,RDX,R8,R9,XMM0..3).
/// Returns the ARM64 byte offset of the generated thunk stub inside `ctx.Code`.
let emitNativeThunk (ctx: JitContext) (guestThunkPc: uint64) (nativeArm64FnPtr: uint64) (abiKind: int) : int =
    let stubOff = ctx.Pos
    if abiKind = ABI_WIN64 then
        // Win64 callee-saved: RBX(X3), RSP(X4), RBP(X5), RSI(X6), RDI(X7), R12..R15(X12..X15), XMM6..XMM15(V6..V15)
        // Frame: 10 GPRs (80 bytes) + 10 Q-regs (160 bytes) = 240 bytes
        emitW ctx (stpX PairMode.Pre 3 4 Regs.SP (-240))
        emitW ctx (stpX PairMode.Offset 5 6 Regs.SP 16)
        emitW ctx (stpX PairMode.Offset 7 12 Regs.SP 32)
        emitW ctx (stpX PairMode.Offset 13 14 Regs.SP 48)
        emitW ctx (stpX PairMode.Offset 15 30 Regs.SP 64)
        emitW ctx (stpQ PairMode.Offset 6 7 Regs.SP 80)
        emitW ctx (stpQ PairMode.Offset 8 9 Regs.SP 112)
        emitW ctx (stpQ PairMode.Offset 10 11 Regs.SP 144)
        emitW ctx (stpQ PairMode.Offset 12 13 Regs.SP 176)
        emitW ctx (stpQ PairMode.Offset 14 15 Regs.SP 208)
        // Marshal Win64 args: RCX(X1)->X0, RDX(X2)->X1, R8(X8)->X2, R9(X9)->X3 (V0..V3 already in place!)
        emitW ctx (movReg true 0 1)
        emitW ctx (movReg true 1 2)
        emitW ctx (movReg true 2 8)
        emitW ctx (movReg true 3 9)
        // Invoke native ARM64 function directly!
        emitMovImm64 ctx SCR0 nativeArm64FnPtr
        emitW ctx (blr SCR0)
        // Return value is already in X0 (RAX) and V0 (XMM0)!
        // Restore Win64 callee-saved GPRs & XMM6..15
        emitW ctx (ldpQ PairMode.Offset 6 7 Regs.SP 80)
        emitW ctx (ldpQ PairMode.Offset 8 9 Regs.SP 112)
        emitW ctx (ldpQ PairMode.Offset 10 11 Regs.SP 144)
        emitW ctx (ldpQ PairMode.Offset 12 13 Regs.SP 176)
        emitW ctx (ldpQ PairMode.Offset 14 15 Regs.SP 208)
        emitW ctx (ldpX PairMode.Offset 5 6 Regs.SP 16)
        emitW ctx (ldpX PairMode.Offset 7 12 Regs.SP 32)
        emitW ctx (ldpX PairMode.Offset 13 14 Regs.SP 48)
        emitW ctx (ldpX PairMode.Offset 15 30 Regs.SP 64)
        emitW ctx (ldpX PairMode.Post 3 4 Regs.SP 240)
    else
        // SysV callee-saved: RBX(X3), RSP(X4), RBP(X5), R12..R15(X12..X15)
        // Frame: 8 GPRs = 64 bytes
        emitW ctx (stpX PairMode.Pre 3 4 Regs.SP (-64))
        emitW ctx (stpX PairMode.Offset 5 12 Regs.SP 16)
        emitW ctx (stpX PairMode.Offset 13 14 Regs.SP 32)
        emitW ctx (stpX PairMode.Offset 15 30 Regs.SP 48)
        // Marshal SysV args: RDI(X7)->X0, RSI(X6)->X1, RDX(X2)->X2, RCX(X1)->X3, R8(X8)->X4, R9(X9)->X5
        emitW ctx (movReg true 0 7)
        emitW ctx (movReg true 3 1)
        emitW ctx (movReg true 1 6)
        emitW ctx (movReg true 4 8)
        emitW ctx (movReg true 5 9)
        // V0..V7 are already in place!
        emitMovImm64 ctx SCR0 nativeArm64FnPtr
        emitW ctx (blr SCR0)
        // Restore SysV callee-saved GPRs
        emitW ctx (ldpX PairMode.Offset 5 12 Regs.SP 16)
        emitW ctx (ldpX PairMode.Offset 13 14 Regs.SP 32)
        emitW ctx (ldpX PairMode.Offset 15 30 Regs.SP 48)
        emitW ctx (ldpX PairMode.Post 3 4 Regs.SP 64)

    // Pop guest return PC from guest RSP (X4) and dispatch straight back to caller block!
    emitW ctx (ldstPost LdSt.Load 8 SCR0 REG_RSP 8)
    emitIndirectDispatch ctx

    registerBlock ctx guestThunkPc stubOff 1 0
    ctx.TotalThunksRegistered <- ctx.TotalThunksRegistered + 1
    patchDirectBranchesFor ctx guestThunkPc stubOff |> ignore
    stubOff

// ============================================================================
// Condition code mapping (canonical subtract-style C = ~CF)
// ============================================================================

let private x86CondToArm64 (cc: int) : Cond =
    match cc with
    | CC_O  -> Cond.VS
    | CC_NO -> Cond.VC
    | CC_B  -> Cond.LO
    | CC_AE -> Cond.HS
    | CC_E  -> Cond.EQ
    | CC_NE -> Cond.NE
    | CC_BE -> Cond.LS
    | CC_A  -> Cond.HI
    | CC_S  -> Cond.MI
    | CC_NS -> Cond.PL
    | CC_P  -> Cond.VS
    | CC_NP -> Cond.VC
    | CC_L  -> Cond.LT
    | CC_GE -> Cond.GE
    | CC_LE -> Cond.LE
    | CC_G  -> Cond.GT
    | _     -> Cond.AL

let inline private condReadsCf (cc: int) =
    cc = CC_B || cc = CC_AE || cc = CC_BE || cc = CC_A

// ============================================================================
// Dead-flag elision pass (backward liveness within each basic block)
// ============================================================================

// Flag live bitmask: bit 0 = NZV live, bit 1 = CF live
[<Literal>]
let FL_NONE = 0
[<Literal>]
let FL_NZV  = 1
[<Literal>]
let FL_CF   = 2
[<Literal>]
let FL_ALL  = 3

let private insnFlagsRead (insn: X64Insn) : int =
    match insn.Kind with
    | IK_JCC_REL | IK_CMOVCC | IK_SETCC ->
        if condReadsCf insn.Cond then FL_ALL else FL_NZV
    | IK_ADC | IK_SBB -> FL_CF
    | _ -> FL_NONE

let private insnFlagsWritten (insn: X64Insn) : int =
    match insn.Kind with
    | IK_ADD | IK_SUB | IK_ADC | IK_SBB | IK_AND | IK_OR | IK_XOR
    | IK_NEG | IK_CMP | IK_TEST | IK_UCOMISS | IK_UCOMISD
    | IK_SHL | IK_SHR | IK_SAR | IK_IMUL1 | IK_IMUL2 | IK_IMUL3 | IK_MUL
    | IK_BT | IK_BSF | IK_BSR | IK_CMPXCHG | IK_XADD -> FL_ALL
    | IK_INC | IK_DEC -> FL_NZV
    | IK_ROL | IK_ROR -> FL_CF
    | _ -> FL_NONE

/// Compute for each instruction `i` in `insns.[0..count-1]` which flags are live AFTER instruction `i`.
let computeLiveFlags (insns: X64Insn[]) (count: int) : int[] =
    let liveAfter = Array.zeroCreate<int> count
    if count = 0 then liveAfter
    else
        let last = insns.[count - 1]
        let mutable live =
            match last.Kind with
            | IK_CALL_REL | IK_CALL_RM | IK_RET | IK_SYSCALL | IK_INT3 -> FL_NONE
            | IK_JCC_REL -> insnFlagsRead last
            | _ -> FL_ALL // conservative across JMP / fallthrough
        for i = count - 1 downto 0 do
            liveAfter.[i] <- live
            let written = insnFlagsWritten insns.[i]
            let read = insnFlagsRead insns.[i]
            live <- (live &&& (~~~written)) ||| read
        liveAfter

// ============================================================================
// Effective Address & Operand Load/Store Helpers
// ============================================================================

/// Emit code computing the effective address of memory operand `mem` into `dstReg`.
let private emitAddr (ctx: JitContext) (dstReg: int) (mem: Operand) (nextRip: uint64) =
    if mem.RipRel = 1 then
        let target = uint64 (int64 nextRip + mem.Disp)
        emitMovImm64 ctx dstReg target
    else
        let hasBase = mem.Reg <> REG_NONE
        let hasIdx = mem.Index <> REG_NONE
        let scaleShift =
            match mem.Scale with
            | 2 -> 1 | 4 -> 2 | 8 -> 3 | _ -> 0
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
            if disp > 0L && disp <= 4095L then
                emitW ctx (addImm true dstReg dstReg (int disp))
            elif disp < 0L && (-disp) <= 4095L then
                emitW ctx (subImm true dstReg dstReg (int (-disp)))
            else
                // Use SCR5 as disp scratch (never collides with SCR0/SCR1/SCR2/SCR3/SCR4)
                emitMovImm64 ctx SCR5 (uint64 disp)
                emitW ctx (addReg true dstReg dstReg SCR5)

/// Fast memory load for GPR: tries direct `[base, #disp]` / `[base, idx, lsl #s]` before falling back to `emitAddr`.
let private emitLoadMem (ctx: JitContext) (dstReg: int) (mem: Operand) (bytes: int) (signExt64: bool) (nextRip: uint64) =
    let ldOp = if signExt64 && bytes < 8 then LdSt.LoadSx64 else LdSt.Load
    if mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
        let disp = mem.Disp
        if disp >= -256L && disp <= 255L then
            if disp >= 0L && canUImm bytes (int disp) then
                emitW ctx (ldstUImm ldOp bytes dstReg mem.Reg (int disp))
            else
                emitW ctx (ldstUnscaled ldOp bytes dstReg mem.Reg (int disp))
        elif disp >= 0L && disp < 65536L && canUImm bytes (int disp) then
            emitW ctx (ldstUImm ldOp bytes dstReg mem.Reg (int disp))
        else
            emitAddr ctx SCR4 mem nextRip
            emitW ctx (ldstUImm ldOp bytes dstReg SCR4 0)
    elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
        emitW ctx (ldstReg ldOp bytes dstReg mem.Reg mem.Index (mem.Scale = bytes && bytes > 1))
    else
        emitAddr ctx SCR4 mem nextRip
        emitW ctx (ldstUImm ldOp bytes dstReg SCR4 0)

/// Fast memory store for GPR.
let private emitStoreMem (ctx: JitContext) (srcReg: int) (mem: Operand) (bytes: int) (nextRip: uint64) =
    if mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
        let disp = mem.Disp
        if disp >= -256L && disp <= 255L then
            if disp >= 0L && canUImm bytes (int disp) then
                emitW ctx (ldstUImm LdSt.Store bytes srcReg mem.Reg (int disp))
            else
                emitW ctx (ldstUnscaled LdSt.Store bytes srcReg mem.Reg (int disp))
        elif disp >= 0L && disp < 65536L && canUImm bytes (int disp) then
            emitW ctx (ldstUImm LdSt.Store bytes srcReg mem.Reg (int disp))
        else
            emitAddr ctx SCR4 mem nextRip
            emitW ctx (ldstUImm LdSt.Store bytes srcReg SCR4 0)
    elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
        emitW ctx (ldstReg LdSt.Store bytes srcReg mem.Reg mem.Index (mem.Scale = bytes && bytes > 1))
    else
        emitAddr ctx SCR4 mem nextRip
        emitW ctx (ldstUImm LdSt.Store bytes srcReg SCR4 0)

/// Fast memory load for FP/SIMD (4 = S, 8 = D, 16 = Q).
let private emitLoadFpMem (ctx: JitContext) (vt: int) (mem: Operand) (bytes: int) (nextRip: uint64) =
    if mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
        let disp = mem.Disp
        if disp >= 0L && disp < 65536L && canUImm bytes (int disp) then
            emitW ctx (ldrFpUImm bytes vt mem.Reg (int disp))
        elif disp >= -256L && disp <= 255L then
            emitW ctx (ldurFp bytes vt mem.Reg (int disp))
        else
            emitAddr ctx SCR4 mem nextRip
            emitW ctx (ldrFpUImm bytes vt SCR4 0)
    elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
        emitW ctx (ldrFpReg bytes vt mem.Reg mem.Index (mem.Scale = bytes))
    else
        emitAddr ctx SCR4 mem nextRip
        emitW ctx (ldrFpUImm bytes vt SCR4 0)

/// Fast memory store for FP/SIMD (4 = S, 8 = D, 16 = Q).
let private emitStoreFpMem (ctx: JitContext) (vt: int) (mem: Operand) (bytes: int) (nextRip: uint64) =
    if mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
        let disp = mem.Disp
        if disp >= 0L && disp < 65536L && canUImm bytes (int disp) then
            emitW ctx (strFpUImm bytes vt mem.Reg (int disp))
        elif disp >= -256L && disp <= 255L then
            emitW ctx (sturFp bytes vt mem.Reg (int disp))
        else
            emitAddr ctx SCR4 mem nextRip
            emitW ctx (strFpUImm bytes vt SCR4 0)
    elif mem.RipRel = 0 && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
        emitW ctx (strFpReg bytes vt mem.Reg mem.Index (mem.Scale = bytes))
    else
        emitAddr ctx SCR4 mem nextRip
        emitW ctx (strFpUImm bytes vt SCR4 0)

/// Read an integer operand into a register (returns the register holding the value; uses `scratch` if needed).
let private emitReadOp (ctx: JitContext) (op: Operand) (scratch: int) (nextRip: uint64) : int =
    match op.Kind with
    | OP_REG ->
        if op.Size = 1 then
            if op.Reg >= REG_AH then
                emitW ctx (ubfx false scratch (op.Reg - REG_AH) 8 8)
                scratch
            else
                emitW ctx (uxtb scratch op.Reg)
                scratch
        elif op.Size = 2 then
            emitW ctx (uxth scratch op.Reg)
            scratch
        else
            op.Reg
    | OP_IMM ->
        if op.Size = 8 then emitMovImm64 ctx scratch (uint64 op.Disp)
        elif op.Size = 4 then emitMovImm32 ctx scratch (uint32 op.Disp)
        elif op.Size = 2 then emitMovImm32 ctx scratch (uint32 op.Disp &&& 0xFFFFu)
        else emitMovImm32 ctx scratch (uint32 op.Disp &&& 0xFFu)
        scratch
    | OP_MEM ->
        emitLoadMem ctx scratch op op.Size false nextRip
        scratch
    | _ -> scratch

/// Write an integer result in `valReg` back to operand `dst` (honoring x86 8/16/32/64-bit register write rules!).
let private emitWriteOp (ctx: JitContext) (dst: Operand) (valReg: int) (nextRip: uint64) =
    match dst.Kind with
    | OP_REG ->
        if dst.Size = 1 then
            if dst.Reg >= REG_AH then
                emitW ctx (bfi true (dst.Reg - REG_AH) valReg 8 8)
            else
                emitW ctx (bfi true dst.Reg valReg 0 8)
        elif dst.Size = 2 then
            emitW ctx (bfi true dst.Reg valReg 0 16)
        elif dst.Size = 4 then
            if valReg <> dst.Reg then emitW ctx (movReg false dst.Reg valReg)
            else emitW ctx (uxtw dst.Reg valReg)
        else
            if valReg <> dst.Reg then emitW ctx (movReg true dst.Reg valReg)
    | OP_MEM ->
        emitStoreMem ctx valReg dst dst.Size nextRip
    | _ -> ()

/// Invert ARM64 NZCV Carry bit (bit 29) to convert between add-carry and canonical subtract-carry (~CF).
let private emitInvertCarry (ctx: JitContext) =
    emitW ctx (mrsNzcv SCR6)
    emitW ctx (eorImm true SCR6 SCR6 (1UL <<< 29))
    emitW ctx (msrNzcv SCR6)

/// Emit direct branch to `targetGuestPc` (chained immediately if compiled, else patched when compiled!).
let private emitDirectJump (ctx: JitContext) (targetGuestPc: uint64) =
    let targetOff = tryFindBlockOffset ctx targetGuestPc
    if targetOff >= 0 then
        emitW ctx (b (targetOff - ctx.Pos))
    else
        let patchOff = ctx.Pos
        emitW ctx (b 4) // placeholder: falls straight into miss stub below until patched!
        addPatchSite ctx patchOff targetGuestPc
        emitMovImm64 ctx SCR0 targetGuestPc
        emitW ctx (strX SCR0 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_MISS 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)

// ============================================================================
// Single x86_64 Instruction -> ARM64 Lowering
// ============================================================================

let private translateInsn (ctx: JitContext) (insn: X64Insn) (liveFlags: int) : int =
    let nextRip = insn.Addr + uint64 insn.Length
    let is64 = insn.OpSize = 8
    let flagsLive = liveFlags <> FL_NONE
    let cfLive = (liveFlags &&& FL_CF) <> 0
    let mutable elidedCount = 0

    match insn.Kind with
    | IK_NOP -> ()

    // ------------------------------------------------------------------------
    // Data Movement
    // ------------------------------------------------------------------------
    | IK_MOV ->
        if insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_IMM then
            if insn.Dst.Size = 8 then emitMovImm64 ctx insn.Dst.Reg (uint64 insn.Src.Disp)
            else emitMovImm32 ctx insn.Dst.Reg (uint32 insn.Src.Disp)
        elif insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_MEM then
            emitLoadMem ctx insn.Dst.Reg insn.Src insn.Dst.Size false nextRip
        elif insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_REG then
            emitW ctx (movReg (insn.Dst.Size = 8) insn.Dst.Reg insn.Src.Reg)
        else
            let srcR = emitReadOp ctx insn.Src SCR0 nextRip
            emitWriteOp ctx insn.Dst srcR nextRip

    | IK_MOVZX ->
        let dstR = insn.Dst.Reg
        if insn.Src.Kind = OP_MEM then
            emitLoadMem ctx dstR insn.Src insn.Src.Size false nextRip
        else
            let srcR = emitReadOp ctx insn.Src SCR0 nextRip
            if insn.Dst.Size = 2 then emitW ctx (bfi true dstR srcR 0 16)
            elif srcR <> dstR then emitW ctx (movReg false dstR srcR)

    | IK_MOVSX ->
        let dstR = insn.Dst.Reg
        if insn.Src.Kind = OP_MEM then
            emitLoadMem ctx dstR insn.Src insn.Src.Size true nextRip
            if insn.Dst.Size = 4 then emitW ctx (uxtw dstR dstR)
            elif insn.Dst.Size = 2 then emitW ctx (bfi true dstR dstR 0 16)
        else
            let srcR = emitReadOp ctx insn.Src SCR0 nextRip
            let to64 = insn.Dst.Size = 8
            if insn.Src.Size = 1 then emitW ctx (sxtb to64 dstR srcR)
            elif insn.Src.Size = 2 then emitW ctx (sxth to64 dstR srcR)
            else emitW ctx (sxtw dstR srcR)

    | IK_LEA ->
        let dstR = insn.Dst.Reg
        emitAddr ctx dstR insn.Src nextRip
        if insn.Dst.Size = 4 then emitW ctx (uxtw dstR dstR)

    | IK_PUSH ->
        let srcR = emitReadOp ctx insn.Dst SCR0 nextRip
        emitW ctx (ldstPre LdSt.Store 8 srcR REG_RSP (-8))

    | IK_POP ->
        if insn.Dst.Kind = OP_REG then
            emitW ctx (ldstPost LdSt.Load 8 insn.Dst.Reg REG_RSP 8)
        else
            emitW ctx (ldstPost LdSt.Load 8 SCR0 REG_RSP 8)
            emitStoreMem ctx SCR0 insn.Dst 8 nextRip

    | IK_XCHG ->
        if insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG && insn.Dst.Reg = insn.Src.Reg then ()
        else
            let a = emitReadOp ctx insn.Dst SCR0 nextRip
            let b = emitReadOp ctx insn.Src SCR1 nextRip
            emitW ctx (movReg true SCR2 a)
            emitWriteOp ctx insn.Dst b nextRip
            emitWriteOp ctx insn.Src SCR2 nextRip

    | IK_BSWAP ->
        let r = insn.Dst.Reg
        emitW ctx (rev is64 r r)

    | IK_CDQE -> emitW ctx (sxtw REG_RAX REG_RAX)
    | IK_CWDE -> emitW ctx (sxth false REG_RAX REG_RAX)
    | IK_CDQ  -> emitW ctx (asrImm false REG_RDX REG_RAX 31)
    | IK_CQO  -> emitW ctx (asrImm true REG_RDX REG_RAX 63)

    // ------------------------------------------------------------------------
    // Integer ALU (with Dead-Flag Elision!)
    // ------------------------------------------------------------------------
    | IK_ADD | IK_SUB ->
        let isAdd = insn.Kind = IK_ADD
        if not flagsLive then elidedCount <- elidedCount + 1
        // Fast path: 32/64-bit reg, imm12
        if insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_IMM && insn.Src.Disp >= 0L && insn.Src.Disp <= 4095L then
            let r = insn.Dst.Reg
            let imm = int insn.Src.Disp
            if isAdd then
                emitW ctx (if flagsLive then addsImm is64 r r imm else addImm is64 r r imm)
                if cfLive then emitInvertCarry ctx
            else
                emitW ctx (if flagsLive then subsImm is64 r r imm else subImm is64 r r imm)
        elif insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_IMM && insn.Src.Disp < 0L && (-insn.Src.Disp) <= 4095L && not flagsLive then
            let r = insn.Dst.Reg
            let imm = int (-insn.Src.Disp)
            emitW ctx (if isAdd then subImm is64 r r imm else addImm is64 r r imm)
        elif insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_REG then
            let d = insn.Dst.Reg
            let s = insn.Src.Reg
            if isAdd then
                emitW ctx (if flagsLive then addsReg is64 d d s else addReg is64 d d s)
                if cfLive then emitInvertCarry ctx
            else
                emitW ctx (if flagsLive then subsReg is64 d d s else subReg is64 d d s)
        elif insn.OpSize >= 4 then
            let lhs = emitReadOp ctx insn.Dst SCR0 nextRip
            let rhs = emitReadOp ctx insn.Src SCR1 nextRip
            let outR = if insn.Dst.Kind = OP_REG then insn.Dst.Reg else SCR0
            if isAdd then
                emitW ctx (if flagsLive then addsReg is64 outR lhs rhs else addReg is64 outR lhs rhs)
                if cfLive then emitInvertCarry ctx
            else
                emitW ctx (if flagsLive then subsReg is64 outR lhs rhs else subReg is64 outR lhs rhs)
            if insn.Dst.Kind = OP_MEM then emitWriteOp ctx insn.Dst outR nextRip
        else
            // 8/16-bit: shift to top of 32-bit W register for exact NZCV flags!
            let sh = if insn.OpSize = 1 then 24 else 16
            let lhs = emitReadOp ctx insn.Dst SCR0 nextRip
            let rhs = emitReadOp ctx insn.Src SCR1 nextRip
            if flagsLive then
                emitW ctx (lslImm false SCR2 lhs sh)
                emitW ctx (lslImm false SCR3 rhs sh)
                if isAdd then
                    emitW ctx (addsReg false SCR2 SCR2 SCR3)
                    if cfLive then emitInvertCarry ctx
                else
                    emitW ctx (subsReg false SCR2 SCR2 SCR3)
                emitW ctx (lsrImm false SCR2 SCR2 sh)
            else
                emitW ctx (if isAdd then addReg false SCR2 lhs rhs else subReg false SCR2 lhs rhs)
            emitWriteOp ctx insn.Dst SCR2 nextRip

    | IK_ADC | IK_SBB ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let lhs = emitReadOp ctx insn.Dst SCR0 nextRip
        let rhs = emitReadOp ctx insn.Src SCR1 nextRip
        let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else SCR2
        if insn.Kind = IK_SBB then
            // Canonical ARM64 C is ALREADY ~CF, so SBCS/SBC directly matches x86 SBB!
            emitW ctx (if flagsLive then sbcs is64 outR lhs rhs else sbc is64 outR lhs rhs)
        else
            emitInvertCarry ctx
            emitW ctx (if flagsLive then adcs is64 outR lhs rhs else adc is64 outR lhs rhs)
            if cfLive then emitInvertCarry ctx
        if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then
            emitWriteOp ctx insn.Dst outR nextRip

    | IK_INC | IK_DEC ->
        let isInc = insn.Kind = IK_INC
        if not flagsLive then elidedCount <- elidedCount + 1
        if cfLive then emitW ctx (mrsNzcv SCR6) // x86 INC/DEC preserve CF!
        if insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 then
            let r = insn.Dst.Reg
            if isInc then emitW ctx (if flagsLive then addsImm is64 r r 1 else addImm is64 r r 1)
            else emitW ctx (if flagsLive then subsImm is64 r r 1 else subImm is64 r r 1)
        else
            let lhs = emitReadOp ctx insn.Dst SCR0 nextRip
            if flagsLive && insn.OpSize < 4 then
                let sh = if insn.OpSize = 1 then 24 else 16
                emitW ctx (lslImm false SCR2 lhs sh)
                emitMovImm32 ctx SCR3 (1u <<< sh)
                emitW ctx (if isInc then addsReg false SCR2 SCR2 SCR3 else subsReg false SCR2 SCR2 SCR3)
                emitW ctx (lsrImm false SCR2 SCR2 sh)
            else
                emitW ctx (if isInc then (if flagsLive then addsImm is64 SCR2 lhs 1 else addImm is64 SCR2 lhs 1)
                           else (if flagsLive then subsImm is64 SCR2 lhs 1 else subImm is64 SCR2 lhs 1))
            emitWriteOp ctx insn.Dst SCR2 nextRip
        if cfLive then
            // Restore original C bit (bit 29) from SCR6 into current NZCV
            emitW ctx (mrsNzcv SCR7)
            emitW ctx (andImm true SCR6 SCR6 (1UL <<< 29))
            emitW ctx (andImm true SCR7 SCR7 (~~~(1UL <<< 29)))
            emitW ctx (orrReg true SCR7 SCR7 SCR6)
            emitW ctx (msrNzcv SCR7)

    | IK_AND | IK_OR | IK_XOR ->
        if not flagsLive then elidedCount <- elidedCount + 1
        // Fast idiom: xor r, r (zero register)
        if insn.Kind = IK_XOR && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG && insn.Dst.Reg = insn.Src.Reg && insn.OpSize >= 4 then
            emitW ctx (movz is64 insn.Dst.Reg 0 0)
            if flagsLive then emitW ctx (cmpImm is64 insn.Dst.Reg 0)
        elif insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_IMM && tryEncodeBitmask is64 (uint64 insn.Src.Disp) |> Option.isSome then
            let r = insn.Dst.Reg
            let v = uint64 insn.Src.Disp
            match insn.Kind with
            | IK_AND ->
                if flagsLive && not cfLive then emitW ctx (andsImm is64 r r v)
                else
                    emitW ctx (andImm is64 r r v)
                    if flagsLive then emitW ctx (cmpImm is64 r 0)
            | IK_OR ->
                emitW ctx (orrImm is64 r r v)
                if flagsLive then emitW ctx (cmpImm is64 r 0)
            | _ ->
                emitW ctx (eorImm is64 r r v)
                if flagsLive then emitW ctx (cmpImm is64 r 0)
        else
            let lhs = emitReadOp ctx insn.Dst SCR0 nextRip
            let rhs = emitReadOp ctx insn.Src SCR1 nextRip
            let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else SCR2
            match insn.Kind with
            | IK_AND ->
                if flagsLive && not cfLive && insn.OpSize >= 4 then emitW ctx (andsReg is64 outR lhs rhs)
                else emitW ctx (andReg is64 outR lhs rhs)
            | IK_OR  -> emitW ctx (orrReg is64 outR lhs rhs)
            | _      -> emitW ctx (eorReg is64 outR lhs rhs)
            if flagsLive && not (insn.Kind = IK_AND && not cfLive && insn.OpSize >= 4) then
                if insn.OpSize < 4 then
                    let sh = if insn.OpSize = 1 then 24 else 16
                    emitW ctx (lslImm false SCR3 outR sh)
                    emitW ctx (cmpImm false SCR3 0)
                else
                    emitW ctx (cmpImm is64 outR 0)
            if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then
                emitWriteOp ctx insn.Dst outR nextRip

    | IK_NOT ->
        let v = emitReadOp ctx insn.Dst SCR0 nextRip
        let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else SCR2
        emitW ctx (mvnReg is64 outR v)
        if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then
            emitWriteOp ctx insn.Dst outR nextRip

    | IK_NEG ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let v = emitReadOp ctx insn.Dst SCR0 nextRip
        let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else SCR2
        if insn.OpSize >= 4 then
            emitW ctx (if flagsLive then negsReg is64 outR v else negReg is64 outR v)
        else
            let sh = if insn.OpSize = 1 then 24 else 16
            emitW ctx (lslImm false SCR2 v sh)
            emitW ctx (if flagsLive then negsReg false SCR2 SCR2 else negReg false SCR2 SCR2)
            emitW ctx (lsrImm false SCR2 SCR2 sh)
        if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then
            emitWriteOp ctx insn.Dst outR nextRip

    | IK_CMP ->
        if insn.OpSize >= 4 && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_IMM && insn.Src.Disp >= 0L && insn.Src.Disp <= 4095L then
            emitW ctx (cmpImm is64 insn.Dst.Reg (int insn.Src.Disp))
        elif insn.OpSize >= 4 && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG then
            emitW ctx (cmpReg is64 insn.Dst.Reg insn.Src.Reg)
        else
            let lhs = emitReadOp ctx insn.Dst SCR0 nextRip
            let rhs = emitReadOp ctx insn.Src SCR1 nextRip
            if insn.OpSize >= 4 then
                emitW ctx (cmpReg is64 lhs rhs)
            else
                let sh = if insn.OpSize = 1 then 24 else 16
                emitW ctx (lslImm false SCR2 lhs sh)
                emitW ctx (lslImm false SCR3 rhs sh)
                emitW ctx (cmpReg false SCR2 SCR3)

    | IK_TEST ->
        let lhs = emitReadOp ctx insn.Dst SCR0 nextRip
        let rhs = emitReadOp ctx insn.Src SCR1 nextRip
        if insn.OpSize >= 4 then
            if not cfLive then
                emitW ctx (tstReg is64 lhs rhs)
            else
                emitW ctx (andReg is64 SCR2 lhs rhs)
                emitW ctx (cmpImm is64 SCR2 0)
        else
            let sh = if insn.OpSize = 1 then 24 else 16
            emitW ctx (andReg false SCR2 lhs rhs)
            emitW ctx (lslImm false SCR2 SCR2 sh)
            emitW ctx (cmpImm false SCR2 0)

    // ------------------------------------------------------------------------
    // Shifts & Rotates
    // ------------------------------------------------------------------------
    | IK_SHL | IK_SHR | IK_SAR | IK_ROL | IK_ROR ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let lhs = emitReadOp ctx insn.Dst SCR0 nextRip
        let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else SCR2
        let w = if is64 then 64 else 32
        if insn.Src.Kind = OP_IMM then
            let cnt = int insn.Src.Disp &&& (w - 1)
            if cnt = 0 then
                if outR <> lhs then emitW ctx (movReg is64 outR lhs)
            else
                match insn.Kind with
                | IK_SHL -> emitW ctx (lslImm is64 outR lhs cnt)
                | IK_SHR -> emitW ctx (lsrImm is64 outR lhs cnt)
                | IK_SAR ->
                    if insn.OpSize = 1 then emitW ctx (sxtb false SCR3 lhs); emitW ctx (asrImm false outR SCR3 cnt)
                    elif insn.OpSize = 2 then emitW ctx (sxth false SCR3 lhs); emitW ctx (asrImm false outR SCR3 cnt)
                    else emitW ctx (asrImm is64 outR lhs cnt)
                | IK_ROR -> emitW ctx (rorImm is64 outR lhs cnt)
                | _      -> emitW ctx (rorImm is64 outR lhs (w - cnt))
        else
            // Shift by CL (REG_RCX)
            match insn.Kind with
            | IK_SHL -> emitW ctx (lslv is64 outR lhs REG_RCX)
            | IK_SHR -> emitW ctx (lsrv is64 outR lhs REG_RCX)
            | IK_SAR -> emitW ctx (asrv is64 outR lhs REG_RCX)
            | IK_ROR -> emitW ctx (rorv is64 outR lhs REG_RCX)
            | _      ->
                emitW ctx (negReg is64 SCR3 REG_RCX)
                emitW ctx (rorv is64 outR lhs SCR3)
        if flagsLive && insn.Kind <> IK_ROL && insn.Kind <> IK_ROR then
            if insn.OpSize < 4 then
                let sh = if insn.OpSize = 1 then 24 else 16
                emitW ctx (lslImm false SCR3 outR sh)
                emitW ctx (cmpImm false SCR3 0)
            else
                emitW ctx (cmpImm is64 outR 0)
        if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then
            emitWriteOp ctx insn.Dst outR nextRip

    // ------------------------------------------------------------------------
    // Multiply & Divide
    // ------------------------------------------------------------------------
    | IK_IMUL2 ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let d = insn.Dst.Reg
        let s = emitReadOp ctx insn.Src SCR0 nextRip
        emitW ctx (mul is64 d d s)

    | IK_IMUL3 ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let d = insn.Dst.Reg
        let s1 = emitReadOp ctx insn.Src SCR0 nextRip
        let s2 = emitReadOp ctx insn.Src2 SCR1 nextRip
        emitW ctx (mul is64 d s1 s2)

    | IK_IMUL1 ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let s = emitReadOp ctx insn.Dst SCR0 nextRip
        if is64 then
            emitW ctx (smulh SCR1 REG_RAX s)
            emitW ctx (mul true REG_RAX REG_RAX s)
            emitW ctx (movReg true REG_RDX SCR1)
        else
            emitW ctx (smull SCR1 REG_RAX s)
            emitW ctx (uxtw REG_RAX SCR1)
            emitW ctx (lsrImm true REG_RDX SCR1 32)

    | IK_MUL ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let s = emitReadOp ctx insn.Dst SCR0 nextRip
        if is64 then
            emitW ctx (umulh SCR1 REG_RAX s)
            emitW ctx (mul true REG_RAX REG_RAX s)
            emitW ctx (movReg true REG_RDX SCR1)
        else
            emitW ctx (umull SCR1 REG_RAX s)
            emitW ctx (uxtw REG_RAX SCR1)
            emitW ctx (lsrImm true REG_RDX SCR1 32)

    | IK_IDIV ->
        let divisor = emitReadOp ctx insn.Dst SCR0 nextRip
        if is64 then
            emitW ctx (sdiv true SCR1 REG_RAX divisor)
            emitW ctx (msub true REG_RDX SCR1 divisor REG_RAX)
            emitW ctx (movReg true REG_RAX SCR1)
        else
            // Full 64-bit EDX:EAX signed divide by sign-extended 32-bit divisor
            emitW ctx (uxtw SCR1 REG_RAX)
            emitW ctx (orrRegS true SCR1 SCR1 REG_RDX Shift.LSL 32)
            emitW ctx (sxtw SCR2 divisor)
            emitW ctx (sdiv true SCR3 SCR1 SCR2)
            emitW ctx (msub true SCR2 SCR3 SCR2 SCR1)
            emitW ctx (uxtw REG_RAX SCR3)
            emitW ctx (uxtw REG_RDX SCR2)

    | IK_DIV ->
        let divisor = emitReadOp ctx insn.Dst SCR0 nextRip
        if is64 then
            emitW ctx (udiv true SCR1 REG_RAX divisor)
            emitW ctx (msub true REG_RDX SCR1 divisor REG_RAX)
            emitW ctx (movReg true REG_RAX SCR1)
        else
            emitW ctx (uxtw SCR1 REG_RAX)
            emitW ctx (orrRegS true SCR1 SCR1 REG_RDX Shift.LSL 32)
            emitW ctx (uxtw SCR2 divisor)
            emitW ctx (udiv true SCR3 SCR1 SCR2)
            emitW ctx (msub true SCR2 SCR3 SCR2 SCR1)
            emitW ctx (uxtw REG_RAX SCR3)
            emitW ctx (uxtw REG_RDX SCR2)

    // ------------------------------------------------------------------------
    // Conditional Move / Set / BitOps
    // ------------------------------------------------------------------------
    | IK_CMOVCC ->
        let cond = x86CondToArm64 insn.Cond
        let d = insn.Dst.Reg
        let s = emitReadOp ctx insn.Src SCR0 nextRip
        emitW ctx (csel is64 d s d cond)

    | IK_SETCC ->
        let cond = x86CondToArm64 insn.Cond
        emitW ctx (cset false SCR0 cond)
        emitWriteOp ctx insn.Dst SCR0 nextRip

    | IK_BT ->
        let lhs = emitReadOp ctx insn.Dst SCR0 nextRip
        let bit = emitReadOp ctx insn.Src SCR1 nextRip
        emitW ctx (lsrv is64 SCR2 lhs bit)
        emitW ctx (andImm is64 SCR2 SCR2 1UL)
        // Set canonical C = ~bit (i.e. CMP #0, bit -> C=1 if bit=0, C=0 if bit=1!)
        emitW ctx (subsReg is64 31 31 SCR2)

    | IK_BSF ->
        let s = emitReadOp ctx insn.Src SCR0 nextRip
        let d = insn.Dst.Reg
        emitW ctx (rbit is64 SCR1 s)
        emitW ctx (clz is64 SCR1 SCR1)
        emitW ctx (cmpImm is64 s 0)
        emitW ctx (csel is64 d d SCR1 Cond.EQ)

    | IK_BSR ->
        let s = emitReadOp ctx insn.Src SCR0 nextRip
        let d = insn.Dst.Reg
        emitW ctx (clz is64 SCR1 s)
        emitMovImm32 ctx SCR2 (if is64 then 63u else 31u)
        emitW ctx (subReg is64 SCR1 SCR2 SCR1)
        emitW ctx (cmpImm is64 s 0)
        emitW ctx (csel is64 d d SCR1 Cond.EQ)

    | IK_CMPXCHG ->
        let cur = emitReadOp ctx insn.Dst SCR0 nextRip
        let src = emitReadOp ctx insn.Src SCR1 nextRip
        let acc = emitReadOp ctx (opReg insn.OpSize REG_RAX) SCR2 nextRip
        emitW ctx (cmpReg is64 acc cur)
        emitW ctx (csel is64 SCR3 src cur Cond.EQ)
        emitWriteOp ctx insn.Dst SCR3 nextRip
        emitW ctx (csel is64 SCR2 acc cur Cond.EQ)
        emitWriteOp ctx (opReg insn.OpSize REG_RAX) SCR2 nextRip

    | IK_XADD ->
        let cur = emitReadOp ctx insn.Dst SCR0 nextRip
        let src = emitReadOp ctx insn.Src SCR1 nextRip
        emitW ctx (addsReg is64 SCR2 cur src)
        if cfLive then emitInvertCarry ctx
        emitWriteOp ctx insn.Src cur nextRip
        emitWriteOp ctx insn.Dst SCR2 nextRip

    // ------------------------------------------------------------------------
    // Control Flow (Direct Branch Block Chaining + Inline Hash Indirect Dispatch!)
    // ------------------------------------------------------------------------
    | IK_JMP_REL ->
        let target = uint64 (int64 nextRip + insn.Dst.Disp)
        emitDirectJump ctx target

    | IK_JCC_REL ->
        let target = uint64 (int64 nextRip + insn.Dst.Disp)
        let armCond = x86CondToArm64 insn.Cond
        let targetOff = tryFindBlockOffset ctx target
        if targetOff >= 0 then
            emitW ctx (bcond armCond (targetOff - ctx.Pos))
            emitDirectJump ctx nextRip
        else
            // Emit `B.<invCond> fallthrough`, then direct-patchable jump to `target`, then fallthrough!
            let bInvPos = ctx.Pos
            emitW ctx (bcond (Cond.invert armCond) 0)
            emitDirectJump ctx target
            let fallPos = ctx.Pos
            patchPcRel ctx.Code bInvPos (fallPos - bInvPos)
            emitDirectJump ctx nextRip

    | IK_CALL_REL ->
        let target = uint64 (int64 nextRip + insn.Dst.Disp)
        emitMovImm64 ctx SCR0 nextRip
        emitW ctx (ldstPre LdSt.Store 8 SCR0 REG_RSP (-8))
        emitDirectJump ctx target

    | IK_CALL_RM ->
        let targetR = emitReadOp ctx insn.Dst SCR0 nextRip
        if targetR <> SCR0 then emitW ctx (movReg true SCR0 targetR)
        emitMovImm64 ctx SCR1 nextRip
        emitW ctx (ldstPre LdSt.Store 8 SCR1 REG_RSP (-8))
        emitIndirectDispatch ctx

    | IK_JMP_RM ->
        let targetR = emitReadOp ctx insn.Dst SCR0 nextRip
        if targetR <> SCR0 then emitW ctx (movReg true SCR0 targetR)
        emitIndirectDispatch ctx

    | IK_RET ->
        let imm16 = int insn.Dst.Disp
        emitW ctx (ldstPost LdSt.Load 8 SCR0 REG_RSP 8)
        if imm16 > 0 then emitW ctx (addImm true REG_RSP REG_RSP imm16)
        emitIndirectDispatch ctx

    | IK_SYSCALL ->
        emitMovImm64 ctx SCR0 nextRip
        emitW ctx (strX SCR0 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_SYSCALL 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)

    | IK_INT3 ->
        emitMovImm64 ctx SCR0 nextRip
        emitW ctx (strX SCR0 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_INT3 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)

    // ------------------------------------------------------------------------
    // SSE / SSE2 Moves
    // ------------------------------------------------------------------------
    | IK_MOVSS ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then
            // Reg-to-reg MOVSS preserves upper 96 bits of Dst!
            emitW ctx (insS insn.Dst.Reg 0 insn.Src.Reg 0)
        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
            // Mem-to-reg MOVSS zeroes upper 96 bits (ARM64 LDR S naturally zeroes upper bits!)
            emitLoadFpMem ctx insn.Dst.Reg insn.Src 4 nextRip
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
            emitStoreFpMem ctx insn.Src.Reg insn.Dst 4 nextRip

    | IK_MOVSD ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then
            // Reg-to-reg MOVSD preserves upper 64 bits of Dst!
            emitW ctx (insD insn.Dst.Reg 0 insn.Src.Reg 0)
        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
            // Mem-to-reg MOVSD zeroes upper 64 bits (ARM64 LDR D naturally zeroes upper bits!)
            emitLoadFpMem ctx insn.Dst.Reg insn.Src 8 nextRip
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
            emitStoreFpMem ctx insn.Src.Reg insn.Dst 8 nextRip

    | IK_MOVAPS ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then
            if insn.Dst.Reg <> insn.Src.Reg then emitW ctx (movV16 insn.Dst.Reg insn.Src.Reg)
        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
            emitLoadFpMem ctx insn.Dst.Reg insn.Src 16 nextRip
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
            emitStoreFpMem ctx insn.Src.Reg insn.Dst 16 nextRip

    | IK_MOVD ->
        if insn.Dst.Kind = OP_XMM then
            let srcR = emitReadOp ctx insn.Src SCR0 nextRip
            emitW ctx (fmovToFp false insn.Dst.Reg srcR) // zeroes upper 96 bits!
        else
            emitW ctx (fmovFromFp false SCR0 insn.Src.Reg)
            emitWriteOp ctx insn.Dst SCR0 nextRip

    | IK_MOVQ ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then
            // MOVQ xmm, xmm: copies low 64 bits and ZEROES upper 64 bits!
            emitW ctx (fmovReg true insn.Dst.Reg insn.Src.Reg)
        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
            emitLoadFpMem ctx insn.Dst.Reg insn.Src 8 nextRip
        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_REG then
            emitW ctx (fmovToFp true insn.Dst.Reg insn.Src.Reg)
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
            emitStoreFpMem ctx insn.Src.Reg insn.Dst 8 nextRip
        elif insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_XMM then
            emitW ctx (fmovFromFp true insn.Dst.Reg insn.Src.Reg)

    | IK_MOVLPS ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
            emitLoadFpMem ctx VSCR0 insn.Src 8 nextRip
            emitW ctx (insD insn.Dst.Reg 0 VSCR0 0) // preserves upper 64 bits!
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
            emitStoreFpMem ctx insn.Src.Reg insn.Dst 8 nextRip

    | IK_MOVHPS ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
            emitLoadFpMem ctx VSCR0 insn.Src 8 nextRip
            emitW ctx (insD insn.Dst.Reg 1 VSCR0 0)
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
            emitW ctx (insD VSCR0 0 insn.Src.Reg 1)
            emitStoreFpMem ctx VSCR0 insn.Dst 8 nextRip

    | IK_MOVLHPS ->
        emitW ctx (insD insn.Dst.Reg 1 insn.Src.Reg 0)

    | IK_MOVHLPS ->
        emitW ctx (insD insn.Dst.Reg 0 insn.Src.Reg 1)

    // ------------------------------------------------------------------------
    // SSE / SSE2 Scalar Floating-Point (preserves upper lanes via INS!)
    // ------------------------------------------------------------------------
    | IK_ADDSS | IK_SUBSS | IK_MULSS | IK_DIVSS | IK_MINSS | IK_MAXSS | IK_SQRTSS ->
        let vd = insn.Dst.Reg
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src 4 nextRip; VSCR1
        match insn.Kind with
        | IK_ADDSS  -> emitW ctx (fadd false VSCR0 vd vs)
        | IK_SUBSS  -> emitW ctx (fsub false VSCR0 vd vs)
        | IK_MULSS  -> emitW ctx (fmul false VSCR0 vd vs)
        | IK_DIVSS  -> emitW ctx (fdiv false VSCR0 vd vs)
        | IK_MINSS  -> emitW ctx (fmin false VSCR0 vd vs)
        | IK_MAXSS  -> emitW ctx (fmax false VSCR0 vd vs)
        | _         -> emitW ctx (fsqrt false VSCR0 vs)
        emitW ctx (insS vd 0 VSCR0 0)

    | IK_ADDSD | IK_SUBSD | IK_MULSD | IK_DIVSD | IK_MINSD | IK_MAXSD | IK_SQRTSD ->
        let vd = insn.Dst.Reg
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src 8 nextRip; VSCR1
        match insn.Kind with
        | IK_ADDSD  -> emitW ctx (fadd true VSCR0 vd vs)
        | IK_SUBSD  -> emitW ctx (fsub true VSCR0 vd vs)
        | IK_MULSD  -> emitW ctx (fmul true VSCR0 vd vs)
        | IK_DIVSD  -> emitW ctx (fdiv true VSCR0 vd vs)
        | IK_MINSD  -> emitW ctx (fmin true VSCR0 vd vs)
        | IK_MAXSD  -> emitW ctx (fmax true VSCR0 vd vs)
        | _         -> emitW ctx (fsqrt true VSCR0 vs)
        emitW ctx (insD vd 0 VSCR0 0)

    | IK_UCOMISS | IK_UCOMISD ->
        let dbl = insn.Kind = IK_UCOMISD
        let sz = if dbl then 8 else 4
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src sz nextRip; VSCR1
        emitW ctx (fcmp dbl insn.Dst.Reg vs)

    // ------------------------------------------------------------------------
    // SSE / SSE2 Packed Floating-Point (.4S & .2D)
    // ------------------------------------------------------------------------
    | IK_ADDPS | IK_SUBPS | IK_MULPS | IK_DIVPS | IK_MINPS | IK_MAXPS | IK_SQRTPS ->
        let vd = insn.Dst.Reg
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src 16 nextRip; VSCR1
        match insn.Kind with
        | IK_ADDPS  -> emitW ctx (vfadd4s vd vd vs)
        | IK_SUBPS  -> emitW ctx (vfsub4s vd vd vs)
        | IK_MULPS  -> emitW ctx (vfmul4s vd vd vs)
        | IK_DIVPS  -> emitW ctx (vfdiv4s vd vd vs)
        | IK_MINPS  -> emitW ctx (vfmin4s vd vd vs)
        | IK_MAXPS  -> emitW ctx (vfmax4s vd vd vs)
        | _         -> emitW ctx (vfsqrt4s vd vs)

    | IK_ADDPD | IK_SUBPD | IK_MULPD | IK_DIVPD | IK_MINPD | IK_MAXPD | IK_SQRTPD ->
        let vd = insn.Dst.Reg
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src 16 nextRip; VSCR1
        match insn.Kind with
        | IK_ADDPD  -> emitW ctx (vfadd2d vd vd vs)
        | IK_SUBPD  -> emitW ctx (vfsub2d vd vd vs)
        | IK_MULPD  -> emitW ctx (vfmul2d vd vd vs)
        | IK_DIVPD  -> emitW ctx (vfdiv2d vd vd vs)
        | IK_MINPD  -> emitW ctx (vfmin2d vd vd vs)
        | IK_MAXPD  -> emitW ctx (vfmax2d vd vd vs)
        | _         -> emitW ctx (vfsqrt2d vd vs)

    | IK_CMPPS | IK_CMPPD ->
        let isPd = insn.Kind = IK_CMPPD
        let vd = insn.Dst.Reg
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src 16 nextRip; VSCR1
        let pred = insn.Cond &&& 7
        if not isPd then
            match pred with
            | 0 -> emitW ctx (vfcmeq4s vd vd vs)
            | 1 -> emitW ctx (vfcmgt4s vd vs vd) // vd < vs <=> vs > vd
            | 2 -> emitW ctx (vfcmge4s vd vs vd) // vd <= vs <=> vs >= vd
            | 3 -> emitW ctx (vfcmeq4s VSCR0 vd vd); emitW ctx (vfcmeq4s VSCR2 vs vs); emitW ctx (vand16b VSCR0 VSCR0 VSCR2); emitW ctx (vmvn16b vd VSCR0)
            | 4 -> emitW ctx (vfcmeq4s VSCR0 vd vs); emitW ctx (vmvn16b vd VSCR0)
            | 5 -> emitW ctx (vfcmgt4s VSCR0 vs vd); emitW ctx (vmvn16b vd VSCR0)
            | 6 -> emitW ctx (vfcmge4s VSCR0 vs vd); emitW ctx (vmvn16b vd VSCR0)
            | _ -> emitW ctx (vfcmeq4s VSCR0 vd vd); emitW ctx (vfcmeq4s VSCR2 vs vs); emitW ctx (vand16b vd VSCR0 VSCR2)
        else
            match pred with
            | 0 -> emitW ctx (vfcmeq2d vd vd vs)
            | 1 -> emitW ctx (vfcmgt2d vd vs vd)
            | 2 -> emitW ctx (vfcmge2d vd vs vd)
            | 3 -> emitW ctx (vfcmeq2d VSCR0 vd vd); emitW ctx (vfcmeq2d VSCR2 vs vs); emitW ctx (vand16b VSCR0 VSCR0 VSCR2); emitW ctx (vmvn16b vd VSCR0)
            | 4 -> emitW ctx (vfcmeq2d VSCR0 vd vs); emitW ctx (vmvn16b vd VSCR0)
            | 5 -> emitW ctx (vfcmgt2d VSCR0 vs vd); emitW ctx (vmvn16b vd VSCR0)
            | 6 -> emitW ctx (vfcmge2d VSCR0 vs vd); emitW ctx (vmvn16b vd VSCR0)
            | _ -> emitW ctx (vfcmeq2d VSCR0 vd vd); emitW ctx (vfcmeq2d VSCR2 vs vs); emitW ctx (vand16b vd VSCR0 VSCR2)

    // ------------------------------------------------------------------------
    // SSE / SSE2 Bitwise, Integer & Shuffle
    // ------------------------------------------------------------------------
    | IK_XORPS ->
        let vd = insn.Dst.Reg
        if insn.Src.Kind = OP_XMM && insn.Src.Reg = vd then
            emitW ctx (moviZeroQ vd) // 1-cycle zeroing idiom!
        else
            let vs =
                if insn.Src.Kind = OP_XMM then insn.Src.Reg
                else emitLoadFpMem ctx VSCR1 insn.Src 16 nextRip; VSCR1
            emitW ctx (veor16b vd vd vs)

    | IK_ANDPS | IK_ORPS | IK_ANDNPS | IK_PADDD | IK_PSUBD | IK_PMULLD | IK_PCMPEQD | IK_PCMPGTD
    | IK_UNPCKLPS | IK_UNPCKHPS | IK_UNPCKLPD | IK_UNPCKHPD ->
        let vd = insn.Dst.Reg
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src 16 nextRip; VSCR1
        match insn.Kind with
        | IK_ANDPS    -> emitW ctx (vand16b vd vd vs)
        | IK_ORPS     -> emitW ctx (vorr16b vd vd vs)
        | IK_ANDNPS   -> emitW ctx (vbic16b vd vs vd) // (~vd) & vs = BIC vs, vd!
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
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src 16 nextRip; VSCR1
        let imm = insn.Cond
        if imm = 0x00 then emitW ctx (dup4s vd vs 0)
        elif imm = 0x55 then emitW ctx (dup4s vd vs 1)
        elif imm = 0xAA then emitW ctx (dup4s vd vs 2)
        elif imm = 0xFF then emitW ctx (dup4s vd vs 3)
        else
            emitW ctx (insS VSCR2 0 vs (imm &&& 3))
            emitW ctx (insS VSCR2 1 vs ((imm >>> 2) &&& 3))
            emitW ctx (insS VSCR2 2 vs ((imm >>> 4) &&& 3))
            emitW ctx (insS VSCR2 3 vs ((imm >>> 6) &&& 3))
            emitW ctx (movV16 vd VSCR2)

    | IK_SHUFPS ->
        let vd = insn.Dst.Reg
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src 16 nextRip; VSCR1
        let imm = insn.Cond
        if vd = vs && imm = 0x00 then emitW ctx (dup4s vd vd 0)
        elif vd = vs && imm = 0x55 then emitW ctx (dup4s vd vd 1)
        elif vd = vs && imm = 0xAA then emitW ctx (dup4s vd vd 2)
        elif vd = vs && imm = 0xFF then emitW ctx (dup4s vd vd 3)
        else
            emitW ctx (insS VSCR2 0 vd (imm &&& 3))
            emitW ctx (insS VSCR2 1 vd ((imm >>> 2) &&& 3))
            emitW ctx (insS VSCR2 2 vs ((imm >>> 4) &&& 3))
            emitW ctx (insS VSCR2 3 vs ((imm >>> 6) &&& 3))
            emitW ctx (movV16 vd VSCR2)

    | IK_SHUFPD ->
        let vd = insn.Dst.Reg
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src 16 nextRip; VSCR1
        let imm = insn.Cond
        emitW ctx (insD VSCR2 0 vd (imm &&& 1))
        emitW ctx (insD VSCR2 1 vs ((imm >>> 1) &&& 1))
        emitW ctx (movV16 vd VSCR2)

    | IK_PSLLD_IMM ->
        let vd = insn.Dst.Reg
        let sh = insn.Cond
        if sh >= 32 then emitW ctx (moviZeroQ vd)
        elif sh > 0 then emitW ctx (vshl4s vd vd sh)

    | IK_PSRLD_IMM ->
        let vd = insn.Dst.Reg
        let sh = insn.Cond
        if sh >= 32 then emitW ctx (moviZeroQ vd)
        elif sh > 0 then emitW ctx (vushr4s vd vd sh)

    | IK_PSRAD_IMM ->
        let vd = insn.Dst.Reg
        let sh = if insn.Cond > 31 then 31 else insn.Cond
        if sh > 0 then emitW ctx (vsshr4s vd vd sh)

    | IK_MOVMSKPD ->
        let rd = insn.Dst.Reg
        let vs = insn.Src.Reg
        emitW ctx (umovD SCR0 vs 0)
        emitW ctx (lsrImm true SCR0 SCR0 63)
        emitW ctx (umovD SCR1 vs 1)
        emitW ctx (lsrImm true SCR1 SCR1 63)
        emitW ctx (orrRegS false rd SCR0 SCR1 Shift.LSL 1)

    | IK_MOVMSKPS ->
        let rd = insn.Dst.Reg
        let vs = insn.Src.Reg
        emitW ctx (umovS SCR0 vs 0)
        emitW ctx (lsrImm false SCR0 SCR0 31)
        emitW ctx (umovS SCR1 vs 1)
        emitW ctx (lsrImm false SCR1 SCR1 31)
        emitW ctx (orrRegS false SCR0 SCR0 SCR1 Shift.LSL 1)
        emitW ctx (umovS SCR1 vs 2)
        emitW ctx (lsrImm false SCR1 SCR1 31)
        emitW ctx (orrRegS false SCR0 SCR0 SCR1 Shift.LSL 2)
        emitW ctx (umovS SCR1 vs 3)
        emitW ctx (lsrImm false SCR1 SCR1 31)
        emitW ctx (orrRegS false rd SCR0 SCR1 Shift.LSL 3)

    // ------------------------------------------------------------------------
    // SSE / SSE2 Conversions
    // ------------------------------------------------------------------------
    | IK_CVTSI2SS | IK_CVTSI2SD ->
        let dbl = insn.Kind = IK_CVTSI2SD
        let vd = insn.Dst.Reg
        let srcR = emitReadOp ctx insn.Src SCR0 nextRip
        emitW ctx (scvtf (insn.OpSize = 8) dbl VSCR0 srcR)
        if dbl then emitW ctx (insD vd 0 VSCR0 0) else emitW ctx (insS vd 0 VSCR0 0)

    | IK_CVTTSS2SI | IK_CVTTSD2SI ->
        let dbl = insn.Kind = IK_CVTTSD2SI
        let sz = if dbl then 8 else 4
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src sz nextRip; VSCR1
        emitW ctx (fcvtzs (insn.OpSize = 8) dbl insn.Dst.Reg vs)

    | IK_CVTSS2SI | IK_CVTSD2SI ->
        let dbl = insn.Kind = IK_CVTSD2SI
        let sz = if dbl then 8 else 4
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src sz nextRip; VSCR1
        emitW ctx (fcvtns (insn.OpSize = 8) dbl insn.Dst.Reg vs)

    | IK_CVTSS2SD ->
        let vd = insn.Dst.Reg
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src 4 nextRip; VSCR1
        emitW ctx (fcvtStoD VSCR0 vs)
        emitW ctx (insD vd 0 VSCR0 0)

    | IK_CVTSD2SS ->
        let vd = insn.Dst.Reg
        let vs =
            if insn.Src.Kind = OP_XMM then insn.Src.Reg
            else emitLoadFpMem ctx VSCR1 insn.Src 8 nextRip; VSCR1
        emitW ctx (fcvtDtoS VSCR0 vs)
        emitW ctx (insS vd 0 VSCR0 0)

    | _ ->
        // Unknown/invalid instruction: exit cleanly with EXIT_INVALID
        emitMovImm64 ctx SCR0 insn.Addr
        emitW ctx (strX SCR0 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_INVALID 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)
    elidedCount

// ============================================================================
// Basic Block Translator Entry Point
// ============================================================================

/// Decode and translate one x86_64 basic block at `guestPc` (mapped inside `guestCode` at `guestBase`)
/// into `ctx.Code`, performing backward dead-flag elision and patching any pending direct branches.
/// Returns the ARM64 byte offset of the translated block entry.
let translateBasicBlock (ctx: JitContext) (guestCode: byte[]) (guestBase: uint64) (guestPc: uint64) : int =
    let existing = tryFindBlockOffset ctx guestPc
    if existing >= 0 then existing
    else
        let insns, count = decodeBasicBlock guestCode guestBase guestPc 128
        let liveFlags = computeLiveFlags insns count
        let startOff = ctx.Pos
        let mutable elided = 0

        let mutable i = 0
        while i < count do
            let cur = insns.[i]
            // Peephole: `MOVAPS Vd, Vs; SHUFPS Vd, Vs, 0x00/0x55/0xAA/0xFF` -> single `DUP Vd.4S, Vs.S[lane]`!
            if i + 1 < count
               && cur.Kind = IK_MOVAPS && cur.Dst.Kind = OP_XMM && cur.Src.Kind = OP_XMM
               && insns.[i + 1].Kind = IK_SHUFPS
               && insns.[i + 1].Dst.Kind = OP_XMM && insns.[i + 1].Src.Kind = OP_XMM
               && insns.[i + 1].Dst.Reg = cur.Dst.Reg && insns.[i + 1].Src.Reg = cur.Src.Reg
               && (insns.[i + 1].Cond = 0x00 || insns.[i + 1].Cond = 0x55 || insns.[i + 1].Cond = 0xAA || insns.[i + 1].Cond = 0xFF) then
                let lane = insns.[i + 1].Cond &&& 3
                emitW ctx (dup4s cur.Dst.Reg cur.Src.Reg lane)
                i <- i + 2
            else
                elided <- elided + translateInsn ctx cur liveFlags.[i]
                i <- i + 1

        // If block hit maxInsns without a terminator, chain directly to fallthrough PC!
        if count > 0 then
            let last = insns.[count - 1]
            if not (isBlockTerminator last.Kind) then
                emitDirectJump ctx (last.Addr + uint64 last.Length)
        else
            emitMovImm64 ctx SCR0 guestPc
            emitW ctx (strX SCR0 REG_STATE OFF_RIP)
            emitW ctx (movz false SCR1 EXIT_INVALID 0)
            emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
            emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
            emitW ctx (br SCR1)

        let arm64Insns = (ctx.Pos - startOff) / 4
        ctx.TotalX64Insns <- ctx.TotalX64Insns + count
        ctx.TotalArm64Insns <- ctx.TotalArm64Insns + arm64Insns
        ctx.TotalDeadFlagsElided <- ctx.TotalDeadFlagsElided + elided

        registerBlock ctx guestPc startOff count elided
        patchDirectBranchesFor ctx guestPc startOff |> ignore
        startOff
