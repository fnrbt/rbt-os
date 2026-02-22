/// Structured assembly - AST → CFG → Passes → Emit
module Fsc.Asm.StructuredAsm

open System.Collections.Generic
open Fsc.Asm.Encoding
open Fsc.Asm.BackendInterface

// ============================================================================
// AST - High-level structured assembly
// ============================================================================

/// Assembly statement
type S =
    | Nil
    | Seq of S * S
    | Instr of byte[]
    | Goto of string
    | Br of Cond * tLabel:string * fLabel:string
    | Ret
    | LabelBlock of (string * S) list
    | CallSym of string
    | CallLabel of string
    | CallAddr of int64
    | LeaLabel of Reg * string

/// Helper: sequence statements, dropping Nil
let rec seqList (stmts: S list) : S =
    match stmts with
    | [] -> Nil
    | [s] -> s
    | s :: rest ->
        match s with
        | Nil -> seqList rest
        | _ ->
            match seqList rest with
            | Nil -> s
            | rest' -> Seq(s, rest')

// ============================================================================
// CFG IR - Control flow graph
// ============================================================================

type CInstr =
    | CRaw of byte[]
    | CCallSym of string
    | CCallLabel of int
    | CCallAddr of int64
    | CLeaLabel of Reg * int

type CTerm =
    | CJmp of int
    | CJcc of Cond * t:int * f:int
    | CRet

type CBlock = {
    Insns: ResizeArray<CInstr>
    mutable Term: CTerm option
}

type CFunc = {
    Blocks: CBlock[]
    Entry: int
    LabelMap: Map<string, int>
}

// ============================================================================
// Lowering - AST → CFG
// ============================================================================

type private LowerCtx = {
    FuncName: string
    ModuleFuncs: Map<string, CFunc>
    Blocks: ResizeArray<CBlock>
    LabelScopes: Stack<Dictionary<string, int>>
    mutable TopLevelLabels: Map<string, int>
}

let private newBlock (ctx: LowerCtx) =
    let idx = ctx.Blocks.Count
    ctx.Blocks.Add({ Insns = ResizeArray(); Term = None })
    idx

let private newDeadBlock (ctx: LowerCtx) = newBlock ctx

let private appendInstr (ctx: LowerCtx) (blockIdx: int) (instr: CInstr) =
    let block = ctx.Blocks.[blockIdx]
    if block.Term.IsSome then
        failwithf "Cannot emit after block terminated in %s" ctx.FuncName
    block.Insns.Add(instr)

let private setTerm (ctx: LowerCtx) (blockIdx: int) (term: CTerm) =
    let block = ctx.Blocks.[blockIdx]
    if block.Term.IsSome then
        failwithf "Block already terminated in %s" ctx.FuncName
    block.Term <- Some term

let private resolveLabel (ctx: LowerCtx) (name: string) : int =
    let mutable result = None
    for scope in ctx.LabelScopes do
        if result.IsNone then
            match scope.TryGetValue(name) with
            | true, idx ->
                result <- Some idx
            | false, _ -> ()
    match result with
    | Some idx -> idx
    | None ->
        match ctx.TopLevelLabels.TryFind(name) with
        | Some idx -> idx
        | None -> failwithf "Undefined label '%s' in %s" name ctx.FuncName

let rec private lowerStmt (ctx: LowerCtx) (stmt: S) (cur: int) : int =
    let mutable s = stmt
    let mutable c = cur
    let mutable running = true
    while running do
        match s with
        | Nil -> running <- false

        | Seq(left, right) ->
            c <- lowerStmt ctx left c
            s <- right

        | Instr bytes ->
            appendInstr ctx c (CRaw bytes)
            running <- false

        | CallSym name ->
            if not (ctx.ModuleFuncs.ContainsKey(name)) then
                failwithf "Undefined CallSym '%s' in %s" name ctx.FuncName
            appendInstr ctx c (CCallSym name)
            running <- false

        | CallLabel label ->
            let blockIdx = resolveLabel ctx label
            appendInstr ctx c (CCallLabel blockIdx)
            running <- false

        | CallAddr addr ->
            appendInstr ctx c (CCallAddr addr)
            running <- false

        | LeaLabel(reg, label) ->
            let blockIdx = resolveLabel ctx label
            appendInstr ctx c (CLeaLabel(reg, blockIdx))
            running <- false

        | Ret ->
            setTerm ctx c CRet
            c <- newDeadBlock ctx
            running <- false

        | Goto label ->
            let tgt = resolveLabel ctx label
            setTerm ctx c (CJmp tgt)
            c <- newDeadBlock ctx
            running <- false

        | Br(cond, tLabel, fLabel) ->
            let t = resolveLabel ctx tLabel
            let f = resolveLabel ctx fLabel
            setTerm ctx c (CJcc(cond, t, f))
            c <- newDeadBlock ctx
            running <- false

        | LabelBlock items ->
            c <- lowerLabelBlock ctx items c
            running <- false
    c

and private lowerLabelBlock (ctx: LowerCtx) (items: (string * S) list) (cur: int) : int =
    if items.IsEmpty then cur
    else
        let scope = Dictionary<string, int>()
        let created = ResizeArray<int>()

        for (label, _) in items do
            if scope.ContainsKey(label) then
                failwithf "Duplicate label '%s' in %s" label ctx.FuncName
            let blockIdx = newBlock ctx
            scope.[label] <- blockIdx
            created.Add(blockIdx)
            ctx.TopLevelLabels <- ctx.TopLevelLabels |> Map.add label blockIdx

        ctx.LabelScopes.Push(scope)

        let block = ctx.Blocks.[cur]
        if block.Term.IsNone then
            setTerm ctx cur (CJmp created.[0])
        let mutable continuation = newDeadBlock ctx

        for i = 0 to items.Length - 1 do
            let (label, body) = items.[i]
            let blockIdx = scope.[label]
            let mutable bodyCur = lowerStmt ctx body blockIdx
            let bodyBlock = ctx.Blocks.[bodyCur]
            let isLast = i = items.Length - 1

            if bodyBlock.Term.IsNone then
                if not isLast then
                    setTerm ctx bodyCur (CJmp created.[i + 1])
                    bodyCur <- newDeadBlock ctx
                else
                    continuation <- bodyCur
            elif isLast then
                continuation <- newDeadBlock ctx

        ctx.LabelScopes.Pop() |> ignore
        continuation

let lowerToCfg (funcName: string) (moduleFuncs: Map<string, CFunc>) (body: S) : CFunc =
    let ctx = {
        FuncName = funcName
        ModuleFuncs = moduleFuncs
        Blocks = ResizeArray<CBlock>()
        LabelScopes = Stack<Dictionary<string, int>>()
        TopLevelLabels = Map.empty
    }

    let entry = newBlock ctx
    let cur = lowerStmt ctx body entry

    let lastBlock = ctx.Blocks.[cur]
    if lastBlock.Term.IsNone then
        setTerm ctx cur CRet

    { Blocks = ctx.Blocks.ToArray(); Entry = entry; LabelMap = ctx.TopLevelLabels }

// ============================================================================
// Passes - Optimization and placement
// ============================================================================

/// P1: Branch folding (iterate to fixpoint)
let private branchFolding (func: CFunc) : bool =
    let mutable changed = false
    let blocks = func.Blocks

    let preds = Array.create blocks.Length []
    for i = 0 to blocks.Length - 1 do
        match blocks.[i].Term with
        | Some (CJmp tgt) ->
            preds.[tgt] <- i :: preds.[tgt]
        | Some (CJcc(_, t, f)) ->
            preds.[t] <- i :: preds.[t]
            preds.[f] <- i :: preds.[f]
        | _ -> ()

    let isEmptyForwarder idx =
        blocks.[idx].Insns.Count = 0 &&
        match blocks.[idx].Term with
        | Some (CJmp _) -> true
        | _ -> false

    let isJustRet idx =
        blocks.[idx].Insns.Count = 0 &&
        match blocks.[idx].Term with
        | Some CRet -> true
        | _ -> false

    let redirect fromIdx oldTgt newTgt =
        let block = blocks.[fromIdx]
        match block.Term with
        | Some (CJmp tgt) when tgt = oldTgt ->
            block.Term <- Some (CJmp newTgt)
            changed <- true
        | Some (CJcc(cond, t, f)) ->
            let newT = if t = oldTgt then newTgt else t
            let newF = if f = oldTgt then newTgt else f
            if newT <> t || newF <> f then
                block.Term <- Some (CJcc(cond, newT, newF))
                changed <- true
        | _ -> ()

    for idx = 0 to blocks.Length - 1 do
        if isEmptyForwarder idx then
            match blocks.[idx].Term with
            | Some (CJmp target) ->
                for predIdx in preds.[idx] do
                    redirect predIdx idx target
            | _ -> ()

    for idx = 0 to blocks.Length - 1 do
        match blocks.[idx].Term with
        | Some (CJmp target) when isJustRet target ->
            blocks.[idx].Term <- Some CRet
            changed <- true
        | _ -> ()

    for idx = 0 to blocks.Length - 1 do
        if isJustRet idx then
            for predIdx in preds.[idx] do
                match blocks.[predIdx].Term with
                | Some (CJmp tgt) when tgt = idx ->
                    blocks.[predIdx].Term <- Some CRet
                    changed <- true
                | Some (CJcc(cond, t, f)) ->
                    if (t = idx || isJustRet t) && (f = idx || isJustRet f) then
                        blocks.[predIdx].Term <- Some CRet
                        changed <- true
                | _ -> ()

    for idx = 0 to blocks.Length - 1 do
        match blocks.[idx].Term with
        | Some (CJmp target) ->
            if isEmptyForwarder target then
                match blocks.[target].Term with
                | Some (CJmp finalTarget) ->
                    blocks.[idx].Term <- Some (CJmp finalTarget)
                    changed <- true
                | _ -> ()
        | Some (CJcc(cond, t, f)) ->
            let newT =
                if isEmptyForwarder t then
                    match blocks.[t].Term with
                    | Some (CJmp finalT) -> finalT
                    | _ -> t
                else t
            let newF =
                if isEmptyForwarder f then
                    match blocks.[f].Term with
                    | Some (CJmp finalF) -> finalF
                    | _ -> f
                else f
            if newT <> t || newF <> f then
                blocks.[idx].Term <- Some (CJcc(cond, newT, newF))
                changed <- true
        | _ -> ()

    changed

/// Run branch folding to fixpoint
let private runBranchFolding (func: CFunc) =
    let mutable iterations = 0
    let mutable keepGoing = true
    while keepGoing && iterations < 100 do
        keepGoing <- branchFolding func
        iterations <- iterations + 1

/// P2: Block placement and fall-through formation
type private BlockOrder = {
    Order: int[]
    FallsThrough: bool[]
}

let private blockPlacement (func: CFunc) : BlockOrder =
    let visited = HashSet<int>()
    let order = ResizeArray<int>()

    let rec visit idx =
        if not (visited.Contains(idx)) && idx < func.Blocks.Length then
            visited.Add(idx) |> ignore
            order.Add(idx)

            match func.Blocks.[idx].Term with
            | Some (CJmp tgt) -> visit tgt
            | Some (CJcc(_, t, f)) ->
                visit t
                visit f
            | Some CRet | None -> ()

    visit func.Entry

    for (KeyValue(label, blockIdx)) in func.LabelMap do
        visit blockIdx

    let orderArr = order.ToArray()
    let fallsThrough = Array.create orderArr.Length false

    for i = 0 to orderArr.Length - 2 do
        let blockIdx = orderArr.[i]
        let nextBlockIdx = orderArr.[i + 1]

        match func.Blocks.[blockIdx].Term with
        | Some (CJmp tgt) when tgt = nextBlockIdx ->
            fallsThrough.[i] <- true
        | Some (CJcc(_, t, f)) ->
            if f = nextBlockIdx then
                fallsThrough.[i] <- true
        | _ -> ()

    { Order = orderArr; FallsThrough = fallsThrough }

/// P3: Jump relaxation (rel8 vs rel32)
type private JumpSize = Short | Near

let private jumpRelaxation (func: CFunc) (ordering: BlockOrder) : Map<int, JumpSize> =
    let jumpSizes = Dictionary<int, JumpSize>()
    for i = 0 to ordering.Order.Length - 1 do
        let blockIdx = ordering.Order.[i]
        match func.Blocks.[blockIdx].Term with
        | Some (CJmp _) -> jumpSizes.[blockIdx] <- Near
        | Some (CJcc _) -> jumpSizes.[blockIdx] <- Near
        | _ -> ()

    jumpSizes |> Seq.map (fun kvp -> kvp.Key, kvp.Value) |> Map.ofSeq

// ============================================================================
// Emitter - CFG → bytes using backend encoder
// ============================================================================

type private JumpPatch = {
    Pos: int
    Target: int
    IsRel32: bool
}

type private CallPatch = {
    Pos: int
    TargetBlock: int
}

type private AddrCallPatch = {
    Pos: int
    TargetAddr: int64
}

/// Address patch to be applied after loading code
type AddrPatch = {
    Offset: int
    Target: int64
}

let emitWithAddrPatches (backend: IBackend) (func: CFunc) : byte[] * AddrPatch list * Map<string, int> =
    runBranchFolding func
    let ordering = blockPlacement func
    let jumpSizes = jumpRelaxation func ordering

    let code = ResizeArray<byte>()
    let blockOffsets = Array.create func.Blocks.Length -1
    let jumpPatches = ResizeArray<JumpPatch>()
    let callPatches = ResizeArray<CallPatch>()
    let addrPatches = ResizeArray<AddrCallPatch>()

    for i = 0 to ordering.Order.Length - 1 do
        let idx = ordering.Order.[i]
        blockOffsets.[idx] <- code.Count
        let block = func.Blocks.[idx]

        for instr in block.Insns do
            match instr with
            | CRaw bytes -> code.AddRange(bytes)
            | CCallSym name ->
                code.AddRange(X64.nop())
            | CCallLabel blockIdx ->
                code.Add(0xE8uy)
                let patchPos = code.Count
                callPatches.Add({ Pos = patchPos; TargetBlock = blockIdx })
                code.AddRange([| 0uy; 0uy; 0uy; 0uy |])
            | CCallAddr addr ->
                code.Add(0x48uy)
                code.Add(0xB8uy)
                let addrBytes = System.BitConverter.GetBytes(addr)
                code.AddRange(addrBytes)
                code.Add(0xFFuy)
                code.Add(0xD0uy)
            | CLeaLabel(reg, blockIdx) ->
                let (rexByte, regBits) =
                    match reg with
                    | Reg.RAX -> (0x48uy, 0uy)
                    | Reg.RCX -> (0x48uy, 1uy)
                    | Reg.RDX -> (0x48uy, 2uy)
                    | Reg.RBX -> (0x48uy, 3uy)
                    | Reg.RSP -> (0x48uy, 4uy)
                    | Reg.RBP -> (0x48uy, 5uy)
                    | Reg.RSI -> (0x48uy, 6uy)
                    | Reg.RDI -> (0x48uy, 7uy)
                    | Reg.R8 -> (0x4Cuy, 0uy)
                    | Reg.R9 -> (0x4Cuy, 1uy)
                    | Reg.R10 -> (0x4Cuy, 2uy)
                    | Reg.R11 -> (0x4Cuy, 3uy)
                    | Reg.R12 -> (0x4Cuy, 4uy)
                    | Reg.R13 -> (0x4Cuy, 5uy)
                    | Reg.R14 -> (0x4Cuy, 6uy)
                    | Reg.R15 -> (0x4Cuy, 7uy)
                let modRM = (regBits <<< 3) ||| 0b101uy
                code.Add(rexByte)
                code.Add(0x8Duy)
                code.Add(modRM)
                let patchPos = code.Count
                callPatches.Add({ Pos = patchPos; TargetBlock = blockIdx })
                code.AddRange([| 0uy; 0uy; 0uy; 0uy |])

        let canFallThrough = i < ordering.Order.Length - 1
        let nextBlock = if canFallThrough then Some ordering.Order.[i + 1] else None

        match block.Term with
        | Some CRet ->
            code.AddRange(backend.EncodeRet())

        | Some (CJmp tgt) ->
            if ordering.FallsThrough.[i] && Some tgt = nextBlock then
                ()
            else
                let patchPos = code.Count + 1
                jumpPatches.Add({ Pos = patchPos; Target = tgt; IsRel32 = true })
                code.AddRange(backend.EncodeJmpRel32 0)

        | Some (CJcc(cond, t, f)) ->
            let useFallThrough = ordering.FallsThrough.[i] && Some f = nextBlock

            code.AddRange(backend.EncodeCondTest cond)

            let condPatchPos = code.Count + 2
            jumpPatches.Add({ Pos = condPatchPos; Target = t; IsRel32 = true })
            code.AddRange(backend.EncodeJccRel32 cond 0)

            if not useFallThrough then
                let uncondPatchPos = code.Count + 1
                jumpPatches.Add({ Pos = uncondPatchPos; Target = f; IsRel32 = true })
                code.AddRange(backend.EncodeJmpRel32 0)

        | None ->
            failwithf "Reachable block %d has no terminator" idx

    for patch in jumpPatches do
        let targetOffset = blockOffsets.[patch.Target]
        if targetOffset < 0 then
            failwithf "Jump to unreachable block %d" patch.Target

        if patch.IsRel32 then
            let offset = targetOffset - (patch.Pos + 4)
            code.[patch.Pos] <- byte offset
            code.[patch.Pos + 1] <- byte (offset >>> 8)
            code.[patch.Pos + 2] <- byte (offset >>> 16)
            code.[patch.Pos + 3] <- byte (offset >>> 24)
        else
            let offset = targetOffset - (patch.Pos + 1)
            if offset < -128 || offset > 127 then
                failwith "Jump too far for rel8"
            code.[patch.Pos] <- byte offset

    for patch in callPatches do
        let targetOffset = blockOffsets.[patch.TargetBlock]
        if targetOffset < 0 then failwithf "Call/LEA to unreachable block %d" patch.TargetBlock
        let offset = targetOffset - (patch.Pos + 4)
        code.[patch.Pos] <- byte offset
        code.[patch.Pos + 1] <- byte (offset >>> 8)
        code.[patch.Pos + 2] <- byte (offset >>> 16)
        code.[patch.Pos + 3] <- byte (offset >>> 24)

    let resultPatches = addrPatches |> Seq.map (fun p -> { Offset = p.Pos; Target = p.TargetAddr }) |> List.ofSeq
    let labelOffsets =
        func.LabelMap
        |> Map.map (fun _ blockIdx -> blockOffsets.[blockIdx])
    (code.ToArray(), resultPatches, labelOffsets)

let emit (backend: IBackend) (func: CFunc) : byte[] =
    let (code, _, _) = emitWithAddrPatches backend func
    code

// ============================================================================
// Public API
// ============================================================================

/// Compile structured assembly to machine code (single function)
/// Returns (code bytes, list of address patches)
let compileWithPatches (backend: IBackend) (funcName: string) (body: S) : byte[] * AddrPatch list =
    let cfg = lowerToCfg funcName Map.empty body
    let (code, patches, _) = emitWithAddrPatches backend cfg
    (code, patches)

/// Compile structured assembly to machine code (single function)
let compile (backend: IBackend) (funcName: string) (body: S) : byte[] =
    let cfg = lowerToCfg funcName Map.empty body
    emit backend cfg
