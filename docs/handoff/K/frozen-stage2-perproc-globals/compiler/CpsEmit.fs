/// Emit CPS from SSA blocks + dominator info via dom-tree walk
module Fsc.CpsEmit

open Fsc.Types
open Fsc.CfgIR
open Fsc.Dominators
open Fsc.SSA
module S = Fsc.STX
module C = Fsc.CPS

// ============================================================================
// Helpers
// ============================================================================

let private atomToValue (a: Atom) : C.Value =
    match a with
    | AVar v -> C.VVar v
    | ALit lit -> C.VLit lit

let private exprToValue (e: S.Expr) : C.Value =
    match e with
    | S.EVar(v, _) -> C.VVar v
    | S.ELit lit -> C.VLit lit
    | _ -> C.VVar "$complex"

let private contName (blockId: BlockId) : string =
    sprintf "$K_%d" blockId

/// Get phi args for an edge from `fromBlock` to `toBlock`
let private phiArgsForEdge (ssaBlocks: Map<BlockId, SSABlock>) (fromBlock: BlockId) (toBlock: BlockId) : C.Value list =
    match Map.tryFind toBlock ssaBlocks with
    | None -> []
    | Some block ->
        block.Phis |> List.map (fun phi ->
            match Map.tryFind fromBlock phi.Args with
            | Some atom -> atomToValue atom
            | None -> C.VLit(LIR.LInt 0L))

/// Detect if a block is a loop header (has a back-edge predecessor)
let private isLoopHeader (blockId: BlockId) (domInfo: DomInfo) (ssaBlocks: Map<BlockId, SSABlock>) : bool =
    match Map.tryFind blockId ssaBlocks with
    | None -> false
    | Some block ->
        block.Preds |> List.exists (fun predId ->
            // predId is dominated by blockId → it's a back-edge
            let rec dominates (a: BlockId) (b: BlockId) =
                if a = b then true
                elif b = domInfo.IDom.[b] then false  // reached root
                else dominates a (Map.find b domInfo.IDom)
            dominates blockId predId)

// ============================================================================
// Statement → CPS let-bindings
// ============================================================================

let mutable private stmtCounter = 0
let private freshName (prefix: string) =
    stmtCounter <- stmtCounter + 1
    sprintf "$%s_%d" prefix stmtCounter

/// A pending CPS let-binding, waiting for the expression it scopes over.
type private Binder = C.Expr -> C.Expr

/// Close a run of binders (in emission order) around `body`.
let private closeBinders (binders: ResizeArray<Binder>) (body: C.Expr) : C.Expr =
    let mutable r = body
    for i in binders.Count - 1 .. -1 .. 0 do
        r <- binders.[i] r
    r

// Expressions and statements are emitted by appending binders to a list and
// closing them around the block terminator at the end, rather than threading
// a continuation through every binding. The continuation version recursed once
// per binding of the whole basic block (several frames each), which overflowed
// the stack on long straight-line functions in the OS build. Recursion depth is
// now bounded by the nesting depth of a single expression.

/// Emit an STX.Expr: append its bindings to `acc`, return the value naming it.
let rec private emitExpr (acc: ResizeArray<Binder>) (e: S.Expr) : C.Value =
    let bind (prefix: string) (mk: string -> C.Expr -> C.Expr) : C.Value =
        let name = freshName prefix
        acc.Add(mk name)
        C.VVar name
    match e with
    | S.EVar(v, _) -> C.VVar v
    | S.ELit lit -> C.VLit lit
    | S.ENull _ -> C.VLit LIR.LUnit
    | S.EDefaultValue _ -> C.VLit LIR.LUnit

    | S.EOp(op, args) ->
        let vs = emitExprs acc args
        bind "op" (fun name k -> C.LetPrim(name, op, vs, k))

    | S.EAlloc(tn, tag, fields) ->
        let vs = emitExprs acc fields
        bind "alloc" (fun name k -> C.LetAlloc(name, tn, tag, vs, k))

    | S.EField(e, i) ->
        let v = emitExpr acc e
        bind "field" (fun name k -> C.LetField(name, v, i, k))

    | S.ETag e ->
        let v = emitExpr acc e
        bind "tag" (fun name k -> C.LetTag(name, v, k))

    | S.ETagTest(e, t) ->
        let v = emitExpr acc e
        let tagV = bind "tag" (fun name k -> C.LetTag(name, v, k))
        bind "tagtest" (fun name k ->
            C.LetPrim(name, ICmp(W32, Eq), [tagV; C.VLit(LIR.LInt(int64 t))], k))

    | S.EArrayGet(a, i) ->
        let va = emitExpr acc a
        let vi = emitExpr acc i
        bind "aget" (fun name k -> C.LetBuiltin(name, "array_get", [va; vi], TUnknown, k))

    | S.EMakeClosure(funcName, env) ->
        let vs = emitExprs acc env
        bind "closure" (fun name k -> C.LetMakeClosure(name, funcName, vs, k))

    | S.EEnvGet i ->
        bind "env" (fun name k -> C.LetBuiltin(name, sprintf "env_get_%d" i, [], TUnknown, k))

    | S.ELoadBox e ->
        let v = emitExpr acc e
        bind "unbox" (fun name k -> C.LetBuiltin(name, "load_box", [v], TUnknown, k))

    | S.EAllocBox e ->
        let v = emitExpr acc e
        bind "box" (fun name k -> C.LetBuiltin(name, "alloc_box", [v], TUnknown, k))

    | S.ECall(target, funcName, typeArgs, retTy, args) ->
        let targetV = target |> Option.map (emitExpr acc)
        let argsV = emitExprs acc args
        bind "call" (fun name k -> C.LetCall(name, targetV, funcName, typeArgs, retTy, argsV, k))

    | S.EClosureCall(closure, args) ->
        let cv = emitExpr acc closure
        let argsV = emitExprs acc args
        bind "ccall" (fun name k -> C.LetClosureCall(name, cv, argsV, TUnknown, k))

    | S.EBuiltin(builtinName, args) ->
        let vs = emitExprs acc args
        // per-proc globals: scalar slots are not GC references
        let rt =
            if builtinName.StartsWith "global_load:" && builtinName.EndsWith ":s" then TInt W64
            else TUnknown
        bind "builtin" (fun name k -> C.LetBuiltin(name, builtinName, vs, rt, k))

    | S.ENewArray(ty, elems) ->
        let vs = emitExprs acc elems
        bind "arr" (fun name k -> C.LetNewArray(name, ty, vs, k))

    | S.ENewObj(ty, args) ->
        let vs = emitExprs acc args
        bind "obj" (fun name k -> C.LetNewObj(name, ty, vs, k))

    | S.ETypeTest(e, _ty) ->
        let v = emitExpr acc e
        bind "typetest" (fun name k -> C.LetBuiltin(name, "type_test", [v], TUnknown, k))

    | S.EUpcast(e, _) | S.EDowncast(e, _) ->
        emitExpr acc e

    | S.EILFieldGet(e, tn, fn) ->
        let args = match e with Some e -> [emitExpr acc e] | None -> []
        bind "ilfld" (fun name k -> C.LetBuiltin(name, sprintf "il_field_get_%s_%s" tn fn, args, TUnknown, k))

    | S.EAddressOf e ->
        let v = emitExpr acc e
        bind "addr" (fun name k -> C.LetBuiltin(name, "address_of", [v], TUnknown, k))

and private emitExprs (acc: ResizeArray<Binder>) (es: S.Expr list) : C.Value list =
    // Explicit left-to-right loop: evaluation (and binding) order matters.
    let vs = ResizeArray<C.Value>()
    for e in es do
        vs.Add(emitExpr acc e)
    List.ofSeq vs

/// Continuation-style wrapper, for one-off uses (e.g. a branch condition).
let private emitExprBinding (e: S.Expr) (cont: C.Value -> C.Expr) : C.Expr =
    let acc = ResizeArray<Binder>()
    let v = emitExpr acc e
    closeBinders acc (cont v)

/// Emit a statement: append its bindings to `acc`.
let private emitStmt (acc: ResizeArray<Binder>) (stmt: S.Stmt) : unit =
    let effect (prefix: string) (builtin: string) (args: C.Value list) =
        let name = freshName prefix
        acc.Add(fun k -> C.LetBuiltin(name, builtin, args, TUnit, k))
    match stmt with
    | S.SLet(name, _, e)
    | S.SSet(name, e) ->
        let v = emitExpr acc e
        acc.Add(fun k -> C.LetVal(name, v, k))

    | S.SDo e ->
        emitExpr acc e |> ignore

    | S.SFieldSet(obj, i, v) ->
        let ov = emitExpr acc obj
        let vv = emitExpr acc v
        effect "fset" (sprintf "field_set_%d" i) [ov; vv]

    | S.SArraySet(a, i, v) ->
        let av = emitExpr acc a
        let iv = emitExpr acc i
        let vv = emitExpr acc v
        effect "aset" "array_set" [av; iv; vv]

    | S.SStoreBox(e, v) ->
        let ev = emitExpr acc e
        let vv = emitExpr acc v
        effect "sbox" "store_box" [ev; vv]

    | S.SILFieldSet(obj, tn, fn, v) ->
        let ov = obj |> Option.map (emitExpr acc)
        let vv = emitExpr acc v
        let args = match ov with Some ov -> [ov; vv] | None -> [vv]
        effect "ilfset" (sprintf "il_field_set_%s_%s" tn fn) args

    | S.SAddressSet(e, v) ->
        let ev = emitExpr acc e
        let vv = emitExpr acc v
        effect "addrset" "address_set" [ev; vv]

/// Emit a list of stmts as nested CPS bindings around `cont()`
let private emitStmts (stmts: S.Stmt list) (cont: unit -> C.Expr) : C.Expr =
    let acc = ResizeArray<Binder>()
    for s in stmts do
        emitStmt acc s
    closeBinders acc (cont())

// ============================================================================
// Emit CPS from SSA blocks
// ============================================================================

let emit (ssaBlocks: Map<BlockId, SSABlock>) (domInfo: DomInfo) (entry: BlockId) : C.Expr =
    stmtCounter <- 0

    /// Emit the terminator of a block as CPS
    let emitTerminator (blockId: BlockId) (term: CfgTerm) : C.Expr =
        match term with
        | TGoto target ->
            let args = phiArgsForEdge ssaBlocks blockId target
            C.AppCont(contName target, args)

        | TIf(cond, thenTarget, elseTarget) ->
            emitExprBinding cond (fun cv ->
                let thenArgs = phiArgsForEdge ssaBlocks blockId thenTarget
                let elseArgs = phiArgsForEdge ssaBlocks blockId elseTarget
                C.If(cv,
                     C.AppCont(contName thenTarget, thenArgs),
                     C.AppCont(contName elseTarget, elseArgs)))

        | TReturn atoms ->
            match atoms with
            | [a] -> C.Halt(atomToValue a)
            | _ -> C.Halt(C.VLit LIR.LUnit)

        | THalt atom ->
            C.Halt(atomToValue atom)

        | TThrowExn atom ->
            C.Throw(atomToValue atom)

    /// Emit a single block: stmts then terminator
    let emitBlockBody (blockId: BlockId) (block: SSABlock) : C.Expr =
        emitStmts block.Stmts (fun () -> emitTerminator blockId block.Term)

    /// Walk the dominator tree, emitting LetCont for each block
    let rec emitDomTree (blockId: BlockId) (innerExpr: C.Expr) : C.Expr =
        match Map.tryFind blockId ssaBlocks with
        | None -> innerExpr
        | Some block ->

        let phiParams = block.Phis |> List.map (fun phi -> phi.Result)
        let body = emitBlockBody blockId block

        // Emit dom-tree children as nested LetConts inside this block's body
        let children = Map.tryFind blockId domInfo.DomChildren |> Option.defaultValue []

        // Wrap children around the body (inner children first)
        let bodyWithChildren =
            children |> List.fold (fun acc childId ->
                emitDomTree childId acc) body

        // Wrap this block as a LetCont around the inner expression
        let kName = contName blockId
        C.LetCont(kName, phiParams, bodyWithChildren, innerExpr)

    // Start from the entry block
    match Map.tryFind entry ssaBlocks with
    | None -> C.Halt(C.VLit LIR.LUnit)
    | Some entryBlock ->

    let entryBody = emitBlockBody entry entryBlock
    let children = Map.tryFind entry domInfo.DomChildren |> Option.defaultValue []

    // Build children as LetConts wrapping the entry body
    children |> List.fold (fun acc childId ->
        emitDomTree childId acc) entryBody

/// Replace all Halt(v) with AppCont(contName, [v]) in a CPS expression
let rec private replaceHaltWithCont (contName: string) (expr: C.Expr) : C.Expr =
    match expr with
    | C.Halt v -> C.AppCont(contName, [v])
    | C.LetVal(n, v, body) -> C.LetVal(n, v, replaceHaltWithCont contName body)
    | C.LetPrim(n, op, args, body) -> C.LetPrim(n, op, args, replaceHaltWithCont contName body)
    | C.LetCall(n, t, fn, ta, rt, args, body) -> C.LetCall(n, t, fn, ta, rt, args, replaceHaltWithCont contName body)
    | C.LetClosureCall(n, c, args, rt, body) -> C.LetClosureCall(n, c, args, rt, replaceHaltWithCont contName body)
    | C.LetBuiltin(n, bn, args, rt, body) -> C.LetBuiltin(n, bn, args, rt, replaceHaltWithCont contName body)
    | C.LetAlloc(n, tn, tag, fields, body) -> C.LetAlloc(n, tn, tag, fields, replaceHaltWithCont contName body)
    | C.LetField(n, v, idx, body) -> C.LetField(n, v, idx, replaceHaltWithCont contName body)
    | C.LetTag(n, v, body) -> C.LetTag(n, v, replaceHaltWithCont contName body)
    | C.LetNewArray(n, ty, elems, body) -> C.LetNewArray(n, ty, elems, replaceHaltWithCont contName body)
    | C.LetNewObj(n, ty, args, body) -> C.LetNewObj(n, ty, args, replaceHaltWithCont contName body)
    | C.LetMakeClosure(n, fn, env, body) -> C.LetMakeClosure(n, fn, env, replaceHaltWithCont contName body)
    | C.LetCont(n, ps, cb, body) -> C.LetCont(n, ps, replaceHaltWithCont contName cb, replaceHaltWithCont contName body)
    | C.LetRec(defs, body) ->
        let defs' = defs |> List.map (fun d -> { d with C.Body = replaceHaltWithCont contName d.Body })
        C.LetRec(defs', replaceHaltWithCont contName body)
    | C.If(c, t, e) -> C.If(c, replaceHaltWithCont contName t, replaceHaltWithCont contName e)
    | C.AppCont _ -> expr
    | C.LetTry(body, cv, cc, ie) -> C.LetTry(replaceHaltWithCont contName body, cv, cc, replaceHaltWithCont contName ie)
    | C.Throw _ -> expr

let mutable private tryCounter = 0
let private freshTryName prefix =
    tryCounter <- tryCounter + 1
    sprintf "$%s_%d" prefix tryCounter

/// Full pipeline: STX.Term → CPS.Expr, handling LetRec function defs
let rec emitFromSTX (term: S.Term) : C.Expr =
    // Handle TTry before it enters the CFG pipeline (which drops catch handlers)
    match term with
    | S.TTry(body, Some(catchVar, _catchTy, catchBody), _finally) ->
        // Process body and catch handler independently through the full pipeline
        // Both need to produce a result that flows to a join continuation
        let joinName = freshTryName "K_join"
        let catchContName = freshTryName "K_catch"
        let resultVar = freshTryName "try_res"

        // Process body: replace its Halt with AppCont(join, [result])
        let bodyCps = emitFromSTX body |> replaceHaltWithCont joinName
        // Process catch handler: replace its Halt with AppCont(join, [result])
        let catchCps = emitFromSTX catchBody |> replaceHaltWithCont joinName

        // Build: LetCont(join, [resultVar], Halt(resultVar),
        //          LetCont(catchCont, [catchVar], catchCps,
        //            LetTry(bodyCps, catchVar, catchCont, Halt(unreachable))))
        C.LetCont(joinName, [resultVar], C.Halt(C.VVar resultVar),
            C.LetCont(catchContName, [catchVar], catchCps,
                C.LetTry(bodyCps, catchVar, catchContName,
                    C.Halt(C.VLit LIR.LUnit))))
    | S.TTry(body, None, Some _finallyBody) ->
        failwith "try/finally is not supported by the CPS emitter yet"
    | S.TTry(body, None, None) ->
        emitFromSTX body
    | _ ->

    let cfg = CfgIR.buildCFG term
    let domInfo = Dominators.computeDominators cfg
    let ssaBlocks = SSA.constructSSA cfg domInfo
    let mainCps = emit ssaBlocks domInfo cfg.Entry

    // Emit function definitions as CPS LetRec
    if cfg.FunDefs.IsEmpty then
        mainCps
    else
        let cpsFunDefs = cfg.FunDefs |> List.map (fun fd ->
            // Each function body is itself a term; run it through the pipeline
            let bodyCps = emitFromSTX fd.Body
            { C.Name = fd.Name
              C.Params = fd.Params |> List.map fst
              C.Body = bodyCps })
        C.LetRec(cpsFunDefs, mainCps)
