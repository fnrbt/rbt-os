/// Code generator: LowIR → StructuredAsm.S with register allocation
/// Emits inline bump allocation with GC slow path, field access, tag extraction
module Fsc.CodeGen

open Fsc.Types
open Fsc.Asm.Encoding
open Fsc.Asm.X64Codec
open Fsc.ObjectLayout
module Low = Fsc.LowIR
module SA = Fsc.Asm.StructuredAsm
module BI = Fsc.Asm.BackendInterface
module Ctx = Fsc.RtContext

// ============================================================================
// Register allocation
// ============================================================================

type Location =
    | InReg of Reg
    | OnStack of int

type AllocCtx = {
    FuncName: string
    mutable FreeRegs: Reg list
    VRegLoc: System.Collections.Generic.Dictionary<Low.VReg, Location>
    VRegIsPtr: System.Collections.Generic.Dictionary<Low.VReg, bool>
    mutable StackOffset: int
    TypeDescs: TypeDescTable
    StackMaps: ResizeArray<RtGc.StackMapEntry>
    mutable SafepointCount: int
    FuncIds: System.Collections.Generic.Dictionary<string, int>
    BuiltinIds: System.Collections.Generic.Dictionary<string, int>
    EnvVreg: Low.VReg option
    LabelLocs: System.Collections.Generic.Dictionary<string, System.Collections.Generic.Dictionary<Low.VReg, Location>>
    StringPool: System.Collections.Generic.Dictionary<string, nativeint>
    /// All RBP-relative stack offsets that may hold heap pointers (for caller frame GC scanning)
    AllPointerSlots: System.Collections.Generic.HashSet<int>
    // ---- Liveness-driven register allocation ----
    /// Live-in set per Low IR node (reference identity)
    LiveIn: System.Collections.Generic.Dictionary<obj, Set<Low.VReg>>
    /// Live-in set per label (loop headers and join blocks)
    LabelIn: System.Collections.Generic.Dictionary<string, Set<Low.VReg>>
    /// Pointer-ness per VReg, OR-ed over all its definitions
    StaticPtr: System.Collections.Generic.Dictionary<Low.VReg, bool>
    /// Live-out of the node being generated (freeAtom frees only dead VRegs)
    mutable CurLiveOut: Set<Low.VReg>
    /// Reusable VReg stack slots: (offset, isPointerClass)
    mutable FreeSlots: (int * bool) list
    /// Class of every VReg stack slot ever handed out (pointer slots never
    /// hold non-pointers: caller-frame GC scanning treats them as roots)
    SlotClass: System.Collections.Generic.Dictionary<int, bool>
    /// Enclosing try bodies, innermost first: (handler frame offset, labels
    /// defined inside the body). Leaving a body must pop its handler.
    mutable TryStack: (int * Set<string>) list
}

// ============================================================================
// Register allocation: liveness over the Low IR (loops and joins iterated to
// a fixpoint). A VReg is freed as soon as it is dead; loop headers and join
// blocks start from the locations recorded by the first jump to them, other
// edges get parallel moves; stack slots are reused within a pointer class.
// ============================================================================

let private atomVr (a: Low.Atom) (acc: Set<Low.VReg>) =
    match a with Low.Vreg v -> Set.add v acc | _ -> acc

/// (defined VReg, used atoms, body) of a Let node; None for control nodes.
let private letInfo (e: Low.Expr) : (Low.VReg * Low.Atom list * Low.Expr) option =
    match e with
    | Low.LetAtom(v, a, b) -> Some(v, [a], b)
    | Low.LetPrim(v, _, args, b) -> Some(v, args, b)
    | Low.LetCall(v, t, _, _, _, args, b) -> Some(v, (match t with Some x -> x :: args | None -> args), b)
    | Low.LetClosureCall(v, c, args, _, b) -> Some(v, c :: args, b)
    | Low.LetBuiltin(v, _, args, _, b) -> Some(v, args, b)
    | Low.LetAlloc(v, _, _, fs, b) -> Some(v, fs, b)
    | Low.LetField(v, o, _, b) -> Some(v, [o], b)
    | Low.LetTag(v, o, b) -> Some(v, [o], b)
    | Low.LetNewArray(v, _, es, b) -> Some(v, es, b)
    | Low.LetNewObj(v, _, args, b) -> Some(v, args, b)
    | Low.LetMakeClosure(v, _, env, b) -> Some(v, env, b)
    | _ -> None

/// Backward liveness over the Low IR tree, iterated to a fixpoint over
/// labels (loop back edges, joins). Returns (liveIn per node, liveIn per
/// label, contains LetTry).
let private computeLiveness (e: Low.Expr) =
    let liveIn = System.Collections.Generic.Dictionary<obj, Set<Low.VReg>>(HashIdentity.Reference)
    let labelIn = System.Collections.Generic.Dictionary<string, Set<Low.VReg>>()
    let mutable changed = true
    let mutable hasTry = false
    let setLabel name (st: Set<Low.VReg>) =
        match labelIn.TryGetValue name with
        | true, old when old = st -> ()
        | _ -> labelIn.[name] <- st; changed <- true
    // extra: VRegs a surrounding catch block needs. They stay live in the
    // whole try body (a callee may throw at any call), so they are never
    // freed or have their slots reused there.
    let rec go (extra: Set<Low.VReg>) (e: Low.Expr) : Set<Low.VReg> =
        let chain = ResizeArray<Low.Expr>()
        let mutable cur = e
        let mutable fin = false
        while not fin do
            match letInfo cur with
            | Some(_, _, b) -> chain.Add cur; cur <- b
            | None -> fin <- true
        let mutable live =
            match cur with
            | Low.Case(c, t, el) -> atomVr c (Set.union (go extra t) (go extra el))
            | Low.Return a | Low.Throw a -> atomVr a Set.empty
            | Low.Goto n -> (match labelIn.TryGetValue n with | true, st -> st | _ -> Set.empty)
            | Low.Label(n, b) -> let st = go extra b in setLabel n st; st
            | Low.MultiLabel blocks ->
                let ins = blocks |> List.map (fun (n, _, b) -> let st = go extra b in setLabel n st; st)
                List.head ins
            | Low.LetTry(b, cv, cb, ie) ->
                hasTry <- true
                let catchLive = Set.remove cv (go extra cb)
                Set.unionMany [go (Set.union extra catchLive) b; catchLive; go extra ie]
            | _ -> failwith "computeLiveness: unexpected node"
        live <- Set.union live extra
        liveIn.[box cur] <- live
        for i in chain.Count - 1 .. -1 .. 0 do
            let node = chain.[i]
            let (v, args, _) = (letInfo node).Value
            live <- Set.union (List.fold (fun st a -> atomVr a st) (Set.remove v live) args) extra
            liveIn.[box node] <- live
        live
    let mutable iters = 0
    while changed do
        changed <- false
        go Set.empty e |> ignore
        iters <- iters + 1
        if iters > 200 then failwith "computeLiveness: no fixpoint"
    (liveIn, labelIn, hasTry)

/// Pointer-ness per VReg: true if any definition yields a pointer (same
/// per-definition rules as the code generator; copies propagate).
let private computeStaticPtr (e: Low.Expr) (paramVregs: Low.VReg list) =
    let res = System.Collections.Generic.Dictionary<Low.VReg, bool>()
    let copies = ResizeArray<Low.VReg * Low.VReg>()
    let setDef v b =
        match res.TryGetValue v with
        | true, true -> ()
        | _ -> res.[v] <- b
    for p in paramVregs do res.[p] <- true
    let stack = System.Collections.Generic.Stack<Low.Expr>()
    stack.Push e
    while stack.Count > 0 do
        match stack.Pop() with
        | Low.LetAtom(v, Low.Vreg src, b) -> copies.Add((v, src)); setDef v false; stack.Push b
        | Low.LetAtom(v, Low.Lit _, b) -> setDef v false; stack.Push b
        | Low.LetPrim(v, _, _, b) | Low.LetTag(v, _, b) -> setDef v false; stack.Push b
        | Low.LetAlloc(v, _, _, _, b) | Low.LetField(v, _, _, b) | Low.LetNewArray(v, _, _, b)
        | Low.LetNewObj(v, _, _, b) | Low.LetMakeClosure(v, _, _, b) -> setDef v true; stack.Push b
        | Low.LetCall(v, _, _, _, rt, _, b) | Low.LetClosureCall(v, _, _, rt, b)
        | Low.LetBuiltin(v, _, _, rt, b) -> setDef v (isPointerTy rt); stack.Push b
        | Low.Case(_, t, el) -> stack.Push t; stack.Push el
        | Low.Label(_, b) -> stack.Push b
        | Low.MultiLabel bs -> for (_, _, b) in bs do stack.Push b
        | Low.LetTry(b, cv, cb, ie) -> setDef cv true; stack.Push b; stack.Push cb; stack.Push ie
        | Low.Return _ | Low.Throw _ | Low.Goto _ -> ()
    let mutable changed = true
    while changed do
        changed <- false
        for (v, src) in copies do
            match res.TryGetValue src with
            | true, true when not res.[v] -> res.[v] <- true; changed <- true
            | _ -> ()
    res

// ============================================================================
// Architecture configuration — register roles and calling convention
// ============================================================================

/// Per-architecture codegen configuration. x64 is the historical layout;
/// x86 has only 8 GPRs: EAX/ECX/EDX scratch, EBP/ESP frame, ESI=context,
/// EDI=alloc pointer, leaving EBX as the sole allocatable register (everything
/// else spills to the stack) and forcing an all-stack calling convention.
type ArchCfg = {
    Is64: bool
    /// Context pointer (x64: R14, x86: ESI) — callee-saved
    RegCtx: Reg
    /// Cached bump-allocation pointer (x64: R12, x86: EDI) — callee-saved
    RegAlloc: Reg
    AllocatableRegs: Reg list
    CallerSaveRegs: Set<Reg>
    /// Register args for named calls; remaining args go on the stack
    ArgRegs: Reg[]
    /// Register args after the closure for closure calls
    ClosureArgRegs: Reg[]
    /// Bytes pushed by a PUSH reg (8 / 4)
    PushSize: int
    /// Bytes per heap-object slot / per pointer (8 on x64, 4 on x86). The
    /// object header stays 8 bytes on both; strings keep their fixed
    /// header(8)+length(8)+bytes(@16) layout (scanned by byte length, not
    /// slots). Records, closures, arrays, and boxes scale by this.
    SlotBytes: int
    /// Callee's first stack param offset from RBP (ret addr + saved RBP)
    ParamBase: int
    /// Registers saved around the GC slow-path call
    GcSaveRegs: Reg list
    /// Stack padding before GC saves to keep 16-byte alignment (x64 only)
    GcAlignPad: int
    /// Scratch register that receives word-sized loads/stores (RAX)
    /// (kept for symmetry; RAX is universal)
    RegScratch: Reg
}

/// First saved-register slot offset from RBP (= -PushSize), used by prologue/epilogue.
let private saveSlot (cfg: ArchCfg) (k: int) = -k * cfg.PushSize

/// Frame slot [rbp-32] holding the stack-map id of the call the function is
/// currently making (dword; 0xFFFFFFFF = none, scan the whole-function
/// pointer-slot set). The collector reads it for every caller frame, so only
/// the slots live across that call are scanned. Same offset on x64 and x86,
/// below main's three saved registers.
[<Literal>]
let CallSiteSlot = -32

// x64 allocatable ordered so that R8/R9 come last — they overlap with System V
// arg regs 4/5, so putting them first would cause param-binding conflicts when
// functions have 5+ params.
let x64Cfg = {
    Is64 = true
    RegCtx = Reg.R14
    RegAlloc = Reg.R12
    AllocatableRegs = [Reg.R10; Reg.R11; Reg.RBX; Reg.RSI; Reg.RDI; Reg.R8; Reg.R9]
    CallerSaveRegs = set [Reg.R8; Reg.R9; Reg.R10; Reg.R11; Reg.RSI; Reg.RDI; Reg.RBX]
    ArgRegs = [| Reg.RDI; Reg.RSI; Reg.RDX; Reg.RCX; Reg.R8; Reg.R9 |]
    ClosureArgRegs = [| Reg.RSI; Reg.RDX; Reg.RCX; Reg.R8; Reg.R9 |]
    PushSize = 8
    SlotBytes = 8
    ParamBase = 16
    GcSaveRegs = [Reg.R8; Reg.R9; Reg.R10; Reg.R11; Reg.RSI; Reg.RDI; Reg.RBX]
    GcAlignPad = 8
    RegScratch = Reg.RAX
}

let x86Cfg = {
    Is64 = false
    RegCtx = Reg.RSI
    RegAlloc = Reg.RDI
    AllocatableRegs = [Reg.RBX]
    CallerSaveRegs = set [Reg.RBX]
    ArgRegs = [||]          // all args on the stack
    ClosureArgRegs = [||]   // closure pushed as first stack arg
    PushSize = 4
    SlotBytes = 4
    ParamBase = 8
    GcSaveRegs = [Reg.RBX]
    GcAlignPad = 0
    RegScratch = Reg.RAX
}

/// Active architecture (set by Main before compilation; default x64)
let mutable arch = x64Cfg

let allocatableRegs = x64Cfg.AllocatableRegs

let private mkCtx (funcName: string) (e: Low.Expr) (funcIds: System.Collections.Generic.Dictionary<string, int>) (builtinIds: System.Collections.Generic.Dictionary<string, int>) (typeDescs: TypeDescTable) (envVreg: Low.VReg option) (isMain: bool) (sharedStringPool: System.Collections.Generic.Dictionary<string, nativeint> option) =
    let (liveIn, labelIn, _hasTry) = computeLiveness e
    let staticPtr = computeStaticPtr e (match envVreg with Some v -> [v] | None -> [])
    {
        FuncName = funcName
        FreeRegs = arch.AllocatableRegs
        VRegLoc = System.Collections.Generic.Dictionary()
        VRegIsPtr = System.Collections.Generic.Dictionary()
        // Main saves 3 regs (alloc, ctx, rbx); internal saves 1 (rbx).
        // [rbp-32] is the call-site map id (CallSiteSlot); spills start below.
        StackOffset = CallSiteSlot - 8
        TypeDescs = typeDescs
        StackMaps = ResizeArray()
        SafepointCount = 0
        FuncIds = funcIds
        BuiltinIds = builtinIds
        EnvVreg = envVreg
        LabelLocs = System.Collections.Generic.Dictionary()
        StringPool = defaultArg sharedStringPool (System.Collections.Generic.Dictionary())
        AllPointerSlots = System.Collections.Generic.HashSet()
        LiveIn = liveIn
        LabelIn = labelIn
        StaticPtr = staticPtr
        CurLiveOut = Set.empty
        FreeSlots = []
        SlotClass = System.Collections.Generic.Dictionary()
        TryStack = []
    }

let genTrace = System.Environment.GetEnvironmentVariable("FSC_TRACE_GEN") = "1"
let genTraceLog = ResizeArray<string>()
/// Pointer class of a VReg (unknown -> pointer, which never
/// shares a slot with a non-pointer).
let private staticIsPtr (ctx: AllocCtx) (vr: Low.VReg) =
    match ctx.StaticPtr.TryGetValue vr with
    | true, b -> b
    | _ -> true

/// A VReg stack slot of the given class, reused if one is free.
let private takeSlot (ctx: AllocCtx) (isPtr: bool) : int =
    match ctx.FreeSlots |> List.tryFind (fun (_, c) -> c = isPtr) with
    | Some (off, _) ->
        ctx.FreeSlots <- ctx.FreeSlots |> List.filter (fun (o, _) -> o <> off)
        off
    | None ->
        let off = ctx.StackOffset
        ctx.StackOffset <- ctx.StackOffset - 8
        ctx.SlotClass.[off] <- isPtr
        if isPtr then ctx.AllPointerSlots.Add(off) |> ignore
        off

let private allocate (ctx: AllocCtx) (vr: Low.VReg) : Location =
    match ctx.VRegLoc.TryGetValue(vr) with
    | true, loc -> loc
    | false, _ ->
        match ctx.FreeRegs with
        | reg :: rest ->
            ctx.FreeRegs <- rest
            let loc = InReg reg
            ctx.VRegLoc.[vr] <- loc
            loc
        | [] ->
            let loc = OnStack (takeSlot ctx (staticIsPtr ctx vr))
            ctx.VRegLoc.[vr] <- loc
            loc

/// Record a VReg's pointer-ness. The static (all-definitions) value wins, so
/// a VReg's class never changes between definitions.
let private setPtr (ctx: AllocCtx) (vr: Low.VReg) (isPtr: bool) =
    ctx.VRegIsPtr.[vr] <- (match ctx.StaticPtr.TryGetValue vr with | true, b -> b | _ -> isPtr)

/// Track a vreg's stack slot in AllPointerSlots if it's a pointer on the stack.
/// Call this after both allocate and VRegIsPtr assignment.
let private trackPtrSlot (ctx: AllocCtx) (vr: Low.VReg) =
    match ctx.VRegIsPtr.TryGetValue(vr) with
    | true, true ->
        match ctx.VRegLoc.TryGetValue(vr) with
        | true, OnStack offset -> ctx.AllPointerSlots.Add(offset) |> ignore
        | _ -> ()
    | _ -> ()

let private free (ctx: AllocCtx) (vr: Low.VReg) =
    match ctx.VRegLoc.TryGetValue(vr) with
    | true, InReg reg ->
        ctx.FreeRegs <- reg :: ctx.FreeRegs
        ctx.VRegLoc.Remove(vr) |> ignore
    | true, OnStack off ->
        ctx.VRegLoc.Remove(vr) |> ignore
        match ctx.SlotClass.TryGetValue off with
        | true, c -> ctx.FreeSlots <- (off, c) :: ctx.FreeSlots
        | _ -> ()
    | _ -> ()

// ============================================================================
// String pool — allocate string literals in native memory
// ============================================================================

/// When nonzero, string literals are given sequential "virtual" addresses
/// starting at this base instead of host pointers. Used for PE emission where
/// the image builder rebases the imm32 to the string's in-image VA; host
/// pointers truncated to 32 bits would be ambiguous to scan for.
/// stringVirtualMap tracks virtual addr → host pointer for content extraction.
let mutable stringVirtualBase : int64 = 0L
let mutable private stringVirtualNext = 0L
let stringVirtualMap = System.Collections.Generic.Dictionary<int64, nativeint>()

/// Win32 FFI configuration (set by Main between compile passes).
/// win32IatSlotVA maps an import id → the absolute VA of its IAT slot;
/// win32ScratchVA is the VA of the static struct-scratch buffer in the image.
let mutable win32IatSlotVA : int -> int64 = fun _ -> 0x40000000L
let mutable win32ScratchVA : int64 = 0x40000000L
/// VA of the stdcall→internal WndProc bridge baked into the image.
let mutable win32WndProcThunkVA : int64 = 0x40000000L
let mutable win32ThreadThunkVA : int64 = 0x40000000L
/// VA of the contiguous id→IAT-slot table (win32_call with a runtime import id).
let mutable win32IatTableVA : int64 = 0x40000000L

/// Enable (base <> 0) or disable (base = 0) virtual string addressing.
let resetStringVirtual (baseAddr: int64) =
    stringVirtualBase <- baseAddr
    stringVirtualNext <- 0L
    stringVirtualMap.Clear()

let private allocString (ctx: AllocCtx) (s: string) : nativeint =
    match ctx.StringPool.TryGetValue(s) with
    | true, ptr -> ptr
    | false, _ ->
        let bytes = System.Text.Encoding.UTF8.GetBytes(s)
        let byteLen = bytes.Length
        // round the byte region up to a multiple of 8 that is STRICTLY larger
        // than byteLen, so there is always at least one trailing NUL — strData
        // hands the bytes straight to C string APIs (SetWindowTextA, etc.).
        let paddedLen = (byteLen + 8) &&& ~~~7
        let totalSize = 8 + 8 + paddedLen   // header + length + bytes
        let ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(totalSize)
        // Write header: kind=4 (string), slotCount=byteLen
        let header = encodeHeader ObjKind.String 0 byteLen 0
        System.Runtime.InteropServices.Marshal.WriteInt64(ptr, header)
        // Write length (character count)
        System.Runtime.InteropServices.Marshal.WriteInt64(ptr + 8n, int64 s.Length)
        // Write UTF-8 bytes
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, ptr + 16n, byteLen)
        // Zero-pad remaining bytes
        for i in byteLen .. paddedLen - 1 do
            System.Runtime.InteropServices.Marshal.WriteByte(ptr + 16n + nativeint i, 0uy)
        if stringVirtualBase <> 0L then
            let virt = nativeint (stringVirtualBase + stringVirtualNext)
            stringVirtualNext <- stringVirtualNext + int64 totalSize
            stringVirtualMap.[int64 virt] <- ptr
            ctx.StringPool.[s] <- virt
            virt
        else
            ctx.StringPool.[s] <- ptr
            ptr

// ============================================================================
// Load / Store helpers
// ============================================================================

/// Named calls to module functions use a direct `call rel32` (linked in
/// Compiler.compileModule). FSC_TABLE_CALLS=1 restores the old indirect call
/// through the function table for A/B checks.
let directCallsEnabled = System.Environment.GetEnvironmentVariable("FSC_TABLE_CALLS") <> "1"

let private loadAtom (ctx: AllocCtx) (a: Low.Atom) : SA.S =
    match a with
    | Low.Lit(LIR.LInt n) -> SA.Instr(X64.movImm64 Reg.RAX (uint64 n))
    | Low.Lit(LIR.LFloat f) -> SA.Instr(X64.movImm64 Reg.RAX (uint64 (System.BitConverter.DoubleToInt64Bits f)))
    | Low.Lit(LIR.LBool b) -> SA.Instr(X64.movImm64 Reg.RAX (if b then 1UL else 0UL))
    | Low.Lit(LIR.LChar c) -> SA.Instr(X64.movImm64 Reg.RAX (uint64 (int c)))
    | Low.Lit(LIR.LString s) -> SA.Instr(X64.movImm64 Reg.RAX (uint64 (int64 (allocString ctx s))))
    | Low.Lit LIR.LUnit -> SA.Instr(X64.movImm64 Reg.RAX 0UL)
    | Low.Vreg vr ->
        match ctx.VRegLoc.TryGetValue(vr) with
        | true, InReg reg ->
            if reg = Reg.RAX then SA.Nil
            else SA.Instr(X64.movRegReg Reg.RAX reg)
        | true, OnStack offset ->
            SA.Instr(movRegMemDisp32 Reg.RAX Reg.RBP offset)
        | false, _ ->
            if genTrace then
                let n = genTraceLog.Count
                for i in max 0 (n - 400) .. n - 1 do eprintfn "TRACE %s" genTraceLog.[i]
            failwithf "CodeGen internal error in %s: VReg v%d is not in VRegLoc" ctx.FuncName vr

let private loadAtomTo (ctx: AllocCtx) (a: Low.Atom) (dest: Reg) : SA.S =
    match a with
    | Low.Lit(LIR.LInt n) -> SA.Instr(X64.movImm64 dest (uint64 n))
    | Low.Lit(LIR.LFloat f) -> SA.Instr(X64.movImm64 dest (uint64 (System.BitConverter.DoubleToInt64Bits f)))
    | Low.Lit(LIR.LBool b) -> SA.Instr(X64.movImm64 dest (if b then 1UL else 0UL))
    | Low.Lit(LIR.LChar c) -> SA.Instr(X64.movImm64 dest (uint64 (int c)))
    | Low.Lit(LIR.LString s) -> SA.Instr(X64.movImm64 dest (uint64 (int64 (allocString ctx s))))
    | Low.Lit LIR.LUnit -> SA.Instr(X64.movImm64 dest 0UL)
    | Low.Vreg vr ->
        match ctx.VRegLoc.TryGetValue(vr) with
        | true, InReg reg ->
            if reg = dest then SA.Nil
            else SA.Instr(X64.movRegReg dest reg)
        | true, OnStack offset ->
            SA.Instr(movRegMemDisp32 dest Reg.RBP offset)
        | false, _ ->
            if genTrace then
                let n = genTraceLog.Count
                for i in max 0 (n - 400) .. n - 1 do eprintfn "TRACE %s" genTraceLog.[i]
            failwithf "CodeGen internal error in %s: VReg v%d is not in VRegLoc" ctx.FuncName vr

let private storeTo (loc: Location) : SA.S =
    match loc with
    | InReg reg ->
        if reg = Reg.RAX then SA.Nil
        else SA.Instr(X64.movRegReg reg Reg.RAX)
    | OnStack offset ->
        SA.Instr(movMemDisp32Reg Reg.RBP offset Reg.RAX)

let private freeAtom (ctx: AllocCtx) (a: Low.Atom) =
    match a with
    | Low.Vreg vr ->
        // Free only if dead after the current node (and never the env).
        if not (ctx.CurLiveOut.Contains vr) && ctx.EnvVreg <> Some vr then free ctx vr
    | _ -> ()

let private freeAtoms (ctx: AllocCtx) (atoms: Low.Atom list) =
    atoms |> List.iter (freeAtom ctx)

// ============================================================================
// Caller-save register spilling
// ============================================================================

/// RBP-relative offsets where allocatable registers are pushed in the GC slow path.
/// Frame is `sub RSP, frameSize`, then alignment padding, then the GcSaveRegs
/// pushes in order. So the first push lands at RBP-(frameSize+pad+pushSize), etc.
let private regGcPushOffset (frameSize: int) (reg: Reg) =
    match arch.GcSaveRegs |> List.tryFindIndex ((=) reg) with
    | Some idx -> -(frameSize + arch.GcAlignPad + arch.PushSize * (idx + 1))
    | None -> failwithf "regGcPushOffset: unexpected reg %A" reg

/// Alignment padding of a GC call made with `pp` words already pushed
/// below the frame (keeps RSP 16-aligned at the trampoline call on x64)
let private gcPadFor (pp: int) =
    if arch.Is64 && pp % 2 = 1 then (arch.GcAlignPad + 8) % 16 else arch.GcAlignPad

/// Sentinel values in stack maps, patched once the frame size is known:
///  - a VReg living in `reg`, saved by the GC call's pushes, which follow
///    `pp` words the allocation sequence pushed first (e.g. alloc_box's value)
///  - pre-pushed word k (1-based) itself, when it may hold a pointer
let private gcRegSentinelPP (pp: int) (reg: Reg) = -(1_000_000 + 1000 * pp + int reg)
let private gcRegSentinel (reg: Reg) = gcRegSentinelPP 0 reg
let private gcPrePushSentinel (pp: int) (k: int) = -(1_000_000 + 1000 * pp + 900 + k)

/// Resolve a stack-map entry (sentinel or real rbp offset) for a frame size
let private patchGcSlot (frameSize: int) (off: int) =
    if off <= -1_000_000 then
        let rem = -off - 1_000_000
        let pp = rem / 1000
        let code = rem % 1000
        if code >= 900 then -(frameSize + arch.PushSize * (code - 900))
        else regGcPushOffset frameSize (enum<Reg>(code)) - arch.PushSize * pp - (gcPadFor pp - arch.GcAlignPad)
    else off

/// Spill all live VRegs in caller-save registers to stack slots.
/// After spilling, the registers are freed for arg setup / call.
let private spillCallerSaveRegs (ctx: AllocCtx) : SA.S =
    let spills = ResizeArray<SA.S>()
    for kvp in ctx.VRegLoc |> Seq.toList do
        let vr = kvp.Key
        match kvp.Value with
        | InReg reg when Set.contains reg arch.CallerSaveRegs ->
            // Everything in VRegLoc is live here (dead VRegs are swept).
            let offset = takeSlot ctx (staticIsPtr ctx vr)
            spills.Add(SA.Instr(movMemDisp32Reg Reg.RBP offset reg))
            ctx.VRegLoc.[vr] <- OnStack offset
            ctx.FreeRegs <- reg :: ctx.FreeRegs
        | _ -> ()
    // Call-site stack map: every live value is now on the stack (all
    // allocatable registers are caller-save), so the pointer slots live
    // across the coming call are exactly these. Record them and store the
    // map id in the frame; a collection during the call scans only them.
    let slots =
        [| for kvp in ctx.VRegLoc do
            match ctx.VRegIsPtr.TryGetValue(kvp.Key), kvp.Value with
            | (true, true), OnStack off -> yield off
            | _ -> () |]
    let id = ctx.SafepointCount
    ctx.StackMaps.Add({ CodeOffset = 0; FrameSlots = slots })
    ctx.SafepointCount <- id + 1
    spills.Add(SA.Instr(movMemDisp8Imm32 Reg.RBP (int8 CallSiteSlot) (int32 id)))
    spills |> Seq.toList |> SA.seqList

/// VRegs that must be in place on entry to a label (its live-in,
/// plus the closure env which codegen reads implicitly).
let private labelLive (ctx: AllocCtx) (name: string) : Set<Low.VReg> =
    let st = match ctx.LabelIn.TryGetValue name with | true, st -> st | _ -> Set.empty
    match ctx.EnvVreg with Some e -> Set.add e st | None -> st

/// The current locations of a label's live-in VRegs.
let private recordLocs (ctx: AllocCtx) (name: string) =
    let live = labelLive ctx name
    let locs = System.Collections.Generic.Dictionary<Low.VReg, Location>()
    for kvp in ctx.VRegLoc do
        if live.Contains kvp.Key then locs.[kvp.Key] <- kvp.Value
    locs

/// Parallel move (src, dst) pairs via push-all/pop-all.
let private parallelMoves (needsMove: ResizeArray<Location * Location>) : SA.S =
    if needsMove.Count = 0 then SA.Nil
    else
        let pushes =
            needsMove |> Seq.map (fun (currentLoc, _) ->
                match currentLoc with
                | InReg r -> SA.Instr(X64.push r)
                | OnStack off -> SA.seqList [SA.Instr(movRegMemDisp32 Reg.RAX Reg.RBP off); SA.Instr(X64.push Reg.RAX)]
            ) |> Seq.toList |> SA.seqList
        let pops =
            needsMove |> Seq.toList |> List.rev |> List.map (fun (_, targetLoc) ->
                match targetLoc with
                | InReg r -> SA.Instr(X64.pop r)
                | OnStack off -> SA.seqList [SA.Instr(X64.pop Reg.RAX); SA.Instr(movMemDisp32Reg Reg.RBP off Reg.RAX)]
            ) |> SA.seqList
        SA.seqList [pushes; pops]

/// Dead-code test: vr is not read after its definition.
let private isDeadDef (ctx: AllocCtx) (vr: Low.VReg) (body: Low.Expr) =
    not (ctx.LiveIn.[box body].Contains vr) && ctx.EnvVreg <> Some vr

/// Ops that cannot trap (no division/remainder) and have no side effects.
let private isPureOp (op: Op) =
    match op with
    | IAdd _ | ISub _ | IMul _ | IAnd _ | IOr _ | IXor _ | IShl _ | IShr _ | IShrU _
    | ICmp _ | ICmpU _ | INeg _ | INot _ | FAdd | FSub | FMul | FNeg | FCmp _ -> true
    | _ -> false

/// Labels defined anywhere inside an expression.
let private labelsDefinedIn (e: Low.Expr) : Set<string> =
    let acc = System.Collections.Generic.HashSet<string>()
    let stack = System.Collections.Generic.Stack<Low.Expr>()
    stack.Push e
    while stack.Count > 0 do
        let cur = stack.Pop()
        match letInfo cur with
        | Some(_, _, b) -> stack.Push b
        | None ->
            match cur with
            | Low.Case(_, t, el) -> stack.Push t; stack.Push el
            | Low.Label(n, b) -> acc.Add n |> ignore; stack.Push b
            | Low.MultiLabel bs -> for (n, _, b) in bs do acc.Add n |> ignore; stack.Push b
            | Low.LetTry(b, _, cb, ie) -> stack.Push b; stack.Push cb; stack.Push ie
            | _ -> ()
    Set.ofSeq acc

/// Code that pops the handler frames of the enclosing try bodies that a jump
/// to `target` leaves (None = return: leave them all). The chain is reset to
/// the outermost exited frame's saved predecessor.
let private popHandlers (ctx: AllocCtx) (target: string option) : SA.S =
    let exited =
        match target with
        | None -> ctx.TryStack
        | Some l -> ctx.TryStack |> List.takeWhile (fun (_, inside) -> not (inside.Contains l))
    match List.tryLast exited with
    | None -> SA.Nil
    | Some (frameBase, _) ->
        SA.seqList [
            SA.Instr(movRegMemDisp32 Reg.RCX Reg.RBP frameBase)
            SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.ExnChain Reg.RCX) ]

let mutable private labelCounter = 0
let private freshLabel prefix =
    labelCounter <- labelCounter + 1
    sprintf "%s_%d" prefix labelCounter

// ============================================================================
// Primitive code generation
// ============================================================================

let private genBinOp (ctx: AllocCtx) (op: Op) (args: Low.Atom list) : SA.S =
    match op, args with
    | IAdd _, [a; b] ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(X64.addRegReg Reg.RAX Reg.RCX)]
    | ISub _, [a; b] ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(subRegReg Reg.RAX Reg.RCX)]
    | IMul _, [a; b] ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(imulRegReg Reg.RAX Reg.RCX)]
    // Nonzero literal divisor: no divide-by-zero check needed.
    | IDiv _, [a; (Low.Lit(LIR.LInt n) as b)] when n <> 0L ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(cqo()); SA.Instr(idivReg Reg.RCX)]
    | IRem _, [a; (Low.Lit(LIR.LInt n) as b)] when n <> 0L ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(cqo()); SA.Instr(idivReg Reg.RCX)
                    SA.Instr(X64.movRegReg Reg.RAX Reg.RDX)]
    | IDiv _, [a; b] ->
        let checkLabel = freshLabel "divchk"
        let okLabel = freshLabel "divok"
        let throwLabel = freshLabel "divthrow"
        SA.LabelBlock [
            (checkLabel, SA.seqList [
                loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX
                SA.Br(BI.CNotZero Reg.RCX, okLabel, throwLabel)
            ])
            (throwLabel, SA.seqList [
                SA.Instr(X64.movImm64 Reg.RAX 0UL)
                SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.ExnValue Reg.RAX)
                SA.Instr(movRegMemDisp32 Reg.RCX arch.RegCtx Ctx.CtxOff.ExnChain)
                SA.Instr(movRegMemDisp32 Reg.RDX Reg.RCX 0)
                SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.ExnChain Reg.RDX)
                SA.Instr(movRegMemDisp32 Reg.RDX Reg.RCX 8)
                SA.Instr(movRegMemDisp32 Reg.RBP Reg.RCX 16)
                SA.Instr(movRegMemDisp32 Reg.RSP Reg.RCX 24)
                SA.Instr(movRegMemDisp32 Reg.RBX Reg.RBP -8)
                SA.Instr(jmpReg Reg.RDX)
            ])
            (okLabel, SA.seqList [SA.Instr(cqo()); SA.Instr(idivReg Reg.RCX)])
        ]
    | IRem _, [a; b] ->
        let checkLabel = freshLabel "remchk"
        let okLabel = freshLabel "remok"
        let throwLabel = freshLabel "remthrow"
        SA.LabelBlock [
            (checkLabel, SA.seqList [
                loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX
                SA.Br(BI.CNotZero Reg.RCX, okLabel, throwLabel)
            ])
            (throwLabel, SA.seqList [
                SA.Instr(X64.movImm64 Reg.RAX 0UL)
                SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.ExnValue Reg.RAX)
                SA.Instr(movRegMemDisp32 Reg.RCX arch.RegCtx Ctx.CtxOff.ExnChain)
                SA.Instr(movRegMemDisp32 Reg.RDX Reg.RCX 0)
                SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.ExnChain Reg.RDX)
                SA.Instr(movRegMemDisp32 Reg.RDX Reg.RCX 8)
                SA.Instr(movRegMemDisp32 Reg.RBP Reg.RCX 16)
                SA.Instr(movRegMemDisp32 Reg.RSP Reg.RCX 24)
                SA.Instr(movRegMemDisp32 Reg.RBX Reg.RBP -8)
                SA.Instr(jmpReg Reg.RDX)
            ])
            (okLabel, SA.seqList [
                SA.Instr(cqo()); SA.Instr(idivReg Reg.RCX)
                SA.Instr(X64.movRegReg Reg.RAX Reg.RDX)
            ])
        ]
    | IAnd _, [a; b] ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(andRegReg Reg.RAX Reg.RCX)]
    | IOr _, [a; b] ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(orRegReg Reg.RAX Reg.RCX)]
    | IXor _, [a; b] ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(xorRegReg Reg.RAX Reg.RCX)]
    | IShl _, [a; b] ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(shlRegCl Reg.RAX)]
    | IShr _, [a; b] ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(sarRegCl Reg.RAX)]
    | IShrU _, [a; b] ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(shrRegCl Reg.RAX)]
    | INeg _, [a] ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; SA.Instr(X64.xorRegReg Reg.RCX Reg.RCX); SA.Instr(subRegReg Reg.RCX Reg.RAX); SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)]
    | INot _, [a] ->
        SA.seqList [loadAtomTo ctx a Reg.RAX; SA.Instr(X64.xorRegReg Reg.RCX Reg.RCX); SA.Instr(subRegReg Reg.RCX Reg.RAX); SA.Instr(X64.addImm32 Reg.RCX -1); SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)]
    | ICmp(_, cmpOp), [a; b] ->
        let setInstr = match cmpOp with
                        | Eq -> sete | Ne -> setne | Lt -> setl
                        | Le -> setle | Gt -> setg | Ge -> setge
        SA.seqList [
            loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX
            SA.Instr(X64.cmpRegReg Reg.RAX Reg.RCX)
            SA.Instr(setInstr Reg.RAX)
            SA.Instr(movzxRegByte Reg.RAX Reg.RAX)
        ]
    | ICmpU(_, cmpOp), [a; b] ->
        // unsigned compare (was missing: fell through to the int3 below)
        let setInstr = match cmpOp with
                        | Eq -> sete | Ne -> setne | Lt -> setb
                        | Le -> setbe | Gt -> seta | Ge -> setae
        SA.seqList [
            loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX
            SA.Instr(X64.cmpRegReg Reg.RAX Reg.RCX)
            SA.Instr(setInstr Reg.RAX)
            SA.Instr(movzxRegByte Reg.RAX Reg.RAX)
        ]
    | FAdd, [a; b] ->
        SA.seqList [
            loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX
            SA.Instr(movqXmmReg Xmm.Xmm0 Reg.RAX); SA.Instr(movqXmmReg Xmm.Xmm1 Reg.RCX)
            SA.Instr(addsdXmm0Xmm1()); SA.Instr(movqRegXmm Reg.RAX Xmm.Xmm0)
        ]
    | FSub, [a; b] ->
        SA.seqList [
            loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX
            SA.Instr(movqXmmReg Xmm.Xmm0 Reg.RAX); SA.Instr(movqXmmReg Xmm.Xmm1 Reg.RCX)
            SA.Instr(subsdXmm0Xmm1()); SA.Instr(movqRegXmm Reg.RAX Xmm.Xmm0)
        ]
    | FMul, [a; b] ->
        SA.seqList [
            loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX
            SA.Instr(movqXmmReg Xmm.Xmm0 Reg.RAX); SA.Instr(movqXmmReg Xmm.Xmm1 Reg.RCX)
            SA.Instr(mulsdXmm0Xmm1()); SA.Instr(movqRegXmm Reg.RAX Xmm.Xmm0)
        ]
    | FDiv, [a; b] ->
        SA.seqList [
            loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX
            SA.Instr(movqXmmReg Xmm.Xmm0 Reg.RAX); SA.Instr(movqXmmReg Xmm.Xmm1 Reg.RCX)
            SA.Instr(divsdXmm0Xmm1()); SA.Instr(movqRegXmm Reg.RAX Xmm.Xmm0)
        ]
    | FRem, [a; b] ->
        // fmod: a - trunc(a/b) * b
        SA.seqList [
            loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX
            SA.Instr(movqXmmReg Xmm.Xmm0 Reg.RAX); SA.Instr(movqXmmReg Xmm.Xmm1 Reg.RCX)
            // xmm0 = a, xmm1 = b
            // Save a in RDX
            SA.Instr(X64.movRegReg Reg.RDX Reg.RAX)
            // xmm0 = a / b
            SA.Instr(divsdXmm0Xmm1())
            // truncate to int64 and back to double
            SA.Instr(cvttsd2siRegXmm Reg.RAX Xmm.Xmm0)
            SA.Instr(cvtsi2sdXmmReg Xmm.Xmm0 Reg.RAX)
            // xmm0 = trunc(a/b) * b
            SA.Instr(mulsdXmm0Xmm1())
            // xmm1 = a
            SA.Instr(movqXmmReg Xmm.Xmm1 Reg.RDX)
            // swap: xmm0 has trunc*b, xmm1 has a
            // result = a - trunc(a/b)*b = xmm1 - xmm0
            // Move xmm1 to xmm0, then sub... easier to just use GPR
            SA.Instr(movqRegXmm Reg.RAX Xmm.Xmm0)  // RAX = trunc*b
            SA.Instr(movqXmmReg Xmm.Xmm0 Reg.RDX)   // xmm0 = a
            SA.Instr(movqXmmReg Xmm.Xmm1 Reg.RAX)   // xmm1 = trunc*b
            SA.Instr(subsdXmm0Xmm1())                 // xmm0 = a - trunc*b
            SA.Instr(movqRegXmm Reg.RAX Xmm.Xmm0)
        ]
    | FNeg, [a] ->
        SA.seqList [
            loadAtomTo ctx a Reg.RAX
            SA.Instr(movqXmmReg Xmm.Xmm1 Reg.RAX)
            SA.Instr(xorpdXmm0())  // xmm0 = 0.0
            SA.Instr(subsdXmm0Xmm1())  // xmm0 = 0.0 - a
            SA.Instr(movqRegXmm Reg.RAX Xmm.Xmm0)
        ]
    | FCmp cmpOp, [a; b] ->
        // UCOMISD sets CF and ZF for unsigned comparison
        // For float: a < b → CF=1 (setb), a > b → CF=0,ZF=0 (seta)
        // a == b → ZF=1 (sete after checking PF=0), a <= b → CF=1 or ZF=1 (setbe)
        let setInstr = match cmpOp with
                        | Eq -> sete    // ZF=1 (note: also set for unordered/NaN, but close enough)
                        | Ne -> setne   // ZF=0
                        | Lt -> setb    // CF=1 (below)
                        | Le -> setbe   // CF=1 or ZF=1
                        | Gt -> seta    // CF=0 and ZF=0 (above)
                        | Ge -> setae   // CF=0
        SA.seqList [
            loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX
            SA.Instr(movqXmmReg Xmm.Xmm0 Reg.RAX); SA.Instr(movqXmmReg Xmm.Xmm1 Reg.RCX)
            SA.Instr(ucomisd())
            SA.Instr(setInstr Reg.RAX)
            SA.Instr(movzxRegByte Reg.RAX Reg.RAX)
        ]
    | _ -> SA.Instr(X64.int3())

// ============================================================================
// Bump allocation helper
// ============================================================================

/// Trap an allocation that can never fit: size (unsigned, in sizeReg) of at
/// least one semispace (ctx YoungSize; 0 = unknown, no check). Emits UD2 followed by the "GCTOOBIG" marker bytes so a
/// panic handler can name it (check ptrRead16 RIP = 0x0B0F and the u64 at
/// RIP+2 = 0x4749424F4F544347). Clobbers RCX. Negative sizes trap too.
/// VMX instruction status -> RAX: 0 = VMsucceed, 1 = VMfailInvalid (CF) or
/// VMfailValid (ZF): setbe al; movzx eax, al. Must directly follow the VMX
/// instruction (mov/pop in between leave the flags intact).
/// TypeDescs key of a record / union case allocation (see typeIdOf)
let private typeDescKey (typeName: string) (tag: int) (numFields: int) =
    sprintf "%s/%d/%d" typeName tag numFields

let private vmxStatusToRax : byte[] = [| 0x0Fuy; 0x96uy; 0xC0uy; 0x0Fuy; 0xB6uy; 0xC0uy |]

let private genTooLargeCheck (sizeReg: Reg) : SA.S =
    let chk = freshLabel "szchk"
    let big = freshLabel "toobig"
    let ok = freshLabel "szok"
    SA.LabelBlock [
        (chk, SA.seqList [
            // limit = YoungSize - 1 (unsigned): a context with YoungSize = 0
            // (no collector configured, e.g. AP scheduler contexts) never traps
            SA.Instr(movRegMemDisp32 Reg.RCX arch.RegCtx Ctx.CtxOff.YoungSize)
            SA.Instr(X64.subImm32 Reg.RCX 1)
            SA.Br(BI.CBelow(Reg.RCX, sizeReg), big, ok)
        ])
        (big, SA.seqList [
            SA.Instr(Array.append (ud2 ()) GcTooBigMarker)
            SA.Goto ok
        ])
        (ok, SA.Nil)
    ]

/// Emit inline bump allocation.
/// totalSize: bytes to allocate (header + slots, 8-aligned)
/// headerImm: 64-bit header value
/// writeSlots: function returning SA.S that writes slots to [RCX + 8], [RCX + 16], etc.
///             RCX = object base at this point
/// After execution: RCX = object base pointer
/// FSC_GC_TORTURE=1 when compiling: every allocation site collects first
/// (stress test for stack maps / root scanning; very slow).
let private gcTorture = System.Environment.GetEnvironmentVariable("FSC_GC_TORTURE") = "1"
/// Added to the stack-map id passed to ctx[72] by a torture pre-collection
[<Literal>]
let GcTortureBit = 0x40000000

/// A torture pre-collection runs only while ctx[160] (GcActive) is 0. A
/// context that must never collect (the OS kernel's PID 0, which keeps heap
/// addresses in raw memory) sets GcActive = 1 permanently; the collector
/// itself runs with it set, so torture never re-enters it either.
/// Clobbers RAX (the GC call does too; no live value is held there).
let private tortureGuard (call: SA.S) : SA.S =
    let chk = freshLabel "tchk"
    let doit = freshLabel "tgc"
    let skip = freshLabel "tskip"
    SA.LabelBlock [
        (chk, SA.seqList [
            SA.Instr(movRegMemDisp32 Reg.RAX arch.RegCtx Ctx.CtxOff.GcActive)
            SA.Br(BI.CZero Reg.RAX, doit, skip)
        ])
        (doit, SA.seqList [ call; SA.Goto skip ])
        (skip, SA.Nil)
    ]

/// prePushed: words the caller pushed just before (popped by writeSlots);
/// each may hold a pointer and is reported as a root, and the saved-register
/// slots are shifted past them. genBumpAlloc = genBumpAllocPP with 0.
let private genBumpAllocPP (ctx: AllocCtx) (prePushed: int) (totalSize: int) (headerImm: int64) (writeSlots: unit -> SA.S) : SA.S =
    let allocLabel = freshLabel "alloc"
    let gcLabel = freshLabel "gc"
    let okLabel = freshLabel "ok"

    // Record stack map for this GC safepoint
    // Use sentinel values for InReg entries; patched after frame size is known
    let frameSlots =
        [| for kvp in ctx.VRegLoc do
            match ctx.VRegIsPtr.TryGetValue(kvp.Key) with
            | true, true ->
                match kvp.Value with
                | InReg reg -> yield gcRegSentinelPP prePushed reg
                | OnStack offset -> yield offset
            | _ -> ()
           for k in 1 .. prePushed -> gcPrePushSentinel prePushed k |]
    let safepointId = ctx.SafepointCount
    // Track OnStack pointer slots for caller-frame GC scanning (exclude sentinels)
    for offset in frameSlots do
        if offset > -1_000_000 then ctx.AllPointerSlots.Add(offset) |> ignore
    ctx.StackMaps.Add({ CodeOffset = 0; FrameSlots = frameSlots })
    ctx.SafepointCount <- safepointId + 1

    // tortureBit (FSC_GC_TORTURE pre-collection): tells the collector this
    // call is not an allocation failure, so "nothing freed" is not OOM
    let gcCall (tortureBit: int) = SA.seqList [
        // Alignment padding so the pushes leave RSP 16-aligned (x64 only)
        (if gcPadFor prePushed > 0 then SA.Instr(X64.subImm32 Reg.RSP (gcPadFor prePushed)) else SA.Nil)
        // Save allocatable registers (may hold live VRegs)
        SA.seqList [ for r in arch.GcSaveRegs -> SA.Instr(X64.push r) ]
        // Sync alloc ptr → context
        SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
        // Call GC trampoline(stackMapId, RBP). x64: System V regs RDI/RSI.
        // x86: cdecl, args pushed right-to-left (RBP then stackMapId).
        (if arch.Is64 then
            SA.seqList [
                SA.Instr(X64.movImm64 Reg.RDI (uint64 (safepointId + tortureBit)))
                SA.Instr(X64.movRegReg Reg.RSI Reg.RBP)
            ]
         else
            SA.seqList [
                SA.Instr(X64.push Reg.RBP)                              // rbpVal (2nd arg)
                SA.Instr(X64.movImm64 Reg.RAX (uint64 (safepointId + tortureBit)))     // stackMapId (1st arg)
                SA.Instr(X64.push Reg.RAX)
            ])
        SA.Instr(movRegMemDisp32 Reg.RAX arch.RegCtx Ctx.CtxOff.GcTrampoline)
        SA.Instr(X64.callReg Reg.RAX)
        // x86 cdecl: caller cleans the two pushed args
        (if arch.Is64 then SA.Nil else SA.Instr(X64.addImm32 Reg.RSP 8))
        // Reload alloc ptr from context
        SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
        // Restore allocatable registers
        SA.seqList [ for r in List.rev arch.GcSaveRegs -> SA.Instr(X64.pop r) ]
        // Undo alignment padding
        (if gcPadFor prePushed > 0 then SA.Instr(X64.addImm32 Reg.RSP (gcPadFor prePushed)) else SA.Nil)
    ]
    // FSC_GC_TORTURE=1 (at compile time): collect before every allocation
    SA.seqList [ (if gcTorture then tortureGuard (gcCall GcTortureBit) else SA.Nil)
                 SA.LabelBlock [
        (allocLabel, SA.seqList [
            // RAX = R12 + totalSize (new allocPtr)
            SA.Instr(X64.movRegReg Reg.RAX arch.RegAlloc)
            SA.Instr(X64.addImm32 Reg.RAX totalSize)
            // RCX = allocEnd from context
            SA.Instr(movRegMemDisp32 Reg.RCX arch.RegCtx Ctx.CtxOff.AllocEnd)
            // If allocEnd < newPtr (unsigned), need GC
            SA.Br(BI.CBelow(Reg.RCX, Reg.RAX), gcLabel, okLabel)
        ])
        (gcLabel, SA.seqList [
            gcCall 0
            // Retry allocation
            SA.Goto allocLabel
        ])
        (okLabel, SA.seqList [
            // RCX = old allocPtr (object base)
            SA.Instr(X64.movRegReg Reg.RCX arch.RegAlloc)
            // Advance R12
            SA.Instr(X64.movRegReg arch.RegAlloc Reg.RAX)
            // Write the full 8-byte header to [RCX]. On x86 a single store is
            // only 32-bit, which would drop typeId (bit 40) and leave 4 header
            // bytes unwritten — the GC needs the whole thing, so write two
            // 32-bit halves.
            (if arch.Is64 then
                SA.seqList [
                    SA.Instr(X64.movImm64 Reg.RAX (uint64 headerImm))
                    SA.Instr(movMemReg Reg.RCX Reg.RAX)
                ]
             else
                SA.seqList [
                    SA.Instr(X64.movImm64 Reg.RAX (uint64 (uint32 headerImm)))            // low 32
                    SA.Instr(movMemReg Reg.RCX Reg.RAX)
                    SA.Instr(X64.movImm64 Reg.RAX (uint64 (uint32 (headerImm >>> 32))))   // high 32
                    SA.Instr(movMemDisp32Reg Reg.RCX 4 Reg.RAX)
                ])
            // Write slots
            writeSlots()
        ])
    ] ]

let private genBumpAlloc (ctx: AllocCtx) (totalSize: int) (headerImm: int64) (writeSlots: unit -> SA.S) : SA.S =
    genBumpAllocPP ctx 0 totalSize headerImm writeSlots

// ============================================================================
// Epilogue helper (used by Return — always uses internal epilogue style)
// Main entry wraps externally to save/restore R12/R14
// ============================================================================

let mutable private isMainFunction = false
let private genReturnEpilogue () : SA.S =
    let s1 = saveSlot arch 1   // alloc (main) / rbx (internal)
    let s2 = saveSlot arch 2   // ctx (main)
    let s3 = saveSlot arch 3   // rbx (main)
    if isMainFunction then
        SA.seqList [
            SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
            SA.Instr(movRegMemDisp32 Reg.RBX Reg.RBP s3)
            SA.Instr(movRegMemDisp32 arch.RegAlloc Reg.RBP s1)
            SA.Instr(movRegMemDisp32 arch.RegCtx Reg.RBP s2)
            SA.Instr(X64.movRegReg Reg.RSP Reg.RBP)
            SA.Instr(X64.pop Reg.RBP)
            SA.Ret
        ]
    else
        SA.seqList [
            SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
            SA.Instr(movRegMemDisp32 Reg.RBX Reg.RBP s1)
            SA.Instr(X64.movRegReg Reg.RSP Reg.RBP)
            SA.Instr(X64.pop Reg.RBP)
            SA.Ret
        ]

// ============================================================================
// Main code generation
// ============================================================================

let rec private gen (ctx: AllocCtx) (e: Low.Expr) : SA.S =
    // Process linear Let chains iteratively to avoid stack overflow on deep IR
    let acc = ResizeArray<SA.S>()
    let mutable current = e
    let mutable iterating = true
    while iterating do
      if genTrace then
        let (ci, fields) = Microsoft.FSharp.Reflection.FSharpValue.GetUnionFields(current, typeof<Low.Expr>)
        let f0 = if fields.Length > 0 then (match fields.[0] with :? int as v -> sprintf " v%d" v | :? string as s -> " " + s | _ -> "") else ""
        genTraceLog.Add(sprintf "%s%s free=%A" ci.Name f0 ctx.FreeRegs)
      // Free every VReg that is dead on entry to this node, and set the
      // live-out set that freeAtom consults while the node is generated.
      let liveHere =
          match ctx.LiveIn.TryGetValue(box current) with
          | true, st -> st
          | _ -> failwithf "regalloc: no liveness for node in %s" ctx.FuncName
      for vr in List.ofSeq ctx.VRegLoc.Keys do
          if not (liveHere.Contains vr) && ctx.EnvVreg <> Some vr then free ctx vr
      ctx.CurLiveOut <-
          match current with
          | Low.Case(_, t, el) -> Set.union ctx.LiveIn.[box t] ctx.LiveIn.[box el]
          | Low.Return _ | Low.Throw _ | Low.Goto _ | Low.Label _ | Low.MultiLabel _ | Low.LetTry _ -> liveHere
          | other ->
              match letInfo other with
              | Some(_, _, b) -> ctx.LiveIn.[box b]
              | None -> liveHere
      match current with
      // A pure definition nobody reads is not generated at all.
      | Low.LetAtom(vr, _, body) when isDeadDef ctx vr body ->
        current <- body
      | Low.LetPrim(vr, op, _, body) when isPureOp op && isDeadDef ctx vr body ->
        current <- body
      | Low.LetAtom(vr, atom, body) ->
        let loc = allocate ctx vr
        let isPtr = match atom with
                    | Low.Vreg src -> ctx.VRegIsPtr.TryGetValue(src) |> function true, v -> v | _ -> false
                    | Low.Lit _ -> false
        setPtr ctx vr (isPtr)
        trackPtrSlot ctx vr
        let load = loadAtom ctx atom
        freeAtom ctx atom
        let store = storeTo loc
        acc.Add(SA.seqList [load; store])
        current <- body

      | Low.LetPrim(vr, op, args, body) ->
        let loc = allocate ctx vr
        setPtr ctx vr (false)
        let code = genBinOp ctx op args
        freeAtoms ctx args
        let store = storeTo loc
        acc.Add(SA.seqList [code; store])
        current <- body

    // ========================================================================
    // Allocation: LetAlloc, LetNewObj, LetNewArray, LetMakeClosure
    // ========================================================================

      | Low.LetAlloc(vr, typeName, tag, fields, body) ->
        let numFields = List.length fields
        let totalSize = max (8 + arch.SlotBytes) (8 + numFields * arch.SlotBytes)  // min 16 for GC forwarding pointer
        let kind = if tag > 0 then ObjKind.Union else ObjKind.Product
        // Register type descriptor (conservative: all slots are pointers),
        // one per type/case so the typeId identifies the type at run time
        let pointerSlots = Array.create numFields true
        let typeId = ctx.TypeDescs.RegisterNamed(typeDescKey typeName tag numFields, pointerSlots)
        let headerImm = encodeHeader kind tag numFields typeId

        // Generate field writes (captures current VReg locations)
        let fieldWrites () =
            fields |> List.mapi (fun i atom ->
                SA.seqList [
                    loadAtomTo ctx atom Reg.RAX
                    SA.Instr(movMemDisp32Reg Reg.RCX (8 + i * arch.SlotBytes) Reg.RAX)
                ]) |> SA.seqList

        let allocCode = genBumpAlloc ctx totalSize headerImm fieldWrites
        freeAtoms ctx fields
        let loc = allocate ctx vr
        setPtr ctx vr (true)
        trackPtrSlot ctx vr
        acc.Add(SA.seqList [
            allocCode
            SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
            storeTo loc
        ])
        current <- body

      | Low.LetNewObj(vr, _ty, args, body) ->
        let numFields = List.length args
        let totalSize = max (8 + arch.SlotBytes) (8 + numFields * arch.SlotBytes)  // min 16 for GC forwarding pointer
        let pointerSlots = Array.create numFields true
        let typeId = ctx.TypeDescs.Register(pointerSlots)
        let headerImm = encodeHeader ObjKind.Product 0 numFields typeId

        let fieldWrites () =
            args |> List.mapi (fun i atom ->
                SA.seqList [
                    loadAtomTo ctx atom Reg.RAX
                    SA.Instr(movMemDisp32Reg Reg.RCX (8 + i * arch.SlotBytes) Reg.RAX)
                ]) |> SA.seqList

        let allocCode = genBumpAlloc ctx totalSize headerImm fieldWrites
        freeAtoms ctx args
        let loc = allocate ctx vr
        setPtr ctx vr (true)
        trackPtrSlot ctx vr
        acc.Add(SA.seqList [
            allocCode
            SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
            storeTo loc
        ])
        current <- body

      | Low.LetNewArray(vr, elemTy, elems, body) ->
        let numElems = List.length elems
        let slotCount = 1 + numElems  // slot 0 = length, rest = elements
        let totalSize = 8 + slotCount * arch.SlotBytes
        // slot 0 = length (not pointer), rest = pointer if elemTy is pointer
        let elemIsPtr = isPointerTy elemTy
        let pointerSlots = Array.init slotCount (fun i -> i > 0 && elemIsPtr)
        let typeId = ctx.TypeDescs.Register(pointerSlots)
        let headerImm = encodeHeader ObjKind.Array 0 slotCount typeId

        let slotWrites () =
            let lenWrite = SA.seqList [
                SA.Instr(X64.movImm64 Reg.RAX (uint64 numElems))
                SA.Instr(movMemDisp32Reg Reg.RCX 8 Reg.RAX)
            ]
            let elemWrites =
                elems |> List.mapi (fun i atom ->
                    SA.seqList [
                        loadAtomTo ctx atom Reg.RAX
                        SA.Instr(movMemDisp32Reg Reg.RCX (8 + (1 + i) * arch.SlotBytes) Reg.RAX)
                    ]) |> SA.seqList
            SA.seqList [lenWrite; elemWrites]

        let allocCode = genBumpAlloc ctx totalSize headerImm slotWrites
        freeAtoms ctx elems
        let loc = allocate ctx vr
        setPtr ctx vr (true)
        trackPtrSlot ctx vr
        acc.Add(SA.seqList [
            allocCode
            SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
            storeTo loc
        ])
        current <- body

      | Low.LetMakeClosure(vr, funcName, env, body) ->
        let numEnv = List.length env
        let slotCount = 1 + numEnv  // slot 0 = funcPtr, rest = env
        let totalSize = 8 + slotCount * arch.SlotBytes
        // slot 0 = funcPtr (not pointer), rest = env values (pointer, conservative)
        let pointerSlots = Array.init slotCount (fun i -> i > 0)
        let typeId = ctx.TypeDescs.Register(pointerSlots)
        let headerImm = encodeHeader ObjKind.Closure 0 slotCount typeId

        let slotWrites () =
            // Load funcPtr from function table (or 0 if unknown)
            let funcPtrWrite =
                match ctx.FuncIds.TryGetValue(funcName) with
                | true, funcId ->
                    SA.seqList [
                        // Save RCX (object base) — we need RAX as scratch
                        SA.Instr(X64.push Reg.RCX)
                        SA.Instr(movRegMemDisp32 Reg.RAX arch.RegCtx Ctx.CtxOff.FuncTableBase)
                        SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX (funcId * 8))
                        SA.Instr(X64.pop Reg.RCX)
                        SA.Instr(movMemDisp32Reg Reg.RCX 8 Reg.RAX)
                    ]
                | _ ->
                    SA.seqList [
                        SA.Instr(X64.movImm64 Reg.RAX 0UL)
                        SA.Instr(movMemDisp32Reg Reg.RCX 8 Reg.RAX)
                    ]
            let envWrites =
                env |> List.mapi (fun i atom ->
                    SA.seqList [
                        loadAtomTo ctx atom Reg.RAX
                        SA.Instr(movMemDisp32Reg Reg.RCX (8 + (1 + i) * arch.SlotBytes) Reg.RAX)
                    ]) |> SA.seqList
            SA.seqList [funcPtrWrite; envWrites]

        let allocCode = genBumpAlloc ctx totalSize headerImm slotWrites
        freeAtoms ctx env
        let loc = allocate ctx vr
        setPtr ctx vr (true)
        trackPtrSlot ctx vr
        acc.Add(SA.seqList [
            allocCode
            SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
            storeTo loc
        ])
        current <- body

    // ========================================================================
    // Field access and tag
    // ========================================================================

      | Low.LetField(vr, obj, idx, body) ->
        // Load object base into RAX, then load field [RAX + 8 + idx*8]
        let load = loadAtom ctx obj
        freeAtom ctx obj
        let offset = 8 + idx * arch.SlotBytes
        let fieldLoad = SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX offset)
        let loc = allocate ctx vr
        // Field could be pointer or not — conservative: mark as pointer
        setPtr ctx vr (true)
        trackPtrSlot ctx vr
        let store = storeTo loc
        acc.Add(SA.seqList [load; fieldLoad; store])
        current <- body

      | Low.LetTag(vr, obj, body) ->
        // Load header, extract tag bits [8:15]
        let load = loadAtom ctx obj
        freeAtom ctx obj
        let headerLoad = SA.Instr(movRegMem Reg.RAX Reg.RAX)
        let shift = SA.Instr(X64.shrImm Reg.RAX 8)
        let mask = SA.Instr(andImm32 Reg.RAX 0xFF)
        let loc = allocate ctx vr
        setPtr ctx vr (false)
        let store = storeTo loc
        acc.Add(SA.seqList [load; headerLoad; shift; mask; store])
        current <- body

    // ========================================================================
    // Calls (stubs for now — need function table for full support)
    // ========================================================================

      | Low.LetCall(vr, _target, funcName, _typeArgs, retTy, args, body) ->
        // Spill all live VRegs from caller-save registers before call
        let spillCode = spillCallerSaveRegs ctx
        // Set up args in convention registers (x86: none — all on stack)
        let argRegs = arch.ArgRegs
        // Push overflow args to stack in reverse order
        let overflowArgs = args |> List.mapi (fun i arg -> (i, arg)) |> List.filter (fun (i, _) -> i >= argRegs.Length)
        // x64: keep RSP 16-byte aligned at the call. An odd number of stack
        // args gets 8 bytes of padding above them (args stay next to the
        // return address, where the callee reads them).
        let pad = if arch.Is64 && overflowArgs.Length % 2 = 1 then 8 else 0
        let pushOverflow =
            SA.seqList [
                (if pad > 0 then SA.Instr(X64.subImm32 Reg.RSP pad) else SA.Nil)
                overflowArgs |> List.rev |> List.map (fun (_, arg) ->
                    SA.seqList [loadAtom ctx arg; SA.Instr(X64.push Reg.RAX)]) |> SA.seqList ]
        let setArgs =
            args |> List.mapi (fun i arg ->
                if i < argRegs.Length then loadAtomTo ctx arg argRegs.[i]
                else SA.Nil) |> SA.seqList
        freeAtoms ctx args
        // Clean up overflow args after call
        let cleanupOverflow =
            if overflowArgs.Length > 0 then SA.Instr(X64.addImm32 Reg.RSP (overflowArgs.Length * arch.PushSize + pad))
            else SA.Nil
        // Sync R12 → context before call
        let syncR12 = SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
        // Load function pointer from function table
        let loadAndCall =
            match ctx.FuncIds.TryGetValue(funcName) with
            | true, funcId ->
                if directCallsEnabled then
                    // Direct `call rel32`; displacement patched by the module linker.
                    SA.CallFunc funcId
                else
                    SA.seqList [
                        SA.Instr(movRegMemDisp32 Reg.RAX arch.RegCtx Ctx.CtxOff.FuncTableBase)
                        SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX (funcId * 8))
                        SA.Instr(callReg Reg.RAX)
                    ]
            | _ ->
                SA.seqList [SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX); SA.Instr(X64.int3())]
        // Reload R12 after call
        let reloadR12 = SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
        let loc = allocate ctx vr
        setPtr ctx vr (isPointerTy retTy)
        trackPtrSlot ctx vr
        let store = storeTo loc
        acc.Add(SA.seqList [spillCode; pushOverflow; setArgs; syncR12; loadAndCall; cleanupOverflow; reloadR12; store])
        current <- body

      | Low.LetClosureCall(vr, closure, args, retTy, body) ->
        // Spill all live VRegs from caller-save registers before call
        let spillCode = spillCallerSaveRegs ctx
        let loc = allocate ctx vr
        setPtr ctx vr (isPointerTy retTy)
        trackPtrSlot ctx vr
        let store = storeTo loc
        let callBody =
          if arch.Is64 then
            // Load closure into RCX, funcPtr into R11, closure as env in RDI
            let loadClosure = loadAtomTo ctx closure Reg.RCX
            freeAtom ctx closure
            let loadFuncPtr = SA.Instr(movRegMemDisp32 Reg.R11 Reg.RCX 8)
            let setClosure = SA.Instr(X64.movRegReg Reg.RDI Reg.RCX)
            let argRegs = arch.ClosureArgRegs
            let overflowArgs = args |> List.mapi (fun i arg -> (i, arg)) |> List.filter (fun (i, _) -> i >= argRegs.Length)
            // Odd number of stack args: pad to keep RSP 16-byte aligned.
            let pad = if overflowArgs.Length % 2 = 1 then 8 else 0
            let pushOverflow =
                SA.seqList [
                    (if pad > 0 then SA.Instr(X64.subImm32 Reg.RSP pad) else SA.Nil)
                    overflowArgs |> List.rev |> List.map (fun (_, arg) ->
                        SA.seqList [loadAtom ctx arg; SA.Instr(X64.push Reg.RAX)]) |> SA.seqList ]
            let setArgs =
                args |> List.mapi (fun i arg ->
                    if i < argRegs.Length then loadAtomTo ctx arg argRegs.[i]
                    else SA.Nil) |> SA.seqList
            freeAtoms ctx args
            let cleanupOverflow =
                if overflowArgs.Length > 0 then SA.Instr(X64.addImm32 Reg.RSP (overflowArgs.Length * arch.PushSize + pad))
                else SA.Nil
            SA.seqList [
                loadClosure; loadFuncPtr; setClosure; pushOverflow; setArgs
                SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
                SA.Instr(callReg Reg.R11)
                cleanupOverflow
                SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
            ]
          else
            // x86 cdecl-style: push args (reverse), then closure (env = first
            // stack arg), call [closure+8]. Caller pops closure + args.
            let pushArgs =
                args |> List.rev |> List.map (fun arg ->
                    SA.seqList [loadAtom ctx arg; SA.Instr(X64.push Reg.RAX)]) |> SA.seqList
            let loadClosure = loadAtomTo ctx closure Reg.RCX
            freeAtom ctx closure
            freeAtoms ctx args
            let totalArgs = args.Length + 1
            SA.seqList [
                pushArgs
                loadClosure                                  // ECX = closure
                SA.Instr(X64.push Reg.RCX)                   // closure = first stack arg
                SA.Instr(movRegMemDisp32 Reg.RAX Reg.RCX 8)  // EAX = funcPtr
                SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
                SA.Instr(callReg Reg.RAX)
                SA.Instr(X64.addImm32 Reg.RSP (totalArgs * arch.PushSize))
                SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
            ]
        acc.Add(SA.seqList [spillCode; callBody; store])
        current <- body

      | Low.LetBuiltin(vr, builtinName, args, retTy, body) when builtinName.StartsWith "type_id_of:" ->
        // typeIdOf<'T>: "type_id_of:<Type>/<tag>/<fieldCount>" -> the id
        // every allocation of that record carries (compile-time constant)
        let spec = builtinName.Substring("type_id_of:".Length)
        let parts = spec.Split('/')
        let n = int parts.[parts.Length - 1]
        let tag = int parts.[parts.Length - 2]
        let tn = System.String.Join("/", parts.[0 .. parts.Length - 3])
        let id = ctx.TypeDescs.RegisterNamed(typeDescKey tn tag n, Array.create n true)
        freeAtoms ctx args
        let loc = allocate ctx vr
        setPtr ctx vr false
        acc.Add(SA.seqList [SA.Instr(X64.movImm64 Reg.RAX (uint64 id)); storeTo loc])
        current <- body

      | Low.LetBuiltin(vr, builtinName, args, retTy, body) ->
        let cryptoId =
            if builtinName.StartsWith("crypto_") then
                match ctx.FuncIds.TryGetValue("$crypto." + builtinName) with
                | true, id -> Some id
                | _ -> None
            else None
        let code =
          match cryptoId with
          | Some funcId ->
                // Crypto routine (Crypto.fs): SysV call linked into the image by
                // Compiler.compileModule. The routine preserves RBX/RBP/R12-R15,
                // never allocates and never reaches a safepoint; caller-save
                // registers are spilled like any call.
                if not arch.Is64 then failwithf "%s: crypto intrinsics are x86-64 only" builtinName
                let spillCode = spillCallerSaveRegs ctx
                let argRegs = arch.ArgRegs
                let overflowArgs = args |> List.mapi (fun i arg -> (i, arg)) |> List.filter (fun (i, _) -> i >= argRegs.Length)
                let pad = if overflowArgs.Length % 2 = 1 then 8 else 0
                let pushOverflow =
                    SA.seqList [
                        (if pad > 0 then SA.Instr(X64.subImm32 Reg.RSP pad) else SA.Nil)
                        overflowArgs |> List.rev |> List.map (fun (_, arg) ->
                            SA.seqList [loadAtom ctx arg; SA.Instr(X64.push Reg.RAX)]) |> SA.seqList ]
                let setArgs =
                    args |> List.mapi (fun i arg ->
                        if i < argRegs.Length then loadAtomTo ctx arg argRegs.[i]
                        else SA.Nil) |> SA.seqList
                freeAtoms ctx args
                let cleanupOverflow =
                    if overflowArgs.Length > 0 then SA.Instr(X64.addImm32 Reg.RSP (overflowArgs.Length * arch.PushSize + pad))
                    else SA.Nil
                SA.seqList [
                    spillCode; pushOverflow; setArgs
                    SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
                    SA.CallFunc funcId
                    cleanupOverflow
                    SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
                ]
          | None ->
            match ctx.BuiltinIds.TryGetValue(builtinName) with
            | true, bId ->
                // External builtin: spill, set up args, call
                let spillCode = spillCallerSaveRegs ctx
                let argRegs = arch.ArgRegs
                let overflowArgs = args |> List.mapi (fun i arg -> (i, arg)) |> List.filter (fun (i, _) -> i >= argRegs.Length)
                // x64: odd number of stack args -> pad to keep RSP aligned.
                let pad = if arch.Is64 && overflowArgs.Length % 2 = 1 then 8 else 0
                let pushOverflow =
                    SA.seqList [
                        (if pad > 0 then SA.Instr(X64.subImm32 Reg.RSP pad) else SA.Nil)
                        overflowArgs |> List.rev |> List.map (fun (_, arg) ->
                            SA.seqList [loadAtom ctx arg; SA.Instr(X64.push Reg.RAX)]) |> SA.seqList ]
                let setArgs =
                    args |> List.mapi (fun i arg ->
                        if i < argRegs.Length then loadAtomTo ctx arg argRegs.[i]
                        else SA.Nil) |> SA.seqList
                freeAtoms ctx args
                let cleanupOverflow =
                    if overflowArgs.Length > 0 then SA.Instr(X64.addImm32 Reg.RSP (overflowArgs.Length * arch.PushSize + pad))
                    else SA.Nil
                SA.seqList [
                    spillCode; pushOverflow; setArgs
                    SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
                    SA.Instr(movRegMemDisp32 Reg.RAX arch.RegCtx Ctx.CtxOff.BuiltinTableBase)
                    SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX (bId * 8))
                    SA.Instr(callReg Reg.RAX)
                    cleanupOverflow
                    SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
                ]
            | _ ->
                // Inline builtins — load from VReg locations directly using RAX/RCX/RDX as scratch
                match builtinName with
                | s when s.StartsWith("env_get_") ->
                    let idx = int (s.Substring(8))
                    freeAtoms ctx args
                    match ctx.EnvVreg with
                    | Some envVr ->
                        let loadEnv = loadAtomTo ctx (Low.Vreg envVr) Reg.RAX
                        let offset = 8 + (1 + idx) * arch.SlotBytes
                        SA.seqList [loadEnv; SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX offset)]
                    | None ->
                        SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                | "alloc_box" ->
                    // Load value to RAX, push, bump alloc, pop into slot
                    let loadVal = loadAtom ctx (List.head args)
                    freeAtoms ctx args
                    let pointerSlots = [| true |]
                    let typeId = ctx.TypeDescs.Register(pointerSlots)
                    let headerImm = encodeHeader ObjKind.Box 0 1 typeId
                    SA.seqList [
                        loadVal
                        SA.Instr(X64.push Reg.RAX)
                        genBumpAllocPP ctx 1 16 headerImm (fun () ->
                            SA.seqList [
                                SA.Instr(X64.pop Reg.RAX)
                                SA.Instr(movMemDisp32Reg Reg.RCX 8 Reg.RAX)
                            ])
                        SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
                    ]
                | "load_box" ->
                    let loadBox = loadAtom ctx (List.head args)
                    freeAtoms ctx args
                    SA.seqList [loadBox; SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX 8)]
                | "store_box" ->
                    // store_box(box, value): [box + 8] = value
                    let loadBox = loadAtom ctx args.[0]
                    let loadVal = loadAtom ctx args.[1]
                    freeAtoms ctx args
                    SA.seqList [
                        loadVal
                        SA.Instr(X64.push Reg.RAX)
                        loadBox
                        SA.Instr(X64.movRegReg Reg.RCX Reg.RAX) // RCX = box
                        SA.Instr(X64.pop Reg.RDX)               // RDX = val
                        SA.Instr(movMemDisp32Reg Reg.RCX 8 Reg.RDX)
                        SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                    ]
                | s when s.StartsWith("field_set_") ->
                    let idx = int (s.Substring(10))
                    let loadObj = loadAtom ctx args.[0]
                    let loadVal = loadAtom ctx args.[1]
                    freeAtoms ctx args
                    SA.seqList [
                        loadVal
                        SA.Instr(X64.push Reg.RAX)
                        loadObj
                        SA.Instr(X64.movRegReg Reg.RCX Reg.RAX) // RCX = obj
                        SA.Instr(X64.pop Reg.RDX)               // RDX = val
                        SA.Instr(movMemDisp32Reg Reg.RCX (8 + idx * arch.SlotBytes) Reg.RDX)
                        SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                    ]
                | "array_create" ->
                    // array_create(size, initVal): allocate array, fill with initVal
                    let spillCode = spillCallerSaveRegs ctx
                    let sizeAtom = args.[0]
                    let initAtom = args.[1]
                    let fillLabel = freshLabel "fill"
                    let fillBody = freshLabel "fillb"
                    let fillDone = freshLabel "filld"
                    match sizeAtom with
                    | Low.Lit(Fsc.LIR.LInt n) ->
                        // Static size path (size known at compile time)
                        let numElems = int n
                        let slotCount = 1 + numElems
                        let totalSize = 8 + slotCount * arch.SlotBytes
                        let pointerSlots = Array.create slotCount false
                        let typeId = ctx.TypeDescs.Register(pointerSlots)
                        let headerImm = encodeHeader ObjKind.Array 0 slotCount typeId
                        let loadInit = loadAtom ctx initAtom
                        freeAtoms ctx args
                        let sizeCheck =
                            if totalSize > 65536 || numElems < 0 then
                                SA.seqList [
                                    SA.Instr(X64.movImm64 Reg.RAX (uint64 (int64 totalSize)))
                                    genTooLargeCheck Reg.RAX
                                ]
                            else SA.Nil
                        SA.seqList [
                            spillCode
                            sizeCheck
                            loadInit
                            SA.Instr(X64.push Reg.RAX)  // save initVal across alloc
                            genBumpAllocPP ctx 1 totalSize headerImm (fun () ->
                                SA.seqList [
                                    SA.Instr(X64.movImm64 Reg.RAX (uint64 numElems))
                                    SA.Instr(movMemDisp32Reg Reg.RCX 8 Reg.RAX)
                                    SA.Instr(X64.pop Reg.RDX) // initVal
                                    SA.Instr(X64.movRegReg Reg.RDI Reg.RCX)
                                    SA.Instr(X64.addImm32 Reg.RDI 16)
                                    SA.Instr(X64.movRegReg Reg.RSI Reg.RCX)
                                    SA.Instr(X64.addImm32 Reg.RSI (16 + numElems * 8))
                                    SA.LabelBlock [
                                        (fillLabel, SA.seqList [
                                            SA.Instr(X64.cmpRegReg Reg.RDI Reg.RSI)
                                            SA.Br(BI.CBelow(Reg.RDI, Reg.RSI), fillBody, fillDone)
                                        ])
                                        (fillBody, SA.seqList [
                                            SA.Instr(movMemReg Reg.RDI Reg.RDX)
                                            SA.Instr(X64.addImm32 Reg.RDI 8)
                                            SA.Goto fillLabel
                                        ])
                                        (fillDone, SA.Nil)
                                    ]
                                ])
                            SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
                        ]
                    | _ ->
                        // Dynamic size path (size is a VReg)
                        let pointerSlots = [| false |]
                        let typeId = ctx.TypeDescs.Register(pointerSlots)
                        // headerBase = kind=Array | typeId<<40; slotCount filled at runtime
                        let headerBase = int64 (int ObjKind.Array) ||| (int64 typeId <<< 40)
                        let loadInit = loadAtom ctx initAtom
                        let loadSize = loadAtomTo ctx sizeAtom Reg.RDX
                        freeAtoms ctx args
                        let allocLabel = freshLabel "dynalloc"
                        let gcLabel = freshLabel "dyngc"
                        let okLabel = freshLabel "dynok"
                        let satChk = freshLabel "satc"
                        let satSet = freshLabel "sats"
                        let satDone = freshLabel "satd"
                        // Record stack map for dynamic alloc GC safepoint
                        // Use sentinel values for InReg entries; patched after frame size is known
                        let dynFrameSlots =
                            [| for kvp in ctx.VRegLoc do
                                match ctx.VRegIsPtr.TryGetValue(kvp.Key) with
                                | true, true ->
                                    match kvp.Value with
                                    // x64: initVal, numElems, totalSize are pushed before the saved registers
                                    | InReg reg -> yield (if arch.Is64 then gcRegSentinelPP 3 reg else gcRegSentinel reg)
                                    | OnStack offset -> yield offset
                                | _ -> ()
                               if arch.Is64 then yield gcPrePushSentinel 3 1 |]   // initVal
                        let dynSafepointId = ctx.SafepointCount
                        for offset in dynFrameSlots do
                            if offset > -1_000_000 then ctx.AllPointerSlots.Add(offset) |> ignore
                        ctx.StackMaps.Add({ CodeOffset = 0; FrameSlots = dynFrameSlots })
                        ctx.SafepointCount <- dynSafepointId + 1
                        let dynGcCall (tortureBit: int) = SA.seqList [
                            // Save registers + totalSize (8 pushes = 64 bytes, 16-byte aligned)
                            SA.Instr(X64.push Reg.RDX) // save totalSize
                            SA.Instr(X64.push Reg.R8)
                            SA.Instr(X64.push Reg.R9)
                            SA.Instr(X64.push Reg.R10)
                            SA.Instr(X64.push Reg.R11)
                            SA.Instr(X64.push Reg.RSI)
                            SA.Instr(X64.push Reg.RDI)
                            SA.Instr(X64.push Reg.RBX)
                            SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
                            SA.Instr(X64.movImm64 Reg.RDI (uint64 (dynSafepointId + tortureBit)))
                            SA.Instr(X64.movRegReg Reg.RSI Reg.RBP)
                            SA.Instr(movRegMemDisp32 Reg.RAX arch.RegCtx Ctx.CtxOff.GcTrampoline)
                            SA.Instr(X64.callReg Reg.RAX)
                            SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
                            // Restore registers + totalSize
                            SA.Instr(X64.pop Reg.RBX)
                            SA.Instr(X64.pop Reg.RDI)
                            SA.Instr(X64.pop Reg.RSI)
                            SA.Instr(X64.pop Reg.R11)
                            SA.Instr(X64.pop Reg.R10)
                            SA.Instr(X64.pop Reg.R9)
                            SA.Instr(X64.pop Reg.R8)
                            SA.Instr(X64.pop Reg.RDX) // restore totalSize
                        ]
                        SA.seqList [
                            spillCode
                            loadInit
                            SA.Instr(X64.push Reg.RAX)    // stack: [initVal, ...]
                            loadSize                       // RDX = numElems
                            SA.Instr(X64.push Reg.RDX)    // stack: [numElems, initVal, ...]
                            // Compute totalSize in RDX = 16 + numElems * 8
                            SA.Instr(X64.shlImm Reg.RDX 3)    // RDX = numElems * 8
                            SA.Instr(X64.addImm32 Reg.RDX 16) // RDX = totalSize
                            // Larger than a semispace (or negative): trap here
                            // rather than collect-and-retry until OOM
                            genTooLargeCheck Reg.RDX
                            // FSC_GC_TORTURE: collect before every allocation
                            (if gcTorture then tortureGuard (dynGcCall GcTortureBit) else SA.Nil)
                            // Dynamic bump allocation (RDX = totalSize preserved across retry)
                            SA.LabelBlock [
                                (allocLabel, SA.seqList [
                                    SA.Instr(X64.movRegReg Reg.RAX arch.RegAlloc)
                                    SA.Instr(X64.addRegReg Reg.RAX Reg.RDX)
                                    SA.Instr(movRegMemDisp32 Reg.RCX arch.RegCtx Ctx.CtxOff.AllocEnd)
                                    SA.Br(BI.CBelow(Reg.RCX, Reg.RAX), gcLabel, okLabel)
                                ])
                                (gcLabel, SA.seqList [
                                    dynGcCall 0
                                    SA.Goto allocLabel
                                ])
                                (okLabel, SA.seqList [
                                    // RCX = object base, advance R12
                                    SA.Instr(X64.movRegReg Reg.RCX arch.RegAlloc)
                                    SA.Instr(X64.movRegReg arch.RegAlloc Reg.RAX)
                                    // Compute header: pop numElems, compute slotCount<<16 | headerBase
                                    SA.Instr(X64.pop Reg.RAX)     // RAX = numElems
                                    SA.Instr(X64.push Reg.RAX)    // re-push for length write
                                    SA.Instr(X64.addImm32 Reg.RAX 1) // slotCount = 1 + numElems
                                    // Saturate at 0xFFFF (escape: the GC then reads
                                    // the length word); unsaturated it would spill
                                    // into the gcBits/typeId bytes
                                    SA.Instr(X64.movImm64 Reg.RDI 0xFFFFUL)
                                    SA.LabelBlock [
                                        (satChk, SA.Br(BI.CBelow(Reg.RAX, Reg.RDI), satDone, satSet))
                                        (satSet, SA.seqList [SA.Instr(X64.movRegReg Reg.RAX Reg.RDI); SA.Goto satDone])
                                        (satDone, SA.Nil)
                                    ]
                                    SA.Instr(X64.shlImm Reg.RAX 16)   // slotCount << 16
                                    SA.Instr(X64.movImm64 Reg.RDI (uint64 headerBase))
                                    SA.Instr(orRegReg Reg.RAX Reg.RDI)
                                    SA.Instr(movMemReg Reg.RCX Reg.RAX) // write header
                                    // Write length
                                    SA.Instr(X64.pop Reg.RAX)     // numElems
                                    SA.Instr(movMemDisp32Reg Reg.RCX 8 Reg.RAX)
                                    // Fill: RDI = start, RSI = end (R12 = obj + totalSize), RDX = initVal
                                    SA.Instr(X64.pop Reg.RDX)     // initVal
                                    SA.Instr(X64.movRegReg Reg.RDI Reg.RCX)
                                    SA.Instr(X64.addImm32 Reg.RDI 16)
                                    SA.Instr(X64.movRegReg Reg.RSI arch.RegAlloc) // end = new allocPtr
                                    SA.LabelBlock [
                                        (fillLabel, SA.seqList [
                                            SA.Instr(X64.cmpRegReg Reg.RDI Reg.RSI)
                                            SA.Br(BI.CBelow(Reg.RDI, Reg.RSI), fillBody, fillDone)
                                        ])
                                        (fillBody, SA.seqList [
                                            SA.Instr(movMemReg Reg.RDI Reg.RDX)
                                            SA.Instr(X64.addImm32 Reg.RDI 8)
                                            SA.Goto fillLabel
                                        ])
                                        (fillDone, SA.Nil)
                                    ]
                                ])
                            ]
                            SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
                        ]
                | "array_get" ->
                    // array_get(arr, idx): result = [arr + 16 + idx*8]
                    // Use push/pop to avoid register conflicts
                    let loadArr = loadAtom ctx args.[0]
                    let loadIdx = loadAtom ctx args.[1]
                    freeAtoms ctx args
                    SA.seqList [
                        loadArr
                        SA.Instr(X64.push Reg.RAX)  // save arr on stack
                        loadIdx
                        SA.Instr(X64.movRegReg Reg.RCX Reg.RAX) // RCX = idx
                        SA.Instr(X64.pop Reg.RAX)   // RAX = arr
                        SA.Instr(X64.shlImm Reg.RCX (if arch.Is64 then 3 else 2))   // idx * SlotBytes
                        SA.Instr(X64.addRegReg Reg.RCX Reg.RAX)
                        SA.Instr(movRegMemDisp32 Reg.RAX Reg.RCX (8 + arch.SlotBytes))  // header+length
                    ]
                | "array_set" ->
                    // array_set(arr, idx, val): [arr + 16 + idx*8] = val
                    let loadArr = loadAtom ctx args.[0]
                    let loadIdx = loadAtom ctx args.[1]
                    let loadVal = loadAtom ctx args.[2]
                    freeAtoms ctx args
                    SA.seqList [
                        loadVal
                        SA.Instr(X64.push Reg.RAX)  // save val
                        loadArr
                        SA.Instr(X64.push Reg.RAX)  // save arr
                        loadIdx
                        SA.Instr(X64.movRegReg Reg.RCX Reg.RAX) // RCX = idx
                        SA.Instr(X64.pop Reg.RAX)   // RAX = arr
                        SA.Instr(X64.pop Reg.RDX)   // RDX = val
                        SA.Instr(X64.shlImm Reg.RCX (if arch.Is64 then 3 else 2))   // idx * SlotBytes
                        SA.Instr(X64.addRegReg Reg.RCX Reg.RAX)
                        SA.Instr(movMemDisp32Reg Reg.RCX (8 + arch.SlotBytes) Reg.RDX)  // header+length
                        SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                    ]
                | "array_length" ->
                    // array_length(arr): read [arr + 8] (slot 0 = length)
                    let loadArr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadArr; SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX 8)]
                | "array_set_length" ->
                    // array_set_length(arr, newLen): write [arr + 8] = newLen
                    let loadArr = loadAtom ctx args.[0]
                    let loadLen = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [loadArr; loadLen; SA.Instr(movMemDisp32Reg Reg.RAX 8 Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "string_get" ->
                    // string_get(str, idx): read byte at [str + 16 + idx]
                    let loadStr = loadAtom ctx args.[0]
                    let loadIdx = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [
                        loadStr; loadIdx
                        SA.Instr(X64.addImm32 Reg.RAX 16)       // skip header + length
                        SA.Instr(X64.addRegReg Reg.RAX Reg.RCX) // add index
                        SA.Instr(movzxRegMemByte Reg.RAX Reg.RAX) // load byte, zero-extend to 64-bit
                    ]
                | "ptr_read64" ->
                    // mov rax, [rax]  — load 64-bit from address in arg
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr; SA.Instr(movRegMem Reg.RAX Reg.RAX)]
                | "ptr_write64" ->
                    // mov [rax], rcx  — store 64-bit value to address
                    let loadAddr = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    // loadAtom only touches RAX and RCX is never allocated, so no save is needed
                    SA.seqList [loadVal; loadAddr; SA.Instr(movMemReg Reg.RAX Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "sx32" | "sx16" | "sx8" | "zx32" | "zx16" | "zx8" ->
                    // fsc --int32 normalization of a narrow integer value in RAX
                    let loadArg = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    let bytes =
                        match builtinName with
                        | "sx32" -> [| 0x48uy; 0x63uy; 0xC0uy |]          // movsxd rax, eax
                        | "sx16" -> [| 0x48uy; 0x0Fuy; 0xBFuy; 0xC0uy |]  // movsx rax, ax
                        | "sx8" -> [| 0x48uy; 0x0Fuy; 0xBEuy; 0xC0uy |]   // movsx rax, al
                        | "zx32" -> [| 0x89uy; 0xC0uy |]                  // mov eax, eax
                        | "zx16" -> [| 0x0Fuy; 0xB7uy; 0xC0uy |]          // movzx eax, ax
                        | _ -> [| 0x0Fuy; 0xB6uy; 0xC0uy |]               // movzx eax, al
                    SA.seqList [loadArg; SA.Instr bytes]
                | "ptr_read8" ->
                    // movzx rax, byte [rax]  — load byte, zero-extend
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr; SA.Instr(movzxRegMemByte Reg.RAX Reg.RAX)]
                | "ptr_write8" ->
                    // mov byte [rax], cl  — store byte
                    let loadAddr = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    // loadAtom only touches RAX and RCX is never allocated, so no save is needed
                    SA.seqList [loadVal; loadAddr; SA.Instr(movMemReg8 Reg.RAX Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "ptr_read16" ->
                    // movzx rax, word [rax] — load 16-bit, zero-extend to 64-bit
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr; SA.Instr(movzxRegMemWord Reg.RAX Reg.RAX)]
                | "ptr_write16" ->
                    // mov word [rax], cx — store 16-bit
                    let loadAddr = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    // loadAtom only touches RAX and RCX is never allocated, so no save is needed
                    SA.seqList [loadVal; loadAddr; SA.Instr(movMemReg16 Reg.RAX Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "ptr_read32" ->
                    // mov eax, [rax] — load 32-bit, zero-extends to 64-bit automatically
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr; SA.Instr(movReg32Mem Reg.RAX Reg.RAX)]
                | "ptr_read32_off" ->
                    // ptr_read32_off(base, offset): mov eax, dword [base + offset]
                    let loadBase = loadAtom ctx args.[0]
                    let loadOff = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [
                        loadBase
                        loadOff
                        SA.Instr(X64.addRegReg Reg.RAX Reg.RCX)
                        SA.Instr(movReg32Mem Reg.RAX Reg.RAX)
                    ]
                | "ptr_read32_idx" ->
                    // ptr_read32_idx(base, offset, index, scale): mov eax, dword [base + offset + index * scale]
                    let loadBase = loadAtom ctx args.[0]
                    let loadOff = loadAtomTo ctx args.[1] Reg.RCX
                    let loadIndex = loadAtomTo ctx args.[2] Reg.RDX
                    let loadScale = loadAtomTo ctx args.[3] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [
                        loadBase
                        SA.Instr(X64.push Reg.RAX)
                        loadIndex
                        loadScale
                        SA.Instr(imulRegReg Reg.RDX Reg.RCX)
                        loadOff
                        SA.Instr(X64.addRegReg Reg.RDX Reg.RCX)
                        SA.Instr(X64.pop Reg.RAX)
                        SA.Instr(X64.addRegReg Reg.RAX Reg.RDX)
                        SA.Instr(movReg32Mem Reg.RAX Reg.RAX)
                    ]
                | "ptr_write32" ->
                    // mov [rax], ecx — store 32-bit
                    let loadAddr = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    // loadAtom only touches RAX and RCX is never allocated, so no save is needed
                    SA.seqList [loadVal; loadAddr; SA.Instr(movMemReg32 Reg.RAX Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "ptr_write32_off" ->
                    // ptr_write32_off(base, offset, value): mov dword [base + offset], value
                    let loadBase = loadAtom ctx args.[0]
                    let loadOff = loadAtomTo ctx args.[1] Reg.RCX
                    let loadVal = loadAtomTo ctx args.[2] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [
                        loadBase
                        loadOff
                        SA.Instr(X64.addRegReg Reg.RAX Reg.RCX)
                        SA.Instr(X64.push Reg.RAX)
                        loadVal
                        SA.Instr(X64.pop Reg.RAX)
                        SA.Instr(movMemReg32 Reg.RAX Reg.RCX)
                        SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                    ]
                | "ptr_write32_idx" ->
                    // ptr_write32_idx(base, offset, index, scale, value): mov dword [base + offset + index * scale], value
                    let loadBase = loadAtom ctx args.[0]
                    let loadOff = loadAtomTo ctx args.[1] Reg.RCX
                    let loadIndex = loadAtomTo ctx args.[2] Reg.RDX
                    let loadScale = loadAtomTo ctx args.[3] Reg.RCX
                    let loadVal = loadAtomTo ctx args.[4] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [
                        loadBase
                        SA.Instr(X64.push Reg.RAX)
                        loadIndex
                        loadScale
                        SA.Instr(imulRegReg Reg.RDX Reg.RCX)
                        loadOff
                        SA.Instr(X64.addRegReg Reg.RDX Reg.RCX)
                        SA.Instr(X64.pop Reg.RAX)
                        SA.Instr(X64.addRegReg Reg.RAX Reg.RDX)
                        SA.Instr(X64.push Reg.RAX)
                        loadVal
                        SA.Instr(X64.pop Reg.RAX)
                        SA.Instr(movMemReg32 Reg.RAX Reg.RCX)
                        SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                    ]
                | "port_in8" ->
                    // mov dx, arg; in al, dx; movzx rax, al
                    let loadPort = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadPort; SA.Instr(X64.movRegReg Reg.RDX Reg.RAX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX); SA.Instr(inAlDx()); SA.Instr(movzxRegByte Reg.RAX Reg.RAX)]
                | "port_out8" ->
                    // mov dx, port; mov al, value; out dx, al
                    let loadPort = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX); loadPort; SA.Instr(X64.movRegReg Reg.RDX Reg.RAX); SA.Instr(X64.pop Reg.RAX); SA.Instr(outDxAl()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "port_in16" ->
                    let loadPort = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadPort; SA.Instr(X64.movRegReg Reg.RDX Reg.RAX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX); SA.Instr(inAxDx())]
                | "port_out16" ->
                    let loadPort = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX); loadPort; SA.Instr(X64.movRegReg Reg.RDX Reg.RAX); SA.Instr(X64.pop Reg.RAX); SA.Instr(outDxAx()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "port_in32" ->
                    let loadPort = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadPort; SA.Instr(X64.movRegReg Reg.RDX Reg.RAX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX); SA.Instr(inEaxDx())]
                | "port_out32" ->
                    let loadPort = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX); loadPort; SA.Instr(X64.movRegReg Reg.RDX Reg.RAX); SA.Instr(X64.pop Reg.RAX); SA.Instr(outDxEax()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_hlt" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(hlt()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_ud2" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(ud2()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_sti" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(sti()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_cli" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(cli()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_pause" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(pause()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_mfence" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(mfence()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_sfence" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(sfence()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_wbinvd" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(wbinvd()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_clflush" | "cpu_clflushopt" ->
                    // Flush the cache line containing the address in RAX.
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    let op = if builtinName = "cpu_clflush" then clflushRax() else clflushoptRax()
                    SA.seqList [loadAddr; SA.Instr(op); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_rdtsc" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(rdtsc()); SA.Instr(shlRegImm8 Reg.RDX 32uy); SA.Instr(orRegReg Reg.RAX Reg.RDX)]
                | "cpu_read_rsp" ->
                    freeAtoms ctx args
                    SA.Instr(X64.movRegReg Reg.RAX Reg.RSP)
                | "mem_copy_words" ->
                    // mem_copy_words(dst, src, nWords): rep movsq (movsd on x86).
                    // RDI/RSI may hold live VRegs, so they are saved around it.
                    let ld = loadAtomTo ctx args.[0] Reg.RAX
                    let ls = loadAtomTo ctx args.[1] Reg.RDX
                    let ln = loadAtomTo ctx args.[2] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [
                        ld; ls; ln
                        SA.Instr(X64.push Reg.RSI)
                        SA.Instr(X64.push Reg.RDI)
                        SA.Instr(X64.movRegReg Reg.RDI Reg.RAX)
                        SA.Instr(X64.movRegReg Reg.RSI Reg.RDX)
                        SA.Instr(if arch.Is64 then [| 0xF3uy; 0x48uy; 0xA5uy |] else [| 0xF3uy; 0xA5uy |])
                        SA.Instr(X64.pop Reg.RDI)
                        SA.Instr(X64.pop Reg.RSI)
                        SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                    ]
                | "ctx_self_addr" ->
                    freeAtoms ctx args
                    SA.Instr(X64.movRegReg Reg.RAX arch.RegCtx)
                | "cpu_read_cs" ->
                    freeAtoms ctx args
                    SA.Instr(readCS())
                | "cpu_lidt" ->
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr; SA.Instr(lidt()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_lgdt" ->
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr; SA.Instr(lgdt()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_ltr" ->
                    let loadSel = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadSel; SA.Instr(ltr()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_swapgs" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(swapgs()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_xchg64" ->
                    // args: [addr, value] → XCHG [addr], value → old value in RAX
                    let loadAddr = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX);  // save value
                                loadAddr; SA.Instr(X64.movRegReg Reg.RCX Reg.RAX);  // RCX = addr
                                SA.Instr(X64.pop Reg.RAX);  // RAX = value
                                SA.Instr(xchgRcxMemRax())]  // XCHG [RCX], RAX → old in RAX
                | "cpu_cmpxchg64" ->
                    // args: [addr, expected, desired] -> lock cmpxchg [rdx], rcx;
                    // RAX = old value (= expected on success). RDX/RCX are scratch.
                    if not arch.Is64 then failwith "cpuCmpxchg64: x64 only"
                    let loadAddr = loadAtom ctx args.[0]
                    let loadExp = loadAtom ctx args.[1]
                    let loadDes = loadAtom ctx args.[2]
                    freeAtoms ctx args
                    SA.seqList [loadDes; SA.Instr(X64.push Reg.RAX)
                                loadExp; SA.Instr(X64.push Reg.RAX)
                                loadAddr; SA.Instr(X64.movRegReg Reg.RDX Reg.RAX)
                                SA.Instr(X64.pop Reg.RAX); SA.Instr(X64.pop Reg.RCX)
                                SA.Instr [| 0xF0uy; 0x48uy; 0x0Fuy; 0xB1uy; 0x0Auy |]]  // lock cmpxchg [rdx], rcx
                | "cpu_read_flags" ->
                    // pushfq; pop rax
                    freeAtoms ctx args
                    SA.Instr [| 0x9Cuy; 0x58uy |]
                | "cpu_read_cr3" ->
                    freeAtoms ctx args
                    SA.Instr(readCR3())
                | "cpu_write_cr3" ->
                    let loadVal = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(writeCR3()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "process_switch" ->
                    let spillCode = spillCallerSaveRegs ctx
                    let switchLabel = freshLabel "pswitch"
                    let resumeLabel = freshLabel "presume"
                    let loadNewCtx = loadAtom ctx args.[2]
                    let loadLoadArea = loadAtomTo ctx args.[1] Reg.RCX
                    let loadSaveArea = loadAtomTo ctx args.[0] Reg.RDX
                    freeAtoms ctx args
                    SA.LabelBlock [
                        (switchLabel, SA.seqList [
                            spillCode
                            // Sync alloc ptr back to context before switching away
                            SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
                            // Load args: RAX=newCtx, RCX=loadArea, RDX=saveArea
                            loadNewCtx
                            SA.Instr(X64.push Reg.RAX)       // save newCtx on stack temporarily
                            loadLoadArea                       // RCX = loadArea
                            SA.Instr(X64.push Reg.RCX)       // save loadArea
                            loadSaveArea                       // RDX = saveArea
                            // RDX=saveArea now. Pop loadArea->R13, newCtx->R15
                            SA.Instr(X64.pop Reg.R13)         // R13 = loadArea
                            SA.Instr(X64.pop Reg.R15)         // R15 = newCtx
                            // Push R13, R15 for callee-save preservation, then resume addr
                            SA.Instr(X64.push Reg.R13)        // save R13 on stack
                            SA.Instr(X64.push Reg.R15)        // save R15 on stack
                            SA.LeaLabel(Reg.RCX, resumeLabel)
                            SA.Instr(X64.push Reg.RCX)        // resume addr on top
                            // SAVE to [RDX]: RSP, RBP, RBX
                            SA.Instr(movMemDisp32Reg Reg.RDX 0 Reg.RSP)
                            SA.Instr(movMemDisp32Reg Reg.RDX 8 Reg.RBP)
                            SA.Instr(movMemDisp32Reg Reg.RDX 16 Reg.RBX)
                            // LOAD from [R13]: RSP, RBP, RBX
                            SA.Instr(movRegMemDisp32 Reg.RSP Reg.R13 0)
                            SA.Instr(movRegMemDisp32 Reg.RBP Reg.R13 8)
                            SA.Instr(movRegMemDisp32 Reg.RBX Reg.R13 16)
                            // Set R14 = newCtx, reload R12 = AllocPtr
                            SA.Instr(X64.movRegReg arch.RegCtx Reg.R15)
                            SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
                            // ret -> pops return address from NEW stack
                            SA.Ret
                        ])
                        (resumeLabel, SA.seqList [
                            // Resumed: pop saved R15, R13, then return unit
                            SA.Instr(X64.pop Reg.R15)
                            SA.Instr(X64.pop Reg.R13)
                            SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                        ])
                    ]
                | "obj_addr" ->
                    // Identity — just load the argument (heap pointer) into RAX
                    let loadArg = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    loadArg
                | "ctx_read64" ->
                    // mov rax, [r14 + offset]  — offset from immediate in first arg
                    match args.[0] with
                    | Low.Lit(LIR.LInt offset) ->
                        freeAtoms ctx args
                        SA.Instr(movRegMemDisp32 Reg.RAX arch.RegCtx (int offset))
                    | _ ->
                        // Dynamic offset: load offset to RAX, add R14, deref
                        let loadOff = loadAtom ctx args.[0]
                        freeAtoms ctx args
                        SA.seqList [loadOff; SA.Instr(X64.addRegReg Reg.RAX arch.RegCtx); SA.Instr(movRegMem Reg.RAX Reg.RAX)]
                | "ctx_write64" ->
                    // mov [r14 + offset], rcx  — offset from immediate in first arg
                    // When writing to AllocPtr (offset 0), also update R12
                    match args.[0] with
                    | Low.Lit(LIR.LInt offset) ->
                        let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                        freeAtoms ctx args
                        let writeInstr = SA.Instr(movMemDisp32Reg arch.RegCtx (int offset) Reg.RCX)
                        if int offset = Ctx.CtxOff.AllocPtr then
                            SA.seqList [loadVal; writeInstr; SA.Instr(X64.movRegReg arch.RegAlloc Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                        else
                            SA.seqList [loadVal; writeInstr; SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                    | _ ->
                        let loadOff = loadAtom ctx args.[0]
                        let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                        freeAtoms ctx args
                        SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX); loadOff; SA.Instr(X64.addRegReg Reg.RAX arch.RegCtx); SA.Instr(X64.pop Reg.RCX); SA.Instr(movMemReg Reg.RAX Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "reload_alloc_ptr" ->
                    // Reload R12 from context[AllocPtr] — used by native GC after updating AllocPtr
                    SA.seqList [SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "call_closure0" | "call_raw0" ->
                    // Invoke a unit -> unit closure from a raw pointer.
                    // call_raw0: same call, but RAX (the callee's return value)
                    // is kept as the result, so raw-code stubs can return ints.
                    let retKeep = (builtinName = "call_raw0")
                    let ret = if retKeep then SA.Nil else SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                    let spillCode = spillCallerSaveRegs ctx
                    let loadClosure = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    if arch.Is64 then
                        SA.seqList [
                            spillCode
                            loadClosure
                            SA.Instr(X64.movRegReg Reg.RDI Reg.RAX)               // RDI = closure (first arg)
                            SA.Instr(movRegMemDisp32 Reg.R11 Reg.RDI 8)           // R11 = funcPtr from closure[1]
                            SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc) // sync alloc ptr
                            SA.Instr(callReg Reg.R11)
                            SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr) // reload alloc ptr
                            ret                                                    // unit (0) unless call_raw0
                        ]
                    else
                        // x86 cdecl: env on the stack, funcPtr via EAX (RDI=alloc
                        // ptr and R11 don't exist here — the old code crashed).
                        SA.seqList [
                            spillCode
                            loadClosure
                            SA.Instr(X64.push Reg.RAX)                            // closure = env (1st param)
                            SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX 8)           // EAX = funcPtr
                            SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
                            SA.Instr(callReg Reg.RAX)
                            SA.Instr(X64.addImm32 Reg.RSP 4)
                            SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
                            ret
                        ]
                | "call_closure1" ->
                    // call_closure1(closurePtr, arg): invoke a 1-arg closure
                    // given its raw pointer. Used to call render/tick callbacks
                    // from the cold WndProc path (which can't carry box params).
                    let spillCode = spillCallerSaveRegs ctx
                    let code =
                        if arch.Is64 then
                            let loadClo = loadAtomTo ctx args.[0] Reg.RDI
                            let loadArg = loadAtomTo ctx args.[1] Reg.RSI
                            freeAtoms ctx args
                            SA.seqList [
                                spillCode; loadClo; loadArg
                                SA.Instr(movRegMemDisp32 Reg.R11 Reg.RDI 8)
                                SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
                                SA.Instr(callReg Reg.R11)
                                SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
                            ]
                        else
                            let loadArg = loadAtom ctx args.[1]
                            let loadClo = loadAtom ctx args.[0]
                            freeAtoms ctx args
                            SA.seqList [
                                spillCode
                                loadArg
                                SA.Instr(X64.push Reg.RAX)                    // arg (2nd param)
                                loadClo
                                SA.Instr(X64.push Reg.RAX)                    // closure = env (1st param)
                                SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX 8)   // EAX = funcPtr
                                SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
                                SA.Instr(callReg Reg.RAX)
                                SA.Instr(X64.addImm32 Reg.RSP 8)
                                SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
                            ]
                    code
                | "float_to_int" ->
                    // CVTTSD2SI: truncate double to int64
                    let loadVal = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(movqXmmReg Xmm.Xmm0 Reg.RAX); SA.Instr(cvttsd2siRegXmm Reg.RAX Xmm.Xmm0)]
                | "int_to_float" ->
                    // CVTSI2SD: convert int64 to double
                    let loadVal = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(cvtsi2sdXmmReg Xmm.Xmm0 Reg.RAX); SA.Instr(movqRegXmm Reg.RAX Xmm.Xmm0)]
                // --- Control register instructions ---
                | "cpu_read_cr0" ->
                    freeAtoms ctx args
                    SA.Instr(readCR0())
                | "cpu_write_cr0" ->
                    let loadVal = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(writeCR0()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_read_cr4" ->
                    freeAtoms ctx args
                    SA.Instr(readCR4())
                | "cpu_write_cr4" ->
                    let loadVal = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(writeCR4()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                // --- MSR instructions ---
                | "cpu_read_msr" ->
                    // RDMSR: ECX=msr → EDX:EAX; combine into RAX
                    let loadMsr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadMsr;
                                SA.Instr(X64.movRegReg Reg.RCX Reg.RAX);  // ECX = MSR number
                                SA.Instr(rdmsr());                         // EDX:EAX = result
                                SA.Instr(shlRegImm8 Reg.RDX 32uy);        // RDX <<= 32
                                SA.Instr(orRegReg Reg.RAX Reg.RDX)]       // RAX |= RDX
                | "cpu_write_msr" ->
                    // WRMSR: ECX=msr, EDX:EAX=value
                    let loadMsr = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX);      // save value
                                loadMsr; SA.Instr(X64.movRegReg Reg.RCX Reg.RAX);  // RCX = MSR
                                SA.Instr(X64.pop Reg.RAX);                // RAX = value
                                SA.Instr(X64.movRegReg Reg.RDX Reg.RAX); // RDX = value
                                SA.Instr(shrRegImm8 Reg.RDX 32uy);       // RDX = high 32
                                SA.Instr(wrmsr());                         // write MSR
                                SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                // --- CPUID ---
                | "cpu_cpuid" ->
                    // CPUID: EAX=leaf → returns ECX (for VMX feature check)
                    // CPUID clobbers EAX, EBX, ECX, EDX — must save RBX (callee-saved)
                    let loadLeaf = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadLeaf;
                                SA.Instr(X64.push Reg.RBX);               // save RBX
                                SA.Instr(X64.xorRegReg Reg.RCX Reg.RCX);  // ECX=0 subleaf
                                SA.Instr(cpuid());
                                SA.Instr(X64.movRegReg Reg.RAX Reg.RCX);  // return ECX
                                SA.Instr(X64.pop Reg.RBX)]                // restore RBX
                // --- VMX instructions ---
                | "cpu_vmxon" ->
                    // VMXON [addr]: addr points to VMXON region physical address
                    // We need to pass the address of a memory location containing the physical addr
                    // Since our OS runs identity-mapped, addr IS the physical addr
                    // VMXON takes [m64] operand — we push addr on stack and use [RSP]
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr;
                                SA.Instr(X64.push Reg.RAX);               // [RSP] = addr
                                SA.Instr(X64.movRegReg Reg.RAX Reg.RSP);  // RAX = RSP
                                SA.Instr(vmxon());                         // VMXON [RAX]
                                SA.Instr(X64.pop Reg.RCX);                // restore stack
                                SA.Instr(vmxStatusToRax)]             // 0 = ok, 1 = fail
                | "cpu_vmptrld" ->
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr;
                                SA.Instr(X64.push Reg.RAX);
                                SA.Instr(X64.movRegReg Reg.RAX Reg.RSP);
                                SA.Instr(vmptrld());
                                SA.Instr(X64.pop Reg.RCX);
                                SA.Instr(vmxStatusToRax)]
                | "cpu_vmclear" ->
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr;
                                SA.Instr(X64.push Reg.RAX);
                                SA.Instr(X64.movRegReg Reg.RAX Reg.RSP);
                                SA.Instr(vmclear());
                                SA.Instr(X64.pop Reg.RCX);
                                SA.Instr(vmxStatusToRax)]
                | "cpu_vmwrite" ->
                    // VMWRITE: field in RCX, value in RAX → VMWRITE RCX, RAX
                    // 0F 79 C1 = VMWRITE r64(reg=RAX: field), r/m64(rm=RCX: value)
                    let loadField = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX);      // save value
                                loadField;                                 // RAX = field
                                SA.Instr(X64.pop Reg.RCX);                // RCX = value
                                SA.Instr(vmwrite());                       // VMWRITE RAX(field) <- RCX
                                SA.Instr(vmxStatusToRax)]
                | "cpu_vmread" ->
                    // VMREAD: field in RCX → result in RAX via VMREAD RAX, RCX
                    let loadField = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadField;
                                SA.Instr(X64.movRegReg Reg.RCX Reg.RAX);  // RCX = field
                                SA.Instr(vmread())]                        // VMREAD RAX, RCX
                | "cpu_vmlaunch" ->
                    freeAtoms ctx args
                    // VMLAUNCH: CF/ZF set on failure
                    SA.seqList [SA.Instr(vmlaunch());
                                // If we get here, launch failed (success doesn't return)
                                SA.Instr(X64.movImm32 Reg.RAX 1u)]        // return 1 = failure
                | "cpu_vmresume" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(vmresume());
                                SA.Instr(X64.movImm32 Reg.RAX 1u)]
                | "cpu_invept" ->
                    // INVEPT type, [desc]: type in RAX, desc addr in RCX
                    let loadType = loadAtom ctx args.[0]
                    let loadDesc = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [loadDesc; SA.Instr(X64.push Reg.RCX);
                                loadType;
                                SA.Instr(X64.pop Reg.RCX);                // RCX = desc addr
                                SA.Instr(invept());
                                SA.Instr(vmxStatusToRax)]
                // --- AMD SVM instructions ---
                | "cpu_vmrun" ->
                    // Full VMRUN cycle with guest GPR save/restore
                    // Save area pointer at phys 0xE00, layout: [0]=RAX,[8]=RCX,...[120]=R15
                    // Before VMRUN: load guest GPRs from save area
                    // Load guest RSI before VMRUN, save all GPRs after
                    // The guest clobbers every caller-save register: spill
                    // live values first (callee-saved ones are pushed below).
                    let spillCode = spillCallerSaveRegs ctx
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [
                        spillCode
                        // Save host callee-saved regs
                        SA.Instr(X64.push Reg.RBX)
                        SA.Instr(X64.push Reg.RBP)
                        SA.Instr(X64.push arch.RegAlloc)
                        SA.Instr(X64.push Reg.R13)
                        SA.Instr(X64.push arch.RegCtx)
                        SA.Instr(X64.push Reg.R15)
                        // Load guest RSI from save area (for boot_params on first entry)
                        loadAddr
                        SA.Instr(X64.push Reg.RAX)                       // save VMCB addr
                        SA.Instr(movabsLoadRax 0xE00L)                   // RAX = &save_area
                        SA.Instr(movRegMemDisp8 Reg.RSI Reg.RAX 48y)    // RSI = guest RSI
                        SA.Instr(movRegMemDisp8 Reg.RDI Reg.RAX 56y)    // RDI = guest RDI
                        SA.Instr(X64.pop Reg.RAX)                        // restore VMCB addr
                        // --- VMRUN ---
                        SA.Instr(vmrun())
                        // --- #VMEXIT: save guest GPRs ---
                        SA.Instr(X64.push Reg.RAX)                      // save VMCB addr
                        SA.Instr(movabsLoadRax 0xE00L)                  // RAX = &save_area
                        SA.Instr(movMemDisp8Reg Reg.RAX 8y Reg.RCX)
                        SA.Instr(movMemDisp8Reg Reg.RAX 16y Reg.RDX)
                        SA.Instr(movMemDisp8Reg Reg.RAX 24y Reg.RBX)
                        SA.Instr(movMemDisp8Reg Reg.RAX 40y Reg.RBP)
                        SA.Instr(movMemDisp8Reg Reg.RAX 48y Reg.RSI)
                        SA.Instr(movMemDisp8Reg Reg.RAX 56y Reg.RDI)
                        SA.Instr(movMemDisp32Reg Reg.RAX 64 Reg.R8)
                        SA.Instr(movMemDisp32Reg Reg.RAX 72 Reg.R9)
                        SA.Instr(movMemDisp32Reg Reg.RAX 80 Reg.R10)
                        SA.Instr(movMemDisp32Reg Reg.RAX 88 Reg.R11)
                        SA.Instr(movMemDisp32Reg Reg.RAX 96 arch.RegAlloc)
                        SA.Instr(movMemDisp32Reg Reg.RAX 104 Reg.R13)
                        SA.Instr(movMemDisp32Reg Reg.RAX 112 arch.RegCtx)
                        SA.Instr(movMemDisp32Reg Reg.RAX 120 Reg.R15)
                        SA.Instr(X64.pop Reg.RAX)                       // restore VMCB addr
                        // Restore host callee-saved regs
                        SA.Instr(X64.pop Reg.R15)
                        SA.Instr(X64.pop arch.RegCtx)
                        SA.Instr(X64.pop Reg.R13)
                        SA.Instr(X64.pop arch.RegAlloc)
                        SA.Instr(X64.pop Reg.RBP)
                        SA.Instr(X64.pop Reg.RBX)
                        SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                    ]
                | "cpu_vmrun_regs" ->
                    // As cpu_vmrun, but the guest GPR save area is an argument
                    // (kept at [RSP] across VMRUN) instead of [0xE00].
                    // The guest clobbers every caller-save register: spill.
                    let spillCode = spillCallerSaveRegs ctx
                    let loadSave = loadAtom ctx args.[1]
                    let loadVmcb = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [
                        spillCode
                        SA.Instr(X64.push Reg.RBX)
                        SA.Instr(X64.push Reg.RBP)
                        SA.Instr(X64.push arch.RegAlloc)
                        SA.Instr(X64.push Reg.R13)
                        SA.Instr(X64.push arch.RegCtx)
                        SA.Instr(X64.push Reg.R15)
                        loadSave
                        SA.Instr(X64.push Reg.RAX)                       // [rsp] = save area
                        loadVmcb                                         // RAX = VMCB (RBP-relative loads still valid)
                        SA.Instr(movRegMemDisp8 Reg.RCX Reg.RSP 0y)
                        // Load all guest GPRs (same layout as the save below;
                        // guest RAX comes from the VMCB). RCX, the base, last.
                        SA.Instr(movRegMemDisp8 Reg.RDX Reg.RCX 16y)
                        SA.Instr(movRegMemDisp8 Reg.RBX Reg.RCX 24y)
                        SA.Instr(movRegMemDisp8 Reg.RBP Reg.RCX 40y)
                        SA.Instr(movRegMemDisp8 Reg.RSI Reg.RCX 48y)
                        SA.Instr(movRegMemDisp8 Reg.RDI Reg.RCX 56y)
                        SA.Instr(movRegMemDisp8 Reg.R8 Reg.RCX 64y)
                        SA.Instr(movRegMemDisp8 Reg.R9 Reg.RCX 72y)
                        SA.Instr(movRegMemDisp8 Reg.R10 Reg.RCX 80y)
                        SA.Instr(movRegMemDisp8 Reg.R11 Reg.RCX 88y)
                        SA.Instr(movRegMemDisp8 arch.RegAlloc Reg.RCX 96y)
                        SA.Instr(movRegMemDisp8 Reg.R13 Reg.RCX 104y)
                        SA.Instr(movRegMemDisp8 arch.RegCtx Reg.RCX 112y)
                        SA.Instr(movRegMemDisp8 Reg.R15 Reg.RCX 120y)
                        SA.Instr(movRegMemDisp8 Reg.RCX Reg.RCX 8y)
                        SA.Instr(vmrun())
                        SA.Instr(X64.push Reg.RAX)                       // save VMCB addr
                        SA.Instr(movRegMemDisp8 Reg.RAX Reg.RSP 8y)      // RAX = save area
                        SA.Instr(movMemDisp8Reg Reg.RAX 8y Reg.RCX)
                        SA.Instr(movMemDisp8Reg Reg.RAX 16y Reg.RDX)
                        SA.Instr(movMemDisp8Reg Reg.RAX 24y Reg.RBX)
                        SA.Instr(movMemDisp8Reg Reg.RAX 40y Reg.RBP)
                        SA.Instr(movMemDisp8Reg Reg.RAX 48y Reg.RSI)
                        SA.Instr(movMemDisp8Reg Reg.RAX 56y Reg.RDI)
                        SA.Instr(movMemDisp32Reg Reg.RAX 64 Reg.R8)
                        SA.Instr(movMemDisp32Reg Reg.RAX 72 Reg.R9)
                        SA.Instr(movMemDisp32Reg Reg.RAX 80 Reg.R10)
                        SA.Instr(movMemDisp32Reg Reg.RAX 88 Reg.R11)
                        SA.Instr(movMemDisp32Reg Reg.RAX 96 arch.RegAlloc)
                        SA.Instr(movMemDisp32Reg Reg.RAX 104 Reg.R13)
                        SA.Instr(movMemDisp32Reg Reg.RAX 112 arch.RegCtx)
                        SA.Instr(movMemDisp32Reg Reg.RAX 120 Reg.R15)
                        SA.Instr(X64.pop Reg.RAX)                        // VMCB addr
                        SA.Instr(X64.addImm32 Reg.RSP 8)                 // drop save area
                        SA.Instr(X64.pop Reg.R15)
                        SA.Instr(X64.pop arch.RegCtx)
                        SA.Instr(X64.pop Reg.R13)
                        SA.Instr(X64.pop arch.RegAlloc)
                        SA.Instr(X64.pop Reg.RBP)
                        SA.Instr(X64.pop Reg.RBX)
                        SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                    ]
                | "cpu_vmload" ->
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr; SA.Instr(vmload()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_vmsave" ->
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr; SA.Instr(vmsave()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_clgi" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(clgi()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_stgi" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(stgi()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | s when s.StartsWith("win32_call") ->
                    // win32_callN(id, a0..a(N-1)): stdcall an imported function.
                    // The id is the FIRST arg; the rest are pushed right-to-left.
                    // The callee (stdcall) cleans its own args. The id may be a
                    // literal or a register, so dispatch through the contiguous
                    // id->IAT-slot table:  EAX = [table + id*4];  call [EAX].
                    let idAtom = List.head args
                    let callArgs = List.tail args
                    let spill = spillCallerSaveRegs ctx
                    let pushes =
                        callArgs |> List.rev |> List.map (fun a ->
                            SA.seqList [loadAtom ctx a; SA.Instr(X64.push Reg.RAX)]) |> SA.seqList
                    let loadId = loadAtomTo ctx idAtom Reg.RAX
                    freeAtoms ctx args
                    // mov eax, [tableVA + eax*4]   (8B 04 85 disp32)
                    let tableLoad =
                        Array.append [| 0x8Buy; 0x04uy; 0x85uy |] (System.BitConverter.GetBytes(int32 win32IatTableVA))
                    SA.seqList [
                        spill; pushes; loadId
                        SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.AllocPtr arch.RegAlloc)
                        SA.Instr(tableLoad)
                        SA.Instr([| 0xFFuy; 0x10uy |])   // call dword [eax]
                        SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
                    ]
                | "win32_iat_ptr" ->
                    // Read the loader-resolved function pointer from an IAT slot.
                    let idx = match args.[0] with Low.Lit(LIR.LInt n) -> int n | _ -> failwith "win32_iat_ptr: literal id"
                    freeAtoms ctx args
                    let slotVA = win32IatSlotVA idx
                    SA.Instr(Array.append [| 0xA1uy |] (System.BitConverter.GetBytes(int32 slotVA)))  // mov eax, [slotVA]
                | "win32_scratch" ->
                    // Address of the static struct-scratch buffer.
                    freeAtoms ctx args
                    SA.Instr(X64.movImm64 Reg.RAX (uint64 (uint32 win32ScratchVA)))
                | "win32_wndproc_thunk" ->
                    // Address of the WndProc bridge (use as WNDCLASS.lpfnWndProc).
                    freeAtoms ctx args
                    SA.Instr(X64.movImm64 Reg.RAX (uint64 (uint32 win32WndProcThunkVA)))
                | "win32_thread_thunk" ->
                    // Address of the thread-entry bridge (use as CreateThread start).
                    freeAtoms ctx args
                    SA.Instr(X64.movImm64 Reg.RAX (uint64 (uint32 win32ThreadThunkVA)))
                | "gc_slot_bytes" ->
                    // Bytes per heap-object slot on THIS arch (8 on x64, 4 on x86).
                    // Lets the shared GC runtime stride objects correctly per target.
                    freeAtoms ctx args
                    SA.Instr(X64.movImm64 Reg.RAX (uint64 arch.SlotBytes))
                | "win32_heap_used" ->
                    // Bytes allocated so far = live bump pointer - heap base.
                    // No GC on this target, so this only grows; it quantifies how
                    // close a long-running program is to heap exhaustion.
                    freeAtoms ctx args
                    SA.seqList [
                        SA.Instr(X64.movRegReg Reg.RAX arch.RegAlloc)
                        SA.Instr(movRegMemDisp32 Reg.RCX arch.RegCtx Ctx.CtxOff.YoungFromBase)
                        SA.Instr(subRegReg Reg.RAX Reg.RCX)
                    ]
                | _ ->
                    freeAtoms ctx args
                    failwithf "Unknown compiler intrinsic '%s'" builtinName

        let loc = allocate ctx vr
        setPtr ctx vr (isPointerTy retTy)
        trackPtrSlot ctx vr
        let store = storeTo loc
        acc.Add(SA.seqList [code; store])
        current <- body

      // ========================================================================
      // Control flow — these use recursion (bounded by control flow depth)
      // ========================================================================
      | _ ->
        // Terminal or branching node: recurse (bounded depth) and stop loop
        acc.Add(genBranching ctx current)
        iterating <- false
    // End of while loop
    SA.seqList (List.ofSeq acc)

and private genBranching (ctx: AllocCtx) (e: Low.Expr) : SA.S =
    match e with

    | Low.Case(cond, thn, els) ->
        let condLoad = loadAtom ctx cond
        freeAtom ctx cond
        let caseLabel = freshLabel "case"
        let tLabel = freshLabel "then"
        let fLabel = freshLabel "else"
        // Snapshot register state so both branches start from the same state
        let snapFreeRegs = ctx.FreeRegs
        let snapStackOff = ctx.StackOffset
        let snapLoc = System.Collections.Generic.Dictionary<Low.VReg, Location>(ctx.VRegLoc)
        let snapIsPtr = System.Collections.Generic.Dictionary<Low.VReg, bool>(ctx.VRegIsPtr)
        let snapFreeSlots = ctx.FreeSlots
        let thenCode = gen ctx thn
        let thenStackOff = ctx.StackOffset
        // Restore snapshot for else branch
        ctx.FreeRegs <- snapFreeRegs
        // Keep the high-water mark; slots first used by the then-branch are
        // free on entry to the else-branch (same class rules).
        let fresh = [ for kv in ctx.SlotClass do
                        if kv.Key < snapStackOff + 8 && kv.Key > ctx.StackOffset then yield (kv.Key, kv.Value) ]
        ctx.FreeSlots <- snapFreeSlots @ fresh
        ctx.VRegLoc.Clear()
        for kvp in snapLoc do ctx.VRegLoc.[kvp.Key] <- kvp.Value
        ctx.VRegIsPtr.Clear()
        for kvp in snapIsPtr do ctx.VRegIsPtr.[kvp.Key] <- kvp.Value
        let elseCode = gen ctx els
        // Use the deeper stack offset from either branch
        ctx.StackOffset <- min thenStackOff ctx.StackOffset
        SA.LabelBlock [
            (caseLabel, SA.seqList [
                condLoad
                // No explicit TEST here: the CNotZero branch emits its own.
                SA.Br(BI.CNotZero Reg.RAX, tLabel, fLabel)
            ])
            (tLabel, thenCode)
            (fLabel, elseCode)
        ]

    | Low.Return atom ->
        let load = loadAtom ctx atom
        freeAtom ctx atom
        SA.seqList [load; popHandlers ctx None; genReturnEpilogue()]

    | Low.Label(name, body) ->
        // Loop header: its state is exactly the live-in set (VRegLoc was
        // swept to it). A live-in VReg not defined on entry (only possible
        // for values first set inside the loop) gets a location now.
        for vr in labelLive ctx name do
            if not (ctx.VRegLoc.ContainsKey vr) then
                allocate ctx vr |> ignore
                setPtr ctx vr true
        ctx.LabelLocs.[name] <- recordLocs ctx name
        SA.LabelBlock [(name, gen ctx body)]

    | Low.Goto name ->
        let moves =
            match ctx.LabelLocs.TryGetValue(name) with
            | true, target ->
                // A live-in VReg this edge carries but earlier edges did not
                // (undefined on those paths): give it a location here. A
                // brand-new slot if its current one is already a target.
                let live = labelLive ctx name
                let used = System.Collections.Generic.HashSet<Location>(target.Values)
                for kvp in List.ofSeq ctx.VRegLoc do
                    if live.Contains kvp.Key && not (target.ContainsKey kvp.Key) then
                        let loc =
                            if used.Contains kvp.Value then
                                let off = ctx.StackOffset
                                ctx.StackOffset <- ctx.StackOffset - 8
                                let isPtr = staticIsPtr ctx kvp.Key
                                ctx.SlotClass.[off] <- isPtr
                                if isPtr then ctx.AllPointerSlots.Add(off) |> ignore
                                OnStack off
                            else kvp.Value
                        target.[kvp.Key] <- loc
                        used.Add loc |> ignore
                let needsMove = ResizeArray()
                for kvp in target do
                    match ctx.VRegLoc.TryGetValue(kvp.Key) with
                    | true, cur when cur <> kvp.Value -> needsMove.Add((cur, kvp.Value))
                    | _ -> ()
                parallelMoves needsMove
            | _ ->
                // First jump here: the label takes the current locations of
                // its live-in VRegs.
                ctx.LabelLocs.[name] <- recordLocs ctx name
                SA.Nil
        SA.seqList [moves; popHandlers ctx (Some name); SA.Goto name]

    | Low.MultiLabel blocks ->
        let items = ResizeArray<string * SA.S>()
        blocks |> List.iteri (fun i (name, _, body) ->
            if i = 0 then
                if not (ctx.LabelLocs.ContainsKey name) then
                    ctx.LabelLocs.[name] <- recordLocs ctx name
                items.Add((name, gen ctx body))
            else
                // Join block: start from exactly the locations its jumps
                // agreed on, independent of which block was generated last.
                let target =
                    match ctx.LabelLocs.TryGetValue(name) with
                    | true, t -> t
                    | _ ->
                        let t = System.Collections.Generic.Dictionary<Low.VReg, Location>()
                        ctx.LabelLocs.[name] <- t
                        t
                ctx.VRegLoc.Clear()
                ctx.FreeRegs <- arch.AllocatableRegs
                ctx.FreeSlots <- [ for kv in ctx.SlotClass -> (kv.Key, kv.Value) ]
                for kvp in target do
                    ctx.VRegLoc.[kvp.Key] <- kvp.Value
                    match kvp.Value with
                    | InReg r -> ctx.FreeRegs <- ctx.FreeRegs |> List.filter ((<>) r)
                    | OnStack off -> ctx.FreeSlots <- ctx.FreeSlots |> List.filter (fun (o, _) -> o <> off)
                for vr in labelLive ctx name do
                    if not (ctx.VRegLoc.ContainsKey vr) then
                        let loc = allocate ctx vr
                        setPtr ctx vr true
                        target.[vr] <- loc
                items.Add((name, gen ctx body)))
        SA.LabelBlock (List.ofSeq items)

    | Low.LetTry(body, catchVreg, catchBody, inExpr) ->
        // Handler frame (32 bytes): prev handler, catch address, RBP, RSP.
        // StackOffset is the next free 8-byte slot: the frame takes it and
        // the three below, so the frame is [SO-24, SO+8).
        let frameBase = ctx.StackOffset - 24
        ctx.StackOffset <- ctx.StackOffset - 32
        let tryEntryLbl = freshLabel "try_entry"
        let catchLbl = freshLabel "catch"
        let afterLbl = freshLabel "after_catch"
        // Values the catch block needs live in fixed stack slots for the whole
        // body: a throw from a callee arrives with every register clobbered.
        // Liveness keeps them live (never freed, slots never reused) in the
        // body; loop and join labels inside it record these slots.
        let catchNeeds =
            ctx.LiveIn.[box catchBody] |> Set.remove catchVreg
            |> fun st -> match ctx.EnvVreg with Some e -> Set.add e st | None -> st
        let homes = System.Collections.Generic.Dictionary<Low.VReg, int>()
        let toHome = ResizeArray<SA.S>()
        for vr in catchNeeds do
            match ctx.VRegLoc.TryGetValue vr with
            | true, OnStack off -> homes.[vr] <- off
            | true, InReg r ->
                let off = takeSlot ctx (staticIsPtr ctx vr)
                toHome.Add(SA.Instr(movMemDisp32Reg Reg.RBP off r))
                ctx.FreeRegs <- r :: ctx.FreeRegs
                ctx.VRegLoc.[vr] <- OnStack off
                homes.[vr] <- off
            | _ -> ()   // not defined on this path: no value to preserve
        let entryCode = SA.seqList [
            SA.seqList (List.ofSeq toHome)
            SA.Instr(movRegMemDisp32 Reg.RCX arch.RegCtx Ctx.CtxOff.ExnChain)
            SA.Instr(movMemDisp32Reg Reg.RBP (frameBase) Reg.RCX)
            SA.LeaLabel(Reg.RCX, catchLbl)
            SA.Instr(movMemDisp32Reg Reg.RBP (frameBase + 8) Reg.RCX)
            SA.Instr(movMemDisp32Reg Reg.RBP (frameBase + 16) Reg.RBP)
            SA.Instr(movMemDisp32Reg Reg.RBP (frameBase + 24) Reg.RSP)
            SA.Instr(leaRegMemDisp32 Reg.RCX Reg.RBP frameBase)
            SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.ExnChain Reg.RCX)
            (let saved = ctx.TryStack
             ctx.TryStack <- (frameBase, labelsDefinedIn body) :: saved
             let code = gen ctx body          // body ends in goto/return (pops)
             ctx.TryStack <- saved
             code)
        ]
        // Catch entry: exactly the home slots; the Throw already popped the
        // handler. Every other register and slot is free here.
        let catchState () =
            ctx.VRegLoc.Clear()
            ctx.FreeRegs <- arch.AllocatableRegs
            let homeSet = System.Collections.Generic.HashSet<int>(homes.Values)
            ctx.FreeSlots <- [ for kv in ctx.SlotClass do
                                 if not (homeSet.Contains kv.Key) then yield (kv.Key, kv.Value) ]
            for kv in homes do ctx.VRegLoc.[kv.Key] <- OnStack kv.Value
        catchState ()
        let catchLoc = allocate ctx catchVreg
        setPtr ctx catchVreg true
        let catchCode = SA.seqList [
            SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
            SA.Instr(movRegMemDisp32 Reg.RAX arch.RegCtx Ctx.CtxOff.ExnValue)
            storeTo catchLoc
            gen ctx catchBody
        ]
        // Continuation: unreachable in practice (body and catch end in a
        // goto/return); generated from the catch-entry state for safety.
        catchState ()
        let afterCode = gen ctx inExpr
        SA.LabelBlock [
            (tryEntryLbl, entryCode)
            (catchLbl, catchCode)
            (afterLbl, afterCode)
        ]

    | Low.Throw atom ->
        let load = loadAtom ctx atom
        freeAtom ctx atom
        SA.seqList [
            load
            // Store exception value in context
            SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.ExnValue Reg.RAX)
            // Load handler frame from ExnChain
            SA.Instr(movRegMemDisp32 Reg.RCX arch.RegCtx Ctx.CtxOff.ExnChain)
            // Pop handler: [R14+ExnChain] = [frame + 0] (previous handler)
            SA.Instr(movRegMemDisp32 Reg.RDX Reg.RCX 0)
            SA.Instr(movMemDisp32Reg arch.RegCtx Ctx.CtxOff.ExnChain Reg.RDX)
            // Load catch address from [frame + 8]
            SA.Instr(movRegMemDisp32 Reg.RDX Reg.RCX 8)
            // Restore RBP from [frame + 16]
            SA.Instr(movRegMemDisp32 Reg.RBP Reg.RCX 16)
            // Restore RSP from [frame + 24]
            SA.Instr(movRegMemDisp32 Reg.RSP Reg.RCX 24)
            // Restore RBX from the restored frame (internal func saves at [rbp-8])
            SA.Instr(movRegMemDisp32 Reg.RBX Reg.RBP -8)
            // Jump to catch handler
            SA.Instr(jmpReg Reg.RDX)
        ]

    | other -> failwithf "genBranching: unexpected node %A" (other.GetType().Name)

// ============================================================================
// Prologue / epilogue
// ============================================================================

/// Main entry point prologue. On x64 the context arrives in RDI (first SysV
/// arg reg); on x86 it arrives as the first stack argument [EBP+ParamBase].
/// Saves the previous alloc/ctx/rbx, then sets RegCtx and loads RegAlloc.
/// Zero the frame's pointer slots and mark "no call site yet": a slot not
/// yet written must not hold stale stack bytes that look like heap pointers
/// when a collection scans this frame with the whole-function fallback.
/// Clobbers RAX only (argument registers are still live).
let private genFrameInit (ptrSlots: int[]) =
    SA.seqList [
        SA.Instr(movMemDisp8Imm32 Reg.RBP (int8 CallSiteSlot) -1)
        (if ptrSlots.Length = 0 then SA.Nil
         else
            SA.seqList [
                SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
                SA.seqList [ for off in Array.sort ptrSlots -> SA.Instr(movMemDisp32Reg Reg.RBP off Reg.RAX) ]
            ])
    ]

let private genMainPrologue (frameSize: int) = SA.seqList [
    SA.Instr(X64.push Reg.RBP)
    SA.Instr(X64.movRegReg Reg.RBP Reg.RSP)
    SA.Instr(X64.subImm32 Reg.RSP frameSize)
    SA.Instr(movMemDisp32Reg Reg.RBP (saveSlot arch 1) arch.RegAlloc)
    SA.Instr(movMemDisp32Reg Reg.RBP (saveSlot arch 2) arch.RegCtx)
    SA.Instr(movMemDisp32Reg Reg.RBP (saveSlot arch 3) Reg.RBX)
    (if arch.Is64 then SA.Instr(X64.movRegReg arch.RegCtx Reg.RDI)
     else SA.Instr(movRegMemDisp32 arch.RegCtx Reg.RBP arch.ParamBase))
    SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
]

/// Internal function prologue (called from other compiled code)
/// RegCtx already set, saves RBX, loads RegAlloc from context
let private genInternalPrologue (frameSize: int) = SA.seqList [
    SA.Instr(X64.push Reg.RBP)
    SA.Instr(X64.movRegReg Reg.RBP Reg.RSP)
    SA.Instr(X64.subImm32 Reg.RSP frameSize)
    SA.Instr(movMemDisp32Reg Reg.RBP (saveSlot arch 1) Reg.RBX)
    SA.Instr(movRegMemDisp32 arch.RegAlloc arch.RegCtx Ctx.CtxOff.AllocPtr)
]

// ============================================================================
// Entry points
// ============================================================================

/// Compile a single function body to structured assembly
/// funcName: for label naming; paramVregs: VRegs to bind args to
let compileFunction (backend: BI.IBackend) (funcName: string)
                    (e: Low.Expr) (paramVregs: Low.VReg list)
                    (funcIds: System.Collections.Generic.Dictionary<string, int>)
                    (builtinIds: System.Collections.Generic.Dictionary<string, int>)
                    (typeDescs: TypeDescTable) (isMain: bool)
                    (startingSafepointId: int)
                    (sharedStringPool: System.Collections.Generic.Dictionary<string, nativeint> option)
                    : byte[] * RtGc.StackMapEntry[] * int[] * (int * int) list =
    labelCounter <- 0
    isMainFunction <- isMain
    // For closure functions, first param is __env (the closure pointer)
    let envVreg = if isMain then None else match paramVregs with vr :: _ -> Some vr | _ -> None
    let ctx = mkCtx funcName e funcIds builtinIds typeDescs envVreg isMain sharedStringPool
    // Parameters are conservatively pointers; redo with all of them.
    let sp = computeStaticPtr e paramVregs
    ctx.StaticPtr.Clear()
    for kv in sp do ctx.StaticPtr.[kv.Key] <- kv.Value
    ctx.SafepointCount <- startingSafepointId
    // Bind parameter VRegs to argument locations. The first ArgRegs.Length
    // params arrive in registers (x64 SysV); the rest (all of them on x86)
    // arrive on the caller's stack at [RBP + ParamBase + slot*PushSize].
    let argRegs = arch.ArgRegs
    let paramBinds =
        paramVregs |> List.mapi (fun i vr ->
            if i < argRegs.Length then
                let loc = allocate ctx vr
                setPtr ctx vr (true) // conservative
                match loc with
                | InReg reg -> SA.Instr(X64.movRegReg reg argRegs.[i])
                | OnStack offset ->
                    ctx.AllPointerSlots.Add(offset) |> ignore
                    SA.Instr(movMemDisp32Reg Reg.RBP offset argRegs.[i])
            else
                // Stack arg from caller's frame
                let srcOffset = arch.ParamBase + (i - argRegs.Length) * arch.PushSize
                let loc = allocate ctx vr
                setPtr ctx vr (true) // conservative
                match loc with
                | InReg reg -> SA.Instr(movRegMemDisp32 reg Reg.RBP srcOffset)
                | OnStack offset ->
                    ctx.AllPointerSlots.Add(offset) |> ignore
                    SA.seqList [
                        SA.Instr(movRegMemDisp32 Reg.RAX Reg.RBP srcOffset)
                        SA.Instr(movMemDisp32Reg Reg.RBP offset Reg.RAX)
                    ]
        ) |> SA.seqList

    let body = gen ctx e
    // Compute frame size from actual stack usage + headroom for push/pop (GC slow path, etc.)
    let rawFrameNeeded = -(ctx.StackOffset) + 256  // 256 bytes headroom for push/pop below RSP
    let frameSize = max 4096 (((rawFrameNeeded) + 15) / 16 * 16)  // align to 16
    if frameSize > 4096 then eprintfn "  [FRAME] %s: stackOff=%d raw=%d frame=%d" funcName ctx.StackOffset rawFrameNeeded frameSize
    // Patch stack map sentinel values with actual GC push offsets
    for i in 0 .. ctx.StackMaps.Count - 1 do
        let entry = ctx.StackMaps.[i]
        let patched = entry.FrameSlots |> Array.map (patchGcSlot frameSize)
        ctx.StackMaps.[i] <- { entry with FrameSlots = patched }
    let prologue = if isMain then genMainPrologue frameSize else genInternalPrologue frameSize
    let ptrSlots = ctx.AllPointerSlots |> Seq.filter (fun o -> o > -1_000_000) |> Seq.toArray
    // A slot must never hold a pointer at one point and a raw integer at
    // another: the pools are split by class, so a pointer slot of class
    // "non-pointer" is a codegen bug (the GC would chase the integer).
    for off in ptrSlots do
        match ctx.SlotClass.TryGetValue off with
        | true, false ->
            failwithf "codegen: %s: stack slot %d holds both pointer and non-pointer values" funcName off
        | _ -> ()
    let asm = SA.seqList [prologue; genFrameInit ptrSlots; paramBinds; body]
    let (code, callPatches) = SA.compileWithFuncCalls backend funcName asm
    (code, ctx.StackMaps.ToArray(), ptrSlots, callPatches)

/// Generate structured assembly from LowIR, wrapped in function prologue/epilogue
/// Returns (asm, TypeDescTable, StackMapEntry[])
let generateWithRuntime (e: Low.Expr) : SA.S * TypeDescTable * RtGc.StackMapEntry[] =
    labelCounter <- 0
    let funcIds = System.Collections.Generic.Dictionary<string, int>()
    let builtinIds = System.Collections.Generic.Dictionary<string, int>()
    let typeDescs = TypeDescTable()
    isMainFunction <- true
    let ctx = mkCtx "main" e funcIds builtinIds typeDescs None true None
    let body = gen ctx e
    // Compute frame size from actual stack usage
    let rawFrameNeeded = -(ctx.StackOffset) + 256
    let frameSize = max 4096 (((rawFrameNeeded) + 15) / 16 * 16)
    // Patch stack map sentinel values
    for i in 0 .. ctx.StackMaps.Count - 1 do
        let entry = ctx.StackMaps.[i]
        let patched = entry.FrameSlots |> Array.map (patchGcSlot frameSize)
        ctx.StackMaps.[i] <- { entry with FrameSlots = patched }
    let ptrSlots = ctx.AllPointerSlots |> Seq.filter (fun o -> o > -1_000_000) |> Seq.toArray
    let asm = SA.seqList [genMainPrologue frameSize; genFrameInit ptrSlots; body]
    (asm, ctx.TypeDescs, ctx.StackMaps.ToArray())

/// Generate structured assembly (backward-compatible, no runtime info)
let generate (e: Low.Expr) : SA.S =
    let (asm, _, _) = generateWithRuntime e
    asm

/// Compile LowIR to machine code bytes with runtime metadata
let compileWithRuntime (backend: BI.IBackend) (e: Low.Expr) : byte[] * TypeDescTable * RtGc.StackMapEntry[] =
    let (asm, typeDescs, stackMaps) = generateWithRuntime e
    let code = SA.compile backend "main" asm
    (code, typeDescs, stackMaps)

/// Compile LowIR to machine code bytes (backward-compatible)
let compile (backend: BI.IBackend) (e: Low.Expr) : byte[] =
    let (code, _, _) = compileWithRuntime backend e
    code
