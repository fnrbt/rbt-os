/// Freestanding pure-F# Tier-1 Basic-Block x86_64 -> ARM64 Dynamic Binary Translator
/// (`Rbt.X64ToArm64.Translator`), built directly on `Js.Asm.Arm64Asm` + `Arm64Neon`.
///
/// Supports both:
///   1. Direct flat-memory translation (`UseSoftTlb = false`) for standalone unit tests & Tier-2 SSA.
///   2. Full 48-bit x86_64 paged Ring-3 guest execution (`UseSoftTlb = true`) with an inline
///      flag-preserving Software TLB (`X27 = SoftTlb*`), pure-ARM64 4-level x86_64 PML4 walker
///      (`SlowTlbFillRead` / `SlowTlbFillWrite`), fault-atomic stack/string ops, exact faulting RIP
///      recovery via `FaultSites`, and timer-slice budget preemption.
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
let REG_TLB = 27
[<Literal>]
let REG_HOST_SP = 28

[<Literal>]
let VSCR0 = 16
[<Literal>]
let VSCR1 = 17
[<Literal>]
let VSCR2 = 18
[<Literal>]
let VSCR3 = 19

// CpuState byte offsets (576-byte struct)
[<Literal>]
let OFF_GPR          = 0     // 16 * 8 = 128 bytes (x86 order: RAX,RCX,RDX,RBX,RSP,RBP,RSI,RDI,R8..R15)
[<Literal>]
let OFF_XMM          = 128   // 16 * 16 = 256 bytes (XMM0..XMM15)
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
let OFF_TEB_PTR      = 432   // uint64 (GS_BASE)
[<Literal>]
let OFF_FS_PTR       = 440   // uint64 (FS_BASE)
[<Literal>]
let OFF_NZCV         = 448   // uint64 (ARM64 NZCV)
[<Literal>]
let OFF_THUNK_ID     = 456   // uint64
[<Literal>]
let OFF_DF           = 464   // uint64 (0 = forward, 1 = backward)
[<Literal>]
let OFF_CR3          = 472   // uint64 (guest x86_64 PML4 physical address)
[<Literal>]
let OFF_TLB_PTR      = 480   // uint64 (SoftTlb* = 512 entries * 32 bytes = 16 KiB)
[<Literal>]
let OFF_FAULT_ADDR   = 488   // uint64 (CR2)
[<Literal>]
let OFF_FAULT_ERR    = 496   // uint64 (x86 #PF error code)
[<Literal>]
let OFF_FAULT_LR     = 504   // uint64 (ARM64 LR at fault site)
[<Literal>]
let OFF_BUDGET       = 512   // uint64 (remaining block budget)
[<Literal>]
let OFF_TMP_NZCV     = 520   // uint64 (scratch NZCV during SlowTlbFill)
[<Literal>]
let OFF_MXCSR        = 528   // uint64
[<Literal>]
let OFF_INT_VEC      = 536   // uint64 (vector for INT imm8 / #DE / #UD)
[<Literal>]
let OFF_SLOW_READ    = 544   // uint64 (absolute code ptr of SlowTlbFillRead)
[<Literal>]
let OFF_SLOW_WRITE   = 552   // uint64 (absolute code ptr of SlowTlbFillWrite)
[<Literal>]
let OFF_FAULT_SIZE   = 560   // uint64 (access size on cross-page)
[<Literal>]
let OFF_FAULT_WRITE  = 568   // uint64 (0=read, 1=write on cross-page)
[<Literal>]
let OFF_FCW          = 576   // uint64 (x87 FPU Control Word, default 0x027F)
[<Literal>]
let CPU_STATE_SIZE   = 584

[<Literal>]
let EXIT_NONE      = 0
[<Literal>]
let EXIT_HALT      = 1
[<Literal>]
let EXIT_MISS      = 2
[<Literal>]
let EXIT_SYSCALL   = 3
[<Literal>]
let EXIT_INT3      = 4
[<Literal>]
let EXIT_INVALID   = 5
[<Literal>]
let EXIT_THUNK     = 6
[<Literal>]
let EXIT_PF        = 7
[<Literal>]
let EXIT_CROSSPAGE = 8
[<Literal>]
let EXIT_BUDGET    = 9
[<Literal>]
let EXIT_INT       = 10
[<Literal>]
let EXIT_UD        = 11
[<Literal>]
let EXIT_DIV0      = 12

[<Literal>]
let HTAB_BITS = 14
[<Literal>]
let HTAB_SIZE = 16384        // 1 << 14 entries (16 bytes each = 256 KiB)
[<Literal>]
let HTAB_MASK = 0x3FFFUL

[<Literal>]
let SOFT_TLB_BITS    = 9
[<Literal>]
let SOFT_TLB_ENTRIES = 512   // 512 * 32 bytes = 16 KiB (fits in L1D!)
[<Literal>]
let SOFT_TLB_BYTES   = 16384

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

[<Struct>]
type FaultSite =
    { Arm64LrOffset: int    // Byte offset in JIT code cache right after BL SlowTlbFill
      GuestRip: uint64 }

type JitContext =
    { Code: byte[]
      mutable Pos: int
      mutable WindowBase: int        // Base offset in global CodeCache mapped to Code.[0] (0 for flat ctx)
      mutable UseSoftTlb: bool
      mutable EntryTrampOffset: int
      mutable ExitTrampOffset: int
      mutable HaltStubOffset: int
      mutable SlowReadOffset: int
      mutable SlowWriteOffset: int
      Blocks: BlockEntry[]
      mutable BlockCount: int
      Patches: PatchSite[]
      mutable PatchCount: int
      FaultSites: FaultSite[]
      mutable FaultSiteCount: int
      // Open-addressed hash map: GuestPc -> BlockEntry index + 1 (0 = empty)
      BlockMapKeys: uint64[]
      BlockMapVals: int[]
      BlockMapMask: int
      // Optional external lookup/record hooks for paged multi-CR3 kernel mode
      mutable ExternalLookupBlock: (uint64 -> int) option
      mutable CurInsnRip: uint64
      mutable TotalX64Insns: int
      mutable TotalArm64Insns: int
      mutable TotalDeadFlagsElided: int
      mutable TotalDirectPatches: int
      mutable TotalThunksRegistered: int }

let createContext (codeCapacity: int) : JitContext =
    let mapSize = 16384
    { Code = Array.zeroCreate<byte> codeCapacity
      Pos = 0
      WindowBase = 0
      UseSoftTlb = false
      EntryTrampOffset = 0
      ExitTrampOffset = 0
      HaltStubOffset = 0
      SlowReadOffset = 0
      SlowWriteOffset = 0
      Blocks = Array.zeroCreate<BlockEntry> 4096
      BlockCount = 0
      Patches = Array.zeroCreate<PatchSite> 8192
      PatchCount = 0
      FaultSites = Array.zeroCreate<FaultSite> 16
      FaultSiteCount = 0
      BlockMapKeys = Array.zeroCreate<uint64> mapSize
      BlockMapVals = Array.zeroCreate<int> mapSize
      BlockMapMask = mapSize - 1
      ExternalLookupBlock = None
      CurInsnRip = 0UL
      TotalX64Insns = 0
      TotalArm64Insns = 0
      TotalDeadFlagsElided = 0
      TotalDirectPatches = 0
      TotalThunksRegistered = 0 }

/// Lightweight local staging context for paged kernel mode (writes into a small reusable `scratchBuf`
/// anchored at `windowBase` in the raw physical executable CodeCache; zero global heap retention!).
let createStagedPagedContext
    (scratchBuf: byte[])
    (windowBase: int)
    (entryOff: int)
    (exitOff: int)
    (haltOff: int)
    (slowReadOff: int)
    (slowWriteOff: int)
    (lookupBlock: uint64 -> int) : JitContext =
    { Code = scratchBuf
      Pos = windowBase
      WindowBase = windowBase
      UseSoftTlb = true
      EntryTrampOffset = entryOff
      ExitTrampOffset = exitOff
      HaltStubOffset = haltOff
      SlowReadOffset = slowReadOff
      SlowWriteOffset = slowWriteOff
      Blocks = [||]
      BlockCount = 0
      Patches = Array.zeroCreate<PatchSite> 128
      PatchCount = 0
      FaultSites = Array.zeroCreate<FaultSite> 256
      FaultSiteCount = 0
      BlockMapKeys = [||]
      BlockMapVals = [||]
      BlockMapMask = 0
      ExternalLookupBlock = Some lookupBlock
      CurInsnRip = 0UL
      TotalX64Insns = 0
      TotalArm64Insns = 0
      TotalDeadFlagsElided = 0
      TotalDirectPatches = 0
      TotalThunksRegistered = 0 }

let inline emitW (ctx: JitContext) (w: uint32) =
    let localOff = ctx.Pos - ctx.WindowBase
    writeWord ctx.Code localOff w
    ctx.Pos <- ctx.Pos + 4

let inline private patchLocalPcRel (ctx: JitContext) (globalPos: int) (relBytes: int) =
    patchPcRel ctx.Code (globalPos - ctx.WindowBase) relBytes

let emitWords (ctx: JitContext) (ws: uint32[]) =
    for i = 0 to ws.Length - 1 do
        emitW ctx ws.[i]

let emitMovImm64 (ctx: JitContext) (rd: int) (v: uint64) =
    emitWords ctx (movImm true rd v)

let emitMovImm32 (ctx: JitContext) (rd: int) (v: uint32) =
    emitWords ctx (movImm false rd (uint64 v))

let tryFindBlockOffset (ctx: JitContext) (guestPc: uint64) : int =
    match ctx.ExternalLookupBlock with
    | Some fn -> fn guestPc
    | None ->
        if ctx.BlockMapMask = 0 then -1
        else
            let mutable idx = int ((guestPc >>> 1) ^^^ (guestPc >>> 15)) &&& ctx.BlockMapMask
            let mutable found = -1
            let mutable scanning = true
            while scanning do
                let v = ctx.BlockMapVals.[idx]
                if v = 0 then scanning <- false
                elif ctx.BlockMapKeys.[idx] = guestPc then
                    found <- ctx.Blocks.[v - 1].Arm64Offset
                    scanning <- false
                else idx <- (idx + 1) &&& ctx.BlockMapMask
            found

let registerBlock (ctx: JitContext) (guestPc: uint64) (arm64Off: int) (insnCount: int) (elidedFlags: int) =
    if ctx.BlockMapMask <> 0 && ctx.BlockCount < ctx.Blocks.Length then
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

let private addFaultSite (ctx: JitContext) (lrOffset: int) (guestRip: uint64) =
    let n = ctx.FaultSiteCount
    if n < ctx.FaultSites.Length then
        ctx.FaultSites.[n] <- { Arm64LrOffset = lrOffset; GuestRip = guestRip }
        ctx.FaultSiteCount <- n + 1

/// Patch any pending direct branches targeting `guestPc` directly to `targetArm64Off` (1-insn B!).
let patchDirectBranchesFor (ctx: JitContext) (guestPc: uint64) (targetArm64Off: int) : int =
    let mutable patched = 0
    let mutable writeIdx = 0
    for i = 0 to ctx.PatchCount - 1 do
        let site = ctx.Patches.[i]
        if site.TargetGuestPc = guestPc then
            let rel = targetArm64Off - site.CodeOffset
            writeWord ctx.Code (site.CodeOffset - ctx.WindowBase) (b rel)
            patched <- patched + 1
            ctx.TotalDirectPatches <- ctx.TotalDirectPatches + 1
        else
            ctx.Patches.[writeIdx] <- site
            writeIdx <- writeIdx + 1
    ctx.PatchCount <- writeIdx
    patched

// ============================================================================
// Entry / Exit / Halt Trampolines + Pure-ARM64 4-level x86_64 PML4 Walker
// ============================================================================

/// Emit inline budget check (does NOT clobber NZCV!) before exiting/branching to `targetInReg` (or `nextPc`).
let private emitBudgetCheckReg (ctx: JitContext) (targetReg: int) =
    if ctx.UseSoftTlb then
        emitW ctx (ldrX SCR5 REG_STATE OFF_BUDGET)
        emitW ctx (subImm true SCR5 SCR5 1)
        emitW ctx (strX SCR5 REG_STATE OFF_BUDGET)
        let okPos = ctx.Pos
        emitW ctx (cbnz true SCR5 0)
        // Budget expired: save target RIP and exit with EXIT_BUDGET
        emitW ctx (strX targetReg REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_BUDGET 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)
        patchLocalPcRel ctx okPos (ctx.Pos - okPos)

let private emitBudgetCheckImm (ctx: JitContext) (targetPc: uint64) =
    if ctx.UseSoftTlb then
        emitW ctx (ldrX SCR5 REG_STATE OFF_BUDGET)
        emitW ctx (subImm true SCR5 SCR5 1)
        emitW ctx (strX SCR5 REG_STATE OFF_BUDGET)
        let okPos = ctx.Pos
        emitW ctx (cbnz true SCR5 0)
        emitMovImm64 ctx SCR0 targetPc
        emitW ctx (strX SCR0 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_BUDGET 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)
        patchLocalPcRel ctx okPos (ctx.Pos - okPos)

/// Emit inline 7-instruction direct-mapped hash table dispatch for target guest PC in `SCR0` (X16).
let emitIndirectDispatch (ctx: JitContext) =
    emitBudgetCheckReg ctx SCR0
    // X16 = target guest_pc
    emitW ctx (lsrImm true SCR1 SCR0 1)                          // X17 = guest_pc >> 1
    emitW ctx (andImm true SCR1 SCR1 HTAB_MASK)                  // X17 &= HTAB_MASK
    emitW ctx (addRegS true SCR1 REG_HTAB SCR1 Shift.LSL 4)      // X17 = htab + idx * 16
    emitW ctx (ldpX PairMode.Offset SCR2 SCR3 SCR1 0)            // X21 = entry.pc, X22 = entry.arm64
    emitW ctx (eorReg true SCR2 SCR2 SCR0)                       // entry.pc == target? (NZCV-safe!)
    let bnePos = ctx.Pos
    emitW ctx (cbnz true SCR2 8)                                 // miss -> +8 bytes (past BR)
    emitW ctx (br SCR3)                                          // HIT -> jump to translated block!
    // Miss path:
    let missPos = ctx.Pos
    patchLocalPcRel ctx bnePos (missPos - bnePos)
    emitW ctx (strX SCR0 REG_STATE OFF_RIP)
    emitW ctx (movz false SCR1 EXIT_MISS 0)
    emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
    emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
    emitW ctx (br SCR1)

/// Emit the pure-ARM64 4-level x86_64 PML4 walker (`SlowTlbFillRead` / `SlowTlbFillWrite`).
/// Contract:
///   In:  X23 (SCR4) = guest_va, X24 (SCR5) = access bytes (1..16), X30 (LR) = return site
///   Out: X23 (SCR4) = host_pa, SoftTlb[idx] updated, ALL X0..X15/SCR0..SCR3/V0..V15/NZCV PRESERVED!
///   On fault or cross-page: restores NZCV, writes OFF_FAULT_* & OFF_EXIT_REASON, branches to ExitTramp.
let private emitSlowTlbFill (ctx: JitContext) (isWrite: bool) =
    // Save guest NZCV (we use CMP inside the walker)
    emitW ctx (mrsNzcv SCR7)
    emitW ctx (strX SCR7 REG_STATE OFF_TMP_NZCV)

    // 1. Check cross-page: ((guest_va + bytes - 1) ^ guest_va) >> 12 != 0
    emitW ctx (subImm true SCR6 SCR5 1)
    emitW ctx (addReg true SCR6 SCR4 SCR6)
    emitW ctx (eorReg true SCR6 SCR6 SCR4)
    emitW ctx (lsrImm true SCR6 SCR6 12)
    let crossPageBr = ctx.Pos
    emitW ctx (cbnz true SCR6 0)

    // 2. Check canonical user VA: (guest_va >> 47) == 0
    emitW ctx (lsrImm true SCR6 SCR4 47)
    let nonCanonBr = ctx.Pos
    emitW ctx (cbnz true SCR6 0)

    // 3. Load PML4 root from [X19, #OFF_CR3]
    emitW ctx (ldrX SCR6 REG_STATE OFF_CR3)
    let nullCr3Br = ctx.Pos
    emitW ctx (cbz true SCR6 0)

    // Track cumulative Write permission across all 4 levels in SCR5 (bit 1 = 2)
    emitW ctx (movz true SCR5 2 0)

    // Level 4 (PML4, bits 39..47)
    emitW ctx (ubfx true SCR7 SCR4 39 9)
    emitW ctx (ldstReg LdSt.Load 8 SCR6 SCR6 SCR7 true)
    let pfL4a = ctx.Pos in emitW ctx (tbz SCR6 0 0)
    let pfL4b = ctx.Pos in emitW ctx (tbz SCR6 2 0)
    let pfL4c = ctx.Pos in emitW ctx (tbnz SCR6 7 0)
    emitW ctx (andReg true SCR5 SCR5 SCR6)
    emitW ctx (ubfx true SCR6 SCR6 12 40)
    emitW ctx (lslImm true SCR6 SCR6 12)

    // Level 3 (PDPT, bits 30..38)
    emitW ctx (ubfx true SCR7 SCR4 30 9)
    emitW ctx (ldstReg LdSt.Load 8 SCR6 SCR6 SCR7 true)
    let pfL3a = ctx.Pos in emitW ctx (tbz SCR6 0 0)
    let pfL3b = ctx.Pos in emitW ctx (tbz SCR6 2 0)
    let pfL3c = ctx.Pos in emitW ctx (tbnz SCR6 7 0)
    emitW ctx (andReg true SCR5 SCR5 SCR6)
    emitW ctx (ubfx true SCR6 SCR6 12 40)
    emitW ctx (lslImm true SCR6 SCR6 12)

    // Level 2 (PD, bits 21..29)
    emitW ctx (ubfx true SCR7 SCR4 21 9)
    emitW ctx (ldstReg LdSt.Load 8 SCR6 SCR6 SCR7 true)
    let pfL2a = ctx.Pos in emitW ctx (tbz SCR6 0 0)
    let pfL2b = ctx.Pos in emitW ctx (tbz SCR6 2 0)
    let pfL2c = ctx.Pos in emitW ctx (tbnz SCR6 7 0)
    emitW ctx (andReg true SCR5 SCR5 SCR6)
    emitW ctx (ubfx true SCR6 SCR6 12 40)
    emitW ctx (lslImm true SCR6 SCR6 12)

    // Level 1 (PT leaf, bits 12..20)
    emitW ctx (ubfx true SCR7 SCR4 12 9)
    emitW ctx (ldstReg LdSt.Load 8 SCR6 SCR6 SCR7 true)
    let pfL1a = ctx.Pos in emitW ctx (tbz SCR6 0 0)
    let pfL1b = ctx.Pos in emitW ctx (tbz SCR6 2 0)
    emitW ctx (andReg true SCR5 SCR5 SCR6)

    // Write permission check (if isWrite and SCR5 == 0 -> Present RO write fault, err = 7!)
    let pfRoWrite =
        if isWrite then
            let p = ctx.Pos
            emitW ctx (cbz true SCR5 0)
            p
        else -1

    // Valid translation! Compute physPage, vaPage, addend = physPage - vaPage
    emitW ctx (ubfx true SCR6 SCR6 12 40)
    emitW ctx (lslImm true SCR6 SCR6 12)         // SCR6 = physPage
    emitW ctx (andImm true SCR7 SCR4 0xFFFFFFFFFFFFF000UL) // SCR7 = vaPage
    emitW ctx (subReg true SCR6 SCR6 SCR7)      // SCR6 = addend = physPage - vaPage

    // Populate SoftTlb[idx] (idx = (va >> 12) & 511, slot = X27 + idx * 32)
    emitW ctx (ubfx true SCR5 SCR4 12 SOFT_TLB_BITS)
    emitW ctx (addRegS true SCR5 REG_TLB SCR5 Shift.LSL 5)
    emitW ctx (stpX PairMode.Offset SCR7 SCR6 SCR5 0)       // ReadTag, ReadAddend
    if isWrite then
        emitW ctx (stpX PairMode.Offset SCR7 SCR6 SCR5 16)  // WriteTag, WriteAddend

    // SCR4 = guest_va + addend = host_pa; restore NZCV; return!
    emitW ctx (addReg true SCR4 SCR4 SCR6)
    emitW ctx (ldrX SCR7 REG_STATE OFF_TMP_NZCV)
    emitW ctx (msrNzcv SCR7)
    emitW ctx (ret ())

    // ---- Cross-page handler -> EXIT_CROSSPAGE ----
    let crossPos = ctx.Pos
    patchLocalPcRel ctx crossPageBr (crossPos - crossPageBr)
    emitW ctx (strX SCR4 REG_STATE OFF_FAULT_ADDR)
    emitW ctx (strX SCR5 REG_STATE OFF_FAULT_SIZE)
    emitW ctx (movz false SCR6 (if isWrite then 1 else 0) 0)
    emitW ctx (strX SCR6 REG_STATE OFF_FAULT_WRITE)
    emitW ctx (strX 30 REG_STATE OFF_FAULT_LR)
    emitW ctx (movz false SCR6 EXIT_CROSSPAGE 0)
    emitW ctx (strX SCR6 REG_STATE OFF_EXIT_REASON)
    emitW ctx (ldrX SCR7 REG_STATE OFF_TMP_NZCV)
    emitW ctx (msrNzcv SCR7)
    emitW ctx (b (ctx.ExitTrampOffset - ctx.Pos))

    // ---- Not-present / supervisor fault -> EXIT_PF (err = 4 read / 6 write) ----
    let pfNpPos = ctx.Pos
    patchLocalPcRel ctx nonCanonBr (pfNpPos - nonCanonBr)
    patchLocalPcRel ctx nullCr3Br (pfNpPos - nullCr3Br)
    patchLocalPcRel ctx pfL4a (pfNpPos - pfL4a)
    patchLocalPcRel ctx pfL4b (pfNpPos - pfL4b)
    patchLocalPcRel ctx pfL4c (pfNpPos - pfL4c)
    patchLocalPcRel ctx pfL3a (pfNpPos - pfL3a)
    patchLocalPcRel ctx pfL3b (pfNpPos - pfL3b)
    patchLocalPcRel ctx pfL3c (pfNpPos - pfL3c)
    patchLocalPcRel ctx pfL2a (pfNpPos - pfL2a)
    patchLocalPcRel ctx pfL2b (pfNpPos - pfL2b)
    patchLocalPcRel ctx pfL2c (pfNpPos - pfL2c)
    patchLocalPcRel ctx pfL1a (pfNpPos - pfL1a)
    patchLocalPcRel ctx pfL1b (pfNpPos - pfL1b)
    emitW ctx (strX SCR4 REG_STATE OFF_FAULT_ADDR)
    emitW ctx (movz false SCR6 (if isWrite then 6 else 4) 0)
    emitW ctx (strX SCR6 REG_STATE OFF_FAULT_ERR)
    emitW ctx (strX 30 REG_STATE OFF_FAULT_LR)
    emitW ctx (movz false SCR6 EXIT_PF 0)
    emitW ctx (strX SCR6 REG_STATE OFF_EXIT_REASON)
    emitW ctx (ldrX SCR7 REG_STATE OFF_TMP_NZCV)
    emitW ctx (msrNzcv SCR7)
    emitW ctx (b (ctx.ExitTrampOffset - ctx.Pos))

    // ---- Present RO write fault -> EXIT_PF (err = 7) ----
    if isWrite then
        let pfRoPos = ctx.Pos
        patchLocalPcRel ctx pfRoWrite (pfRoPos - pfRoWrite)
        emitW ctx (strX SCR4 REG_STATE OFF_FAULT_ADDR)
        emitW ctx (movz false SCR6 7 0)
        emitW ctx (strX SCR6 REG_STATE OFF_FAULT_ERR)
        emitW ctx (strX 30 REG_STATE OFF_FAULT_LR)
        emitW ctx (movz false SCR6 EXIT_PF 0)
        emitW ctx (strX SCR6 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR7 REG_STATE OFF_TMP_NZCV)
        emitW ctx (msrNzcv SCR7)
        emitW ctx (b (ctx.ExitTrampOffset - ctx.Pos))

/// Emit entry trampoline (`void entry(CpuState* state, void* arm64_block)` in X0, X1),
/// exit trampoline, halt stub, and (when `UseSoftTlb`) `SlowTlbFillRead`/`SlowTlbFillWrite`.
let emitTrampolines (ctx: JitContext) =
    // 1. Entry trampoline: AAPCS64 signature: void enter(CpuState* X0, void* target_block X1)
    ctx.EntryTrampOffset <- ctx.Pos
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

    emitW ctx (movReg true REG_STATE 0)                          // X19 = CpuState*
    emitW ctx (movReg true SCR0 1)                               // X16 = target ARM64 entry
    emitW ctx (movSp REG_HOST_SP Regs.SP)                        // X28 = saved host SP
    emitW ctx (ldrX REG_HTAB REG_STATE OFF_HTAB_PTR)             // X20 = hash table ptr
    if ctx.UseSoftTlb then
        emitW ctx (ldrX REG_TLB REG_STATE OFF_TLB_PTR)           // X27 = SoftTlb*

    // Load guest XMM0..15 -> V0..V15
    for i = 0 to 7 do
        emitW ctx (ldpQ PairMode.Offset (i * 2) (i * 2 + 1) REG_STATE (OFF_XMM + i * 32))
    // Restore guest NZCV
    emitW ctx (ldrX SCR1 REG_STATE OFF_NZCV)
    emitW ctx (msrNzcv SCR1)
    // Load guest GPRs RAX..R15 -> X0..X15
    for i = 0 to 7 do
        emitW ctx (ldpX PairMode.Offset (i * 2) (i * 2 + 1) REG_STATE (OFF_GPR + i * 16))
    // Jump into guest block!
    emitW ctx (br SCR0)

    // 2. Exit trampoline: saves guest NZCV, X0..X15, V0..V15 back to CpuState* (X19), restores host regs, returns!
    ctx.ExitTrampOffset <- ctx.Pos
    emitW ctx (mrsNzcv SCR6)
    emitW ctx (strX SCR6 REG_STATE OFF_NZCV)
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

    // 3. Halt stub
    ctx.HaltStubOffset <- ctx.Pos
    emitW ctx (ldrX SCR0 REG_STATE OFF_SENTINEL_RET)
    emitW ctx (strX SCR0 REG_STATE OFF_RIP)
    emitW ctx (movz false SCR1 EXIT_HALT 0)
    emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
    emitW ctx (b (ctx.ExitTrampOffset - ctx.Pos))

    // 4. SlowTlbFillRead / SlowTlbFillWrite (pure ARM64 4-level x86_64 PML4 walker)
    if ctx.UseSoftTlb then
        ctx.SlowReadOffset <- ctx.Pos
        emitSlowTlbFill ctx false
        ctx.SlowWriteOffset <- ctx.Pos
        emitSlowTlbFill ctx true

/// Emit a zero-emulation Native ARM64 Import/Thunk Hook stub (used in flat mode / RbtCheck).
let emitNativeThunk (ctx: JitContext) (guestThunkPc: uint64) (nativeArm64FnPtr: uint64) (abiKind: int) : int =
    let stubOff = ctx.Pos
    if abiKind = ABI_WIN64 then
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
        emitW ctx (movReg true 0 1)
        emitW ctx (movReg true 1 2)
        emitW ctx (movReg true 2 8)
        emitW ctx (movReg true 3 9)
        emitMovImm64 ctx SCR0 nativeArm64FnPtr
        emitW ctx (blr SCR0)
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
        emitW ctx (stpX PairMode.Pre 3 4 Regs.SP (-64))
        emitW ctx (stpX PairMode.Offset 5 12 Regs.SP 16)
        emitW ctx (stpX PairMode.Offset 13 14 Regs.SP 32)
        emitW ctx (stpX PairMode.Offset 15 30 Regs.SP 48)
        emitW ctx (movReg true 0 7)
        emitW ctx (movReg true 3 1)
        emitW ctx (movReg true 1 6)
        emitW ctx (movReg true 4 8)
        emitW ctx (movReg true 5 9)
        emitMovImm64 ctx SCR0 nativeArm64FnPtr
        emitW ctx (blr SCR0)
        emitW ctx (ldpX PairMode.Offset 5 12 Regs.SP 16)
        emitW ctx (ldpX PairMode.Offset 13 14 Regs.SP 32)
        emitW ctx (ldpX PairMode.Offset 15 30 Regs.SP 48)
        emitW ctx (ldpX PairMode.Post 3 4 Regs.SP 64)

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
    | IK_ADC | IK_SBB | IK_CMC -> FL_CF
    | IK_PUSHFQ | IK_LAHF -> FL_ALL
    | IK_LOOP -> if insn.Cond < 2 then FL_NZV else FL_NONE
    | _ -> FL_NONE

let private insnFlagsWritten (insn: X64Insn) : int =
    match insn.Kind with
    | IK_ADD | IK_SUB | IK_ADC | IK_SBB | IK_AND | IK_OR | IK_XOR
    | IK_NEG | IK_CMP | IK_TEST | IK_UCOMISS | IK_UCOMISD | IK_PTEST
    | IK_IMUL1 | IK_IMUL2 | IK_IMUL3 | IK_MUL
    | IK_TZCNT | IK_LZCNT | IK_POPCNT
    | IK_CMPXCHG | IK_CMPXCHG8B | IK_XADD | IK_CMPS | IK_REP_CMPS | IK_SCAS | IK_REP_SCAS
    | IK_POPFQ | IK_SAHF -> FL_ALL
    | IK_SHL | IK_SHR | IK_SAR ->
        if insn.Src.Kind = OP_IMM && (int insn.Src.Disp &&& 63) <> 0 then FL_ALL else FL_NONE
    | IK_SHLD | IK_SHRD ->
        if insn.Src2.Kind = OP_IMM && (int insn.Src2.Disp &&& 63) <> 0 then FL_ALL else FL_NONE
    | IK_INC | IK_DEC | IK_BSF | IK_BSR -> FL_NZV
    | IK_BT | IK_BTS | IK_BTR | IK_BTC | IK_CLC | IK_STC | IK_CMC -> FL_CF
    | IK_ROL | IK_ROR ->
        if insn.Src.Kind = OP_IMM && (int insn.Src.Disp &&& 63) <> 0 then FL_CF else FL_NONE
    | _ -> FL_NONE

let computeLiveFlags (insns: X64Insn[]) (count: int) : int[] =
    let liveAfter = Array.zeroCreate<int> count
    if count = 0 then liveAfter
    else
        let last = insns.[count - 1]
        let mutable live =
            match last.Kind with
            | IK_SYSCALL | IK_INT3 | IK_INT_IMM | IK_UD2 -> FL_NONE
            | _ -> FL_ALL
        for i = count - 1 downto 0 do
            liveAfter.[i] <- live
            let written = insnFlagsWritten insns.[i]
            let read = insnFlagsRead insns.[i]
            live <- (live &&& (~~~written)) ||| read
        liveAfter

// ============================================================================
// Effective Address & Inline Flag-Preserving Software TLB Translation
// ============================================================================

/// Compute effective guest virtual address of `mem` into `dstReg` (preserves NZCV!).
let private emitAddr (ctx: JitContext) (dstReg: int) (mem: Operand) (nextRip: uint64) =
    if mem.RipRel = ADDR_RIPREL then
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
        elif mem.RipRel = ADDR_GS then
            emitW ctx (ldrX dstReg REG_STATE OFF_TEB_PTR)
        elif mem.RipRel = ADDR_FS then
            emitW ctx (ldrX dstReg REG_STATE OFF_FS_PTR)
        else
            emitW ctx (movz true dstReg 0 0)

        if (hasBase || hasIdx) && (mem.RipRel = ADDR_GS || mem.RipRel = ADDR_FS) then
            let segOff = if mem.RipRel = ADDR_GS then OFF_TEB_PTR else OFF_FS_PTR
            emitW ctx (ldrX SCR5 REG_STATE segOff)
            emitW ctx (addReg true dstReg dstReg SCR5)

        let disp = mem.Disp
        if disp <> 0L then
            if disp > 0L && disp <= 4095L then
                emitW ctx (addImm true dstReg dstReg (int disp))
            elif disp < 0L && (-disp) <= 4095L then
                emitW ctx (subImm true dstReg dstReg (int (-disp)))
            else
                emitMovImm64 ctx SCR5 (uint64 disp)
                emitW ctx (addReg true dstReg dstReg SCR5)

/// Translate guest VA in `SCR4` (X23) -> host PA in `SCR4` (X23) via inline SoftTlb (100% NZCV-preserving!).
/// Clobbers ONLY SCR5 (X24), SCR6 (X25), SCR7 (X26) (and LR on miss). Preserves X0..X15, SCR0..SCR3, V0..V15, NZCV!
let private emitTranslateScr4 (ctx: JitContext) (bytes: int) (isWrite: bool) =
    if ctx.UseSoftTlb then
        let tagOff = if isWrite then 16 else 0
        emitW ctx (andImm true SCR5 SCR4 0xFFFFFFFFFFFFF000UL)       // SCR5 = start_page
        emitW ctx (ubfx true SCR6 SCR4 12 SOFT_TLB_BITS)             // SCR6 = idx
        emitW ctx (addRegS true SCR6 REG_TLB SCR6 Shift.LSL 5)       // SCR6 = &tlb[idx]
        emitW ctx (ldpX PairMode.Offset SCR7 SCR6 SCR6 tagOff)       // SCR7 = tag, SCR6 = addend
        emitW ctx (eorReg true SCR7 SCR7 SCR5)                       // SCR7 = tag ^ start_page
        if bytes > 1 then
            emitW ctx (addImm true SCR5 SCR4 (bytes - 1))            // SCR5 = end_va
            emitW ctx (eorReg true SCR5 SCR5 SCR4)                   // SCR5 = end_va ^ start_va
            emitW ctx (orrRegS true SCR7 SCR7 SCR5 Shift.LSR 12)     // SCR7 |= (diff >> 12)
        let hitPos = ctx.Pos
        emitW ctx (cbz true SCR7 0)                                  // HIT -> skip slow call!
        // Cold miss / cross-page call:
        emitW ctx (movz false SCR5 bytes 0)
        let targetOff = if isWrite then ctx.SlowWriteOffset else ctx.SlowReadOffset
        emitW ctx (bl (targetOff - ctx.Pos))
        addFaultSite ctx ctx.Pos ctx.CurInsnRip                      // LR right after BL -> exact guest RIP!
        let donePos = ctx.Pos
        emitW ctx (b 0)                                              // skip fast add (SlowTlbFill returned host PA!)
        // Fast HIT path:
        patchLocalPcRel ctx hitPos (ctx.Pos - hitPos)
        emitW ctx (addReg true SCR4 SCR4 SCR6)                       // SCR4 = guest_va + addend = host_pa
        patchLocalPcRel ctx donePos (ctx.Pos - donePos)

/// Memory load for GPR (uses SoftTlb when `ctx.UseSoftTlb = true`, else fast direct addressing).
let private emitLoadMem (ctx: JitContext) (dstReg: int) (mem: Operand) (bytes: int) (signExt64: bool) (nextRip: uint64) =
    let ldOp = if signExt64 && bytes < 8 then LdSt.LoadSx64 else LdSt.Load
    if ctx.UseSoftTlb then
        emitAddr ctx SCR4 mem nextRip
        emitTranslateScr4 ctx bytes false
        emitW ctx (ldstUImm ldOp bytes dstReg SCR4 0)
    else
        if mem.RipRel = ADDR_NORMAL && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
            let disp = mem.Disp
            if disp >= -256L && disp <= 255L then
                if disp >= 0L && canUImm bytes (int disp) then emitW ctx (ldstUImm ldOp bytes dstReg mem.Reg (int disp))
                else emitW ctx (ldstUnscaled ldOp bytes dstReg mem.Reg (int disp))
            elif disp >= 0L && disp < 65536L && canUImm bytes (int disp) then
                emitW ctx (ldstUImm ldOp bytes dstReg mem.Reg (int disp))
            else
                emitAddr ctx SCR4 mem nextRip
                emitW ctx (ldstUImm ldOp bytes dstReg SCR4 0)
        elif mem.RipRel = ADDR_NORMAL && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
            emitW ctx (ldstReg ldOp bytes dstReg mem.Reg mem.Index (mem.Scale = bytes && bytes > 1))
        else
            emitAddr ctx SCR4 mem nextRip
            emitW ctx (ldstUImm ldOp bytes dstReg SCR4 0)

/// Memory store for GPR.
let private emitStoreMem (ctx: JitContext) (srcReg: int) (mem: Operand) (bytes: int) (nextRip: uint64) =
    if ctx.UseSoftTlb then
        emitAddr ctx SCR4 mem nextRip
        emitTranslateScr4 ctx bytes true
        emitW ctx (ldstUImm LdSt.Store bytes srcReg SCR4 0)
    else
        if mem.RipRel = ADDR_NORMAL && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
            let disp = mem.Disp
            if disp >= -256L && disp <= 255L then
                if disp >= 0L && canUImm bytes (int disp) then emitW ctx (ldstUImm LdSt.Store bytes srcReg mem.Reg (int disp))
                else emitW ctx (ldstUnscaled LdSt.Store bytes srcReg mem.Reg (int disp))
            elif disp >= 0L && disp < 65536L && canUImm bytes (int disp) then
                emitW ctx (ldstUImm LdSt.Store bytes srcReg mem.Reg (int disp))
            else
                emitAddr ctx SCR4 mem nextRip
                emitW ctx (ldstUImm LdSt.Store bytes srcReg SCR4 0)
        elif mem.RipRel = ADDR_NORMAL && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
            emitW ctx (ldstReg LdSt.Store bytes srcReg mem.Reg mem.Index (mem.Scale = bytes && bytes > 1))
        else
            emitAddr ctx SCR4 mem nextRip
            emitW ctx (ldstUImm LdSt.Store bytes srcReg SCR4 0)

/// Memory load for FP/SIMD (4 = S, 8 = D, 16 = Q; also supports 2 bytes via GPR+insH).
let private emitLoadFpMem (ctx: JitContext) (vt: int) (mem: Operand) (bytes: int) (nextRip: uint64) =
    if ctx.UseSoftTlb then
        emitAddr ctx SCR4 mem nextRip
        emitTranslateScr4 ctx bytes false
        if bytes = 2 then
            emitW ctx (ldstUImm LdSt.Load 2 SCR0 SCR4 0)
            emitW ctx (moviZeroQ vt)
            emitW ctx (insHFromGpr vt 0 SCR0)
        else
            emitW ctx (ldrFpUImm bytes vt SCR4 0)
    else
        if bytes = 2 then
            emitAddr ctx SCR4 mem nextRip
            emitW ctx (ldstUImm LdSt.Load 2 SCR0 SCR4 0)
            emitW ctx (moviZeroQ vt)
            emitW ctx (insHFromGpr vt 0 SCR0)
        elif mem.RipRel = ADDR_NORMAL && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
            let disp = mem.Disp
            if disp >= 0L && disp < 65536L && canUImm bytes (int disp) then emitW ctx (ldrFpUImm bytes vt mem.Reg (int disp))
            elif disp >= -256L && disp <= 255L then emitW ctx (ldurFp bytes vt mem.Reg (int disp))
            else
                emitAddr ctx SCR4 mem nextRip
                emitW ctx (ldrFpUImm bytes vt SCR4 0)
        elif mem.RipRel = ADDR_NORMAL && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
            emitW ctx (ldrFpReg bytes vt mem.Reg mem.Index (mem.Scale = bytes))
        else
            emitAddr ctx SCR4 mem nextRip
            emitW ctx (ldrFpUImm bytes vt SCR4 0)

/// Memory store for FP/SIMD (4 = S, 8 = D, 16 = Q).
let private emitStoreFpMem (ctx: JitContext) (vt: int) (mem: Operand) (bytes: int) (nextRip: uint64) =
    if ctx.UseSoftTlb then
        emitAddr ctx SCR4 mem nextRip
        emitTranslateScr4 ctx bytes true
        emitW ctx (strFpUImm bytes vt SCR4 0)
    else
        if mem.RipRel = ADDR_NORMAL && mem.Reg <> REG_NONE && mem.Index = REG_NONE then
            let disp = mem.Disp
            if disp >= 0L && disp < 65536L && canUImm bytes (int disp) then emitW ctx (strFpUImm bytes vt mem.Reg (int disp))
            elif disp >= -256L && disp <= 255L then emitW ctx (sturFp bytes vt mem.Reg (int disp))
            else
                emitAddr ctx SCR4 mem nextRip
                emitW ctx (strFpUImm bytes vt SCR4 0)
        elif mem.RipRel = ADDR_NORMAL && mem.Reg <> REG_NONE && mem.Index <> REG_NONE && mem.Disp = 0L && (mem.Scale = 1 || mem.Scale = bytes) then
            emitW ctx (strFpReg bytes vt mem.Reg mem.Index (mem.Scale = bytes))
        else
            emitAddr ctx SCR4 mem nextRip
            emitW ctx (strFpUImm bytes vt SCR4 0)

/// Fault-atomic push of 64-bit `srcReg` onto guest RSP (never decrements RSP before store succeeds!).
let private emitPush64 (ctx: JitContext) (srcReg: int) =
    if ctx.UseSoftTlb then
        emitW ctx (subImm true SCR4 REG_RSP 8)
        emitTranslateScr4 ctx 8 true
        emitW ctx (ldstUImm LdSt.Store 8 srcReg SCR4 0)
        emitW ctx (subImm true REG_RSP REG_RSP 8)
    else
        emitW ctx (ldstPre LdSt.Store 8 srcReg REG_RSP (-8))

/// Fault-atomic pop of 64-bit value from guest RSP into `dstReg` (never increments RSP before load succeeds!).
let private emitPop64 (ctx: JitContext) (dstReg: int) =
    if ctx.UseSoftTlb then
        emitW ctx (movReg true SCR4 REG_RSP)
        emitTranslateScr4 ctx 8 false
        emitW ctx (ldstUImm LdSt.Load 8 dstReg SCR4 0)
        if dstReg <> REG_RSP then emitW ctx (addImm true REG_RSP REG_RSP 8)
    else
        emitW ctx (ldstPost LdSt.Load 8 dstReg REG_RSP 8)

/// Read an integer operand into a register.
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
            if dst.Reg >= REG_AH then emitW ctx (bfi true (dst.Reg - REG_AH) valReg 8 8)
            else emitW ctx (bfi true dst.Reg valReg 0 8)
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
let private emitDirectJump (ctx: JitContext) (targetGuestPc: uint64) (isBackEdge: bool) =
    if isBackEdge then emitBudgetCheckImm ctx targetGuestPc
    let targetOff = tryFindBlockOffset ctx targetGuestPc
    if targetOff >= 0 then
        emitW ctx (b (targetOff - ctx.Pos))
    else
        let patchOff = ctx.Pos
        emitW ctx (b 4) // falls into miss stub below until patched!
        addPatchSite ctx patchOff targetGuestPc
        emitMovImm64 ctx SCR0 targetGuestPc
        emitW ctx (strX SCR0 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_MISS 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)

/// Load an XMM source operand (either OP_XMM or OP_MEM of `bytes`) into a V register (uses `vscr` if OP_MEM).
let private emitReadXmm (ctx: JitContext) (op: Operand) (vscr: int) (bytes: int) (nextRip: uint64) : int =
    if op.Kind = OP_XMM then op.Reg
    else
        emitLoadFpMem ctx vscr op bytes nextRip
        vscr

/// Emit step helper for string ops: SCR2 = (DF == 0 ? +sz : -sz) (preserves NZCV!).
let private emitDfStep (ctx: JitContext) (sz: int) =
    emitW ctx (ldrX SCR2 REG_STATE OFF_DF)
    emitW ctx (movz true SCR3 sz 0)
    let fwd = ctx.Pos
    emitW ctx (cbz true SCR2 0)
    emitW ctx (negReg true SCR3 SCR3)
    patchLocalPcRel ctx fwd (ctx.Pos - fwd)

/// Emit RFLAGS (64-bit) from current ARM64 NZCV + CpuState[OFF_DF] into `dstReg`.
let private emitPackRflags (ctx: JitContext) (dstReg: int) =
    emitW ctx (mrsNzcv SCR2)
    emitW ctx (movz true dstReg 0x202 0)                   // bit 1 (reserved=1) | bit 9 (IF=1)
    // CF (bit 0) = ~C (bit 29 of NZCV)
    emitW ctx (ubfx true SCR3 SCR2 29 1)
    emitW ctx (eorImm true SCR3 SCR3 1UL)
    emitW ctx (orrReg true dstReg dstReg SCR3)
    // ZF (bit 6) = Z (bit 30 of NZCV)
    emitW ctx (ubfx true SCR3 SCR2 30 1)
    emitW ctx (orrRegS true dstReg dstReg SCR3 Shift.LSL 6)
    // SF (bit 7) = N (bit 31 of NZCV)
    emitW ctx (ubfx true SCR3 SCR2 31 1)
    emitW ctx (orrRegS true dstReg dstReg SCR3 Shift.LSL 7)
    // OF (bit 11) = V (bit 28 of NZCV)
    emitW ctx (ubfx true SCR3 SCR2 28 1)
    emitW ctx (orrRegS true dstReg dstReg SCR3 Shift.LSL 11)
    // DF (bit 10) = CpuState[OFF_DF]
    emitW ctx (ldrX SCR3 REG_STATE OFF_DF)
    emitW ctx (andImm true SCR3 SCR3 1UL)
    emitW ctx (orrRegS true dstReg dstReg SCR3 Shift.LSL 10)

/// Unpack RFLAGS from `srcReg` into ARM64 NZCV + CpuState[OFF_DF].
let private emitUnpackRflags (ctx: JitContext) (srcReg: int) =
    // DF = (srcReg >> 10) & 1
    emitW ctx (ubfx true SCR2 srcReg 10 1)
    emitW ctx (strX SCR2 REG_STATE OFF_DF)
    // NZCV: N=SF(7)<<31, Z=ZF(6)<<30, C=(~CF(0))<<29, V=OF(11)<<28
    emitW ctx (ubfx true SCR2 srcReg 7 1)
    emitW ctx (lslImm true SCR2 SCR2 31)
    emitW ctx (ubfx true SCR3 srcReg 6 1)
    emitW ctx (orrRegS true SCR2 SCR2 SCR3 Shift.LSL 30)
    emitW ctx (andImm true SCR3 srcReg 1UL)
    emitW ctx (eorImm true SCR3 SCR3 1UL)
    emitW ctx (orrRegS true SCR2 SCR2 SCR3 Shift.LSL 29)
    emitW ctx (ubfx true SCR3 srcReg 11 1)
    emitW ctx (orrRegS true SCR2 SCR2 SCR3 Shift.LSL 28)
    emitW ctx (msrNzcv SCR2)

// ============================================================================
// Single x86_64 Instruction -> ARM64 Lowering
// ============================================================================

let private translateInsn (ctx: JitContext) (insn: X64Insn) (liveFlags: int) : int =
    ctx.CurInsnRip <- insn.Addr
    let nextRip = insn.Addr + uint64 insn.Length
    let is64 = insn.OpSize = 8
    let flagsLive = liveFlags <> FL_NONE
    let cfLive = (liveFlags &&& FL_CF) <> 0
    let mutable elidedCount = 0

    match insn.Kind with
    | IK_NOP -> ()

    | IK_FENCE ->
        emitW ctx (dmbIsh ())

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

    | IK_MOV_FROM_SEG ->
        // 0=ES(0x2B), 1=CS(0x33), 2=SS(0x2B), 3=DS(0x2B), 4=FS(0x53), 5=GS(0x2B)
        let v = match insn.Cond with 1 -> 0x33u | 4 -> 0x53u | _ -> 0x2Bu
        emitMovImm32 ctx SCR0 v
        emitWriteOp ctx insn.Dst SCR0 nextRip

    | IK_MOV_TO_SEG ->
        // Validate/read source operand (for fault semantics); flat selectors are fixed in 64-bit mode.
        emitReadOp ctx insn.Dst SCR0 nextRip |> ignore

    | IK_MOVZX ->
        let dstR = insn.Dst.Reg
        if insn.Src.Kind = OP_MEM then
            emitLoadMem ctx SCR0 insn.Src insn.Src.Size false nextRip
            if insn.Dst.Size = 2 then emitW ctx (bfi true dstR SCR0 0 16)
            else emitW ctx (movReg false dstR SCR0)
        else
            let srcR = emitReadOp ctx insn.Src SCR0 nextRip
            if insn.Dst.Size = 2 then emitW ctx (bfi true dstR srcR 0 16)
            elif srcR <> dstR then emitW ctx (movReg false dstR srcR)

    | IK_MOVSX ->
        let dstR = insn.Dst.Reg
        if insn.Src.Kind = OP_MEM then
            emitLoadMem ctx SCR0 insn.Src insn.Src.Size true nextRip
            if insn.Dst.Size = 8 then emitW ctx (movReg true dstR SCR0)
            elif insn.Dst.Size = 4 then emitW ctx (uxtw dstR SCR0)
            else emitW ctx (bfi true dstR SCR0 0 16)
        else
            let srcR = emitReadOp ctx insn.Src SCR0 nextRip
            let to64 = insn.Dst.Size = 8
            if insn.Dst.Size = 2 then
                emitW ctx (sxtb false SCR1 srcR)
                emitW ctx (bfi true dstR SCR1 0 16)
            elif insn.Src.Size = 1 then emitW ctx (sxtb to64 dstR srcR)
            elif insn.Src.Size = 2 then emitW ctx (sxth to64 dstR srcR)
            else emitW ctx (sxtw dstR srcR)

    | IK_LEA ->
        let dstR = insn.Dst.Reg
        emitAddr ctx SCR0 insn.Src nextRip
        if insn.Dst.Size = 4 then emitW ctx (uxtw dstR SCR0)
        elif insn.Dst.Size = 2 then emitW ctx (bfi true dstR SCR0 0 16)
        else emitW ctx (movReg true dstR SCR0)

    | IK_PUSH ->
        let srcR = emitReadOp ctx insn.Dst SCR0 nextRip
        emitPush64 ctx srcR

    | IK_POP ->
        if insn.Dst.Kind = OP_REG then
            emitPop64 ctx insn.Dst.Reg
        else
            // Fault-atomic pop to [mem]: read [RSP] first, then store [mem], THEN increment RSP!
            if ctx.UseSoftTlb then
                emitW ctx (movReg true SCR4 REG_RSP)
                emitTranslateScr4 ctx 8 false
                emitW ctx (ldstUImm LdSt.Load 8 SCR0 SCR4 0)
                // Note: if mem uses RSP as base, x86 POP [RSP+disp] computes EA AFTER RSP += 8!
                emitW ctx (addImm true REG_RSP REG_RSP 8)
                emitStoreMem ctx SCR0 insn.Dst 8 nextRip
            else
                emitW ctx (ldstPost LdSt.Load 8 SCR0 REG_RSP 8)
                emitStoreMem ctx SCR0 insn.Dst 8 nextRip

    | IK_LEAVE ->
        if ctx.UseSoftTlb then
            emitW ctx (movReg true SCR4 REG_RBP)
            emitTranslateScr4 ctx 8 false
            emitW ctx (ldstUImm LdSt.Load 8 SCR0 SCR4 0)
            emitW ctx (addImm true REG_RSP REG_RBP 8)
            emitW ctx (movReg true REG_RBP SCR0)
        else
            emitW ctx (movReg true REG_RSP REG_RBP)
            emitW ctx (ldstPost LdSt.Load 8 REG_RBP REG_RSP 8)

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

    | IK_CBW  ->
        emitW ctx (sxtb false SCR0 REG_RAX)
        emitW ctx (bfi true REG_RAX SCR0 0 16)
    | IK_CWDE -> emitW ctx (sxth false REG_RAX REG_RAX)
    | IK_CDQE -> emitW ctx (sxtw REG_RAX REG_RAX)
    | IK_CWD  ->
        emitW ctx (sxth false SCR0 REG_RAX)
        emitW ctx (asrImm false SCR0 SCR0 16)
        emitW ctx (bfi true REG_RDX SCR0 0 16)
    | IK_CDQ  -> emitW ctx (asrImm false REG_RDX REG_RAX 31)
    | IK_CQO  -> emitW ctx (asrImm true REG_RDX REG_RAX 63)

    // ------------------------------------------------------------------------
    // Flags & Special System Instructions
    // ------------------------------------------------------------------------
    | IK_CLD ->
        emitW ctx (strX Regs.XZR REG_STATE OFF_DF)
    | IK_STD ->
        emitW ctx (movz true SCR0 1 0)
        emitW ctx (strX SCR0 REG_STATE OFF_DF)
    | IK_CLC ->
        // Canonical C = ~CF, so CF=0 => C=1 (bit 29 = 1)
        emitW ctx (mrsNzcv SCR6)
        emitW ctx (orrImm true SCR6 SCR6 (1UL <<< 29))
        emitW ctx (msrNzcv SCR6)
    | IK_STC ->
        // CF=1 => C=0 (bit 29 = 0)
        emitW ctx (mrsNzcv SCR6)
        emitW ctx (andImm true SCR6 SCR6 (~~~(1UL <<< 29)))
        emitW ctx (msrNzcv SCR6)
    | IK_CMC ->
        emitInvertCarry ctx

    | IK_PUSHFQ ->
        emitPackRflags ctx SCR0
        emitPush64 ctx SCR0

    | IK_POPFQ ->
        emitPop64 ctx SCR0
        emitUnpackRflags ctx SCR0

    | IK_LAHF ->
        // AH = SF:ZF:0:AF:0:PF:1:CF
        emitPackRflags ctx SCR0
        emitW ctx (bfi true REG_RAX SCR0 8 8)

    | IK_SAHF ->
        emitW ctx (ubfx true SCR0 REG_RAX 8 8)
        // Preserve OF (bit 28) from NZCV, update N(31)=bit7, Z(30)=bit6, C(29)=~bit0
        emitW ctx (mrsNzcv SCR2)
        emitW ctx (andImm true SCR2 SCR2 (1UL <<< 28))
        emitW ctx (ubfx true SCR3 SCR0 7 1)
        emitW ctx (orrRegS true SCR2 SCR2 SCR3 Shift.LSL 31)
        emitW ctx (ubfx true SCR3 SCR0 6 1)
        emitW ctx (orrRegS true SCR2 SCR2 SCR3 Shift.LSL 30)
        emitW ctx (andImm true SCR3 SCR0 1UL)
        emitW ctx (eorImm true SCR3 SCR3 1UL)
        emitW ctx (orrRegS true SCR2 SCR2 SCR3 Shift.LSL 29)
        emitW ctx (msrNzcv SCR2)

    | IK_LDMXCSR ->
        let v = emitReadOp ctx insn.Dst SCR0 nextRip
        emitW ctx (strX v REG_STATE OFF_MXCSR)

    | IK_STMXCSR ->
        emitW ctx (ldrX SCR0 REG_STATE OFF_MXCSR)
        emitWriteOp ctx insn.Dst SCR0 nextRip

    | IK_FLDCW ->
        let v = emitReadOp ctx insn.Dst SCR0 nextRip
        emitW ctx (strX v REG_STATE OFF_FCW)

    | IK_FNSTCW ->
        emitW ctx (ldrX SCR0 REG_STATE OFF_FCW)
        emitWriteOp ctx insn.Dst SCR0 nextRip

    | IK_FNSTSW ->
        emitW ctx (movz false SCR0 0 0)
        emitWriteOp ctx insn.Dst SCR0 nextRip

    | IK_FNINIT ->
        emitW ctx (movz false SCR0 0x027F 0)
        emitW ctx (strX SCR0 REG_STATE OFF_FCW)

    | IK_FXSAVE ->
        // Save FCW (+0), MXCSR (+24), and XMM0..XMM15 (+160..+415) into 512-byte m512 area
        emitAddr ctx SCR4 insn.Dst nextRip
        emitTranslateScr4 ctx 512 true
        emitW ctx (ldrX SCR0 REG_STATE OFF_FCW)
        emitW ctx (ldstUImm LdSt.Store 2 SCR0 SCR4 0)
        emitW ctx (movz false SCR1 0 0)
        emitW ctx (ldstUImm LdSt.Store 2 SCR1 SCR4 2)   // FSW = 0
        emitW ctx (ldrX SCR0 REG_STATE OFF_MXCSR)
        emitW ctx (ldstUImm LdSt.Store 4 SCR0 SCR4 24)
        emitMovImm32 ctx SCR1 0x0000FFFFu
        emitW ctx (ldstUImm LdSt.Store 4 SCR1 SCR4 28)  // MXCSR_MASK
        for r = 0 to 15 do
            emitW ctx (strFpUImm 16 r SCR4 (160 + r * 16))

    | IK_FXRSTOR ->
        // Restore FCW (+0), MXCSR (+24), and XMM0..XMM15 (+160..+415) from 512-byte m512 area
        emitAddr ctx SCR4 insn.Dst nextRip
        emitTranslateScr4 ctx 512 false
        emitW ctx (ldstUImm LdSt.Load 2 SCR0 SCR4 0)
        emitW ctx (strX SCR0 REG_STATE OFF_FCW)
        emitW ctx (ldstUImm LdSt.Load 4 SCR0 SCR4 24)
        emitW ctx (strX SCR0 REG_STATE OFF_MXCSR)
        for r = 0 to 15 do
            emitW ctx (ldrFpUImm 16 r SCR4 (160 + r * 16))

    | IK_RDTSC ->
        emitW ctx (mrsCntvct SCR0)
        emitW ctx (uxtw REG_RAX SCR0)
        emitW ctx (lsrImm true REG_RDX SCR0 32)

    | IK_RDTSCP ->
        emitW ctx (mrsCntvct SCR0)
        emitW ctx (uxtw REG_RAX SCR0)
        emitW ctx (lsrImm true REG_RDX SCR0 32)
        emitW ctx (movz false REG_RCX 0 0)

    | IK_XGETBV ->
        // Report x87 + SSE only (bit 0 | bit 1 = 3), NO AVX (bit 2 = 0) so apps stay on SSE2/SSE4.1!
        emitW ctx (movz false REG_RAX 3 0)
        emitW ctx (movz false REG_RDX 0 0)

    | IK_CPUID ->
        // Clean x86_64 + SSE2 + SSSE3 + SSE4.1 + POPCNT + CX16 (NO AVX/OSXSAVE so CRT uses SSE2/SSE4.1!)
        // CPUID MUST NOT modify RFLAGS (MSVC __isa_available_init branches on flags set before CPUID!)
        if flagsLive then emitW ctx (mrsNzcv SCR7)
        let notZero = ctx.Pos
        emitW ctx (cbnz false REG_RAX 0)
        // Leaf 0: max leaf = 1, "GenuineIntel"
        emitMovImm32 ctx REG_RAX 1u
        emitMovImm32 ctx REG_RBX 0x756E6547u
        emitMovImm32 ctx REG_RDX 0x49656E69u
        emitMovImm32 ctx REG_RCX 0x6C65746Eu
        let done0 = ctx.Pos
        emitW ctx (b 0)
        patchLocalPcRel ctx notZero (ctx.Pos - notZero)
        // Leaf 1: ECX = SSE3(0) | SSSE3(9) | CX16(13) | SSE4.1(19) | POPCNT(23) = 0x00882201
        //         EDX = FPU|TSC|MSR|CX8|CMOV|MMX|FXSR|SSE|SSE2 = 0x078BFBFF
        emitW ctx (cmpImm false REG_RAX 1)
        let notOne = ctx.Pos
        emitW ctx (bcond Cond.NE 0)
        emitMovImm32 ctx REG_RAX 0x000306C3u
        emitW ctx (movz true REG_RBX 0 0)
        emitMovImm32 ctx REG_RCX 0x00882201u
        emitMovImm32 ctx REG_RDX 0x078BFBFFu
        let done1 = ctx.Pos
        emitW ctx (b 0)
        patchLocalPcRel ctx notOne (ctx.Pos - notOne)
        // Extended leaf 0x80000000 -> 0x80000001
        emitMovImm32 ctx SCR0 0x80000000u
        emitW ctx (cmpReg false REG_RAX SCR0)
        let notExt0 = ctx.Pos
        emitW ctx (bcond Cond.NE 0)
        emitMovImm32 ctx REG_RAX 0x80000001u
        emitW ctx (movz true REG_RBX 0 0)
        emitW ctx (movz true REG_RCX 0 0)
        emitW ctx (movz true REG_RDX 0 0)
        let done2 = ctx.Pos
        emitW ctx (b 0)
        patchLocalPcRel ctx notExt0 (ctx.Pos - notExt0)
        // Extended leaf 0x80000001 -> LAHF(ECX.0) | SYSCALL(EDX.11) | NX(EDX.20) | RDTSCP(EDX.27) | LM(EDX.29)
        emitMovImm32 ctx SCR0 0x80000001u
        emitW ctx (cmpReg false REG_RAX SCR0)
        let notExt1 = ctx.Pos
        emitW ctx (bcond Cond.NE 0)
        emitW ctx (movz true REG_RAX 0 0)
        emitW ctx (movz true REG_RBX 0 0)
        emitMovImm32 ctx REG_RCX 0x00000021u // LAHF + LZCNT
        emitMovImm32 ctx REG_RDX 0x28100800u // SYSCALL + NX + RDTSCP + LM
        let done3 = ctx.Pos
        emitW ctx (b 0)
        patchLocalPcRel ctx notExt1 (ctx.Pos - notExt1)
        emitW ctx (movz true REG_RAX 0 0)
        emitW ctx (movz true REG_RBX 0 0)
        emitW ctx (movz true REG_RCX 0 0)
        emitW ctx (movz true REG_RDX 0 0)
        patchLocalPcRel ctx done0 (ctx.Pos - done0)
        patchLocalPcRel ctx done1 (ctx.Pos - done1)
        patchLocalPcRel ctx done2 (ctx.Pos - done2)
        patchLocalPcRel ctx done3 (ctx.Pos - done3)
        if flagsLive then emitW ctx (msrNzcv SCR7)

    // ------------------------------------------------------------------------
    // String Instructions (DF-aware and 100% fault-atomic!)
    // ------------------------------------------------------------------------
    | IK_MOVS ->
        let sz = insn.OpSize
        emitDfStep ctx sz
        emitW ctx (movReg true SCR4 REG_RSI)
        emitTranslateScr4 ctx sz false
        emitW ctx (ldstUImm LdSt.Load sz SCR0 SCR4 0)
        emitW ctx (movReg true SCR4 REG_RDI)
        emitTranslateScr4 ctx sz true
        emitW ctx (ldstUImm LdSt.Store sz SCR0 SCR4 0)
        emitW ctx (addReg true REG_RSI REG_RSI SCR3)
        emitW ctx (addReg true REG_RDI REG_RDI SCR3)

    | IK_REP_MOVS ->
        let sz = insn.OpSize
        emitDfStep ctx sz
        let doneBr = ctx.Pos
        emitW ctx (cbz true REG_RCX 0)
        let loopPos = ctx.Pos
        emitW ctx (movReg true SCR4 REG_RSI)
        emitTranslateScr4 ctx sz false
        emitW ctx (ldstUImm LdSt.Load sz SCR0 SCR4 0)
        emitW ctx (movReg true SCR4 REG_RDI)
        emitTranslateScr4 ctx sz true
        emitW ctx (ldstUImm LdSt.Store sz SCR0 SCR4 0)
        emitW ctx (addReg true REG_RSI REG_RSI SCR3)
        emitW ctx (addReg true REG_RDI REG_RDI SCR3)
        emitW ctx (subImm true REG_RCX REG_RCX 1)
        emitW ctx (cbnz true REG_RCX (loopPos - ctx.Pos))
        patchLocalPcRel ctx doneBr (ctx.Pos - doneBr)

    | IK_STOS ->
        let sz = insn.OpSize
        emitDfStep ctx sz
        emitW ctx (movReg true SCR4 REG_RDI)
        emitTranslateScr4 ctx sz true
        emitW ctx (ldstUImm LdSt.Store sz REG_RAX SCR4 0)
        emitW ctx (addReg true REG_RDI REG_RDI SCR3)

    | IK_REP_STOS ->
        let sz = insn.OpSize
        emitDfStep ctx sz
        let doneBr = ctx.Pos
        emitW ctx (cbz true REG_RCX 0)
        let loopPos = ctx.Pos
        emitW ctx (movReg true SCR4 REG_RDI)
        emitTranslateScr4 ctx sz true
        emitW ctx (ldstUImm LdSt.Store sz REG_RAX SCR4 0)
        emitW ctx (addReg true REG_RDI REG_RDI SCR3)
        emitW ctx (subImm true REG_RCX REG_RCX 1)
        emitW ctx (cbnz true REG_RCX (loopPos - ctx.Pos))
        patchLocalPcRel ctx doneBr (ctx.Pos - doneBr)

    | IK_LODS ->
        let sz = insn.OpSize
        emitDfStep ctx sz
        emitW ctx (movReg true SCR4 REG_RSI)
        emitTranslateScr4 ctx sz false
        emitW ctx (ldstUImm LdSt.Load sz SCR0 SCR4 0)
        emitWriteOp ctx (opReg sz REG_RAX) SCR0 nextRip
        emitW ctx (addReg true REG_RSI REG_RSI SCR3)

    | IK_REP_LODS ->
        let sz = insn.OpSize
        emitDfStep ctx sz
        let doneBr = ctx.Pos
        emitW ctx (cbz true REG_RCX 0)
        let loopPos = ctx.Pos
        emitW ctx (movReg true SCR4 REG_RSI)
        emitTranslateScr4 ctx sz false
        emitW ctx (ldstUImm LdSt.Load sz SCR0 SCR4 0)
        emitWriteOp ctx (opReg sz REG_RAX) SCR0 nextRip
        emitW ctx (addReg true REG_RSI REG_RSI SCR3)
        emitW ctx (subImm true REG_RCX REG_RCX 1)
        emitW ctx (cbnz true REG_RCX (loopPos - ctx.Pos))
        patchLocalPcRel ctx doneBr (ctx.Pos - doneBr)

    | IK_CMPS ->
        let sz = insn.OpSize
        emitDfStep ctx sz
        emitW ctx (movReg true SCR4 REG_RSI)
        emitTranslateScr4 ctx sz false
        emitW ctx (ldstUImm LdSt.Load sz SCR0 SCR4 0)
        emitW ctx (movReg true SCR4 REG_RDI)
        emitTranslateScr4 ctx sz false
        emitW ctx (ldstUImm LdSt.Load sz SCR1 SCR4 0)
        emitW ctx (addReg true REG_RSI REG_RSI SCR3)
        emitW ctx (addReg true REG_RDI REG_RDI SCR3)
        if sz >= 4 then emitW ctx (cmpReg (sz = 8) SCR0 SCR1)
        else
            let sh = if sz = 1 then 24 else 16
            emitW ctx (lslImm false SCR0 SCR0 sh)
            emitW ctx (lslImm false SCR1 SCR1 sh)
            emitW ctx (cmpReg false SCR0 SCR1)

    | IK_REP_CMPS ->
        let sz = insn.OpSize
        let isRepe = insn.Cond = 1
        emitDfStep ctx sz
        let doneBr = ctx.Pos
        emitW ctx (cbz true REG_RCX 0)
        let loopPos = ctx.Pos
        emitW ctx (movReg true SCR4 REG_RSI)
        emitTranslateScr4 ctx sz false
        emitW ctx (ldstUImm LdSt.Load sz SCR0 SCR4 0)
        emitW ctx (movReg true SCR4 REG_RDI)
        emitTranslateScr4 ctx sz false
        emitW ctx (ldstUImm LdSt.Load sz SCR1 SCR4 0)
        emitW ctx (addReg true REG_RSI REG_RSI SCR3)
        emitW ctx (addReg true REG_RDI REG_RDI SCR3)
        emitW ctx (subImm true REG_RCX REG_RCX 1)
        if sz >= 4 then emitW ctx (cmpReg (sz = 8) SCR0 SCR1)
        else
            let sh = if sz = 1 then 24 else 16
            emitW ctx (lslImm false SCR0 SCR0 sh)
            emitW ctx (lslImm false SCR1 SCR1 sh)
            emitW ctx (cmpReg false SCR0 SCR1)
        let stopBr = ctx.Pos
        emitW ctx (bcond (if isRepe then Cond.NE else Cond.EQ) 0)
        emitW ctx (cbnz true REG_RCX (loopPos - ctx.Pos))
        patchLocalPcRel ctx stopBr (ctx.Pos - stopBr)
        patchLocalPcRel ctx doneBr (ctx.Pos - doneBr)

    | IK_SCAS ->
        let sz = insn.OpSize
        emitDfStep ctx sz
        emitW ctx (movReg true SCR4 REG_RDI)
        emitTranslateScr4 ctx sz false
        emitW ctx (ldstUImm LdSt.Load sz SCR1 SCR4 0)
        emitW ctx (addReg true REG_RDI REG_RDI SCR3)
        if sz >= 4 then emitW ctx (cmpReg (sz = 8) REG_RAX SCR1)
        else
            let sh = if sz = 1 then 24 else 16
            emitW ctx (lslImm false SCR0 REG_RAX sh)
            emitW ctx (lslImm false SCR1 SCR1 sh)
            emitW ctx (cmpReg false SCR0 SCR1)

    | IK_REP_SCAS ->
        let sz = insn.OpSize
        let isRepe = insn.Cond = 1
        emitDfStep ctx sz
        let doneBr = ctx.Pos
        emitW ctx (cbz true REG_RCX 0)
        let loopPos = ctx.Pos
        emitW ctx (movReg true SCR4 REG_RDI)
        emitTranslateScr4 ctx sz false
        emitW ctx (ldstUImm LdSt.Load sz SCR1 SCR4 0)
        emitW ctx (addReg true REG_RDI REG_RDI SCR3)
        emitW ctx (subImm true REG_RCX REG_RCX 1)
        if sz >= 4 then emitW ctx (cmpReg (sz = 8) REG_RAX SCR1)
        else
            let sh = if sz = 1 then 24 else 16
            emitW ctx (lslImm false SCR0 REG_RAX sh)
            emitW ctx (lslImm false SCR1 SCR1 sh)
            emitW ctx (cmpReg false SCR0 SCR1)
        let stopBr = ctx.Pos
        emitW ctx (bcond (if isRepe then Cond.NE else Cond.EQ) 0)
        emitW ctx (cbnz true REG_RCX (loopPos - ctx.Pos))
        patchLocalPcRel ctx stopBr (ctx.Pos - stopBr)
        patchLocalPcRel ctx doneBr (ctx.Pos - doneBr)

    // ------------------------------------------------------------------------
    // Integer ALU (with Dead-Flag Elision!)
    // ------------------------------------------------------------------------
    | IK_ADD | IK_SUB ->
        let isAdd = insn.Kind = IK_ADD
        if not flagsLive then elidedCount <- elidedCount + 1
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
        if insn.OpSize >= 4 then
            let outR = if insn.Dst.Kind = OP_REG then insn.Dst.Reg else SCR2
            if insn.Kind = IK_SBB then
                emitW ctx (if flagsLive then sbcs is64 outR lhs rhs else sbc is64 outR lhs rhs)
            else
                emitInvertCarry ctx
                emitW ctx (if flagsLive then adcs is64 outR lhs rhs else adc is64 outR lhs rhs)
                if cfLive then emitInvertCarry ctx
            if insn.Dst.Kind = OP_MEM then emitWriteOp ctx insn.Dst outR nextRip
        else
            let sh = if insn.OpSize = 1 then 24 else 16
            emitW ctx (lslImm false SCR2 lhs sh)
            emitW ctx (lslImm false SCR3 rhs sh)
            if insn.Kind = IK_SBB then
                // Need borrow in LSB of shifted value: use 1-bit carry extract
                emitW ctx (cset false SCR0 Cond.LO) // borrow = CF = ~C
                emitW ctx (lslImm false SCR0 SCR0 sh)
                emitW ctx (subsReg false SCR2 SCR2 SCR3)
                emitW ctx (cset false SCR1 Cond.LO)
                emitW ctx (subsReg false SCR2 SCR2 SCR0)
                if cfLive then
                    emitW ctx (cset false SCR0 Cond.LO)
                    emitW ctx (orrReg false SCR0 SCR0 SCR1)
                    emitW ctx (mrsNzcv SCR6)
                    emitW ctx (eorImm true SCR0 SCR0 1UL)
                    emitW ctx (bfi true SCR6 SCR0 29 1)
                    emitW ctx (msrNzcv SCR6)
            else
                emitW ctx (cset false SCR0 Cond.LO)
                emitW ctx (lslImm false SCR0 SCR0 sh)
                emitW ctx (addsReg false SCR2 SCR2 SCR3)
                emitW ctx (cset false SCR1 Cond.HS)
                emitW ctx (addsReg false SCR2 SCR2 SCR0)
                if cfLive then
                    emitW ctx (cset false SCR0 Cond.HS)
                    emitW ctx (orrReg false SCR0 SCR0 SCR1)
                    emitW ctx (mrsNzcv SCR6)
                    emitW ctx (eorImm true SCR0 SCR0 1UL)
                    emitW ctx (bfi true SCR6 SCR0 29 1)
                    emitW ctx (msrNzcv SCR6)
            emitW ctx (lsrImm false SCR2 SCR2 sh)
            emitWriteOp ctx insn.Dst SCR2 nextRip

    | IK_INC | IK_DEC ->
        let isInc = insn.Kind = IK_INC
        if not flagsLive then elidedCount <- elidedCount + 1
        if cfLive then emitW ctx (mrsNzcv SCR6)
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
            emitW ctx (mrsNzcv SCR7)
            emitW ctx (andImm true SCR6 SCR6 (1UL <<< 29))
            emitW ctx (andImm true SCR7 SCR7 (~~~(1UL <<< 29)))
            emitW ctx (orrReg true SCR7 SCR7 SCR6)
            emitW ctx (msrNzcv SCR7)

    | IK_AND | IK_OR | IK_XOR ->
        if not flagsLive then elidedCount <- elidedCount + 1
        if insn.Kind = IK_XOR && insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_REG && insn.Dst.Reg = insn.Src.Reg && insn.OpSize >= 4 then
            emitW ctx (movz is64 insn.Dst.Reg 0 0)
            if flagsLive then emitW ctx (cmpImm is64 insn.Dst.Reg 0)
        elif insn.Dst.Kind = OP_REG && insn.Dst.Size >= 4 && insn.Src.Kind = OP_IMM && tryEncodeBitmask is64 (uint64 insn.Src.Disp) |> Option.isSome then
            let r = insn.Dst.Reg
            let v = uint64 insn.Src.Disp
            match insn.Kind with
            | IK_AND ->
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
            | IK_AND -> emitW ctx (andReg is64 outR lhs rhs)
            | IK_OR  -> emitW ctx (orrReg is64 outR lhs rhs)
            | _      -> emitW ctx (eorReg is64 outR lhs rhs)
            if flagsLive then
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
            emitW ctx (andReg is64 SCR2 lhs rhs)
            emitW ctx (cmpImm is64 SCR2 0)
        else
            let sh = if insn.OpSize = 1 then 24 else 16
            emitW ctx (andReg false SCR2 lhs rhs)
            emitW ctx (lslImm false SCR2 SCR2 sh)
            emitW ctx (cmpImm false SCR2 0)

    // ------------------------------------------------------------------------
    // Shifts, Rotates, SHLD / SHRD
    // ------------------------------------------------------------------------
    | IK_SHL | IK_SHR | IK_SAR | IK_ROL | IK_ROR ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let lhs = emitReadOp ctx insn.Dst SCR0 nextRip
        let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else SCR2
        let w = if is64 then 64 else 32
        let bits = insn.OpSize * 8
        if insn.Src.Kind = OP_IMM then
            let cnt = int insn.Src.Disp &&& (w - 1)
            if cnt = 0 then
                if outR <> lhs then emitW ctx (movReg is64 outR lhs)
            else
                // Compute CF (last bit shifted out) & OF (for cnt == 1) when flagsLive
                if cfLive || (flagsLive && cnt = 1) then
                    if insn.Kind = IK_SHL then
                        if cnt <= bits then emitW ctx (ubfx is64 SCR1 lhs (bits - cnt) 1)
                        else emitW ctx (movz true SCR1 0 0)
                    elif insn.Kind = IK_SHR || insn.Kind = IK_SAR then
                        if cnt <= bits then emitW ctx (ubfx is64 SCR1 lhs (cnt - 1) 1)
                        else emitW ctx (movz true SCR1 0 0)
                        if flagsLive && cnt = 1 && insn.Kind = IK_SHR then
                            emitW ctx (ubfx is64 SCR5 lhs (bits - 1) 1) // OF = orig MSB
                match insn.Kind with
                | IK_SHL -> emitW ctx (lslImm is64 outR lhs cnt)
                | IK_SHR -> emitW ctx (lsrImm is64 outR lhs cnt)
                | IK_SAR ->
                    if insn.OpSize = 1 then emitW ctx (sxtb false SCR3 lhs); emitW ctx (asrImm false outR SCR3 cnt)
                    elif insn.OpSize = 2 then emitW ctx (sxth false SCR3 lhs); emitW ctx (asrImm false outR SCR3 cnt)
                    else emitW ctx (asrImm is64 outR lhs cnt)
                | IK_ROR ->
                    if insn.OpSize < 4 then
                        let c = cnt % bits
                        if c = 0 then emitW ctx (movReg false outR lhs)
                        else
                            emitW ctx (lsrImm false SCR3 lhs c)
                            emitW ctx (orrRegS false outR SCR3 lhs Shift.LSL (bits - c))
                    else emitW ctx (rorImm is64 outR lhs cnt)
                | _ -> // ROL
                    if insn.OpSize < 4 then
                        let c = cnt % bits
                        if c = 0 then emitW ctx (movReg false outR lhs)
                        else
                            emitW ctx (lslImm false SCR3 lhs c)
                            emitW ctx (orrRegS false outR SCR3 lhs Shift.LSR (bits - c))
                    else emitW ctx (rorImm is64 outR lhs (w - cnt))
                if flagsLive && insn.Kind <> IK_ROL && insn.Kind <> IK_ROR then
                    if insn.OpSize < 4 then
                        let sh = if insn.OpSize = 1 then 24 else 16
                        emitW ctx (lslImm false SCR3 outR sh)
                        emitW ctx (cmpImm false SCR3 0)
                    else
                        emitW ctx (cmpImm is64 outR 0)
                    if cfLive || cnt = 1 then
                        emitW ctx (mrsNzcv SCR6)
                        if cnt = 1 then
                            if insn.Kind = IK_SHL then
                                emitW ctx (ubfx is64 SCR5 outR (bits - 1) 1)
                                emitW ctx (eorReg true SCR5 SCR5 SCR1) // OF = MSB(res) ^ CF
                                emitW ctx (bfi true SCR6 SCR5 28 1)
                            elif insn.Kind = IK_SHR then
                                emitW ctx (bfi true SCR6 SCR5 28 1) // OF = orig MSB
                            else
                                emitW ctx (andImm true SCR6 SCR6 (~~~(1UL <<< 28))) // SAR: OF = 0
                        if cfLive then
                            emitW ctx (eorImm true SCR1 SCR1 1UL)
                            emitW ctx (bfi true SCR6 SCR1 29 1)
                        emitW ctx (msrNzcv SCR6)
                elif (cfLive || (flagsLive && cnt = 1)) && (insn.Kind = IK_ROL || insn.Kind = IK_ROR) then
                    // ROL: CF = LSB(res), OF(cnt=1) = MSB(res) ^ CF
                    // ROR: CF = MSB(res), OF(cnt=1) = MSB(res) ^ bit(bits-2)(res)
                    emitW ctx (mrsNzcv SCR6)
                    if insn.Kind = IK_ROL then
                        emitW ctx (andImm true SCR1 outR 1UL)
                        if cnt = 1 then
                            emitW ctx (ubfx is64 SCR5 outR (bits - 1) 1)
                            emitW ctx (eorReg true SCR5 SCR5 SCR1)
                            emitW ctx (bfi true SCR6 SCR5 28 1)
                    else
                        emitW ctx (ubfx is64 SCR1 outR (bits - 1) 1)
                        if cnt = 1 then
                            emitW ctx (ubfx is64 SCR5 outR (bits - 2) 1)
                            emitW ctx (eorReg true SCR5 SCR5 SCR1)
                            emitW ctx (bfi true SCR6 SCR5 28 1)
                    if cfLive then
                        emitW ctx (eorImm true SCR1 SCR1 1UL)
                        emitW ctx (bfi true SCR6 SCR1 29 1)
                    emitW ctx (msrNzcv SCR6)
        else
            // Shift by CL (REG_RCX)
            let cntMask = if is64 then 63UL else 31UL
            emitW ctx (andImm is64 SCR3 REG_RCX cntMask)
            let zeroSkip = ctx.Pos
            emitW ctx (cbz is64 SCR3 0)
            if cfLive && insn.Kind <> IK_ROL && insn.Kind <> IK_ROR then
                if insn.Kind = IK_SHL then
                    emitMovImm32 ctx SCR5 (uint32 bits)
                    emitW ctx (subReg is64 SCR5 SCR5 SCR3)
                    emitW ctx (lsrv is64 SCR5 lhs SCR5)
                    emitW ctx (andImm true SCR5 SCR5 1UL)
                else
                    emitW ctx (subImm is64 SCR5 SCR3 1)
                    emitW ctx (lsrv is64 SCR5 lhs SCR5)
                    emitW ctx (andImm true SCR5 SCR5 1UL)
            match insn.Kind with
            | IK_SHL -> emitW ctx (lslv is64 outR lhs SCR3)
            | IK_SHR -> emitW ctx (lsrv is64 outR lhs SCR3)
            | IK_SAR ->
                if insn.OpSize = 1 then emitW ctx (sxtb false SCR1 lhs); emitW ctx (asrv false outR SCR1 SCR3)
                elif insn.OpSize = 2 then emitW ctx (sxth false SCR1 lhs); emitW ctx (asrv false outR SCR1 SCR3)
                else emitW ctx (asrv is64 outR lhs SCR3)
            | IK_ROR -> emitW ctx (rorv is64 outR lhs SCR3)
            | _ ->
                emitW ctx (negReg is64 SCR1 SCR3)
                emitW ctx (rorv is64 outR lhs SCR1)
            if flagsLive && insn.Kind <> IK_ROL && insn.Kind <> IK_ROR then
                if insn.OpSize < 4 then
                    let sh = if insn.OpSize = 1 then 24 else 16
                    emitW ctx (lslImm false SCR1 outR sh)
                    emitW ctx (cmpImm false SCR1 0)
                else
                    emitW ctx (cmpImm is64 outR 0)
                if cfLive then
                    emitW ctx (mrsNzcv SCR6)
                    emitW ctx (eorImm true SCR5 SCR5 1UL)
                    emitW ctx (bfi true SCR6 SCR5 29 1)
                    emitW ctx (msrNzcv SCR6)
            let doneSkip = ctx.Pos
            emitW ctx (b 0)
            patchLocalPcRel ctx zeroSkip (ctx.Pos - zeroSkip)
            if outR <> lhs then emitW ctx (movReg is64 outR lhs)
            patchLocalPcRel ctx doneSkip (ctx.Pos - doneSkip)
        if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then
            emitWriteOp ctx insn.Dst outR nextRip

    | IK_SHLD | IK_SHRD ->
        let isLeft = insn.Kind = IK_SHLD
        let dstV = emitReadOp ctx insn.Dst SCR0 nextRip
        let srcV = emitReadOp ctx insn.Src SCR1 nextRip
        let w = if is64 then 64 else 32
        let outR = if insn.Dst.Kind = OP_REG && insn.OpSize >= 4 then insn.Dst.Reg else SCR2
        if insn.Src2.Kind = OP_IMM then
            let cnt = int insn.Src2.Disp &&& (w - 1)
            if cnt = 0 then
                if outR <> dstV then emitW ctx (movReg is64 outR dstV)
            else
                if isLeft then
                    emitW ctx (lslImm is64 SCR3 dstV cnt)
                    emitW ctx (orrRegS is64 outR SCR3 srcV Shift.LSR (w - cnt))
                else
                    emitW ctx (lsrImm is64 SCR3 dstV cnt)
                    emitW ctx (orrRegS is64 outR SCR3 srcV Shift.LSL (w - cnt))
                if flagsLive then emitW ctx (cmpImm is64 outR 0)
        else
            emitW ctx (andImm is64 SCR3 REG_RCX (uint64 (w - 1)))
            let zeroPos = ctx.Pos
            emitW ctx (cbz is64 SCR3 0)
            emitMovImm32 ctx SCR5 (uint32 w)
            emitW ctx (subReg is64 SCR5 SCR5 SCR3)
            if isLeft then
                emitW ctx (lslv is64 SCR6 dstV SCR3)
                emitW ctx (lsrv is64 SCR7 srcV SCR5)
            else
                emitW ctx (lsrv is64 SCR6 dstV SCR3)
                emitW ctx (lslv is64 SCR7 srcV SCR5)
            emitW ctx (orrReg is64 outR SCR6 SCR7)
            if flagsLive then emitW ctx (cmpImm is64 outR 0)
            let donePos = ctx.Pos
            emitW ctx (b 0)
            patchLocalPcRel ctx zeroPos (ctx.Pos - zeroPos)
            if outR <> dstV then emitW ctx (movReg is64 outR dstV)
            patchLocalPcRel ctx donePos (ctx.Pos - donePos)
        if not (insn.Dst.Kind = OP_REG && insn.OpSize >= 4) then
            emitWriteOp ctx insn.Dst outR nextRip

    // ------------------------------------------------------------------------
    // Multiply & Divide (exact CF/OF overflow flags + #DE divide-by-zero trap!)
    // ------------------------------------------------------------------------
    | IK_IMUL2 ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let d = insn.Dst.Reg
        let s = emitReadOp ctx insn.Src SCR0 nextRip
        if insn.OpSize = 2 then
            emitW ctx (sxth false SCR1 d)
            emitW ctx (sxth false SCR2 s)
            emitW ctx (mul false SCR1 SCR1 SCR2)
            emitW ctx (bfi true d SCR1 0 16)
            if flagsLive then
                emitW ctx (sxth false SCR2 SCR1)
                emitW ctx (cmpReg false SCR1 SCR2)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
        elif is64 then
            if flagsLive then
                emitW ctx (smulh SCR1 d s)
                emitW ctx (mul true d d s)
                emitW ctx (asrImm true SCR2 d 63)
                emitW ctx (cmpReg true SCR1 SCR2)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
            else
                emitW ctx (mul true d d s)
        else
            if flagsLive then
                emitW ctx (smull SCR1 d s)
                emitW ctx (uxtw d SCR1)
                emitW ctx (sxtw SCR2 SCR1)
                emitW ctx (cmpReg true SCR1 SCR2)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
            else
                emitW ctx (mul false d d s)

    | IK_IMUL3 ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let d = insn.Dst.Reg
        let s1 = emitReadOp ctx insn.Src SCR0 nextRip
        let s2 = emitReadOp ctx insn.Src2 SCR1 nextRip
        if insn.OpSize = 2 then
            emitW ctx (sxth false SCR2 s1)
            emitW ctx (sxth false SCR3 s2)
            emitW ctx (mul false SCR2 SCR2 SCR3)
            emitW ctx (bfi true d SCR2 0 16)
            if flagsLive then
                emitW ctx (sxth false SCR3 SCR2)
                emitW ctx (cmpReg false SCR2 SCR3)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
        elif is64 then
            if flagsLive then
                emitW ctx (smulh SCR2 s1 s2)
                emitW ctx (mul true d s1 s2)
                emitW ctx (asrImm true SCR3 d 63)
                emitW ctx (cmpReg true SCR2 SCR3)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
            else
                emitW ctx (mul true d s1 s2)
        else
            if flagsLive then
                emitW ctx (smull SCR2 s1 s2)
                emitW ctx (uxtw d SCR2)
                emitW ctx (sxtw SCR3 SCR2)
                emitW ctx (cmpReg true SCR2 SCR3)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
            else
                emitW ctx (mul false d s1 s2)

    | IK_IMUL1 ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let s = emitReadOp ctx insn.Dst SCR0 nextRip
        if insn.OpSize = 1 then
            emitW ctx (sxtb false SCR1 REG_RAX)
            emitW ctx (sxtb false SCR2 s)
            emitW ctx (mul false SCR1 SCR1 SCR2)
            emitW ctx (bfi true REG_RAX SCR1 0 16)
            if flagsLive then
                emitW ctx (sxtb false SCR2 SCR1)
                emitW ctx (cmpReg false SCR1 SCR2)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
        elif insn.OpSize = 2 then
            emitW ctx (sxth false SCR1 REG_RAX)
            emitW ctx (sxth false SCR2 s)
            emitW ctx (mul false SCR1 SCR1 SCR2)
            emitW ctx (bfi true REG_RAX SCR1 0 16)
            if flagsLive then
                emitW ctx (sxth false SCR2 SCR1)
                emitW ctx (cmpReg false SCR1 SCR2)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
            emitW ctx (lsrImm false SCR1 SCR1 16)
            emitW ctx (bfi true REG_RDX SCR1 0 16)
        elif is64 then
            emitW ctx (smulh SCR1 REG_RAX s)
            emitW ctx (mul true REG_RAX REG_RAX s)
            emitW ctx (movReg true REG_RDX SCR1)
            if flagsLive then
                emitW ctx (asrImm true SCR2 REG_RAX 63)
                emitW ctx (cmpReg true REG_RDX SCR2)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
        else
            emitW ctx (smull SCR1 REG_RAX s)
            emitW ctx (uxtw REG_RAX SCR1)
            emitW ctx (lsrImm true REG_RDX SCR1 32)
            if flagsLive then
                emitW ctx (sxtw SCR2 SCR1)
                emitW ctx (cmpReg true SCR1 SCR2)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)

    | IK_MUL ->
        if not flagsLive then elidedCount <- elidedCount + 1
        let s = emitReadOp ctx insn.Dst SCR0 nextRip
        if insn.OpSize = 1 then
            emitW ctx (uxtb SCR1 REG_RAX)
            emitW ctx (uxtb SCR2 s)
            emitW ctx (mul false SCR1 SCR1 SCR2)
            emitW ctx (bfi true REG_RAX SCR1 0 16)
            if flagsLive then
                emitW ctx (lsrImm false SCR2 SCR1 8)
                emitW ctx (cmpImm false SCR2 0)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
        elif insn.OpSize = 2 then
            emitW ctx (uxth SCR1 REG_RAX)
            emitW ctx (uxth SCR2 s)
            emitW ctx (mul false SCR1 SCR1 SCR2)
            emitW ctx (bfi true REG_RAX SCR1 0 16)
            emitW ctx (lsrImm false SCR1 SCR1 16)
            emitW ctx (bfi true REG_RDX SCR1 0 16)
            if flagsLive then
                emitW ctx (cmpImm false SCR1 0)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
        elif is64 then
            emitW ctx (umulh SCR1 REG_RAX s)
            emitW ctx (mul true REG_RAX REG_RAX s)
            emitW ctx (movReg true REG_RDX SCR1)
            if flagsLive then
                emitW ctx (cmpImm true REG_RDX 0)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)
        else
            emitW ctx (umull SCR1 REG_RAX s)
            emitW ctx (uxtw REG_RAX SCR1)
            emitW ctx (lsrImm true REG_RDX SCR1 32)
            if flagsLive then
                emitW ctx (cmpImm false REG_RDX 0)
                emitW ctx (movz false SCR6 0x2000 1)
                emitW ctx (movz false SCR7 0x1000 1)
                emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
                emitW ctx (msrNzcv SCR6)

    | IK_IDIV ->
        let divisor = emitReadOp ctx insn.Dst SCR0 nextRip
        // Trap divide by zero -> #DE (vector 0)!
        let nzPos = ctx.Pos
        emitW ctx (cbnz is64 divisor 0)
        emitMovImm64 ctx SCR1 insn.Addr
        emitW ctx (strX SCR1 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_DIV0 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)
        patchLocalPcRel ctx nzPos (ctx.Pos - nzPos)
        if insn.OpSize = 1 then
            emitW ctx (sxth false SCR1 REG_RAX)
            emitW ctx (sxtb false SCR2 divisor)
            emitW ctx (sdiv false SCR3 SCR1 SCR2)
            emitW ctx (msub false SCR2 SCR3 SCR2 SCR1)
            emitW ctx (bfi true REG_RAX SCR3 0 8)
            emitW ctx (bfi true REG_RAX SCR2 8 8)
        elif insn.OpSize = 2 then
            emitW ctx (uxth SCR1 REG_RAX)
            emitW ctx (orrRegS false SCR1 SCR1 REG_RDX Shift.LSL 16)
            emitW ctx (sxth false SCR2 divisor)
            emitW ctx (sdiv false SCR3 SCR1 SCR2)
            emitW ctx (msub false SCR2 SCR3 SCR2 SCR1)
            emitW ctx (bfi true REG_RAX SCR3 0 16)
            emitW ctx (bfi true REG_RDX SCR2 0 16)
        elif is64 then
            // Note: handles 64-bit signed division (RDX:RAX where RDX is sign extension of RAX)
            emitW ctx (sdiv true SCR1 REG_RAX divisor)
            emitW ctx (msub true REG_RDX SCR1 divisor REG_RAX)
            emitW ctx (movReg true REG_RAX SCR1)
        else
            emitW ctx (uxtw SCR1 REG_RAX)
            emitW ctx (orrRegS true SCR1 SCR1 REG_RDX Shift.LSL 32)
            emitW ctx (sxtw SCR2 divisor)
            emitW ctx (sdiv true SCR3 SCR1 SCR2)
            emitW ctx (msub true SCR2 SCR3 SCR2 SCR1)
            emitW ctx (uxtw REG_RAX SCR3)
            emitW ctx (uxtw REG_RDX SCR2)

    | IK_DIV ->
        let divisor = emitReadOp ctx insn.Dst SCR0 nextRip
        let nzPos = ctx.Pos
        emitW ctx (cbnz is64 divisor 0)
        emitMovImm64 ctx SCR1 insn.Addr
        emitW ctx (strX SCR1 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_DIV0 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)
        patchLocalPcRel ctx nzPos (ctx.Pos - nzPos)
        if insn.OpSize = 1 then
            emitW ctx (uxth SCR1 REG_RAX)
            emitW ctx (uxtb SCR2 divisor)
            emitW ctx (udiv false SCR3 SCR1 SCR2)
            emitW ctx (msub false SCR2 SCR3 SCR2 SCR1)
            emitW ctx (bfi true REG_RAX SCR3 0 8)
            emitW ctx (bfi true REG_RAX SCR2 8 8)
        elif insn.OpSize = 2 then
            emitW ctx (uxth SCR1 REG_RAX)
            emitW ctx (orrRegS false SCR1 SCR1 REG_RDX Shift.LSL 16)
            emitW ctx (uxth SCR2 divisor)
            emitW ctx (udiv false SCR3 SCR1 SCR2)
            emitW ctx (msub false SCR2 SCR3 SCR2 SCR1)
            emitW ctx (bfi true REG_RAX SCR3 0 16)
            emitW ctx (bfi true REG_RDX SCR2 0 16)
        elif is64 then
            // Full 128-bit RDX:RAX / divisor when RDX <> 0, fast UDIV when RDX == 0!
            let fastPos = ctx.Pos
            emitW ctx (cbz true REG_RDX 0)
            // Software 64-step restoring 128/64 unsigned division: rem=REG_RDX, quo=REG_RAX, div=divisor(SCR0/reg)
            emitW ctx (movReg true SCR1 divisor)     // SCR1 = divisor
            emitW ctx (movReg true SCR2 REG_RDX)     // SCR2 = hi (rem)
            emitW ctx (movReg true SCR3 REG_RAX)     // SCR3 = lo (quo)
            emitW ctx (movz false SCR5 64 0)         // loop counter
            let divLoop = ctx.Pos
            emitW ctx (lsrImm true SCR6 SCR3 63)     // top bit of lo
            emitW ctx (lslImm true SCR3 SCR3 1)
            emitW ctx (lslImm true SCR2 SCR2 1)
            emitW ctx (orrReg true SCR2 SCR2 SCR6)   // rem = (rem << 1) | top_bit
            emitW ctx (cmpReg true SCR2 SCR1)
            let noSub = ctx.Pos
            emitW ctx (bcond Cond.LO 0)
            emitW ctx (subReg true SCR2 SCR2 SCR1)
            emitW ctx (orrImm true SCR3 SCR3 1UL)
            patchLocalPcRel ctx noSub (ctx.Pos - noSub)
            emitW ctx (subImm false SCR5 SCR5 1)
            emitW ctx (cbnz false SCR5 (divLoop - ctx.Pos))
            emitW ctx (movReg true REG_RAX SCR3)
            emitW ctx (movReg true REG_RDX SCR2)
            let doneDiv = ctx.Pos
            emitW ctx (b 0)
            patchLocalPcRel ctx fastPos (ctx.Pos - fastPos)
            emitW ctx (udiv true SCR1 REG_RAX divisor)
            emitW ctx (msub true REG_RDX SCR1 divisor REG_RAX)
            emitW ctx (movReg true REG_RAX SCR1)
            patchLocalPcRel ctx doneDiv (ctx.Pos - doneDiv)
        else
            emitW ctx (uxtw SCR1 REG_RAX)
            emitW ctx (orrRegS true SCR1 SCR1 REG_RDX Shift.LSL 32)
            emitW ctx (uxtw SCR2 divisor)
            emitW ctx (udiv true SCR3 SCR1 SCR2)
            emitW ctx (msub true SCR2 SCR3 SCR2 SCR1)
            emitW ctx (uxtw REG_RAX SCR3)
            emitW ctx (uxtw REG_RDX SCR2)

    // ------------------------------------------------------------------------
    // Conditional Move / Set / BitOps / Atomics
    // ------------------------------------------------------------------------
    | IK_CMOVCC ->
        let cond = x86CondToArm64 insn.Cond
        let d = insn.Dst.Reg
        let s = emitReadOp ctx insn.Src SCR0 nextRip
        if insn.OpSize = 2 then
            emitW ctx (csel false SCR1 s d cond)
            emitW ctx (bfi true d SCR1 0 16)
        else
            emitW ctx (csel is64 d s d cond)

    | IK_SETCC ->
        let cond = x86CondToArm64 insn.Cond
        emitW ctx (cset false SCR0 cond)
        emitWriteOp ctx insn.Dst SCR0 nextRip

    | IK_BT | IK_BTS | IK_BTR | IK_BTC ->
        let isMod = insn.Kind <> IK_BT
        let bitMask = uint64 (insn.OpSize * 8 - 1)
        if insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_REG then
            // Memory BT* with register bit offset: byte offset += (signed bit_idx) >> 3!
            let bitR = insn.Src.Reg
            emitAddr ctx SCR4 insn.Dst nextRip
            if is64 then emitW ctx (asrImm true SCR1 bitR 3)
            else
                emitW ctx (sxtw SCR1 bitR)
                emitW ctx (asrImm true SCR1 SCR1 3)
            emitW ctx (addReg true SCR4 SCR4 SCR1)
            emitTranslateScr4 ctx 1 isMod
            emitW ctx (ldstUImm LdSt.Load 1 SCR0 SCR4 0)
            emitW ctx (andImm false SCR1 bitR 7UL)
            emitW ctx (lsrv false SCR2 SCR0 SCR1)
            emitW ctx (andImm false SCR2 SCR2 1UL)
            if isMod then
                emitW ctx (movz false SCR3 1 0)
                emitW ctx (lslv false SCR3 SCR3 SCR1)
                match insn.Kind with
                | IK_BTS -> emitW ctx (orrReg false SCR0 SCR0 SCR3)
                | IK_BTR -> emitW ctx (bicReg false SCR0 SCR0 SCR3)
                | _      -> emitW ctx (eorReg false SCR0 SCR0 SCR3)
                emitW ctx (ldstUImm LdSt.Store 1 SCR0 SCR4 0)
            if cfLive then
                emitW ctx (mrsNzcv SCR6)
                emitW ctx (eorImm true SCR2 SCR2 1UL)
                emitW ctx (bfi true SCR6 SCR2 29 1)
                emitW ctx (msrNzcv SCR6)
        else
            let lhs = emitReadOp ctx insn.Dst SCR0 nextRip
            let bit = emitReadOp ctx insn.Src SCR1 nextRip
            emitW ctx (andImm is64 SCR1 bit bitMask)
            emitW ctx (lsrv is64 SCR2 lhs SCR1)
            emitW ctx (andImm is64 SCR2 SCR2 1UL)
            if isMod then
                emitW ctx (movz is64 SCR3 1 0)
                emitW ctx (lslv is64 SCR3 SCR3 SCR1)
                match insn.Kind with
                | IK_BTS -> emitW ctx (orrReg is64 SCR0 lhs SCR3)
                | IK_BTR -> emitW ctx (bicReg is64 SCR0 lhs SCR3)
                | _      -> emitW ctx (eorReg is64 SCR0 lhs SCR3)
                emitWriteOp ctx insn.Dst SCR0 nextRip
            if cfLive then
                emitW ctx (mrsNzcv SCR6)
                emitW ctx (eorImm true SCR2 SCR2 1UL)
                emitW ctx (bfi true SCR6 SCR2 29 1)
                emitW ctx (msrNzcv SCR6)

    | IK_BSF | IK_TZCNT ->
        let rawS = emitReadOp ctx insn.Src SCR0 nextRip
        let s =
            if insn.OpSize = 2 then emitW ctx (uxth SCR0 rawS); SCR0
            else rawS
        let d = insn.Dst.Reg
        emitW ctx (rbit is64 SCR1 s)
        emitW ctx (clz is64 SCR1 SCR1)
        if insn.Kind = IK_TZCNT then
            if insn.OpSize = 2 then
                emitMovImm32 ctx SCR2 16u
                emitW ctx (cmpImm false s 0)
                emitW ctx (csel false SCR1 SCR2 SCR1 Cond.EQ)
            if flagsLive then
                // Compute CF = (s == 0) -> ARM64 C = (s != 0) BEFORE writing d (in case d = s!)
                emitW ctx (cmpImm is64 s 0)
                emitW ctx (cset false SCR2 Cond.NE)
                emitW ctx (cmpImm is64 SCR1 0)
                emitW ctx (mrsNzcv SCR6)
                emitW ctx (bfi true SCR6 SCR2 29 1)
                emitW ctx (msrNzcv SCR6)
            if insn.OpSize = 2 then emitW ctx (bfi true d SCR1 0 16)
            else emitW ctx (movReg is64 d SCR1)
        else
            // BSF: ZF = (s == 0); dst unchanged if s == 0
            emitW ctx (cmpImm is64 s 0)
            if insn.OpSize = 2 then
                emitW ctx (csel false SCR1 d SCR1 Cond.EQ)
                emitW ctx (bfi true d SCR1 0 16)
            else emitW ctx (csel is64 d d SCR1 Cond.EQ)

    | IK_BSR | IK_LZCNT ->
        let rawS = emitReadOp ctx insn.Src SCR0 nextRip
        let s =
            if insn.OpSize = 2 then emitW ctx (uxth SCR0 rawS); SCR0
            else rawS
        let d = insn.Dst.Reg
        emitW ctx (clz is64 SCR1 s)
        if insn.Kind = IK_LZCNT then
            if insn.OpSize = 2 then emitW ctx (subImm false SCR1 SCR1 16)
            if flagsLive then
                // Compute CF = (s == 0) -> ARM64 C = (s != 0) BEFORE writing d (in case d = s!)
                emitW ctx (cmpImm is64 s 0)
                emitW ctx (cset false SCR2 Cond.NE)
                emitW ctx (cmpImm is64 SCR1 0)
                emitW ctx (mrsNzcv SCR6)
                emitW ctx (bfi true SCR6 SCR2 29 1)
                emitW ctx (msrNzcv SCR6)
            if insn.OpSize = 2 then emitW ctx (bfi true d SCR1 0 16)
            else emitW ctx (movReg is64 d SCR1)
        else
            emitMovImm32 ctx SCR2 (if is64 then 63u else 31u)
            emitW ctx (subReg is64 SCR1 SCR2 SCR1)
            emitW ctx (cmpImm is64 s 0)
            if insn.OpSize = 2 then
                emitW ctx (csel false SCR1 d SCR1 Cond.EQ)
                emitW ctx (bfi true d SCR1 0 16)
            else emitW ctx (csel is64 d d SCR1 Cond.EQ)

    | IK_POPCNT ->
        let rawS = emitReadOp ctx insn.Src SCR0 nextRip
        let d = insn.Dst.Reg
        if insn.OpSize = 8 then
            emitW ctx (fmovToFp true VSCR0 rawS)
            emitW ctx (movReg true SCR2 rawS)
        elif insn.OpSize = 2 then
            emitW ctx (uxth SCR2 rawS)
            emitW ctx (fmovToFp true VSCR0 SCR2)
        else
            emitW ctx (uxtw SCR2 rawS)
            emitW ctx (fmovToFp true VSCR0 SCR2)
        emitW ctx (cnt8b VSCR0 VSCR0)
        emitW ctx (addv8b VSCR0 VSCR0)
        emitW ctx (umovB SCR1 VSCR0 0)
        if flagsLive then
            // POPCNT: ZF = (src == 0), CF=0 (ARM64 C=1), SF=0, OF=0
            emitW ctx (cmpImm is64 SCR2 0)
            emitW ctx (movz false SCR6 0x6000 1) // Z=1, C=1
            emitW ctx (movz false SCR7 0x2000 1) // Z=0, C=1
            emitW ctx (csel false SCR6 SCR6 SCR7 Cond.EQ)
            emitW ctx (msrNzcv SCR6)
        if insn.OpSize = 2 then emitW ctx (bfi true d SCR1 0 16)
        else emitW ctx (movReg is64 d SCR1)

    | IK_CMPXCHG ->
        let cur = emitReadOp ctx insn.Dst SCR0 nextRip
        let src = emitReadOp ctx insn.Src SCR1 nextRip
        let acc = emitReadOp ctx (opReg insn.OpSize REG_RAX) SCR2 nextRip
        if insn.OpSize >= 4 then
            emitW ctx (cmpReg is64 acc cur)
        else
            let sh = if insn.OpSize = 1 then 24 else 16
            emitW ctx (lslImm false SCR3 acc sh)
            emitW ctx (lslImm false SCR5 cur sh)
            emitW ctx (cmpReg false SCR3 SCR5)
        emitW ctx (csel is64 SCR3 src cur Cond.EQ)
        emitWriteOp ctx insn.Dst SCR3 nextRip
        if insn.OpSize = 4 then
            emitW ctx (uxtw SCR2 cur)
            emitW ctx (csel true REG_RAX REG_RAX SCR2 Cond.EQ)
        else
            emitW ctx (csel is64 SCR2 acc cur Cond.EQ)
            emitWriteOp ctx (opReg insn.OpSize REG_RAX) SCR2 nextRip

    | IK_CMPXCHG8B ->
        if insn.OpSize = 16 then
            // CMPXCHG16B m128: compare RDX:RAX with [m128]; if eq store RCX:RBX, ZF=1 else load RDX:RAX, ZF=0
            emitAddr ctx SCR4 insn.Dst nextRip
            emitTranslateScr4 ctx 16 true
            emitW ctx (ldpX PairMode.Offset SCR0 SCR1 SCR4 0) // SCR0=lo, SCR1=hi
            emitW ctx (eorReg true SCR2 SCR0 REG_RAX)
            emitW ctx (eorReg true SCR3 SCR1 REG_RDX)
            emitW ctx (orrReg true SCR2 SCR2 SCR3)
            emitW ctx (cmpImm true SCR2 0) // EQ (Z=1) iff equal!
            let nePos = ctx.Pos
            emitW ctx (bcond Cond.NE 0)
            emitW ctx (stpX PairMode.Offset REG_RBX REG_RCX SCR4 0)
            let donePos = ctx.Pos
            emitW ctx (b 0)
            patchLocalPcRel ctx nePos (ctx.Pos - nePos)
            emitW ctx (movReg true REG_RAX SCR0)
            emitW ctx (movReg true REG_RDX SCR1)
            patchLocalPcRel ctx donePos (ctx.Pos - donePos)
        else
            // CMPXCHG8B m64: compare EDX:EAX with [m64]; if eq store ECX:EBX else load EDX:EAX
            emitAddr ctx SCR4 insn.Dst nextRip
            emitTranslateScr4 ctx 8 true
            emitW ctx (ldstUImm LdSt.Load 4 SCR0 SCR4 0)
            emitW ctx (ldstUImm LdSt.Load 4 SCR1 SCR4 4)
            emitW ctx (eorReg false SCR2 SCR0 REG_RAX)
            emitW ctx (eorReg false SCR3 SCR1 REG_RDX)
            emitW ctx (orrReg false SCR2 SCR2 SCR3)
            emitW ctx (cmpImm false SCR2 0)
            let nePos = ctx.Pos
            emitW ctx (bcond Cond.NE 0)
            emitW ctx (ldstUImm LdSt.Store 4 REG_RBX SCR4 0)
            emitW ctx (ldstUImm LdSt.Store 4 REG_RCX SCR4 4)
            let donePos = ctx.Pos
            emitW ctx (b 0)
            patchLocalPcRel ctx nePos (ctx.Pos - nePos)
            emitW ctx (uxtw REG_RAX SCR0)
            emitW ctx (uxtw REG_RDX SCR1)
            patchLocalPcRel ctx donePos (ctx.Pos - donePos)

    | IK_XADD ->
        let cur = emitReadOp ctx insn.Dst SCR0 nextRip
        let src = emitReadOp ctx insn.Src SCR1 nextRip
        if insn.OpSize >= 4 then
            emitW ctx (addsReg is64 SCR2 cur src)
            if cfLive then emitInvertCarry ctx
        else
            let sh = if insn.OpSize = 1 then 24 else 16
            emitW ctx (lslImm false SCR2 cur sh)
            emitW ctx (lslImm false SCR3 src sh)
            emitW ctx (addsReg false SCR2 SCR2 SCR3)
            if cfLive then emitInvertCarry ctx
            emitW ctx (lsrImm false SCR2 SCR2 sh)
        if insn.Dst.Kind = OP_MEM then
            emitWriteOp ctx insn.Dst SCR2 nextRip
            emitWriteOp ctx insn.Src cur nextRip
        else
            emitWriteOp ctx insn.Src cur nextRip
            emitWriteOp ctx insn.Dst SCR2 nextRip

    // ------------------------------------------------------------------------
    // Control Flow (Direct Branch Block Chaining + Inline Hash Indirect Dispatch!)
    // ------------------------------------------------------------------------
    | IK_JMP_REL ->
        let target = uint64 (int64 nextRip + insn.Dst.Disp)
        emitDirectJump ctx target (target <= insn.Addr)

    | IK_JCC_REL ->
        let target = uint64 (int64 nextRip + insn.Dst.Disp)
        let isBack = target <= insn.Addr
        let armCond = x86CondToArm64 insn.Cond
        let targetOff = tryFindBlockOffset ctx target
        if targetOff >= 0 && not isBack && abs (targetOff - ctx.Pos) < 0xF0000 then
            emitW ctx (bcond armCond (targetOff - ctx.Pos))
            emitDirectJump ctx nextRip false
        else
            let bInvPos = ctx.Pos
            emitW ctx (bcond (Cond.invert armCond) 0)
            emitDirectJump ctx target isBack
            let fallPos = ctx.Pos
            patchLocalPcRel ctx bInvPos (fallPos - bInvPos)
            emitDirectJump ctx nextRip false

    | IK_JRCXZ ->
        let target = uint64 (int64 nextRip + insn.Dst.Disp)
        let skipPos = ctx.Pos
        emitW ctx (cbnz true REG_RCX 0)
        emitDirectJump ctx target (target <= insn.Addr)
        patchLocalPcRel ctx skipPos (ctx.Pos - skipPos)
        emitDirectJump ctx nextRip false

    | IK_LOOP ->
        let target = uint64 (int64 nextRip + insn.Dst.Disp)
        emitW ctx (subImm true REG_RCX REG_RCX 1)
        let fallBr1 = ctx.Pos
        emitW ctx (cbz true REG_RCX 0)
        let fallBr2 =
            if insn.Cond = 0 then // LOOPNE: jump if RCX != 0 && ZF == 0
                let p = ctx.Pos in emitW ctx (bcond Cond.EQ 0); p
            elif insn.Cond = 1 then // LOOPE: jump if RCX != 0 && ZF == 1
                let p = ctx.Pos in emitW ctx (bcond Cond.NE 0); p
            else -1
        emitDirectJump ctx target true
        let fallPos = ctx.Pos
        patchLocalPcRel ctx fallBr1 (fallPos - fallBr1)
        if fallBr2 >= 0 then patchLocalPcRel ctx fallBr2 (fallPos - fallBr2)
        emitDirectJump ctx nextRip false

    | IK_CALL_REL ->
        let target = uint64 (int64 nextRip + insn.Dst.Disp)
        emitMovImm64 ctx SCR0 nextRip
        emitPush64 ctx SCR0
        emitDirectJump ctx target (target <= insn.Addr)

    | IK_CALL_RM ->
        let targetR = emitReadOp ctx insn.Dst SCR0 nextRip
        if targetR <> SCR0 then emitW ctx (movReg true SCR0 targetR)
        emitMovImm64 ctx SCR1 nextRip
        emitPush64 ctx SCR1
        emitIndirectDispatch ctx

    | IK_JMP_RM ->
        let targetR = emitReadOp ctx insn.Dst SCR0 nextRip
        if targetR <> SCR0 then emitW ctx (movReg true SCR0 targetR)
        emitIndirectDispatch ctx

    | IK_RET ->
        let imm16 = int insn.Dst.Disp
        emitPop64 ctx SCR0
        if imm16 > 0 then
            if imm16 <= 4095 then emitW ctx (addImm true REG_RSP REG_RSP imm16)
            else
                emitMovImm64 ctx SCR1 (uint64 imm16)
                emitW ctx (addReg true REG_RSP REG_RSP SCR1)
        emitIndirectDispatch ctx

    | IK_IRETQ ->
        // Architectural 64-bit IRETQ (used by NT trap/context restore in Ring-3):
        // Atomically loads [RSP+0]=RIP, [RSP+16]=RFLAGS, [RSP+24]=RSP (40-byte frame).
        emitW ctx (movReg true SCR4 REG_RSP)
        emitTranslateScr4 ctx 40 false
        emitW ctx (ldrX SCR0 SCR4 0)      // new RIP
        emitW ctx (ldrX SCR1 SCR4 16)     // new RFLAGS
        emitW ctx (ldrX REG_RSP SCR4 24)  // new RSP
        emitUnpackRflags ctx SCR1         // clobbers SCR2/SCR3 only, preserves SCR0!
        emitIndirectDispatch ctx

    | IK_SYSCALL ->
        // Architectural SYSCALL: RCX = nextRip, R11 = RFLAGS, RIP = nextRip
        emitMovImm64 ctx SCR0 nextRip
        emitW ctx (movReg true REG_RCX SCR0)
        emitPackRflags ctx REG_R11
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

    | IK_INT_IMM ->
        emitMovImm64 ctx SCR0 nextRip
        emitW ctx (strX SCR0 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 insn.Cond 0)
        emitW ctx (strX SCR1 REG_STATE OFF_INT_VEC)
        emitW ctx (movz false SCR1 EXIT_INT 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)

    | IK_UD2 ->
        emitMovImm64 ctx SCR0 insn.Addr
        emitW ctx (strX SCR0 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_UD 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)

    // ------------------------------------------------------------------------
    // SSE / SSE2 Moves
    // ------------------------------------------------------------------------
    | IK_MOVSS ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then emitW ctx (insS insn.Dst.Reg 0 insn.Src.Reg 0)
        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then emitLoadFpMem ctx insn.Dst.Reg insn.Src 4 nextRip
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then emitStoreFpMem ctx insn.Src.Reg insn.Dst 4 nextRip

    | IK_MOVSD ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then emitW ctx (insD insn.Dst.Reg 0 insn.Src.Reg 0)
        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then emitLoadFpMem ctx insn.Dst.Reg insn.Src 8 nextRip
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then emitStoreFpMem ctx insn.Src.Reg insn.Dst 8 nextRip

    | IK_MOVAPS ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then
            if insn.Dst.Reg <> insn.Src.Reg then emitW ctx (movV16 insn.Dst.Reg insn.Src.Reg)
        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then emitLoadFpMem ctx insn.Dst.Reg insn.Src 16 nextRip
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then emitStoreFpMem ctx insn.Src.Reg insn.Dst 16 nextRip

    | IK_MOVD ->
        if insn.Dst.Kind = OP_XMM then
            let srcR = emitReadOp ctx insn.Src SCR0 nextRip
            emitW ctx (fmovToFp false insn.Dst.Reg srcR)
        else
            emitW ctx (fmovFromFp false SCR0 insn.Src.Reg)
            emitWriteOp ctx insn.Dst SCR0 nextRip

    | IK_MOVQ ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_XMM then emitW ctx (fmovReg true insn.Dst.Reg insn.Src.Reg)
        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then emitLoadFpMem ctx insn.Dst.Reg insn.Src 8 nextRip
        elif insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_REG then emitW ctx (fmovToFp true insn.Dst.Reg insn.Src.Reg)
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then emitStoreFpMem ctx insn.Src.Reg insn.Dst 8 nextRip
        elif insn.Dst.Kind = OP_REG && insn.Src.Kind = OP_XMM then emitW ctx (fmovFromFp true insn.Dst.Reg insn.Src.Reg)

    | IK_MOVLPS ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
            emitLoadFpMem ctx VSCR0 insn.Src 8 nextRip
            emitW ctx (insD insn.Dst.Reg 0 VSCR0 0)
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
            emitStoreFpMem ctx insn.Src.Reg insn.Dst 8 nextRip

    | IK_MOVHPS ->
        if insn.Dst.Kind = OP_XMM && insn.Src.Kind = OP_MEM then
            emitLoadFpMem ctx VSCR0 insn.Src 8 nextRip
            emitW ctx (insD insn.Dst.Reg 1 VSCR0 0)
        elif insn.Dst.Kind = OP_MEM && insn.Src.Kind = OP_XMM then
            emitW ctx (insD VSCR0 0 insn.Src.Reg 1)
            emitStoreFpMem ctx VSCR0 insn.Dst 8 nextRip

    | IK_MOVLHPS -> emitW ctx (insD insn.Dst.Reg 1 insn.Src.Reg 0)
    | IK_MOVHLPS -> emitW ctx (insD insn.Dst.Reg 0 insn.Src.Reg 1)

    | IK_MOVDDUP ->
        let vs = emitReadXmm ctx insn.Src VSCR1 8 nextRip
        emitW ctx (dup2d insn.Dst.Reg vs 0)

    | IK_MOVSLDUP ->
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (insS VSCR2 0 vs 0)
        emitW ctx (insS VSCR2 1 vs 0)
        emitW ctx (insS VSCR2 2 vs 2)
        emitW ctx (insS VSCR2 3 vs 2)
        emitW ctx (movV16 insn.Dst.Reg VSCR2)

    | IK_MOVSHDUP ->
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (insS VSCR2 0 vs 1)
        emitW ctx (insS VSCR2 1 vs 1)
        emitW ctx (insS VSCR2 2 vs 3)
        emitW ctx (insS VSCR2 3 vs 3)
        emitW ctx (movV16 insn.Dst.Reg VSCR2)

    // ------------------------------------------------------------------------
    // SSE / SSE2 Scalar & Packed Floating-Point
    // ------------------------------------------------------------------------
    | IK_ADDSS | IK_SUBSS | IK_MULSS | IK_DIVSS | IK_MINSS | IK_MAXSS | IK_SQRTSS ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 4 nextRip
        match insn.Kind with
        | IK_ADDSS -> emitW ctx (fadd false VSCR0 vd vs)
        | IK_SUBSS -> emitW ctx (fsub false VSCR0 vd vs)
        | IK_MULSS -> emitW ctx (fmul false VSCR0 vd vs)
        | IK_DIVSS -> emitW ctx (fdiv false VSCR0 vd vs)
        | IK_MINSS -> emitW ctx (fmin false VSCR0 vd vs)
        | IK_MAXSS -> emitW ctx (fmax false VSCR0 vd vs)
        | _        -> emitW ctx (fsqrt false VSCR0 vs)
        emitW ctx (insS vd 0 VSCR0 0)

    | IK_ADDSD | IK_SUBSD | IK_MULSD | IK_DIVSD | IK_MINSD | IK_MAXSD | IK_SQRTSD ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 8 nextRip
        match insn.Kind with
        | IK_ADDSD -> emitW ctx (fadd true VSCR0 vd vs)
        | IK_SUBSD -> emitW ctx (fsub true VSCR0 vd vs)
        | IK_MULSD -> emitW ctx (fmul true VSCR0 vd vs)
        | IK_DIVSD -> emitW ctx (fdiv true VSCR0 vd vs)
        | IK_MINSD -> emitW ctx (fmin true VSCR0 vd vs)
        | IK_MAXSD -> emitW ctx (fmax true VSCR0 vd vs)
        | _        -> emitW ctx (fsqrt true VSCR0 vs)
        emitW ctx (insD vd 0 VSCR0 0)

    | IK_UCOMISS | IK_UCOMISD ->
        let dbl = insn.Kind = IK_UCOMISD
        let vs = emitReadXmm ctx insn.Src VSCR1 (if dbl then 8 else 4) nextRip
        emitW ctx (fcmp dbl insn.Dst.Reg vs)
        // Exact x86 NaN (unordered): V=1 -> set Z=1, C=0 (CF=1), V=1 (PF=1)
        let ordPos = ctx.Pos
        emitW ctx (bcond Cond.VC 0)
        emitMovImm32 ctx SCR6 0x50000000u
        emitW ctx (msrNzcv SCR6)
        patchLocalPcRel ctx ordPos (ctx.Pos - ordPos)

    | IK_ROUNDSS | IK_ROUNDSD ->
        let dbl = insn.Kind = IK_ROUNDSD
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 (if dbl then 8 else 4) nextRip
        match insn.Cond &&& 3 with
        | 0 -> emitW ctx (frintn dbl VSCR0 vs)
        | 1 -> emitW ctx (frintm dbl VSCR0 vs)
        | 2 -> emitW ctx (frintp dbl VSCR0 vs)
        | _ -> emitW ctx (frintz dbl VSCR0 vs)
        if dbl then emitW ctx (insD vd 0 VSCR0 0) else emitW ctx (insS vd 0 VSCR0 0)

    | IK_ADDPS | IK_SUBPS | IK_MULPS | IK_DIVPS | IK_MINPS | IK_MAXPS | IK_SQRTPS ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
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
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        match insn.Kind with
        | IK_ADDPD -> emitW ctx (vfadd2d vd vd vs)
        | IK_SUBPD -> emitW ctx (vfsub2d vd vd vs)
        | IK_MULPD -> emitW ctx (vfmul2d vd vd vs)
        | IK_DIVPD -> emitW ctx (vfdiv2d vd vd vs)
        | IK_MINPD -> emitW ctx (vfmin2d vd vd vs)
        | IK_MAXPD -> emitW ctx (vfmax2d vd vd vs)
        | _        -> emitW ctx (vfsqrt2d vd vs)

    | IK_CMPPS | IK_CMPPD | IK_CMPSS | IK_CMPSD ->
        let isPd = insn.Kind = IK_CMPPD || insn.Kind = IK_CMPSD
        let isScalar = insn.Kind = IK_CMPSS || insn.Kind = IK_CMPSD
        let vd = insn.Dst.Reg
        let sz = if isScalar then (if isPd then 8 else 4) else 16
        let vs = emitReadXmm ctx insn.Src VSCR1 sz nextRip
        let outV = if isScalar then VSCR3 else vd
        let pred = insn.Cond &&& 7
        if not isPd then
            match pred with
            | 0 -> emitW ctx (vfcmeq4s outV vd vs)
            | 1 -> emitW ctx (vfcmgt4s outV vs vd)
            | 2 -> emitW ctx (vfcmge4s outV vs vd)
            | 3 -> emitW ctx (vfcmeq4s VSCR0 vd vd); emitW ctx (vfcmeq4s VSCR2 vs vs); emitW ctx (vand16b VSCR0 VSCR0 VSCR2); emitW ctx (vmvn16b outV VSCR0)
            | 4 -> emitW ctx (vfcmeq4s VSCR0 vd vs); emitW ctx (vmvn16b outV VSCR0)
            | 5 -> emitW ctx (vfcmgt4s VSCR0 vs vd); emitW ctx (vmvn16b outV VSCR0)
            | 6 -> emitW ctx (vfcmge4s VSCR0 vs vd); emitW ctx (vmvn16b outV VSCR0)
            | _ -> emitW ctx (vfcmeq4s VSCR0 vd vd); emitW ctx (vfcmeq4s VSCR2 vs vs); emitW ctx (vand16b outV VSCR0 VSCR2)
            if isScalar then emitW ctx (insS vd 0 outV 0)
        else
            match pred with
            | 0 -> emitW ctx (vfcmeq2d outV vd vs)
            | 1 -> emitW ctx (vfcmgt2d outV vs vd)
            | 2 -> emitW ctx (vfcmge2d outV vs vd)
            | 3 -> emitW ctx (vfcmeq2d VSCR0 vd vd); emitW ctx (vfcmeq2d VSCR2 vs vs); emitW ctx (vand16b VSCR0 VSCR0 VSCR2); emitW ctx (vmvn16b outV VSCR0)
            | 4 -> emitW ctx (vfcmeq2d VSCR0 vd vs); emitW ctx (vmvn16b outV VSCR0)
            | 5 -> emitW ctx (vfcmgt2d VSCR0 vs vd); emitW ctx (vmvn16b outV VSCR0)
            | 6 -> emitW ctx (vfcmge2d VSCR0 vs vd); emitW ctx (vmvn16b outV VSCR0)
            | _ -> emitW ctx (vfcmeq2d VSCR0 vd vd); emitW ctx (vfcmeq2d VSCR2 vs vs); emitW ctx (vand16b outV VSCR0 VSCR2)
            if isScalar then emitW ctx (insD vd 0 outV 0)

    // ------------------------------------------------------------------------
    // SSE / SSE2 / SSSE3 / SSE4.1 Packed Integer, Bitwise, Permute & Pack
    // ------------------------------------------------------------------------
    | IK_XORPS ->
        let vd = insn.Dst.Reg
        if insn.Src.Kind = OP_XMM && insn.Src.Reg = vd then emitW ctx (moviZeroQ vd)
        else
            let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
            emitW ctx (veor16b vd vd vs)

    | IK_ANDPS | IK_ORPS | IK_ANDNPS
    | IK_PADDB | IK_PADDW | IK_PADDD | IK_PADDQ
    | IK_PSUBB | IK_PSUBW | IK_PSUBD | IK_PSUBQ
    | IK_PADDUSB | IK_PADDUSW | IK_PADDSB | IK_PADDSW
    | IK_PSUBUSB | IK_PSUBUSW | IK_PSUBSB | IK_PSUBSW
    | IK_PMULLW | IK_PMULLD
    | IK_PCMPEQB | IK_PCMPEQW | IK_PCMPEQD | IK_PCMPEQQ
    | IK_PCMPGTB | IK_PCMPGTW | IK_PCMPGTD
    | IK_PMINUB | IK_PMAXUB | IK_PMINSB | IK_PMAXSB
    | IK_PMINSW | IK_PMAXSW | IK_PMINUW | IK_PMAXUW
    | IK_PMINSD | IK_PMAXSD | IK_PMINUD | IK_PMAXUD
    | IK_PAVGB | IK_PAVGW
    | IK_PUNPCKLBW | IK_PUNPCKHBW | IK_PUNPCKLWD | IK_PUNPCKHWD
    | IK_UNPCKLPS | IK_UNPCKHPS | IK_UNPCKLPD | IK_UNPCKHPD ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        match insn.Kind with
        | IK_ANDPS     -> emitW ctx (vand16b vd vd vs)
        | IK_ORPS      -> emitW ctx (vorr16b vd vd vs)
        | IK_ANDNPS    -> emitW ctx (vbic16b vd vs vd)
        | IK_PADDB     -> emitW ctx (vadd16b vd vd vs)
        | IK_PADDW     -> emitW ctx (vadd8h vd vd vs)
        | IK_PADDD     -> emitW ctx (vadd4s vd vd vs)
        | IK_PADDQ     -> emitW ctx (vadd2d vd vd vs)
        | IK_PSUBB     -> emitW ctx (vsub16b vd vd vs)
        | IK_PSUBW     -> emitW ctx (vsub8h vd vd vs)
        | IK_PSUBD     -> emitW ctx (vsub4s vd vd vs)
        | IK_PSUBQ     -> emitW ctx (vsub2d vd vd vs)
        | IK_PADDUSB   -> emitW ctx (vuqadd16b vd vd vs)
        | IK_PADDUSW   -> emitW ctx (vuqadd8h vd vd vs)
        | IK_PADDSB    -> emitW ctx (vsqadd16b vd vd vs)
        | IK_PADDSW    -> emitW ctx (vsqadd8h vd vd vs)
        | IK_PSUBUSB   -> emitW ctx (vuqsub16b vd vd vs)
        | IK_PSUBUSW   -> emitW ctx (vuqsub8h vd vd vs)
        | IK_PSUBSB    -> emitW ctx (vsqsub16b vd vd vs)
        | IK_PSUBSW    -> emitW ctx (vsqsub8h vd vd vs)
        | IK_PMULLW    -> emitW ctx (vmul8h vd vd vs)
        | IK_PMULLD    -> emitW ctx (vmul4s vd vd vs)
        | IK_PCMPEQB   -> emitW ctx (vcmeq16b vd vd vs)
        | IK_PCMPEQW   -> emitW ctx (vcmeq8h vd vd vs)
        | IK_PCMPEQD   -> emitW ctx (vcmeq4s vd vd vs)
        | IK_PCMPEQQ   -> emitW ctx (vcmeq2d vd vd vs)
        | IK_PCMPGTB   -> emitW ctx (vcmgt16b vd vd vs)
        | IK_PCMPGTW   -> emitW ctx (vcmgt8h vd vd vs)
        | IK_PCMPGTD   -> emitW ctx (vcmgt4s vd vd vs)
        | IK_PMINUB    -> emitW ctx (vumin16b vd vd vs)
        | IK_PMAXUB    -> emitW ctx (vumax16b vd vd vs)
        | IK_PMINSB    -> emitW ctx (vsmin16b vd vd vs)
        | IK_PMAXSB    -> emitW ctx (vsmax16b vd vd vs)
        | IK_PMINSW    -> emitW ctx (vsmin8h vd vd vs)
        | IK_PMAXSW    -> emitW ctx (vsmax8h vd vd vs)
        | IK_PMINUW    -> emitW ctx (vumin8h vd vd vs)
        | IK_PMAXUW    -> emitW ctx (vumax8h vd vd vs)
        | IK_PMINSD    -> emitW ctx (vsmin4s vd vd vs)
        | IK_PMAXSD    -> emitW ctx (vsmax4s vd vd vs)
        | IK_PMINUD    -> emitW ctx (vumin4s vd vd vs)
        | IK_PMAXUD    -> emitW ctx (vumax4s vd vd vs)
        | IK_PAVGB     -> emitW ctx (vurhadd16b vd vd vs)
        | IK_PAVGW     -> emitW ctx (vurhadd8h vd vd vs)
        | IK_PUNPCKLBW -> emitW ctx (vzip1_16b vd vd vs)
        | IK_PUNPCKHBW -> emitW ctx (vzip2_16b vd vd vs)
        | IK_PUNPCKLWD -> emitW ctx (vzip1_8h vd vd vs)
        | IK_PUNPCKHWD -> emitW ctx (vzip2_8h vd vd vs)
        | IK_UNPCKLPS  -> emitW ctx (vzip1_4s vd vd vs)
        | IK_UNPCKHPS  -> emitW ctx (vzip2_4s vd vd vs)
        | IK_UNPCKLPD  -> emitW ctx (vzip1_2d vd vd vs)
        | _            -> emitW ctx (vzip2_2d vd vd vs)

    | IK_PACKUSWB | IK_PACKSSWB | IK_PACKSSDW | IK_PACKUSDW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        match insn.Kind with
        | IK_PACKUSWB -> emitW ctx (vsqxtun_8b VSCR0 vd); emitW ctx (vsqxtun2_16b VSCR0 vs)
        | IK_PACKSSWB -> emitW ctx (vsqxtn_8b VSCR0 vd);  emitW ctx (vsqxtn2_16b VSCR0 vs)
        | IK_PACKSSDW -> emitW ctx (vsqxtn_4h VSCR0 vd);  emitW ctx (vsqxtn2_8h VSCR0 vs)
        | _           -> emitW ctx (vsqxtun_4h VSCR0 vd); emitW ctx (vsqxtun2_8h VSCR0 vs)
        emitW ctx (movV16 vd VSCR0)

    | IK_PMULHW | IK_PMULHUW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        if insn.Kind = IK_PMULHW then
            emitW ctx (vsmull4s VSCR0 vd vs)
            emitW ctx (vsmull2_4s VSCR2 vd vs)
        else
            emitW ctx (vumull4s VSCR0 vd vs)
            emitW ctx (vumull2_4s VSCR2 vd vs)
        emitW ctx (vuzp2_8h vd VSCR0 VSCR2)

    | IK_PMULUDQ ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vuzp1_4s VSCR0 vd vd) // even 32-bit lanes of vd in low 64 bits
        emitW ctx (vuzp1_4s VSCR2 vs vs) // even 32-bit lanes of vs in low 64 bits
        emitW ctx (vumull2d vd VSCR0 VSCR2)

    | IK_PMADDWD ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vsmull4s VSCR0 vd vs)
        emitW ctx (vsmull2_4s VSCR2 vd vs)
        emitW ctx (vaddp4s vd VSCR0 VSCR2)

    | IK_PSADBW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vuabd16b VSCR0 vd vs)
        emitW ctx (vuaddlp8h VSCR0 VSCR0)
        emitW ctx (vuaddlp4s VSCR0 VSCR0)
        emitW ctx (vuaddlp2d vd VSCR0)

    | IK_PSHUFB ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        // Mask index with 0x8F so bit 7 (>=16 -> TBL zeroes!) and bits [3:0] select 0..15!
        emitW ctx (movi16b VSCR0 0x8F)
        emitW ctx (vand16b VSCR0 vs VSCR0)
        emitW ctx (vtbl1_16b vd vd VSCR0)

    | IK_PBLENDVB ->
        // Blend bytes of vd (where XMM0[i].bit7==0) and vs (where XMM0[i].bit7==1)
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vsshr16b VSCR0 0 7) // XMM0 MSB replicated to 0xFF/0x00 mask
        emitW ctx (vbsl16b VSCR0 vs vd)
        emitW ctx (movV16 vd VSCR0)

    | IK_BLENDPS ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        let imm = insn.Cond
        for lane = 0 to 3 do
            if ((imm >>> lane) &&& 1) <> 0 then emitW ctx (insS vd lane vs lane)

    | IK_BLENDPD ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        let imm = insn.Cond
        if (imm &&& 1) <> 0 then emitW ctx (insD vd 0 vs 0)
        if (imm &&& 2) <> 0 then emitW ctx (insD vd 1 vs 1)

    | IK_PBLENDW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        let imm = insn.Cond
        for lane = 0 to 7 do
            if ((imm >>> lane) &&& 1) <> 0 then emitW ctx (insH vd lane vs lane)

    | IK_INSERTPS ->
        let vd = insn.Dst.Reg
        let imm = insn.Cond
        let countS = (imm >>> 6) &&& 3
        let countD = (imm >>> 4) &&& 3
        let zmask = imm &&& 0xF
        if insn.Src.Kind = OP_MEM then
            let vs = emitReadXmm ctx insn.Src VSCR1 4 nextRip
            emitW ctx (insS vd countD vs 0)
        else
            emitW ctx (insS vd countD insn.Src.Reg countS)
        if zmask <> 0 then
            emitW ctx (movz false SCR0 0 0)
            for lane = 0 to 3 do
                if ((zmask >>> lane) &&& 1) <> 0 then emitW ctx (insSFromGpr vd lane SCR0)

    | IK_PALIGNR ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        let imm = insn.Cond
        if imm = 0 then emitW ctx (movV16 vd vs)
        elif imm < 16 then emitW ctx (vext16b vd vs vd imm)
        elif imm = 16 then ()
        elif imm < 32 then
            emitW ctx (moviZeroQ VSCR0)
            emitW ctx (vext16b vd vd VSCR0 (imm - 16))
        else emitW ctx (moviZeroQ vd)

    | IK_PSHUFD ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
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

    | IK_PSHUFLW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        let imm = insn.Cond
        emitW ctx (movV16 VSCR2 vs)
        emitW ctx (insH VSCR2 0 vs (imm &&& 3))
        emitW ctx (insH VSCR2 1 vs ((imm >>> 2) &&& 3))
        emitW ctx (insH VSCR2 2 vs ((imm >>> 4) &&& 3))
        emitW ctx (insH VSCR2 3 vs ((imm >>> 6) &&& 3))
        emitW ctx (movV16 vd VSCR2)

    | IK_PSHUFHW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        let imm = insn.Cond
        emitW ctx (movV16 VSCR2 vs)
        emitW ctx (insH VSCR2 4 vs (4 + (imm &&& 3)))
        emitW ctx (insH VSCR2 5 vs (4 + ((imm >>> 2) &&& 3)))
        emitW ctx (insH VSCR2 6 vs (4 + ((imm >>> 4) &&& 3)))
        emitW ctx (insH VSCR2 7 vs (4 + ((imm >>> 6) &&& 3)))
        emitW ctx (movV16 vd VSCR2)

    | IK_SHUFPS ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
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
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        let imm = insn.Cond
        emitW ctx (insD VSCR2 0 vd (imm &&& 1))
        emitW ctx (insD VSCR2 1 vs ((imm >>> 1) &&& 1))
        emitW ctx (movV16 vd VSCR2)

    // Packed integer immediate shifts
    | IK_PSLLW_IMM ->
        let vd = insn.Dst.Reg
        let sh = insn.Cond
        if sh >= 16 then emitW ctx (moviZeroQ vd)
        elif sh > 0 then emitW ctx (vshl8h vd vd sh)
    | IK_PSRLW_IMM ->
        let vd = insn.Dst.Reg
        let sh = insn.Cond
        if sh >= 16 then emitW ctx (moviZeroQ vd)
        elif sh > 0 then emitW ctx (vushr8h vd vd sh)
    | IK_PSRAW_IMM ->
        let vd = insn.Dst.Reg
        let sh = if insn.Cond > 15 then 15 else insn.Cond
        if sh > 0 then emitW ctx (vsshr8h vd vd sh)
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
    | IK_PSLLQ_IMM ->
        let vd = insn.Dst.Reg
        let sh = insn.Cond
        if sh >= 64 then emitW ctx (moviZeroQ vd)
        elif sh > 0 then emitW ctx (vshl2d vd vd sh)
    | IK_PSRLQ_IMM ->
        let vd = insn.Dst.Reg
        let sh = insn.Cond
        if sh >= 64 then emitW ctx (moviZeroQ vd)
        elif sh > 0 then emitW ctx (vushr2d vd vd sh)

    | IK_PSLLDQ ->
        let vd = insn.Dst.Reg
        let sh = insn.Cond
        if sh >= 16 then emitW ctx (moviZeroQ vd)
        elif sh > 0 then
            emitW ctx (moviZeroQ VSCR0)
            emitW ctx (vext16b vd VSCR0 vd (16 - sh))
    | IK_PSRLDQ ->
        let vd = insn.Dst.Reg
        let sh = insn.Cond
        if sh >= 16 then emitW ctx (moviZeroQ vd)
        elif sh > 0 then
            emitW ctx (moviZeroQ VSCR0)
            emitW ctx (vext16b vd vd VSCR0 sh)

    // Packed integer variable shifts (shift count in low 64 bits of Src; must preserve NZCV!)
    | IK_PSLLW_REG | IK_PSRLW_REG | IK_PSRAW_REG
    | IK_PSLLD_REG | IK_PSRLD_REG | IK_PSRAD_REG
    | IK_PSLLQ_REG | IK_PSRLQ_REG ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        if flagsLive then emitW ctx (mrsNzcv SCR7)
        emitW ctx (umovD SCR0 vs 0)
        let isRight =
            insn.Kind = IK_PSRLW_REG || insn.Kind = IK_PSRAW_REG ||
            insn.Kind = IK_PSRLD_REG || insn.Kind = IK_PSRAD_REG || insn.Kind = IK_PSRLQ_REG
        let isArith = insn.Kind = IK_PSRAW_REG || insn.Kind = IK_PSRAD_REG
        let maxShift =
            match insn.Kind with
            | IK_PSLLW_REG | IK_PSRLW_REG | IK_PSRAW_REG -> 16
            | IK_PSLLD_REG | IK_PSRLD_REG | IK_PSRAD_REG -> 32
            | _ -> 64
        if isArith then
            emitW ctx (cmpImm true SCR0 (maxShift - 1))
            emitMovImm32 ctx SCR1 (uint32 (maxShift - 1))
            emitW ctx (csel true SCR0 SCR1 SCR0 Cond.HI)
            emitW ctx (negReg true SCR0 SCR0)
            if maxShift = 16 then emitW ctx (dup8hFromGpr VSCR0 SCR0); emitW ctx (vsshl8h vd vd VSCR0)
            else emitW ctx (dup4sFromGpr VSCR0 SCR0); emitW ctx (vsshl4s vd vd VSCR0)
        else
            emitW ctx (cmpImm true SCR0 maxShift)
            let ovfPos = ctx.Pos
            emitW ctx (bcond Cond.HS 0)
            if isRight then emitW ctx (negReg true SCR0 SCR0)
            if maxShift = 16 then emitW ctx (dup8hFromGpr VSCR0 SCR0); emitW ctx (vushl8h vd vd VSCR0)
            elif maxShift = 32 then emitW ctx (dup4sFromGpr VSCR0 SCR0); emitW ctx (vushl4s vd vd VSCR0)
            else emitW ctx (dup2dFromGpr VSCR0 SCR0); emitW ctx (vushl2d vd vd VSCR0)
            let donePos = ctx.Pos
            emitW ctx (b 0)
            patchLocalPcRel ctx ovfPos (ctx.Pos - ovfPos)
            emitW ctx (moviZeroQ vd)
            patchLocalPcRel ctx donePos (ctx.Pos - donePos)
        if flagsLive then emitW ctx (msrNzcv SCR7)

    | IK_PMULHRSW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vsqrdmulh8h vd vd vs)

    | IK_PMADDUBSW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        // Low 8 bytes: u8(vd) * s8(vs) -> 8 x s16 in VSCR0
        emitW ctx (vuxtl8h VSCR0 vd)
        emitW ctx (vsxtl8h VSCR2 vs)
        emitW ctx (vmul8h VSCR0 VSCR0 VSCR2)
        // High 8 bytes: u8(vd[8..15]) * s8(vs[8..15]) -> 8 x s16 in VSCR2
        emitW ctx (vuxtl2_8h VSCR2 vd)
        emitW ctx (vsxtl2_8h VSCR1 vs)
        emitW ctx (vmul8h VSCR2 VSCR2 VSCR1)
        // Pairwise signed saturating add of adjacent products
        emitW ctx (vuzp1_8h VSCR1 VSCR0 VSCR2)
        emitW ctx (vuzp2_8h VSCR0 VSCR0 VSCR2)
        emitW ctx (vsqadd8h vd VSCR1 VSCR0)

    | IK_PHADDW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vaddp8h vd vd vs)

    | IK_PHADDD ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vaddp4s vd vd vs)

    | IK_PHADDSW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vuzp1_8h VSCR0 vd vs)
        emitW ctx (vuzp2_8h VSCR2 vd vs)
        emitW ctx (vsqadd8h vd VSCR0 VSCR2)

    | IK_PHSUBW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vuzp1_8h VSCR0 vd vs)
        emitW ctx (vuzp2_8h VSCR2 vd vs)
        emitW ctx (vsub8h vd VSCR0 VSCR2)

    | IK_PHSUBD ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vuzp1_4s VSCR0 vd vs)
        emitW ctx (vuzp2_4s VSCR2 vd vs)
        emitW ctx (vsub4s vd VSCR0 VSCR2)

    | IK_PHSUBSW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vuzp1_8h VSCR0 vd vs)
        emitW ctx (vuzp2_8h VSCR2 vd vs)
        emitW ctx (vsqsub8h vd VSCR0 VSCR2)

    | IK_PABSB ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vabs16b vd vs)

    | IK_PABSW ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vabs8h vd vs)

    | IK_PABSD ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vabs4s vd vs)

    | IK_PSIGNB | IK_PSIGNW | IK_PSIGND ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        if insn.Kind = IK_PSIGNB then
            emitW ctx (vneg16b VSCR0 vd)
            emitW ctx (vcmlt0_16b VSCR2 vs)
            emitW ctx (vbsl16b VSCR2 VSCR0 vd)
            emitW ctx (vcmeq0_16b VSCR0 vs)
        elif insn.Kind = IK_PSIGNW then
            emitW ctx (vneg8h VSCR0 vd)
            emitW ctx (vcmlt0_8h VSCR2 vs)
            emitW ctx (vbsl16b VSCR2 VSCR0 vd)
            emitW ctx (vcmeq0_8h VSCR0 vs)
        else
            emitW ctx (vneg4s VSCR0 vd)
            emitW ctx (vcmlt0_4s VSCR2 vs)
            emitW ctx (vbsl16b VSCR2 VSCR0 vd)
            emitW ctx (vcmeq0_4s VSCR0 vs)
        emitW ctx (vbic16b vd VSCR2 VSCR0)

    | IK_PMOVMSKB ->
        // Exact 16-bit byte-MSB mask into 32-bit GPR (zero-extended to 64-bit)!
        let rd = insn.Dst.Reg
        let vs = insn.Src.Reg
        emitW ctx (vsshr16b VSCR0 vs 7)
        emitMovImm64 ctx SCR0 0x8040201008040201UL
        emitW ctx (dup2dFromGpr VSCR1 SCR0)
        emitW ctx (vand16b VSCR0 VSCR0 VSCR1)
        emitW ctx (addv8b VSCR1 VSCR0)
        emitW ctx (vext16b VSCR0 VSCR0 VSCR0 8)
        emitW ctx (addv8b VSCR0 VSCR0)
        emitW ctx (umovB SCR0 VSCR1 0)
        emitW ctx (umovB SCR1 VSCR0 0)
        emitW ctx (orrRegS false rd SCR0 SCR1 Shift.LSL 8)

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

    | IK_PINSR ->
        let vd = insn.Dst.Reg
        let srcR = emitReadOp ctx insn.Src SCR0 nextRip
        match insn.OpSize with
        | 1 -> emitW ctx (insBFromGpr vd (insn.Cond &&& 15) srcR)
        | 2 -> emitW ctx (insHFromGpr vd (insn.Cond &&& 7) srcR)
        | 4 -> emitW ctx (insSFromGpr vd (insn.Cond &&& 3) srcR)
        | _ -> emitW ctx (insDFromGpr vd (insn.Cond &&& 1) srcR)

    | IK_PEXTR ->
        let vs = insn.Src.Reg
        match insn.OpSize with
        | 1 -> emitW ctx (umovB SCR0 vs (insn.Cond &&& 15))
        | 2 -> emitW ctx (umovH SCR0 vs (insn.Cond &&& 7))
        | 4 -> emitW ctx (umovS SCR0 vs (insn.Cond &&& 3))
        | _ -> emitW ctx (umovD SCR0 vs (insn.Cond &&& 1))
        if insn.Dst.Kind = OP_REG && insn.OpSize < 4 then
            // PEXTRB/PEXTRW to reg zero-extends to 32/64-bit!
            emitW ctx (movReg false insn.Dst.Reg SCR0)
        else
            emitWriteOp ctx insn.Dst SCR0 nextRip

    | IK_PTEST ->
        // ZF = ((dst & src) == 0), CF = ((~dst & src) == 0)
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vand16b VSCR0 vd vs)
        emitW ctx (umovD SCR0 VSCR0 0)
        emitW ctx (umovD SCR1 VSCR0 1)
        emitW ctx (orrReg true SCR0 SCR0 SCR1) // SCR0 == 0 => ZF=1
        emitW ctx (vbic16b VSCR0 vs vd)
        emitW ctx (umovD SCR1 VSCR0 0)
        emitW ctx (umovD SCR2 VSCR0 1)
        emitW ctx (orrReg true SCR1 SCR1 SCR2) // SCR1 == 0 => CF=1 (canonical C=0!)
        // Build NZCV: Z = (SCR0 == 0), C = (SCR1 != 0)
        emitW ctx (cmpImm true SCR0 0)
        emitW ctx (cset true SCR2 Cond.EQ)    // Z
        emitW ctx (cmpImm true SCR1 0)
        emitW ctx (cset true SCR3 Cond.NE)    // C = ~CF
        emitW ctx (lslImm true SCR2 SCR2 30)
        emitW ctx (orrRegS true SCR2 SCR2 SCR3 Shift.LSL 29)
        emitW ctx (msrNzcv SCR2)

    | IK_PMOVZX | IK_PMOVSX ->
        let isSx = insn.Kind = IK_PMOVSX
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 insn.Src.Size nextRip
        match insn.Cond with
        | 0x12 -> emitW ctx (if isSx then vsxtl8h vd vs else vuxtl8h vd vs)
        | 0x14 ->
            emitW ctx (if isSx then vsxtl8h VSCR0 vs else vuxtl8h VSCR0 vs)
            emitW ctx (if isSx then vsxtl4s vd VSCR0 else vuxtl4s vd VSCR0)
        | 0x18 ->
            emitW ctx (if isSx then vsxtl8h VSCR0 vs else vuxtl8h VSCR0 vs)
            emitW ctx (if isSx then vsxtl4s VSCR0 VSCR0 else vuxtl4s VSCR0 VSCR0)
            emitW ctx (if isSx then vsxtl2d vd VSCR0 else vuxtl2d vd VSCR0)
        | 0x24 -> emitW ctx (if isSx then vsxtl4s vd vs else vuxtl4s vd vs)
        | 0x28 ->
            emitW ctx (if isSx then vsxtl4s VSCR0 vs else vuxtl4s VSCR0 vs)
            emitW ctx (if isSx then vsxtl2d vd VSCR0 else vuxtl2d vd VSCR0)
        | _ -> // 0x48
            emitW ctx (if isSx then vsxtl2d vd vs else vuxtl2d vd vs)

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
        let vs = emitReadXmm ctx insn.Src VSCR1 (if dbl then 8 else 4) nextRip
        emitW ctx (fcvtzs (insn.OpSize = 8) dbl insn.Dst.Reg vs)

    | IK_CVTSS2SI | IK_CVTSD2SI ->
        let dbl = insn.Kind = IK_CVTSD2SI
        let vs = emitReadXmm ctx insn.Src VSCR1 (if dbl then 8 else 4) nextRip
        emitW ctx (fcvtns (insn.OpSize = 8) dbl insn.Dst.Reg vs)

    | IK_CVTSS2SD ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 4 nextRip
        emitW ctx (fcvtStoD VSCR0 vs)
        emitW ctx (insD vd 0 VSCR0 0)

    | IK_CVTSD2SS ->
        let vd = insn.Dst.Reg
        let vs = emitReadXmm ctx insn.Src VSCR1 8 nextRip
        emitW ctx (fcvtDtoS VSCR0 vs)
        emitW ctx (insS vd 0 VSCR0 0)

    | IK_CVTDQ2PS ->
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vscvtf4s insn.Dst.Reg vs)
    | IK_CVTPS2DQ ->
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vfcvtns4s insn.Dst.Reg vs)
    | IK_CVTTPS2DQ ->
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vfcvtzs4s insn.Dst.Reg vs)
    | IK_CVTPS2PD ->
        let vs = emitReadXmm ctx insn.Src VSCR1 8 nextRip
        emitW ctx (vfcvtl2d insn.Dst.Reg vs)
    | IK_CVTPD2PS ->
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (vfcvtn2s insn.Dst.Reg vs)
    | IK_CVTDQ2PD ->
        let vs = emitReadXmm ctx insn.Src VSCR1 8 nextRip
        emitW ctx (vsxtl2d VSCR0 vs)
        emitW ctx (vscvtf2d insn.Dst.Reg VSCR0)
    | IK_CVTPD2DQ | IK_CVTTPD2DQ ->
        let vs = emitReadXmm ctx insn.Src VSCR1 16 nextRip
        emitW ctx (if insn.Kind = IK_CVTPD2DQ then vfcvtns2d VSCR0 vs else vfcvtzs2d VSCR0 vs)
        emitW ctx (moviZeroQ insn.Dst.Reg)
        emitW ctx (umovD SCR0 VSCR0 0)
        emitW ctx (umovD SCR1 VSCR0 1)
        emitW ctx (insSFromGpr insn.Dst.Reg 0 SCR0)
        emitW ctx (insSFromGpr insn.Dst.Reg 1 SCR1)

    | _ ->
        emitMovImm64 ctx SCR0 insn.Addr
        emitW ctx (strX SCR0 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_INVALID 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)
    elidedCount

// ============================================================================
// Basic Block Translator Entry Points
// ============================================================================

/// Core basic-block emitter over a decoded instruction slice `insns.[0..count-1]`.
/// Returns `(startOff, arm64Bytes, x64Insns, elidedFlags)`.
let translateDecodedBlock (ctx: JitContext) (insns: X64Insn[]) (count: int) (guestPc: uint64) : struct (int * int * int * int) =
    let liveFlags = computeLiveFlags insns count
    let startOff = ctx.Pos
    let mutable elided = 0
    let mutable i = 0
    while i < count do
        let cur = insns.[i]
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

    if count > 0 then
        let last = insns.[count - 1]
        if not (isBlockTerminator last.Kind) then
            emitDirectJump ctx (last.Addr + uint64 last.Length) false
    else
        emitMovImm64 ctx SCR0 guestPc
        emitW ctx (strX SCR0 REG_STATE OFF_RIP)
        emitW ctx (movz false SCR1 EXIT_INVALID 0)
        emitW ctx (strX SCR1 REG_STATE OFF_EXIT_REASON)
        emitW ctx (ldrX SCR1 REG_STATE OFF_EXIT_TRAMP)
        emitW ctx (br SCR1)

    let bytesEmitted = ctx.Pos - startOff
    ctx.TotalX64Insns <- ctx.TotalX64Insns + count
    ctx.TotalArm64Insns <- ctx.TotalArm64Insns + (bytesEmitted / 4)
    ctx.TotalDeadFlagsElided <- ctx.TotalDeadFlagsElided + elided
    struct (startOff, bytesEmitted, count, elided)

/// Decode and translate one x86_64 basic block at `guestPc` (mapped inside `guestCode` at `guestBase`)
/// into `ctx.Code`, performing backward dead-flag elision and patching any pending direct branches.
let translateBasicBlock (ctx: JitContext) (guestCode: byte[]) (guestBase: uint64) (guestPc: uint64) : int =
    let existing = tryFindBlockOffset ctx guestPc
    if existing >= 0 then existing
    else
        let insns, count = decodeBasicBlock guestCode guestBase guestPc 128
        let struct (startOff, _, _, elided) = translateDecodedBlock ctx insns count guestPc
        registerBlock ctx guestPc startOff count elided
        patchDirectBranchesFor ctx guestPc startOff |> ignore
        startOff
