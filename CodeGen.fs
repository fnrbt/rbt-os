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
    | Low.Label(_, body) -> countUses counts body
    | Low.Goto _ -> ()
    | Low.MultiLabel blocks -> blocks |> List.iter (fun (_, _, body) -> countUses counts body)
    | Low.LetTry(body, _, inExpr) -> countUses counts body; countUses counts inExpr
    | Low.Throw a -> countAtomUse counts a

/// R8-R11, RSI, RDI, RBX are allocatable
/// RAX, RCX, RDX are scratch
/// R12 = cached AllocPtr (callee-saved)
/// R14 = context base (callee-saved)
let allocatableRegs = [Reg.R8; Reg.R9; Reg.R10; Reg.R11; Reg.RSI; Reg.RDI; Reg.RBX]

let private mkCtx (e: Low.Expr) =
    let uses = System.Collections.Generic.Dictionary()
    countUses uses e
    {
        FreeRegs = allocatableRegs
        VRegLoc = System.Collections.Generic.Dictionary()
        VRegIsPtr = System.Collections.Generic.Dictionary()
        VRegUses = uses
        // -8 = saved R12, -16 = saved R14, -24+ = VReg spills
        StackOffset = -24
        TypeDescs = TypeDescTable()
        StackMaps = ResizeArray()
        SafepointCount = 0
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

let private free (ctx: AllocCtx) (vr: Low.VReg) =
    match ctx.VRegLoc.TryGetValue(vr) with
    | true, InReg reg ->
        ctx.FreeRegs <- reg :: ctx.FreeRegs
        ctx.VRegLoc.Remove(vr) |> ignore
    | true, OnStack _ ->
        ctx.VRegLoc.Remove(vr) |> ignore
    | _ -> ()

// ============================================================================
// Load / Store helpers
// ============================================================================

let private loadAtom (ctx: AllocCtx) (a: Low.Atom) : SA.S =
    match a with
    | Low.Lit(LIR.LInt n) -> SA.Instr(X64.movImm64 Reg.RAX (uint64 n))
    | Low.Lit(LIR.LFloat _) -> SA.Instr(X64.movImm64 Reg.RAX 0UL)
    | Low.Lit(LIR.LBool b) -> SA.Instr(X64.movImm64 Reg.RAX (if b then 1UL else 0UL))
    | Low.Lit(LIR.LChar c) -> SA.Instr(X64.movImm64 Reg.RAX (uint64 (int c)))
    | Low.Lit(LIR.LString _) -> SA.Instr(X64.movImm64 Reg.RAX 0UL)
    | Low.Lit LIR.LUnit -> SA.Instr(X64.movImm64 Reg.RAX 0UL)
    | Low.Vreg vr ->
        match ctx.VRegLoc.TryGetValue(vr) with
        | true, InReg reg ->
            if reg = Reg.RAX then SA.Nil
            else SA.Instr(X64.movRegReg Reg.RAX reg)
        | true, OnStack offset ->
            SA.Instr(movRegMemDisp32 Reg.RAX Reg.RBP offset)
        | false, _ ->
            SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)

let private loadAtomTo (ctx: AllocCtx) (a: Low.Atom) (dest: Reg) : SA.S =
    match a with
    | Low.Lit(LIR.LInt n) -> SA.Instr(X64.movImm64 dest (uint64 n))
    | Low.Lit(LIR.LFloat _) -> SA.Instr(X64.movImm64 dest 0UL)
    | Low.Lit(LIR.LBool b) -> SA.Instr(X64.movImm64 dest (if b then 1UL else 0UL))
    | Low.Lit(LIR.LChar c) -> SA.Instr(X64.movImm64 dest (uint64 (int c)))
    | Low.Lit(LIR.LString _) -> SA.Instr(X64.movImm64 dest 0UL)
    | Low.Lit LIR.LUnit -> SA.Instr(X64.movImm64 dest 0UL)
    | Low.Vreg vr ->
        match ctx.VRegLoc.TryGetValue(vr) with
        | true, InReg reg ->
            if reg = dest then SA.Nil
            else SA.Instr(X64.movRegReg dest reg)
        | true, OnStack offset ->
            SA.Instr(movRegMemDisp32 dest Reg.RBP offset)
        | false, _ ->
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
        SA.seqList [loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX; SA.Instr(cqo()); SA.Instr(idivReg Reg.RCX)]
    | IRem _, [a; b] ->
        SA.seqList [
            loadAtomTo ctx a Reg.RAX; loadAtomTo ctx b Reg.RCX
            SA.Instr(cqo()); SA.Instr(idivReg Reg.RCX)
            SA.Instr(X64.movRegReg Reg.RAX Reg.RDX)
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
    | FAdd, _ | FSub, _ | FMul, _ | FDiv, _ | FRem, _ | FNeg, _ | FCmp _, _ ->
        SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX)
    | _ -> SA.Instr(X64.int3())

// ============================================================================
// Bump allocation helper
// ============================================================================

let mutable private labelCounter = 0
let private freshLabel prefix =
    labelCounter <- labelCounter + 1
    sprintf "%s_%d" prefix labelCounter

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
            // Sync R12 → context
            SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
            // Call GC trampoline(stackMapId, RSP)
            SA.Instr(X64.movImm64 Reg.RDI (uint64 ctx.SafepointCount))
            SA.Instr(X64.movRegReg Reg.RSI Reg.RSP)
            SA.Instr(movRegMemDisp32 Reg.RAX Reg.R14 Ctx.CtxOff.GcTrampoline)
            SA.Instr(X64.callReg Reg.RAX)
            // Reload R12 from context
            SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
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
// Epilogue helper
// ============================================================================

let private genEpilogue : SA.S =
    SA.seqList [
        // Sync R12 → context[AllocPtr]
        SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
        // Restore callee-saved regs
        SA.Instr(movRegMemDisp32 Reg.R12 Reg.RBP -8)
        SA.Instr(movRegMemDisp32 Reg.R14 Reg.RBP -16)
        // Standard epilogue
        SA.Instr(X64.movRegReg Reg.RSP Reg.RBP)
        SA.Instr(X64.pop Reg.RBP)
        SA.Ret
    ]

// ============================================================================
// Main code generation
// ============================================================================

let rec private gen (ctx: AllocCtx) (e: Low.Expr) : SA.S =
    match e with
    | Low.LetAtom(vr, atom, body) ->
        let loc = allocate ctx vr
        let isPtr = match atom with
                    | Low.Vreg src -> ctx.VRegIsPtr.TryGetValue(src) |> function true, v -> v | _ -> false
                    | Low.Lit _ -> false
        ctx.VRegIsPtr.[vr] <- isPtr
        let load = loadAtom ctx atom
        freeAtom ctx atom
        let store = storeTo loc
        SA.seqList [load; store; gen ctx body]

    | Low.LetPrim(vr, op, args, body) ->
        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- false
        let code = genBinOp ctx op args
        freeAtoms ctx args
        let store = storeTo loc
        SA.seqList [code; store; gen ctx body]

    // ========================================================================
    // Allocation: LetAlloc, LetNewObj, LetNewArray, LetMakeClosure
    // ========================================================================

    | Low.LetAlloc(vr, _typeName, tag, fields, body) ->
        let numFields = List.length fields
        let totalSize = 8 + numFields * 8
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
        SA.seqList [
            allocCode
            SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
            storeTo loc
            gen ctx body
        ]

    | Low.LetNewObj(vr, _ty, args, body) ->
        let numFields = List.length args
        let totalSize = 8 + numFields * 8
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
        SA.seqList [
            allocCode
            SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
            storeTo loc
            gen ctx body
        ]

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
        SA.seqList [
            allocCode
            SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
            storeTo loc
            gen ctx body
        ]

    | Low.LetMakeClosure(vr, _funcName, env, body) ->
        let numEnv = List.length env
        let slotCount = 1 + numEnv  // slot 0 = funcPtr, rest = env
        let totalSize = 8 + slotCount * 8
        // slot 0 = funcPtr (not pointer), rest = env values (pointer, conservative)
        let pointerSlots = Array.init slotCount (fun i -> i > 0)
        let typeId = ctx.TypeDescs.Register(pointerSlots)
        let headerImm = encodeHeader ObjKind.Closure 0 slotCount typeId

        let slotWrites () =
            let funcPtrWrite = SA.seqList [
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
        SA.seqList [
            allocCode
            SA.Instr(X64.movRegReg Reg.RAX Reg.RCX)
            storeTo loc
            gen ctx body
        ]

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
        let store = storeTo loc
        SA.seqList [load; fieldLoad; store; gen ctx body]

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
        SA.seqList [load; headerLoad; shift; mask; store; gen ctx body]

    // ========================================================================
    // Calls (stubs for now — need function table for full support)
    // ========================================================================

    | Low.LetCall(vr, _target, _funcName, _typeArgs, retTy, args, body) ->
        freeAtoms ctx args
        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- isPointerTy retTy
        let store = storeTo loc
        // TODO: lookup function in table, set up args, call
        SA.seqList [SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX); SA.Instr(X64.int3()); store; gen ctx body]

    | Low.LetClosureCall(vr, closure, args, retTy, body) ->
        // Load closure into RCX, funcPtr into R11, set up args, call
        let loadClosure = loadAtomTo ctx closure Reg.RCX
        freeAtom ctx closure
        // Save funcPtr (slot 0 of closure) to R11
        let loadFuncPtr = SA.Instr(movRegMemDisp32 Reg.R11 Reg.RCX 8)
        // Set RDI = closure (first arg)
        let setClosure = SA.Instr(X64.movRegReg Reg.RDI Reg.RCX)
        // Set remaining args in RSI, RDX, RCX, R8, R9
        let argRegs = [| Reg.RSI; Reg.RDX; Reg.RCX; Reg.R8; Reg.R9 |]
        let setArgs =
            args |> List.mapi (fun i arg ->
                if i < argRegs.Length then loadAtomTo ctx arg argRegs.[i]
                else SA.Nil) |> SA.seqList
        freeAtoms ctx args
        // Sync R12 → context before call
        let syncR12 = SA.Instr(movMemDisp32Reg Reg.R14 Ctx.CtxOff.AllocPtr Reg.R12)
        // Call via R11
        let call = SA.Instr(callReg Reg.R11)
        // Reload R12 after call
        let reloadR12 = SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- isPointerTy retTy
        let store = storeTo loc
        SA.seqList [
            loadClosure; loadFuncPtr; setClosure; setArgs
            syncR12; call; reloadR12
            store; gen ctx body
        ]

    | Low.LetBuiltin(vr, _builtinName, args, retTy, body) ->
        freeAtoms ctx args
        let loc = allocate ctx vr
        ctx.VRegIsPtr.[vr] <- isPointerTy retTy
        let store = storeTo loc
        // TODO: dispatch builtins
        SA.seqList [SA.Instr(X64.xorRegReg Reg.RAX Reg.RAX); store; gen ctx body]

    // ========================================================================
    // Control flow
    // ========================================================================

    | Low.Case(cond, thn, els) ->
        let condLoad = loadAtom ctx cond
        freeAtom ctx cond
        let caseLabel = freshLabel "case"
        let tLabel = freshLabel "then"
        let fLabel = freshLabel "else"
        SA.LabelBlock [
            (caseLabel, SA.seqList [
                condLoad
                SA.Instr(X64.testRegReg Reg.RAX Reg.RAX)
                SA.Br(BI.CNotZero Reg.RAX, tLabel, fLabel)
            ])
            (tLabel, gen ctx thn)
            (fLabel, gen ctx els)
        ]

    | Low.Return atom ->
        let load = loadAtom ctx atom
        freeAtom ctx atom
        SA.seqList [load; genEpilogue]

    | Low.Label(name, body) ->
        SA.LabelBlock [(name, gen ctx body)]

    | Low.Goto name ->
        SA.Goto name

    | Low.MultiLabel blocks ->
        let items = blocks |> List.map (fun (name, _parms, body) ->
            (name, gen ctx body))
        SA.LabelBlock items

    | Low.LetTry(body, _catchLabel, inExpr) ->
        SA.seqList [gen ctx body; gen ctx inExpr]

    | Low.Throw atom ->
        let load = loadAtom ctx atom
        freeAtom ctx atom
        SA.seqList [load; SA.Instr(X64.int3())]

// ============================================================================
// Entry points
// ============================================================================

/// Generate structured assembly from LowIR, wrapped in function prologue/epilogue
/// Returns (asm, TypeDescTable, StackMapEntry[])
let generateWithRuntime (e: Low.Expr) : SA.S * TypeDescTable * RtGc.StackMapEntry[] =
    labelCounter <- 0
    let ctx = mkCtx e
    let prologue = SA.seqList [
        // Standard prologue
        SA.Instr(X64.push Reg.RBP)
        SA.Instr(X64.movRegReg Reg.RBP Reg.RSP)
        SA.Instr(X64.subImm32 Reg.RSP 256)
        // Save callee-saved regs (R12, R14)
        SA.Instr(movMemDisp32Reg Reg.RBP -8 Reg.R12)
        SA.Instr(movMemDisp32Reg Reg.RBP -16 Reg.R14)
        // R14 = context base (passed in RDI)
        SA.Instr(X64.movRegReg Reg.R14 Reg.RDI)
        // R12 = cached AllocPtr from context
        SA.Instr(movRegMemDisp32 Reg.R12 Reg.R14 Ctx.CtxOff.AllocPtr)
    ]
    let body = gen ctx e
    let asm = SA.seqList [prologue; body]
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
