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
    /// Direct `call rel32` to module function #id; the displacement is filled
    /// in by the module linker (Compiler.compileModule) once layout is known.
    | CallFunc of int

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
// Combinators - high-level control flow
// ============================================================================

let private labelCounter = ref 0
let private genLabel prefix =
    labelCounter.Value <- labelCounter.Value + 1
    sprintf "__%s_%d" prefix labelCounter.Value

/// If-then-else
let If (cond: Cond) (thn: S) (els: S) : S =
    let tL = genLabel "then"
    let fL = genLabel "else"
    let dL = genLabel "done"
    Seq(Br(cond, tL, fL),
        LabelBlock [(tL, seqList [thn; Goto dL]); (fL, seqList [els; Goto dL]); (dL, Nil)])

/// If-then (no else)
let When (cond: Cond) (body: S) : S =
    let tL = genLabel "when"
    let dL = genLabel "wend"
    Seq(Br(cond, tL, dL), LabelBlock [(tL, seqList [body; Goto dL]); (dL, Nil)])

/// While loop (test at top)
let While (cond: Cond) (body: S) : S =
    let lL = genLabel "loop"
    let bL = genLabel "body"
    let eL = genLabel "exit"
    LabelBlock [(lL, Br(cond, bL, eL)); (bL, seqList [body; Goto lL]); (eL, Nil)]

/// Do-while loop (test at bottom)
let DoWhile (body: S) (cond: Cond) : S =
    let tL = genLabel "do"
    let eL = genLabel "dend"
    LabelBlock [(tL, seqList [body; Br(cond, tL, eL)]); (eL, Nil)]

/// Unroll: call f(0), f(1), ..., f(n-1) sequentially
let Unroll (n: int) (f: int -> S) : S =
    List.init n f |> seqList

// ============================================================================
// CFG IR - Control flow graph
// ============================================================================

type CInstr =
    | CRaw of byte[]
    | CCallSym of string
    | CCallLabel of int
    | CCallAddr of int64
    | CLeaLabel of Reg * int
    | CCallFunc of int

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

        | CallFunc funcId ->
            appendInstr ctx c (CCallFunc funcId)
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

/// P0: Peephole over RAX-scratch copies (x64 only).
/// CodeGen moves every value through RAX, producing `mov rax,X; mov Y,rax`
/// pairs. Within a basic block:
///   * `mov D,rax; mov rax,D`  → drop the second (RAX already equals D)
///   * `<rax := src>; mov D,rax` (or `mov [b+d],rax`) where RAX is dead
///     afterwards → a single move from src to D.
/// RAX is only considered dead if a later instruction in the same block
/// overwrites it before anything could read it; any instruction we don't
/// decode (and the block end: terminators test/return RAX) counts as a read.
/// Only exact single-instruction byte arrays of known shapes are rewritten.
type private PInsn =
    | PRR of dst: int * src: int                   // mov r64, r64
    | PImm of dst: int * imm: byte[]               // movabs r64, imm64 (8 bytes)
    | PLd of dst: int * baseR: int * disp: byte[]  // mov r64, [base+disp32]
    | PSt of baseR: int * disp: byte[] * src: int  // mov [base+disp32], r64
    | PXorRax                                      // xor rax, rax
    | POther

let private decodeP (b: byte[]) : PInsn =
    let isRexW (x: byte) = x &&& 0xF8uy = 0x48uy
    let rexR (x: byte) = if x &&& 4uy <> 0uy then 8 else 0
    let rexB (x: byte) = if x &&& 1uy <> 0uy then 8 else 0
    match b.Length with
    | 3 when isRexW b.[0] && b.[0] &&& 2uy = 0uy && b.[1] = 0x89uy && b.[2] >= 0xC0uy ->
        PRR((int b.[2] &&& 7) + rexB b.[0], ((int b.[2] >>> 3) &&& 7) + rexR b.[0])
    | 3 when b.[0] = 0x48uy && b.[1] = 0x31uy && b.[2] = 0xC0uy -> PXorRax
    | 10 when (b.[0] = 0x48uy || b.[0] = 0x49uy) && b.[1] >= 0xB8uy && b.[1] <= 0xBFuy ->
        PImm((int b.[1] - 0xB8) + rexB b.[0], b.[2..9])
    | 7 when isRexW b.[0] && b.[0] &&& 2uy = 0uy && (b.[1] = 0x8Buy || b.[1] = 0x89uy)
             && b.[2] &&& 0xC0uy = 0x80uy && b.[2] &&& 7uy <> 4uy ->
        let reg = ((int b.[2] >>> 3) &&& 7) + rexR b.[0]
        let baseR = (int b.[2] &&& 7) + rexB b.[0]
        if b.[1] = 0x8Buy then PLd(reg, baseR, b.[3..6]) else PSt(baseR, b.[3..6], reg)
    | _ -> POther

let private encRR (dst: int) (src: int) : byte[] =
    [| rex 1 (src >>> 3) 0 (dst >>> 3); 0x89uy; modrm 0b11 (src &&& 7) (dst &&& 7) |]
let private encImm (dst: int) (imm: byte[]) : byte[] =
    Array.append [| rex 1 0 0 (dst >>> 3); byte (0xB8 + (dst &&& 7)) |] imm
let private encMem (opc: byte) (reg: int) (baseR: int) (disp: byte[]) : byte[] =
    Array.append [| rex 1 (reg >>> 3) 0 (baseR >>> 3); opc; modrm 0b10 (reg &&& 7) (baseR &&& 7) |] disp

let private peepholeBlock (insns: ResizeArray<CInstr>) : bool =
    let dec i = match insns.[i] with CRaw b -> decodeP b | _ -> POther
    // Is RAX overwritten (before any possible read) after index i?
    let raxDeadAfter (i: int) =
        let mutable j = i + 1
        let mutable result = None
        while result.IsNone do
            if j >= insns.Count then result <- Some false
            else
                match dec j with
                | PRR(0, s) when s <> 0 -> result <- Some true
                | PImm(0, _) -> result <- Some true
                | PLd(0, b, _) when b <> 0 -> result <- Some true
                | PXorRax -> result <- Some true
                | PRR(d, s) when d <> 0 && s <> 0 -> j <- j + 1
                | PImm(d, _) when d <> 0 -> j <- j + 1
                | PLd(d, b, _) when d <> 0 && b <> 0 -> j <- j + 1
                | PSt(b, _, s) when b <> 0 && s <> 0 -> j <- j + 1
                | _ -> result <- Some false
            ()
        result.Value
    let mutable changed = false
    let mutable i = 0
    while i + 1 < insns.Count do
        let a = dec i
        let b = dec (i + 1)
        let replacement =
            match a, b with
            // mov D,rax ; mov rax,D  → second is a no-op
            | PRR(d, 0), PRR(0, d2) when d = d2 && d <> 0 -> Some [insns.[i]]
            // rax := S ; mov S,rax  → second is a no-op
            | PRR(0, s), PRR(d, 0) when d = s -> Some [insns.[i]]
            | PRR(0, s), PRR(d, 0) when s <> 0 && d <> 0 && raxDeadAfter (i + 1) -> Some [CRaw(encRR d s)]
            | PRR(0, s), PSt(bs, disp, 0) when s <> 0 && bs <> 0 && raxDeadAfter (i + 1) ->
                Some [CRaw(encMem 0x89uy s bs disp)]
            // Stack slots only (base RBP), never MMIO:
            // mov [rbp+d],R ; mov R,[rbp+d]  → drop the reload (R still holds the value)
            | PSt(bs, disp, r), PLd(r2, bs2, disp2) when bs = 5 && r = r2 && bs = bs2 && disp = disp2 ->
                Some [insns.[i]]
            // mov [b+d],R ; mov R2,[b+d]  → mov R2,R  (same value, no memory read)
            | PSt(bs, disp, r), PLd(r2, bs2, disp2) when bs = 5 && bs = bs2 && disp = disp2 && r <> r2 ->
                Some [insns.[i]; CRaw(encRR r2 r)]
            // rax := S ; mov rax,[rax+d]  → mov rax,[S+d]  (RAX overwritten anyway)
            | PRR(0, s), PLd(0, 0, disp) when s <> 0 && (s &&& 7) <> 4 ->
                Some [CRaw(encMem 0x8Buy 0 s disp)]
            // mov D,rax ; mov X,rax ; ... ; mov D,rax  → last one is redundant
            | PRR(d, 0), PRR(d2, 0) when d <> 0 && d2 <> 0 && d <> d2 && i + 2 < insns.Count
                                        && dec (i + 2) = PRR(d, 0) ->
                Some [insns.[i]; insns.[i + 1]; ]
                |> Option.map (fun keep -> insns.RemoveAt(i + 2); keep)
            | PImm(0, imm), PRR(d, 0) when d <> 0 && raxDeadAfter (i + 1) -> Some [CRaw(encImm d imm)]
            | PLd(0, bs, disp), PRR(d, 0) when bs <> 0 && d <> 0 && raxDeadAfter (i + 1) ->
                Some [CRaw(encMem 0x8Buy d bs disp)]
            | _ -> None
        match replacement with
        | Some rs ->
            insns.RemoveRange(i, 2)
            insns.InsertRange(i, rs)
            changed <- true
            // Re-examine the previous pair: the rewrite may enable another.
            if i > 0 then i <- i - 1
        | None -> i <- i + 1
    changed

/// FSC_NO_PEEPHOLE=1 disables the pass (for A/B checks).
let peepholeEnabled = System.Environment.GetEnvironmentVariable("FSC_NO_PEEPHOLE") <> "1"

/// Drop reg-reg moves whose destination already holds the source's value.
/// Tracks which registers are known copies of each other within the block;
/// any instruction that is not a decoded move forgets everything.
let private dropRedundantMoves (insns: ResizeArray<CInstr>) : bool =
    // cls.[r] = id of the value register r currently holds (unique ids)
    let cls = Array.init 16 id
    let mutable next = 16
    let fresh (r: int) = cls.[r] <- next; next <- next + 1
    let resetAll () = for r in 0 .. 15 do fresh r
    let mutable changed = false
    let mutable i = 0
    while i < insns.Count do
        let d = match insns.[i] with CRaw b -> decodeP b | _ -> POther
        match d with
        | PRR(dst, src) when cls.[dst] = cls.[src] ->
            insns.RemoveAt i
            changed <- true
        | PRR(dst, src) -> cls.[dst] <- cls.[src]; i <- i + 1
        | PImm(dst, _) -> fresh dst; i <- i + 1
        | PLd(dst, _, _) -> fresh dst; i <- i + 1
        | PSt _ -> i <- i + 1
        | PXorRax -> fresh 0; i <- i + 1
        | POther -> resetAll (); i <- i + 1
    changed

let private peephole (func: CFunc) =
    if arch64 then
        for block in func.Blocks do
            let mutable again = true
            while again do
                let a = dropRedundantMoves block.Insns
                let b = peepholeBlock block.Insns
                again <- a || b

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

/// P3: Jump relaxation (rel8 vs rel32) — iterative fixpoint
type private JumpSize = Short | Near

let private jumpRelaxation (backend: IBackend) (func: CFunc) (ordering: BlockOrder) : Dictionary<int, JumpSize> * Dictionary<int, JumpSize> =
    let primary = Dictionary<int, JumpSize>()    // CJmp or CJcc-conditional
    let secondary = Dictionary<int, JumpSize>()  // CJcc false-branch Jmp

    // Initialize all as Short
    for i = 0 to ordering.Order.Length - 1 do
        let idx = ordering.Order.[i]
        match func.Blocks.[idx].Term with
        | Some (CJmp _) ->
            if not ordering.FallsThrough.[i] then
                primary.[idx] <- Short
        | Some (CJcc _) ->
            primary.[idx] <- Short
            if not ordering.FallsThrough.[i] then
                secondary.[idx] <- Short
        | _ -> ()

    // Compute per-block instruction sizes (excluding terminator)
    let instrSize = Array.create func.Blocks.Length 0
    for i = 0 to ordering.Order.Length - 1 do
        let idx = ordering.Order.[i]
        let mutable sz = 0
        for instr in func.Blocks.[idx].Insns do
            sz <- sz + match instr with
                       | CRaw bytes -> bytes.Length
                       | CCallSym _ -> 1
                       | CCallLabel _ -> 5
                       | CCallAddr _ -> if arch64 then 12 else 7    // mov+call imm64 vs imm32
                       | CLeaLabel _ -> if arch64 then 7 else 6     // REX dropped on x86
                       | CCallFunc _ -> 5
        instrSize.[idx] <- sz

    let mutable changed = true
    let mutable iters = 0
    while changed && iters < 100 do
        changed <- false
        iters <- iters + 1

        // Compute block offsets with current sizes
        let offsets = Array.create func.Blocks.Length 0
        let mutable pos = 0
        for i = 0 to ordering.Order.Length - 1 do
            let idx = ordering.Order.[i]
            offsets.[idx] <- pos
            pos <- pos + instrSize.[idx]
            match func.Blocks.[idx].Term with
            | Some CRet -> pos <- pos + 1
            | Some (CJmp _) ->
                match primary.TryGetValue(idx) with
                | true, Short -> pos <- pos + backend.JmpRel8Size
                | true, Near -> pos <- pos + backend.JmpRel32Size
                | _ -> ()
            | Some (CJcc(cond, _, _)) ->
                pos <- pos + (backend.EncodeCondTest cond).Length
                match primary.TryGetValue(idx) with
                | true, Short -> pos <- pos + backend.JccRel8Size
                | true, Near -> pos <- pos + backend.JccRel32Size
                | _ -> ()
                match secondary.TryGetValue(idx) with
                | true, Short -> pos <- pos + backend.JmpRel8Size
                | true, Near -> pos <- pos + backend.JmpRel32Size
                | _ -> ()
            | None -> ()

        // Check displacements, upgrade Short→Near if needed
        for i = 0 to ordering.Order.Length - 1 do
            let idx = ordering.Order.[i]
            match func.Blocks.[idx].Term with
            | Some (CJmp tgt) ->
                match primary.TryGetValue(idx) with
                | true, Short ->
                    let jumpEnd = offsets.[idx] + instrSize.[idx] + backend.JmpRel8Size
                    let disp = offsets.[tgt] - jumpEnd
                    if disp < -128 || disp > 127 then
                        primary.[idx] <- Near
                        changed <- true
                | _ -> ()
            | Some (CJcc(cond, t, f)) ->
                let condLen = (backend.EncodeCondTest cond).Length
                match primary.TryGetValue(idx) with
                | true, Short ->
                    let jccEnd = offsets.[idx] + instrSize.[idx] + condLen + backend.JccRel8Size
                    let disp = offsets.[t] - jccEnd
                    if disp < -128 || disp > 127 then
                        primary.[idx] <- Near
                        changed <- true
                | _ -> ()
                match secondary.TryGetValue(idx) with
                | true, Short ->
                    let primSz = match primary.TryGetValue(idx) with
                                 | true, Short -> backend.JccRel8Size
                                 | _ -> backend.JccRel32Size
                    let jmpEnd = offsets.[idx] + instrSize.[idx] + condLen + primSz + backend.JmpRel8Size
                    let disp = offsets.[f] - jmpEnd
                    if disp < -128 || disp > 127 then
                        secondary.[idx] <- Near
                        changed <- true
                | _ -> ()
            | _ -> ()

    (primary, secondary)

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

/// Full emit: also returns positions (within this function's code) of LEA
/// disp32 fields that were patched function-relative but must be converted to
/// ABSOLUTE virtual addresses by the image builder (x86 only — no RIP-relative
/// addressing). The builder adds (VA of the byte after the field) to each.
let emitFull (backend: IBackend) (func: CFunc) : byte[] * AddrPatch list * Map<string, int> * int list * (int * int) list =
    if peepholeEnabled then peephole func
    runBranchFolding func
    let ordering = blockPlacement func
    let (primarySizes, secondarySizes) = jumpRelaxation backend func ordering

    let code = ResizeArray<byte>()
    let blockOffsets = Array.create func.Blocks.Length -1
    let jumpPatches = ResizeArray<JumpPatch>()
    let callPatches = ResizeArray<CallPatch>()
    let addrPatches = ResizeArray<AddrCallPatch>()
    let leaAbsPositions = ResizeArray<int>()
    // (offset of rel32 field, target funcId) for CallFunc, resolved by the linker
    let funcCallPatches = ResizeArray<int * int>()

    for i = 0 to ordering.Order.Length - 1 do
        let idx = ordering.Order.[i]
        blockOffsets.[idx] <- code.Count
        let block = func.Blocks.[idx]

        for instr in block.Insns do
            match instr with
            | CRaw bytes -> code.AddRange(bytes)
            | CCallSym name ->
                code.AddRange(X64.nop())
            | CCallFunc funcId ->
                code.Add(0xE8uy)
                funcCallPatches.Add((code.Count, funcId))
                code.AddRange([| 0uy; 0uy; 0uy; 0uy |])
            | CCallLabel blockIdx ->
                code.Add(0xE8uy)
                let patchPos = code.Count
                callPatches.Add({ Pos = patchPos; TargetBlock = blockIdx })
                code.AddRange([| 0uy; 0uy; 0uy; 0uy |])
            | CCallAddr addr ->
                if arch64 then
                    code.Add(0x48uy)
                    code.Add(0xB8uy)
                    let addrBytes = System.BitConverter.GetBytes(addr)
                    code.AddRange(addrBytes)
                else
                    code.Add(0xB8uy)
                    code.AddRange(System.BitConverter.GetBytes(int32 addr))
                code.Add(0xFFuy)
                code.Add(0xD0uy)
            | CLeaLabel(reg, blockIdx) ->
                let regBits = byte ((int reg) &&& 0x7)
                let modRM = (regBits <<< 3) ||| 0b101uy
                if arch64 then
                    code.Add(if int reg >= 8 then 0x4Cuy else 0x48uy)
                    code.Add(0x8Duy)
                    code.Add(modRM)
                else
                    // x86: LEA r32, [disp32] — absolute address. Patched
                    // function-relative here; image builder converts to VA.
                    if int reg >= 8 then failwith "x86: R8-R15 not available"
                    code.Add(0x8Duy)
                    code.Add(modRM)
                    leaAbsPositions.Add(code.Count)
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
                match primarySizes.TryGetValue(idx) with
                | true, Short ->
                    let patchPos = code.Count + 1
                    jumpPatches.Add({ Pos = patchPos; Target = tgt; IsRel32 = false })
                    code.AddRange(backend.EncodeJmpRel8 0y)
                | _ ->
                    let patchPos = code.Count + 1
                    jumpPatches.Add({ Pos = patchPos; Target = tgt; IsRel32 = true })
                    code.AddRange(backend.EncodeJmpRel32 0)

        | Some (CJcc(cond, t, f)) ->
            let useFallThrough = ordering.FallsThrough.[i] && Some f = nextBlock

            code.AddRange(backend.EncodeCondTest cond)

            match primarySizes.TryGetValue(idx) with
            | true, Short ->
                let patchPos = code.Count + 1
                jumpPatches.Add({ Pos = patchPos; Target = t; IsRel32 = false })
                code.AddRange(backend.EncodeJccRel8 cond 0y)
            | _ ->
                let patchPos = code.Count + 2
                jumpPatches.Add({ Pos = patchPos; Target = t; IsRel32 = true })
                code.AddRange(backend.EncodeJccRel32 cond 0)

            if not useFallThrough then
                match secondarySizes.TryGetValue(idx) with
                | true, Short ->
                    let patchPos = code.Count + 1
                    jumpPatches.Add({ Pos = patchPos; Target = f; IsRel32 = false })
                    code.AddRange(backend.EncodeJmpRel8 0y)
                | _ ->
                    let patchPos = code.Count + 1
                    jumpPatches.Add({ Pos = patchPos; Target = f; IsRel32 = true })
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
    (code.ToArray(), resultPatches, labelOffsets, List.ofSeq leaAbsPositions, List.ofSeq funcCallPatches)

let emitWithAddrPatches (backend: IBackend) (func: CFunc) : byte[] * AddrPatch list * Map<string, int> =
    let (code, patches, labels, _, calls) = emitFull backend func
    if not calls.IsEmpty then failwith "CallFunc requires compileWithFuncCalls (module linking)"
    (code, patches, labels)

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

/// Compile a single function, also returning LEA-absolute patch positions
/// (offsets into the returned code where a disp32 must be converted to an
/// absolute VA by the image builder — x86 only, empty on x64).
let compileFullInfo (backend: IBackend) (funcName: string) (body: S) : byte[] * int list =
    let cfg = lowerToCfg funcName Map.empty body
    let (code, _, _, leaAbs, calls) = emitFull backend cfg
    if not calls.IsEmpty then failwith "CallFunc requires compileWithFuncCalls (module linking)"
    (code, leaAbs)

/// Compile a module function. Also returns the direct-call relocations:
/// (offset of the rel32 field in the returned code, target function id).
let compileWithFuncCalls (backend: IBackend) (funcName: string) (body: S) : byte[] * (int * int) list =
    let cfg = lowerToCfg funcName Map.empty body
    let (code, _, _, _, calls) = emitFull backend cfg
    (code, calls)
