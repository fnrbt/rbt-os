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
    mutable FreeRegs: Reg list
    VRegLoc: System.Collections.Generic.Dictionary<Low.VReg, Location>
    VRegIsPtr: System.Collections.Generic.Dictionary<Low.VReg, bool>
    VRegUses: System.Collections.Generic.Dictionary<Low.VReg, int>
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
}

// ============================================================================
// Use counting — count how many times each VReg appears as an Atom
// ============================================================================

let private countAtomUse (counts: System.Collections.Generic.Dictionary<Low.VReg, int>) (a: Low.Atom) =
    match a with
    | Low.Vreg vr ->
        match counts.TryGetValue(vr) with
        | true, n -> counts.[vr] <- n + 1
        | _ -> counts.[vr] <- 1
    | _ -> ()

let private countAtomsUse (counts: System.Collections.Generic.Dictionary<Low.VReg, int>) (atoms: Low.Atom list) =
    atoms |> List.iter (countAtomUse counts)

let rec private collectDefined (e: Low.Expr) (defined: System.Collections.Generic.HashSet<Low.VReg>) =
    match e with
    | Low.LetAtom(vr, _, body) -> defined.Add(vr) |> ignore; collectDefined body defined
    | Low.LetPrim(vr, _, _, body) -> defined.Add(vr) |> ignore; collectDefined body defined
    | Low.LetCall(vr, _, _, _, _, _, body) -> defined.Add(vr) |> ignore; collectDefined body defined
    | Low.LetClosureCall(vr, _, _, _, body) -> defined.Add(vr) |> ignore; collectDefined body defined
    | Low.LetBuiltin(vr, _, _, _, body) -> defined.Add(vr) |> ignore; collectDefined body defined
    | Low.LetAlloc(vr, _, _, _, body) -> defined.Add(vr) |> ignore; collectDefined body defined
    | Low.LetField(vr, _, _, body) -> defined.Add(vr) |> ignore; collectDefined body defined
    | Low.LetTag(vr, _, body) -> defined.Add(vr) |> ignore; collectDefined body defined
    | Low.LetNewArray(vr, _, _, body) -> defined.Add(vr) |> ignore; collectDefined body defined
    | Low.LetNewObj(vr, _, _, body) -> defined.Add(vr) |> ignore; collectDefined body defined
    | Low.LetMakeClosure(vr, _, _, body) -> defined.Add(vr) |> ignore; collectDefined body defined
    | Low.Case(_, thn, els) -> collectDefined thn defined; collectDefined els defined
    | Low.Label(_, body) -> collectDefined body defined
    | Low.Goto _ | Low.Return _ | Low.Throw _ -> ()
    | Low.MultiLabel blocks -> blocks |> List.iter (fun (_, parms, body) -> for vr in parms do defined.Add(vr) |> ignore; collectDefined body defined)
    | Low.LetTry(body, catchVr, catchBody, inExpr) -> defined.Add(catchVr) |> ignore; collectDefined body defined; collectDefined catchBody defined; collectDefined inExpr defined

let rec private countUses (counts: System.Collections.Generic.Dictionary<Low.VReg, int>) (e: Low.Expr) =
    match e with
    | Low.LetAtom(_, a, body) -> countAtomUse counts a; countUses counts body
    | Low.LetPrim(_, _, args, body) -> countAtomsUse counts args; countUses counts body
    | Low.LetCall(_, target, _, _, _, args, body) ->
        target |> Option.iter (countAtomUse counts); countAtomsUse counts args; countUses counts body
    | Low.LetClosureCall(_, closure, args, _, body) ->
        countAtomUse counts closure; countAtomsUse counts args; countUses counts body
    | Low.LetBuiltin(_, _, args, _, body) -> countAtomsUse counts args; countUses counts body
    | Low.LetAlloc(_, _, _, fields, body) -> countAtomsUse counts fields; countUses counts body
    | Low.LetField(_, obj, _, body) -> countAtomUse counts obj; countUses counts body
    | Low.LetTag(_, obj, body) -> countAtomUse counts obj; countUses counts body
    | Low.LetNewArray(_, _, elems, body) -> countAtomsUse counts elems; countUses counts body
    | Low.LetNewObj(_, _, args, body) -> countAtomsUse counts args; countUses counts body
    | Low.LetMakeClosure(_, _, env, body) -> countAtomsUse counts env; countUses counts body
    | Low.Case(cond, thn, els) -> countAtomUse counts cond; countUses counts thn; countUses counts els
    | Low.Return a -> countAtomUse counts a
    | Low.Label(_, body) ->
        // Loop body: scale use counts for VRegs defined OUTSIDE the loop by 1000x
        // so they are never freed during a single iteration.  VRegs defined INSIDE
        // the loop keep their natural count so they are freed after their real uses.
        let defined = System.Collections.Generic.HashSet<Low.VReg>()
        collectDefined body defined
        let loopCounts = System.Collections.Generic.Dictionary<Low.VReg, int>()
        countUses loopCounts body
        for kvp in loopCounts do
            if defined.Contains(kvp.Key) then
                // Loop-internal VReg: natural count (freed at correct time)
                match counts.TryGetValue(kvp.Key) with
                | true, n -> counts.[kvp.Key] <- n + kvp.Value
                | _ -> counts.[kvp.Key] <- kvp.Value
            else
                // Loop-external VReg: scale by 1000 (prevent premature freeing)
                let scaled = min (int64 kvp.Value * 1000L) 1_000_000_000L |> int
                match counts.TryGetValue(kvp.Key) with
                | true, n -> counts.[kvp.Key] <- n + scaled
                | _ -> counts.[kvp.Key] <- scaled
    | Low.Goto _ -> ()
    | Low.MultiLabel blocks -> blocks |> List.iter (fun (_, _, body) -> countUses counts body)
    | Low.LetTry(body, _, catchBody, inExpr) -> countUses counts body; countUses counts catchBody; countUses counts inExpr
    | Low.Throw a -> countAtomUse counts a

/// R8-R11, RSI, RDI, RBX are allocatable
/// RAX, RCX, RDX are scratch
/// R12 = cached AllocPtr (callee-saved)
/// R14 = context base (callee-saved)
// Ordered so that R8/R9 come last — they overlap with System V arg regs 4/5,
// so putting them first would cause param-binding conflicts when functions have 5+ params
// (param 0 in RDI would be allocated to R8, clobbering R8 before param 4 is read from R8).
let allocatableRegs = [Reg.R10; Reg.R11; Reg.RBX; Reg.RSI; Reg.RDI; Reg.R8; Reg.R9]

let private mkCtx (e: Low.Expr) (funcIds: System.Collections.Generic.Dictionary<string, int>) (builtinIds: System.Collections.Generic.Dictionary<string, int>) (typeDescs: TypeDescTable) (envVreg: Low.VReg option) (isMain: bool) (sharedStringPool: System.Collections.Generic.Dictionary<string, nativeint> option) =
    let uses = System.Collections.Generic.Dictionary()
    countUses uses e
    {
        FreeRegs = allocatableRegs
        VRegLoc = System.Collections.Generic.Dictionary()
        VRegIsPtr = System.Collections.Generic.Dictionary()
        VRegUses = uses
        // Main: -8=R12, -16=R14, -24=RBX, spills at -32+
        // Internal: -8=RBX, spills at -16+
        StackOffset = if isMain then -32 else -16
        TypeDescs = typeDescs
        StackMaps = ResizeArray()
        SafepointCount = 0
        FuncIds = funcIds
        BuiltinIds = builtinIds
        EnvVreg = envVreg
        LabelLocs = System.Collections.Generic.Dictionary()
        StringPool = defaultArg sharedStringPool (System.Collections.Generic.Dictionary())
        AllPointerSlots = System.Collections.Generic.HashSet()
    }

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
            let offset = ctx.StackOffset
            ctx.StackOffset <- ctx.StackOffset - 8
            let loc = OnStack offset
            ctx.VRegLoc.[vr] <- loc
            loc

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
    | true, OnStack _ ->
        ctx.VRegLoc.Remove(vr) |> ignore
    | _ -> ()

// ============================================================================
// String pool — allocate string literals in native memory
// ============================================================================

let private allocString (ctx: AllocCtx) (s: string) : nativeint =
    match ctx.StringPool.TryGetValue(s) with
    | true, ptr -> ptr
    | false, _ ->
        let bytes = System.Text.Encoding.UTF8.GetBytes(s)
        let byteLen = bytes.Length
        let paddedLen = (byteLen + 7) &&& ~~~7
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
        ctx.StringPool.[s] <- ptr
        ptr

// ============================================================================
// Load / Store helpers
// ============================================================================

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
            eprintfn "WARNING: loadAtom VReg v%d not in VRegLoc — producing 0" vr
            SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)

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
            eprintfn "WARNING: loadAtomTo VReg v%d not in VRegLoc — producing 0" vr
            SA.Instr(X64.xorRegReg dest dest)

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
        match ctx.VRegUses.TryGetValue(vr) with
        | true, n ->
            let remaining = n - 1
            ctx.VRegUses.[vr] <- remaining
            if remaining <= 0 then free ctx vr
        | _ -> free ctx vr
    | _ -> ()

let private freeAtoms (ctx: AllocCtx) (atoms: Low.Atom list) =
    atoms |> List.iter (freeAtom ctx)

// ============================================================================
// Caller-save register spilling
// ============================================================================

let private callerSaveRegs = set [Reg.R8; Reg.R9; Reg.R10; Reg.R11; Reg.RSI; Reg.RDI; Reg.RBX]

/// RBP-relative offsets where allocatable registers are pushed in the GC slow path.
/// Frame is `sub RSP, frameSize`, then `sub RSP, 8` for alignment, then 7 pushes.
/// So first push lands at RBP-(frameSize+16), etc.
let private regGcPushOffset (frameSize: int) = function
    | Reg.R8  -> -(frameSize + 16)
    | Reg.R9  -> -(frameSize + 24)
    | Reg.R10 -> -(frameSize + 32)
    | Reg.R11 -> -(frameSize + 40)
    | Reg.RSI -> -(frameSize + 48)
    | Reg.RDI -> -(frameSize + 56)
    | Reg.RBX -> -(frameSize + 64)
    | r -> failwithf "regGcPushOffset: unexpected reg %A" r

/// Sentinel value for InReg GC push offsets during body generation.
/// Replaced with actual offsets after frame size is computed.
let private gcRegSentinel (reg: Reg) = -(1_000_000 + int reg)

/// Spill all live VRegs in caller-save registers to stack slots.
/// After spilling, the registers are freed for arg setup / call.
let private spillCallerSaveRegs (ctx: AllocCtx) : SA.S =
    let spills = ResizeArray<SA.S>()
    for kvp in ctx.VRegLoc |> Seq.toList do
        let vr = kvp.Key
        match kvp.Value with
        | InReg reg when Set.contains reg callerSaveRegs ->
            // Only spill if this VReg still has remaining uses
            match ctx.VRegUses.TryGetValue(vr) with
            | true, n when n > 0 ->
                let offset = ctx.StackOffset
                ctx.StackOffset <- ctx.StackOffset - 8
                spills.Add(SA.Instr(movMemDisp32Reg Reg.RBP offset reg))
                ctx.VRegLoc.[vr] <- OnStack offset
                ctx.FreeRegs <- reg :: ctx.FreeRegs
                // Track pointer spill slots for caller-frame GC scanning
                match ctx.VRegIsPtr.TryGetValue(vr) with
                | true, true -> ctx.AllPointerSlots.Add(offset) |> ignore
                | _ -> ()
            | _ -> ()
        | _ -> ()
    spills |> Seq.toList |> SA.seqList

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
                SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.ExnValue Reg.RAX)
                SA.Instr(movRegMemDisp32 Reg.RCX Reg.R14 Ctx.CtxOff.ExnChain)
                SA.Instr(movRegMemDisp32 Reg.RDX Reg.RCX 0)
                SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.ExnChain Reg.RDX)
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
                SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.ExnValue Reg.RAX)
                SA.Instr(movRegMemDisp32 Reg.RCX Reg.R14 Ctx.CtxOff.ExnChain)
                SA.Instr(movRegMemDisp32 Reg.RDX Reg.RCX 0)
                SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.ExnChain Reg.RDX)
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

/// Emit inline bump allocation.
/// totalSize: bytes to allocate (header + slots, 8-aligned)
/// headerImm: 64-bit header value
/// writeSlots: function returning SA.S that writes slots to [RCX + 8], [RCX + 16], etc.
///             RCX = object base at this point
/// After execution: RCX = object base pointer
let private genBumpAlloc (ctx: AllocCtx) (totalSize: int) (headerImm: int64) (writeSlots: unit -> SA.S) : SA.S =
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
                | InReg reg -> yield gcRegSentinel reg
                | OnStack offset -> yield offset
            | _ -> () |]
    let safepointId = ctx.SafepointCount
    // Track OnStack pointer slots for caller-frame GC scanning (exclude sentinels)
    for offset in frameSlots do
        if offset > -1_000_000 then ctx.AllPointerSlots.Add(offset) |> ignore
    ctx.StackMaps.Add({ CodeOffset = 0; FrameSlots = frameSlots })
    ctx.SafepointCount <- safepointId + 1

    SA.LabelBlock [
        (allocLabel, SA.seqList [
            // RAX = R12 + totalSize (new allocPtr)
            SA.Instr(X64.movRegReg Reg.RAX Reg.R12)
            SA.Instr(X64.addImm32 Reg.RAX totalSize)
            // RCX = allocEnd from context
            SA.Instr(movRegMemDisp32 Reg.RCX Reg.R14 Ctx.CtxOff.AllocEnd)
            // If allocEnd < newPtr (unsigned), need GC
            SA.Br(BI.CBelow(Reg.RCX, Reg.RAX), gcLabel, okLabel)
        ])
        (gcLabel, SA.seqList [
            // Alignment padding (7 pushes = 56 bytes, need 64 for 16-byte alignment)
            SA.Instr(X64.subImm32 Reg.RSP 8)
            // Save allocatable registers (may hold live VRegs)
            SA.Instr(X64.push Reg.R8)
            SA.Instr(X64.push Reg.R9)
            SA.Instr(X64.push Reg.R10)
            SA.Instr(X64.push Reg.R11)
            SA.Instr(X64.push Reg.RSI)
            SA.Instr(X64.push Reg.RDI)
            SA.Instr(X64.push Reg.RBX)
            // Sync R12 → context
            SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
            // Call GC trampoline(stackMapId, RBP)
            SA.Instr(X64.movImm64 Reg.RDI (uint64 safepointId))
            SA.Instr(X64.movRegReg Reg.RSI Reg.RBP)
            SA.Instr(movRegMemDisp32 Reg.RAX Reg.R14 Ctx.CtxOff.GcTrampoline)
            SA.Instr(X64.callReg Reg.RAX)
            // Reload R12 from context
            SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
            // Restore allocatable registers
            SA.Instr(X64.pop Reg.RBX)
            SA.Instr(X64.pop Reg.RDI)
            SA.Instr(X64.pop Reg.RSI)
            SA.Instr(X64.pop Reg.R11)
            SA.Instr(X64.pop Reg.R10)
            SA.Instr(X64.pop Reg.R9)
            SA.Instr(X64.pop Reg.R8)
            // Undo alignment padding
            SA.Instr(X64.addImm32 Reg.RSP 8)
            // Retry allocation
            SA.Goto allocLabel
        ])
        (okLabel, SA.seqList [
            // RCX = old allocPtr (object base)
            SA.Instr(X64.movRegReg Reg.RCX Reg.R12)
            // Advance R12
            SA.Instr(X64.movRegReg Reg.R12 Reg.RAX)
            // Write header to [RCX]
            SA.Instr(X64.movImm64 Reg.RAX (uint64 headerImm))
            SA.Instr(movMemReg Reg.RCX Reg.RAX)
            // Write slots
            writeSlots()
        ])
    ]

// ============================================================================
// Epilogue helper (used by Return — always uses internal epilogue style)
// Main entry wraps externally to save/restore R12/R14
// ============================================================================

let mutable private isMainFunction = false
let private genReturnEpilogue () : SA.S =
    if isMainFunction then
        SA.seqList [
            SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
            SA.Instr(movRegMemDisp32 Reg.RBX Reg.RBP -24)
            SA.Instr(movRegMemDisp32 Reg.R12 Reg.RBP -8)
            SA.Instr(movRegMemDisp32 Reg.R14 Reg.RBP -16)
            SA.Instr(X64.movRegReg Reg.RSP Reg.RBP)
            SA.Instr(X64.pop Reg.RBP)
            SA.Ret
        ]
    else
        SA.seqList [
            SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
            SA.Instr(movRegMemDisp32 Reg.RBX Reg.RBP -8)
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
      match current with
      | Low.LetAtom(vr, atom, body) ->
        let loc = allocate ctx vr
        let isPtr = match atom with
                    | Low.Vreg src -> ctx.VRegIsPtr.TryGetValue(src) |> function true, v -> v | _ -> false
                    | Low.Lit _ -> false
        ctx.VRegIsPtr.[vr] <- isPtr
        trackPtrSlot ctx vr
        let load = loadAtom ctx atom
        freeAtom ctx atom
        let store = storeTo loc
        acc.Add(SA.seqList [load; store])
        current <- body

      | Low.LetPrim(vr, op, args, body) ->
        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- false
        let code = genBinOp ctx op args
        freeAtoms ctx args
        let store = storeTo loc
        acc.Add(SA.seqList [code; store])
        current <- body

    // ========================================================================
    // Allocation: LetAlloc, LetNewObj, LetNewArray, LetMakeClosure
    // ========================================================================

      | Low.LetAlloc(vr, _typeName, tag, fields, body) ->
        let numFields = List.length fields
        let totalSize = max 16 (8 + numFields * 8)  // min 16 for GC forwarding pointer
        let kind = if tag > 0 then ObjKind.Union else ObjKind.Product
        // Register type descriptor (conservative: all slots are pointers)
        let pointerSlots = Array.create numFields true
        let typeId = ctx.TypeDescs.Register(pointerSlots)
        let headerImm = encodeHeader kind tag numFields typeId

        // Generate field writes (captures current VReg locations)
        let fieldWrites () =
            fields |> List.mapi (fun i atom ->
                SA.seqList [
                    loadAtomTo ctx atom Reg.RAX
                    SA.Instr(movMemDisp32Reg Reg.RCX (8 + i * 8) Reg.RAX)
                ]) |> SA.seqList

        let allocCode = genBumpAlloc ctx totalSize headerImm fieldWrites
        freeAtoms ctx fields
        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- true
        trackPtrSlot ctx vr
        acc.Add(SA.seqList [
            allocCode
            SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
            storeTo loc
        ])
        current <- body

      | Low.LetNewObj(vr, _ty, args, body) ->
        let numFields = List.length args
        let totalSize = max 16 (8 + numFields * 8)  // min 16 for GC forwarding pointer
        let pointerSlots = Array.create numFields true
        let typeId = ctx.TypeDescs.Register(pointerSlots)
        let headerImm = encodeHeader ObjKind.Product 0 numFields typeId

        let fieldWrites () =
            args |> List.mapi (fun i atom ->
                SA.seqList [
                    loadAtomTo ctx atom Reg.RAX
                    SA.Instr(movMemDisp32Reg Reg.RCX (8 + i * 8) Reg.RAX)
                ]) |> SA.seqList

        let allocCode = genBumpAlloc ctx totalSize headerImm fieldWrites
        freeAtoms ctx args
        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- true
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
        let totalSize = 8 + slotCount * 8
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
                        SA.Instr(movMemDisp32Reg Reg.RCX (16 + i * 8) Reg.RAX)
                    ]) |> SA.seqList
            SA.seqList [lenWrite; elemWrites]

        let allocCode = genBumpAlloc ctx totalSize headerImm slotWrites
        freeAtoms ctx elems
        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- true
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
        let totalSize = 8 + slotCount * 8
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
                        SA.Instr(movRegMemDisp32 Reg.RAX Reg.R14 Ctx.CtxOff.FuncTableBase)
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
                        SA.Instr(movMemDisp32Reg Reg.RCX (16 + i * 8) Reg.RAX)
                    ]) |> SA.seqList
            SA.seqList [funcPtrWrite; envWrites]

        let allocCode = genBumpAlloc ctx totalSize headerImm slotWrites
        freeAtoms ctx env
        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- true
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
        let offset = 8 + idx * 8
        let fieldLoad = SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX offset)
        let loc = allocate ctx vr
        // Field could be pointer or not — conservative: mark as pointer
        ctx.VRegIsPtr.[vr] <- true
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
        ctx.VRegIsPtr.[vr] <- false
        let store = storeTo loc
        acc.Add(SA.seqList [load; headerLoad; shift; mask; store])
        current <- body

    // ========================================================================
    // Calls (stubs for now — need function table for full support)
    // ========================================================================

      | Low.LetCall(vr, _target, funcName, _typeArgs, retTy, args, body) ->
        // Spill all live VRegs from caller-save registers before call
        let spillCode = spillCallerSaveRegs ctx
        // Set up args in System V registers: RDI, RSI, RDX, RCX, R8, R9
        let argRegs = [| Reg.RDI; Reg.RSI; Reg.RDX; Reg.RCX; Reg.R8; Reg.R9 |]
        // Push overflow args (index >= 6) to stack in reverse order
        let overflowArgs = args |> List.mapi (fun i arg -> (i, arg)) |> List.filter (fun (i, _) -> i >= argRegs.Length)
        let pushOverflow =
            overflowArgs |> List.rev |> List.map (fun (_, arg) ->
                SA.seqList [loadAtom ctx arg; SA.Instr(X64.push Reg.RAX)]) |> SA.seqList
        let setArgs =
            args |> List.mapi (fun i arg ->
                if i < argRegs.Length then loadAtomTo ctx arg argRegs.[i]
                else SA.Nil) |> SA.seqList
        freeAtoms ctx args
        // Clean up overflow args after call
        let cleanupOverflow =
            if overflowArgs.Length > 0 then SA.Instr(X64.addImm32 Reg.RSP (overflowArgs.Length * 8))
            else SA.Nil
        // Sync R12 → context before call
        let syncR12 = SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
        // Load function pointer from function table
        let loadAndCall =
            match ctx.FuncIds.TryGetValue(funcName) with
            | true, funcId ->
                SA.seqList [
                    SA.Instr(movRegMemDisp32 Reg.RAX Reg.R14 Ctx.CtxOff.FuncTableBase)
                    SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX (funcId * 8))
                    SA.Instr(callReg Reg.RAX)
                ]
            | _ ->
                SA.seqList [SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX); SA.Instr(X64.int3())]
        // Reload R12 after call
        let reloadR12 = SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- isPointerTy retTy
        trackPtrSlot ctx vr
        let store = storeTo loc
        acc.Add(SA.seqList [spillCode; pushOverflow; setArgs; syncR12; loadAndCall; cleanupOverflow; reloadR12; store])
        current <- body

      | Low.LetClosureCall(vr, closure, args, retTy, body) ->
        // Spill all live VRegs from caller-save registers before call
        let spillCode = spillCallerSaveRegs ctx
        // Load closure into RCX, funcPtr into R11, set up args, call
        let loadClosure = loadAtomTo ctx closure Reg.RCX
        freeAtom ctx closure
        let loadFuncPtr = SA.Instr(movRegMemDisp32 Reg.R11 Reg.RCX 8)
        let setClosure = SA.Instr(X64.movRegReg Reg.RDI Reg.RCX)
        let argRegs = [| Reg.RSI; Reg.RDX; Reg.RCX; Reg.R8; Reg.R9 |]
        // Push overflow args (index >= 5) to stack in reverse order
        let overflowArgs = args |> List.mapi (fun i arg -> (i, arg)) |> List.filter (fun (i, _) -> i >= argRegs.Length)
        let pushOverflow =
            overflowArgs |> List.rev |> List.map (fun (_, arg) ->
                SA.seqList [loadAtom ctx arg; SA.Instr(X64.push Reg.RAX)]) |> SA.seqList
        let setArgs =
            args |> List.mapi (fun i arg ->
                if i < argRegs.Length then loadAtomTo ctx arg argRegs.[i]
                else SA.Nil) |> SA.seqList
        freeAtoms ctx args
        let cleanupOverflow =
            if overflowArgs.Length > 0 then SA.Instr(X64.addImm32 Reg.RSP (overflowArgs.Length * 8))
            else SA.Nil
        let syncR12 = SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
        let call = SA.Instr(callReg Reg.R11)
        let reloadR12 = SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- isPointerTy retTy
        trackPtrSlot ctx vr
        let store = storeTo loc
        acc.Add(SA.seqList [
            spillCode; loadClosure; loadFuncPtr; setClosure; pushOverflow; setArgs
            syncR12; call; cleanupOverflow; reloadR12
            store
        ])
        current <- body

      | Low.LetBuiltin(vr, builtinName, args, retTy, body) ->
        let code =
            match ctx.BuiltinIds.TryGetValue(builtinName) with
            | true, bId ->
                // External builtin: spill, set up args, call
                let spillCode = spillCallerSaveRegs ctx
                let argRegs = [| Reg.RDI; Reg.RSI; Reg.RDX; Reg.RCX; Reg.R8; Reg.R9 |]
                let overflowArgs = args |> List.mapi (fun i arg -> (i, arg)) |> List.filter (fun (i, _) -> i >= argRegs.Length)
                let pushOverflow =
                    overflowArgs |> List.rev |> List.map (fun (_, arg) ->
                        SA.seqList [loadAtom ctx arg; SA.Instr(X64.push Reg.RAX)]) |> SA.seqList
                let setArgs =
                    args |> List.mapi (fun i arg ->
                        if i < argRegs.Length then loadAtomTo ctx arg argRegs.[i]
                        else SA.Nil) |> SA.seqList
                freeAtoms ctx args
                let cleanupOverflow =
                    if overflowArgs.Length > 0 then SA.Instr(X64.addImm32 Reg.RSP (overflowArgs.Length * 8))
                    else SA.Nil
                SA.seqList [
                    spillCode; pushOverflow; setArgs
                    SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
                    SA.Instr(movRegMemDisp32 Reg.RAX Reg.R14 Ctx.CtxOff.BuiltinTableBase)
                    SA.Instr(movRegMemDisp32 Reg.RAX Reg.RAX (bId * 8))
                    SA.Instr(callReg Reg.RAX)
                    cleanupOverflow
                    SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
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
                        let offset = 16 + idx * 8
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
                        genBumpAlloc ctx 16 headerImm (fun () ->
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
                        SA.Instr(movMemDisp32Reg Reg.RCX (8 + idx * 8) Reg.RDX)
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
                        let totalSize = 8 + slotCount * 8
                        let pointerSlots = Array.create slotCount false
                        let typeId = ctx.TypeDescs.Register(pointerSlots)
                        let headerImm = encodeHeader ObjKind.Array 0 slotCount typeId
                        let loadInit = loadAtom ctx initAtom
                        freeAtoms ctx args
                        SA.seqList [
                            spillCode
                            loadInit
                            SA.Instr(X64.push Reg.RAX)  // save initVal across alloc
                            genBumpAlloc ctx totalSize headerImm (fun () ->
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
                        // Record stack map for dynamic alloc GC safepoint
                        // Use sentinel values for InReg entries; patched after frame size is known
                        let dynFrameSlots =
                            [| for kvp in ctx.VRegLoc do
                                match ctx.VRegIsPtr.TryGetValue(kvp.Key) with
                                | true, true ->
                                    match kvp.Value with
                                    | InReg reg -> yield gcRegSentinel reg
                                    | OnStack offset -> yield offset
                                | _ -> () |]
                        let dynSafepointId = ctx.SafepointCount
                        for offset in dynFrameSlots do
                            if offset > -1_000_000 then ctx.AllPointerSlots.Add(offset) |> ignore
                        ctx.StackMaps.Add({ CodeOffset = 0; FrameSlots = dynFrameSlots })
                        ctx.SafepointCount <- dynSafepointId + 1
                        SA.seqList [
                            spillCode
                            loadInit
                            SA.Instr(X64.push Reg.RAX)    // stack: [initVal, ...]
                            loadSize                       // RDX = numElems
                            SA.Instr(X64.push Reg.RDX)    // stack: [numElems, initVal, ...]
                            // Compute totalSize in RDX = 16 + numElems * 8
                            SA.Instr(X64.shlImm Reg.RDX 3)    // RDX = numElems * 8
                            SA.Instr(X64.addImm32 Reg.RDX 16) // RDX = totalSize
                            // Dynamic bump allocation (RDX = totalSize preserved across retry)
                            SA.LabelBlock [
                                (allocLabel, SA.seqList [
                                    SA.Instr(X64.movRegReg Reg.RAX Reg.R12)
                                    SA.Instr(X64.addRegReg Reg.RAX Reg.RDX)
                                    SA.Instr(movRegMemDisp32 Reg.RCX Reg.R14 Ctx.CtxOff.AllocEnd)
                                    SA.Br(BI.CBelow(Reg.RCX, Reg.RAX), gcLabel, okLabel)
                                ])
                                (gcLabel, SA.seqList [
                                    // Save registers + totalSize (8 pushes = 64 bytes, 16-byte aligned)
                                    SA.Instr(X64.push Reg.RDX) // save totalSize
                                    SA.Instr(X64.push Reg.R8)
                                    SA.Instr(X64.push Reg.R9)
                                    SA.Instr(X64.push Reg.R10)
                                    SA.Instr(X64.push Reg.R11)
                                    SA.Instr(X64.push Reg.RSI)
                                    SA.Instr(X64.push Reg.RDI)
                                    SA.Instr(X64.push Reg.RBX)
                                    SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
                                    SA.Instr(X64.movImm64 Reg.RDI (uint64 dynSafepointId))
                                    SA.Instr(X64.movRegReg Reg.RSI Reg.RBP)
                                    SA.Instr(movRegMemDisp32 Reg.RAX Reg.R14 Ctx.CtxOff.GcTrampoline)
                                    SA.Instr(X64.callReg Reg.RAX)
                                    SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
                                    // Restore registers + totalSize
                                    SA.Instr(X64.pop Reg.RBX)
                                    SA.Instr(X64.pop Reg.RDI)
                                    SA.Instr(X64.pop Reg.RSI)
                                    SA.Instr(X64.pop Reg.R11)
                                    SA.Instr(X64.pop Reg.R10)
                                    SA.Instr(X64.pop Reg.R9)
                                    SA.Instr(X64.pop Reg.R8)
                                    SA.Instr(X64.pop Reg.RDX) // restore totalSize
                                    SA.Goto allocLabel
                                ])
                                (okLabel, SA.seqList [
                                    // RCX = object base, advance R12
                                    SA.Instr(X64.movRegReg Reg.RCX Reg.R12)
                                    SA.Instr(X64.movRegReg Reg.R12 Reg.RAX)
                                    // Compute header: pop numElems, compute slotCount<<16 | headerBase
                                    SA.Instr(X64.pop Reg.RAX)     // RAX = numElems
                                    SA.Instr(X64.push Reg.RAX)    // re-push for length write
                                    SA.Instr(X64.addImm32 Reg.RAX 1) // slotCount = 1 + numElems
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
                                    SA.Instr(X64.movRegReg Reg.RSI Reg.R12) // end = new allocPtr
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
                        SA.Instr(X64.shlImm Reg.RCX 3)
                        SA.Instr(X64.addRegReg Reg.RCX Reg.RAX)
                        SA.Instr(movRegMemDisp32 Reg.RAX Reg.RCX 16)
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
                        SA.Instr(X64.shlImm Reg.RCX 3)
                        SA.Instr(X64.addRegReg Reg.RCX Reg.RAX)
                        SA.Instr(movMemDisp32Reg Reg.RCX 16 Reg.RDX)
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
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX); loadAddr; SA.Instr(X64.pop Reg.RCX); SA.Instr(movMemReg Reg.RAX Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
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
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX); loadAddr; SA.Instr(X64.pop Reg.RCX); SA.Instr(movMemReg8 Reg.RAX Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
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
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX); loadAddr; SA.Instr(X64.pop Reg.RCX); SA.Instr(movMemReg16 Reg.RAX Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "ptr_read32" ->
                    // mov eax, [rax] — load 32-bit, zero-extends to 64-bit automatically
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr; SA.Instr(movReg32Mem Reg.RAX Reg.RAX)]
                | "ptr_write32" ->
                    // mov [rax], ecx — store 32-bit
                    let loadAddr = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX); loadAddr; SA.Instr(X64.pop Reg.RCX); SA.Instr(movMemReg32 Reg.RAX Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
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
                | "cpu_rdtsc" ->
                    freeAtoms ctx args
                    SA.seqList [SA.Instr(rdtsc()); SA.Instr(shlRegImm8 Reg.RDX 32uy); SA.Instr(orRegReg Reg.RAX Reg.RDX)]
                | "ctx_self_addr" ->
                    freeAtoms ctx args
                    SA.Instr(X64.movRegReg Reg.RAX Reg.R14)
                | "cpu_read_cs" ->
                    freeAtoms ctx args
                    SA.Instr(readCS())
                | "cpu_lidt" ->
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr; SA.Instr(lidt()); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "cpu_xchg64" ->
                    // args: [addr, value] → XCHG [addr], value → old value in RAX
                    let loadAddr = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX);  // save value
                                loadAddr; SA.Instr(X64.movRegReg Reg.RCX Reg.RAX);  // RCX = addr
                                SA.Instr(X64.pop Reg.RAX);  // RAX = value
                                SA.Instr(xchgRcxMemRax())]  // XCHG [RCX], RAX → old in RAX
                | "cpu_read_cr3" ->
                    freeAtoms ctx args
                    SA.Instr(readCR3())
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
                            SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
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
                            SA.Instr(X64.movRegReg Reg.R14 Reg.R15)
                            SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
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
                        SA.Instr(movRegMemDisp32 Reg.RAX Reg.R14 (int offset))
                    | _ ->
                        // Dynamic offset: load offset to RAX, add R14, deref
                        let loadOff = loadAtom ctx args.[0]
                        freeAtoms ctx args
                        SA.seqList [loadOff; SA.Instr(X64.addRegReg Reg.RAX Reg.R14); SA.Instr(movRegMem Reg.RAX Reg.RAX)]
                | "ctx_write64" ->
                    // mov [r14 + offset], rcx  — offset from immediate in first arg
                    // When writing to AllocPtr (offset 0), also update R12
                    match args.[0] with
                    | Low.Lit(LIR.LInt offset) ->
                        let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                        freeAtoms ctx args
                        let writeInstr = SA.Instr(movMemDisp32Reg Reg.R14 (int offset) Reg.RCX)
                        if int offset = Ctx.CtxOff.AllocPtr then
                            SA.seqList [loadVal; writeInstr; SA.Instr(X64.movRegReg Reg.R12 Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                        else
                            SA.seqList [loadVal; writeInstr; SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                    | _ ->
                        let loadOff = loadAtom ctx args.[0]
                        let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                        freeAtoms ctx args
                        SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX); loadOff; SA.Instr(X64.addRegReg Reg.RAX Reg.R14); SA.Instr(X64.pop Reg.RCX); SA.Instr(movMemReg Reg.RAX Reg.RCX); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "reload_alloc_ptr" ->
                    // Reload R12 from context[AllocPtr] — used by native GC after updating AllocPtr
                    SA.seqList [SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr); SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)]
                | "call_closure0" ->
                    // Invoke a unit -> unit closure from a raw pointer
                    let spillCode = spillCallerSaveRegs ctx
                    let loadClosure = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [
                        spillCode
                        loadClosure
                        SA.Instr(X64.movRegReg Reg.RDI Reg.RAX)               // RDI = closure (first arg)
                        SA.Instr(movRegMemDisp32 Reg.R11 Reg.RDI 8)           // R11 = funcPtr from closure[1]
                        SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12) // sync alloc ptr
                        SA.Instr(callReg Reg.R11)
                        SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr) // reload alloc ptr
                        SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)               // return unit (0)
                    ]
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
                                // CF=1 on failure; use SBB to capture: RAX = 0 - CF
                                SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX);
                                SA.Instr(sbbRegReg Reg.RAX Reg.RAX);
                                SA.Instr(andImm32 Reg.RAX 1)]             // RAX = CF (0=ok, 1=fail)
                | "cpu_vmptrld" ->
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr;
                                SA.Instr(X64.push Reg.RAX);
                                SA.Instr(X64.movRegReg Reg.RAX Reg.RSP);
                                SA.Instr(vmptrld());
                                SA.Instr(X64.pop Reg.RCX);
                                SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX);
                                SA.Instr(sbbRegReg Reg.RAX Reg.RAX);
                                SA.Instr(andImm32 Reg.RAX 1)]
                | "cpu_vmclear" ->
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [loadAddr;
                                SA.Instr(X64.push Reg.RAX);
                                SA.Instr(X64.movRegReg Reg.RAX Reg.RSP);
                                SA.Instr(vmclear());
                                SA.Instr(X64.pop Reg.RCX);
                                SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX);
                                SA.Instr(sbbRegReg Reg.RAX Reg.RAX);
                                SA.Instr(andImm32 Reg.RAX 1)]
                | "cpu_vmwrite" ->
                    // VMWRITE: field in RCX, value in RAX → VMWRITE RCX, RAX
                    let loadField = loadAtom ctx args.[0]
                    let loadVal = loadAtomTo ctx args.[1] Reg.RCX
                    freeAtoms ctx args
                    SA.seqList [loadVal; SA.Instr(X64.push Reg.RCX);      // save value
                                loadField; SA.Instr(X64.movRegReg Reg.RCX Reg.RAX);  // RCX = field
                                SA.Instr(X64.pop Reg.RAX);                // RAX = value
                                SA.Instr(vmwrite());                       // VMWRITE RCX, RAX
                                SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX);
                                SA.Instr(sbbRegReg Reg.RAX Reg.RAX);
                                SA.Instr(andImm32 Reg.RAX 1)]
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
                                SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX);
                                SA.Instr(sbbRegReg Reg.RAX Reg.RAX);
                                SA.Instr(andImm32 Reg.RAX 1)]
                // --- AMD SVM instructions ---
                | "cpu_vmrun" ->
                    // Full VMRUN cycle with guest GPR save/restore
                    // Save area pointer at phys 0xE00, layout: [0]=RAX,[8]=RCX,...[120]=R15
                    // Before VMRUN: load guest GPRs from save area
                    // After VMRUN (#VMEXIT): save guest GPRs to save area
                    let loadAddr = loadAtom ctx args.[0]
                    freeAtoms ctx args
                    SA.seqList [
                        // Save host callee-saved regs + VMCB addr
                        SA.Instr(X64.push Reg.RBX)
                        SA.Instr(X64.push Reg.RBP)
                        SA.Instr(X64.push Reg.R12)
                        SA.Instr(X64.push Reg.R13)
                        SA.Instr(X64.push Reg.R14)
                        SA.Instr(X64.push Reg.R15)
                        loadAddr
                        SA.Instr(X64.push Reg.RAX)
                        SA.Instr(movabsLoadRax 0xE00L)
                        SA.Instr(movRegMemDisp8 Reg.RCX Reg.RAX 8y)
                        SA.Instr(movRegMemDisp8 Reg.RDX Reg.RAX 16y)
                        SA.Instr(movRegMemDisp8 Reg.RSI Reg.RAX 48y)
                        SA.Instr(movRegMemDisp8 Reg.RDI Reg.RAX 56y)
                        SA.Instr(movRegMemDisp32 Reg.R8 Reg.RAX 64)
                        SA.Instr(movRegMemDisp32 Reg.R9 Reg.RAX 72)
                        // Skip R10/R11 — KVM nested SVM uses them during VMRUN emulation
                        SA.Instr(X64.pop Reg.RAX)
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
                        SA.Instr(movMemDisp32Reg Reg.RAX 96 Reg.R12)
                        SA.Instr(movMemDisp32Reg Reg.RAX 104 Reg.R13)
                        SA.Instr(movMemDisp32Reg Reg.RAX 112 Reg.R14)
                        SA.Instr(movMemDisp32Reg Reg.RAX 120 Reg.R15)
                        SA.Instr(X64.pop Reg.RAX)                       // restore VMCB addr
                        // Restore host callee-saved regs
                        SA.Instr(X64.pop Reg.R15)
                        SA.Instr(X64.pop Reg.R14)
                        SA.Instr(X64.pop Reg.R13)
                        SA.Instr(X64.pop Reg.R12)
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
                | _ ->
                    freeAtoms ctx args
                    SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)

        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- isPointerTy retTy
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
        let snapUses = System.Collections.Generic.Dictionary<Low.VReg, int>(ctx.VRegUses)
        let snapIsPtr = System.Collections.Generic.Dictionary<Low.VReg, bool>(ctx.VRegIsPtr)
        let thenCode = gen ctx thn
        let thenStackOff = ctx.StackOffset
        // Restore snapshot for else branch
        ctx.FreeRegs <- snapFreeRegs
        ctx.StackOffset <- snapStackOff
        ctx.VRegLoc.Clear()
        for kvp in snapLoc do ctx.VRegLoc.[kvp.Key] <- kvp.Value
        ctx.VRegUses.Clear()
        for kvp in snapUses do ctx.VRegUses.[kvp.Key] <- kvp.Value
        ctx.VRegIsPtr.Clear()
        for kvp in snapIsPtr do ctx.VRegIsPtr.[kvp.Key] <- kvp.Value
        let elseCode = gen ctx els
        // Use the deeper stack offset from either branch
        ctx.StackOffset <- min thenStackOff ctx.StackOffset
        SA.LabelBlock [
            (caseLabel, SA.seqList [
                condLoad
                SA.Instr(X64.testRegReg Reg.RAX Reg.RAX)
                SA.Br(BI.CNotZero Reg.RAX, tLabel, fLabel)
            ])
            (tLabel, thenCode)
            (fLabel, elseCode)
        ]

    | Low.Return atom ->
        let load = loadAtom ctx atom
        freeAtom ctx atom
        SA.seqList [load; genReturnEpilogue()]

    | Low.Label(name, body) ->
        // Save VReg→Location mapping so Goto can reconcile
        ctx.LabelLocs.[name] <- System.Collections.Generic.Dictionary<Low.VReg, Location>(ctx.VRegLoc)
        SA.LabelBlock [(name, gen ctx body)]

    | Low.Goto name ->
        // Emit moves to put VRegs into the locations the label expects.
        // Use push-all/pop-all to avoid the parallel move problem where
        // sequential moves through RAX corrupt values when registers swap.
        let moves =
            match ctx.LabelLocs.TryGetValue(name) with
            | true, targetLocs ->
                // Extend targetLocs with ALL live VRegs not already tracked.
                // This ensures free variables at join points are reconciled
                // across branches (e.g., when one branch spills a VReg via a
                // function call but the other doesn't).
                for kvp in ctx.VRegLoc do
                    if not (targetLocs.ContainsKey(kvp.Key)) then
                        match ctx.VRegUses.TryGetValue(kvp.Key) with
                        | true, n when n > 0 -> targetLocs.[kvp.Key] <- kvp.Value
                        | _ -> ()
                let needsMove = ResizeArray()
                for kvp in targetLocs do
                    let vr = kvp.Key
                    let targetLoc = kvp.Value
                    match ctx.VRegLoc.TryGetValue(vr) with
                    | true, currentLoc when currentLoc <> targetLoc ->
                        needsMove.Add((currentLoc, targetLoc))
                    | _ -> ()
                if needsMove.Count = 0 then SA.Nil
                else
                    // Phase 1: Push all current values to stack (reads originals before any writes)
                    let pushes =
                        needsMove |> Seq.map (fun (currentLoc, _) ->
                            match currentLoc with
                            | InReg r -> SA.Instr(X64.push r)
                            | OnStack off -> SA.seqList [SA.Instr(movRegMemDisp32 Reg.RAX Reg.RBP off); SA.Instr(X64.push Reg.RAX)]
                        ) |> Seq.toList |> SA.seqList
                    // Phase 2: Pop into target locations (reverse order)
                    let pops =
                        needsMove |> Seq.toList |> List.rev |> List.map (fun (_, targetLoc) ->
                            match targetLoc with
                            | InReg r -> SA.Instr(X64.pop r)
                            | OnStack off -> SA.seqList [SA.Instr(X64.pop Reg.RAX); SA.Instr(movMemDisp32Reg Reg.RBP off Reg.RAX)]
                        ) |> SA.seqList
                    SA.seqList [pushes; pops]
            | _ ->
                // First Goto to this label (no LabelLocs entry yet, e.g. parameter-less
                // join points from unit-returning if-then blocks). Record ALL live VRegs
                // so the next Goto can reconcile against them.
                let locs = System.Collections.Generic.Dictionary<Low.VReg, Location>()
                for kvp in ctx.VRegLoc do
                    match ctx.VRegUses.TryGetValue(kvp.Key) with
                    | true, n when n > 0 -> locs.[kvp.Key] <- kvp.Value
                    | _ -> ()
                ctx.LabelLocs.[name] <- locs
                SA.Nil
        SA.seqList [moves; SA.Goto name]

    | Low.MultiLabel blocks ->
        // Pre-allocate parameter VRegs for join point blocks and save LabelLocs
        // so Goto can reconcile register locations for the join parameters.
        let joinParamLocs = System.Collections.Generic.Dictionary<string, System.Collections.Generic.Dictionary<Low.VReg, Location>>()
        for (name, parms, _) in blocks do
            if not parms.IsEmpty then
                for vr in parms do
                    allocate ctx vr |> ignore
                    ctx.VRegIsPtr.[vr] <- false
                    trackPtrSlot ctx vr
                // LabelLocs only needs join params for Goto reconciliation
                let paramLocs = System.Collections.Generic.Dictionary<Low.VReg, Location>()
                for vr in parms do
                    paramLocs.[vr] <- ctx.VRegLoc.[vr]
                ctx.LabelLocs.[name] <- paramLocs
                joinParamLocs.[name] <- paramLocs

        let items = ResizeArray<string * SA.S>()
        for (name, parms, body) in blocks do
            // Update VReg locations from LabelLocs (populated by Goto reconciliation).
            // This handles both join parameters AND free variables that were reconciled
            // across branches (e.g., when one branch spills VRegs via function calls).
            match ctx.LabelLocs.TryGetValue(name) with
            | true, allLocs ->
                for kvp in allLocs do
                    match ctx.VRegLoc.TryGetValue(kvp.Key) with
                    | true, currentLoc when currentLoc <> kvp.Value ->
                        match currentLoc with
                        | InReg r when not (List.contains r ctx.FreeRegs) ->
                            ctx.FreeRegs <- r :: ctx.FreeRegs
                        | _ -> ()
                    | _ -> ()
                    ctx.VRegLoc.[kvp.Key] <- kvp.Value
            | _ ->
                // Fallback: use join parameter locations if available
                match joinParamLocs.TryGetValue(name) with
                | true, paramLocs ->
                    for kvp in paramLocs do
                        ctx.VRegLoc.[kvp.Key] <- kvp.Value
                | _ -> ()
            items.Add((name, gen ctx body))
        SA.LabelBlock (List.ofSeq items)

    | Low.LetTry(body, catchVreg, catchBody, inExpr) ->
        // Allocate handler frame on stack (32 bytes)
        ctx.StackOffset <- ctx.StackOffset - 32
        let frameBase = ctx.StackOffset
        let tryEntryLbl = freshLabel "try_entry"
        let catchLbl = freshLabel "catch"
        let afterLbl = freshLabel "after_catch"

        // Allocate catch variable
        let catchLoc = allocate ctx catchVreg
        ctx.VRegIsPtr.[catchVreg] <- true
        trackPtrSlot ctx catchVreg

        // Entry block: setup handler frame + body + normal exit
        let entryCode = SA.seqList [
            // Setup handler frame
            SA.Instr(movRegMemDisp32 Reg.RCX Reg.R14 Ctx.CtxOff.ExnChain)
            SA.Instr(movMemDisp32Reg Reg.RBP (frameBase) Reg.RCX)
            SA.LeaLabel(Reg.RCX, catchLbl)
            SA.Instr(movMemDisp32Reg Reg.RBP (frameBase + 8) Reg.RCX)
            SA.Instr(movMemDisp32Reg Reg.RBP (frameBase + 16) Reg.RBP)
            SA.Instr(movMemDisp32Reg Reg.RBP (frameBase + 24) Reg.RSP)
            SA.Instr(leaRegMemDisp32 Reg.RCX Reg.RBP frameBase)
            SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.ExnChain Reg.RCX)
            // Body
            gen ctx body
            // Normal exit: restore previous handler
            SA.Instr(movRegMemDisp32 Reg.RCX Reg.RBP frameBase)
            SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.ExnChain Reg.RCX)
            SA.Goto afterLbl
        ]

        // Catch block: exception value → catchVreg, then run catchBody
        let catchCode = SA.seqList [
            SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
            SA.Instr(movRegMemDisp32 Reg.RAX Reg.R14 Ctx.CtxOff.ExnValue)
            storeTo catchLoc
            gen ctx catchBody
            SA.Goto afterLbl
        ]

        // After block: continuation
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
            SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.ExnValue Reg.RAX)
            // Load handler frame from ExnChain
            SA.Instr(movRegMemDisp32 Reg.RCX Reg.R14 Ctx.CtxOff.ExnChain)
            // Pop handler: [R14+ExnChain] = [frame + 0] (previous handler)
            SA.Instr(movRegMemDisp32 Reg.RDX Reg.RCX 0)
            SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.ExnChain Reg.RDX)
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

/// Main entry point prologue (called from .NET via delegate)
/// Saves R12/R14/RBX, sets R14=RDI (context), loads R12 from context
let private genMainPrologue (frameSize: int) = SA.seqList [
    SA.Instr(X64.push Reg.RBP)
    SA.Instr(X64.movRegReg Reg.RBP Reg.RSP)
    SA.Instr(X64.subImm32 Reg.RSP frameSize)
    SA.Instr(movMemDisp32Reg Reg.RBP -8 Reg.R12)
    SA.Instr(movMemDisp32Reg Reg.RBP -16 Reg.R14)
    SA.Instr(movMemDisp32Reg Reg.RBP -24 Reg.RBX)
    SA.Instr(X64.movRegReg Reg.R14 Reg.RDI)
    SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
]

/// Internal function prologue (called from other compiled code)
/// R14 already set, saves RBX, loads R12 from context
let private genInternalPrologue (frameSize: int) = SA.seqList [
    SA.Instr(X64.push Reg.RBP)
    SA.Instr(X64.movRegReg Reg.RBP Reg.RSP)
    SA.Instr(X64.subImm32 Reg.RSP frameSize)
    SA.Instr(movMemDisp32Reg Reg.RBP -8 Reg.RBX)
    SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
]

/// Internal function epilogue — sync R12, restore RBX, standard frame teardown
let private internalEpilogue = SA.seqList [
    SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
    SA.Instr(movRegMemDisp32 Reg.RBX Reg.RBP -8)
    SA.Instr(X64.movRegReg Reg.RSP Reg.RBP)
    SA.Instr(X64.pop Reg.RBP)
    SA.Ret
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
                    : byte[] * RtGc.StackMapEntry[] * int[] =
    labelCounter <- 0
    isMainFunction <- isMain
    // For closure functions, first param is __env (the closure pointer)
    let envVreg = if isMain then None else match paramVregs with vr :: _ -> Some vr | _ -> None
    let ctx = mkCtx e funcIds builtinIds typeDescs envVreg isMain sharedStringPool
    ctx.SafepointCount <- startingSafepointId
    // Bind parameter VRegs to argument registers
    // First 6 args in registers: RDI, RSI, RDX, RCX, R8, R9
    // Overflow args on stack at [RBP+16], [RBP+24], etc.
    let argRegs = [| Reg.RDI; Reg.RSI; Reg.RDX; Reg.RCX; Reg.R8; Reg.R9 |]
    let paramBinds =
        paramVregs |> List.mapi (fun i vr ->
            if i < argRegs.Length then
                let loc = allocate ctx vr
                ctx.VRegIsPtr.[vr] <- true // conservative
                match loc with
                | InReg reg -> SA.Instr(X64.movRegReg reg argRegs.[i])
                | OnStack offset ->
                    ctx.AllPointerSlots.Add(offset) |> ignore
                    SA.Instr(movMemDisp32Reg Reg.RBP offset argRegs.[i])
            else
                // Overflow arg: load from caller's stack frame [RBP+16+8*(i-6)]
                let srcOffset = 16 + (i - argRegs.Length) * 8
                let loc = allocate ctx vr
                ctx.VRegIsPtr.[vr] <- true // conservative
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
        let patched = entry.FrameSlots |> Array.map (fun off ->
            if off <= -1_000_000 then
                let regVal = -(off + 1_000_000)
                let reg = enum<Reg>(regVal)
                regGcPushOffset frameSize reg
            else off)
        ctx.StackMaps.[i] <- { entry with FrameSlots = patched }
    let prologue = if isMain then genMainPrologue frameSize else genInternalPrologue frameSize
    let asm = SA.seqList [prologue; paramBinds; body]
    let code = SA.compile backend funcName asm
    let ptrSlots = ctx.AllPointerSlots |> Seq.toArray
    (code, ctx.StackMaps.ToArray(), ptrSlots)

/// Generate structured assembly from LowIR, wrapped in function prologue/epilogue
/// Returns (asm, TypeDescTable, StackMapEntry[])
let generateWithRuntime (e: Low.Expr) : SA.S * TypeDescTable * RtGc.StackMapEntry[] =
    labelCounter <- 0
    let funcIds = System.Collections.Generic.Dictionary<string, int>()
    let builtinIds = System.Collections.Generic.Dictionary<string, int>()
    let typeDescs = TypeDescTable()
    isMainFunction <- true
    let ctx = mkCtx e funcIds builtinIds typeDescs None true None
    let body = gen ctx e
    // Compute frame size from actual stack usage
    let rawFrameNeeded = -(ctx.StackOffset) + 256
    let frameSize = max 4096 (((rawFrameNeeded) + 15) / 16 * 16)
    // Patch stack map sentinel values
    for i in 0 .. ctx.StackMaps.Count - 1 do
        let entry = ctx.StackMaps.[i]
        let patched = entry.FrameSlots |> Array.map (fun off ->
            if off <= -1_000_000 then
                let regVal = -(off + 1_000_000)
                let reg = enum<Reg>(regVal)
                regGcPushOffset frameSize reg
            else off)
        ctx.StackMaps.[i] <- { entry with FrameSlots = patched }
    let asm = SA.seqList [genMainPrologue frameSize; body]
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
