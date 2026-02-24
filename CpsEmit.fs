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

/// Convert an STX.Expr to CPS, wrapping in a let-binding if needed
let rec private emitExprBinding (e: S.Expr) (cont: C.Value -> C.Expr) : C.Expr =
    match e with
    | S.EVar(v, _) -> cont (C.VVar v)
    | S.ELit lit -> cont (C.VLit lit)
    | S.ENull _ -> cont (C.VLit LIR.LUnit)
    | S.EDefaultValue _ -> cont (C.VLit LIR.LUnit)

    | S.EOp(op, args) ->
        emitExprListBindings args (fun vs ->
            let name = freshName "op"
            C.LetPrim(name, op, vs, cont (C.VVar name)))

    | S.EAlloc(tn, tag, fields) ->
        emitExprListBindings fields (fun vs ->
            let name = freshName "alloc"
            C.LetAlloc(name, tn, tag, vs, cont (C.VVar name)))

    | S.EField(e, i) ->
        emitExprBinding e (fun v ->
            let name = freshName "field"
            C.LetField(name, v, i, cont (C.VVar name)))

    | S.ETag e ->
        emitExprBinding e (fun v ->
            let name = freshName "tag"
            C.LetTag(name, v, cont (C.VVar name)))

    | S.ETagTest(e, t) ->
        emitExprBinding e (fun v ->
            let tagName = freshName "tag"
            C.LetTag(tagName, v,
                let name = freshName "tagtest"
                C.LetPrim(name, ICmp(W32, Eq), [C.VVar tagName; C.VLit(LIR.LInt(int64 t))], cont (C.VVar name))))

    | S.EArrayGet(a, i) ->
        emitExprBinding a (fun va ->
            emitExprBinding i (fun vi ->
                let name = freshName "aget"
                C.LetBuiltin(name, "array_get", [va; vi], TUnknown, cont (C.VVar name))))

    | S.EMakeClosure(funcName, env) ->
        emitExprListBindings env (fun vs ->
            let name = freshName "closure"
            C.LetMakeClosure(name, funcName, vs, cont (C.VVar name)))

    | S.EEnvGet i ->
        let name = freshName "env"
        C.LetBuiltin(name, sprintf "env_get_%d" i, [], TUnknown, cont (C.VVar name))

    | S.ELoadBox e ->
        emitExprBinding e (fun v ->
            let name = freshName "unbox"
            C.LetBuiltin(name, "load_box", [v], TUnknown, cont (C.VVar name)))

    | S.EAllocBox e ->
        emitExprBinding e (fun v ->
            let name = freshName "box"
            C.LetBuiltin(name, "alloc_box", [v], TUnknown, cont (C.VVar name)))

    | S.ECall(target, funcName, typeArgs, retTy, args) ->
        let emitWithArgs targetV argsV =
            let name = freshName "call"
            C.LetCall(name, targetV, funcName, typeArgs, retTy, argsV, cont (C.VVar name))
        match target with
        | None ->
            emitExprListBindings args (fun argsV -> emitWithArgs None argsV)
        | Some t ->
            emitExprBinding t (fun tv ->
                emitExprListBindings args (fun argsV -> emitWithArgs (Some tv) argsV))

    | S.EClosureCall(closure, args) ->
        emitExprBinding closure (fun cv ->
            emitExprListBindings args (fun argsV ->
                let name = freshName "ccall"
                C.LetClosureCall(name, cv, argsV, TUnknown, cont (C.VVar name))))

    | S.EBuiltin(builtinName, args) ->
        emitExprListBindings args (fun vs ->
            let name = freshName "builtin"
            C.LetBuiltin(name, builtinName, vs, TUnknown, cont (C.VVar name)))

    | S.ENewArray(ty, elems) ->
        emitExprListBindings elems (fun vs ->
            let name = freshName "arr"
            C.LetNewArray(name, ty, vs, cont (C.VVar name)))

    | S.ENewObj(ty, args) ->
        emitExprListBindings args (fun vs ->
            let name = freshName "obj"
            C.LetNewObj(name, ty, vs, cont (C.VVar name)))

    | S.ETypeTest(e, _ty) ->
        emitExprBinding e (fun v ->
            let name = freshName "typetest"
            C.LetBuiltin(name, "type_test", [v], TUnknown, cont (C.VVar name)))

    | S.EUpcast(e, _) | S.EDowncast(e, _) ->
        emitExprBinding e cont

    | S.EILFieldGet(e, tn, fn) ->
        match e with
        | Some e ->
            emitExprBinding e (fun v ->
                let name = freshName "ilfld"
                C.LetBuiltin(name, sprintf "il_field_get_%s_%s" tn fn, [v], TUnknown, cont (C.VVar name)))
        | None ->
            let name = freshName "ilfld"
            C.LetBuiltin(name, sprintf "il_field_get_%s_%s" tn fn, [], TUnknown, cont (C.VVar name))

    | S.EAddressOf e ->
        emitExprBinding e (fun v ->
            let name = freshName "addr"
            C.LetBuiltin(name, "address_of", [v], TUnknown, cont (C.VVar name)))

and private emitExprListBindings (es: S.Expr list) (cont: C.Value list -> C.Expr) : C.Expr =
    let rec go (remaining: S.Expr list) (acc: C.Value list) =
        match remaining with
        | [] -> cont (List.rev acc)
        | e :: rest ->
            emitExprBinding e (fun v -> go rest (v :: acc))
    go es []

/// Emit a statement as CPS let-bindings, then call cont for the rest
let private emitStmt (stmt: S.Stmt) (cont: unit -> C.Expr) : C.Expr =
    match stmt with
    | S.SLet(name, _ty, e) ->
        emitExprBinding e (fun v -> C.LetVal(name, v, cont()))

    | S.SSet(name, e) ->
        emitExprBinding e (fun v -> C.LetVal(name, v, cont()))

    | S.SDo e ->
        emitExprBinding e (fun _ -> cont())

    | S.SFieldSet(obj, i, v) ->
        emitExprBinding obj (fun ov ->
            emitExprBinding v (fun vv ->
                let name = freshName "fset"
                C.LetBuiltin(name, sprintf "field_set_%d" i, [ov; vv], TUnit, cont())))

    | S.SArraySet(a, i, v) ->
        emitExprBinding a (fun av ->
            emitExprBinding i (fun iv ->
                emitExprBinding v (fun vv ->
                    let name = freshName "aset"
                    C.LetBuiltin(name, "array_set", [av; iv; vv], TUnit, cont()))))

    | S.SStoreBox(e, v) ->
        emitExprBinding e (fun ev ->
            emitExprBinding v (fun vv ->
                let name = freshName "sbox"
                C.LetBuiltin(name, "store_box", [ev; vv], TUnit, cont())))

    | S.SILFieldSet(obj, tn, fn, v) ->
        let emitWithTarget ov =
            emitExprBinding v (fun vv ->
                let name = freshName "ilfset"
                let args = match ov with Some ov -> [ov; vv] | None -> [vv]
                C.LetBuiltin(name, sprintf "il_field_set_%s_%s" tn fn, args, TUnit, cont()))
        match obj with
        | Some e -> emitExprBinding e (fun ov -> emitWithTarget (Some ov))
        | None -> emitWithTarget None

    | S.SAddressSet(e, v) ->
        emitExprBinding e (fun ev ->
            emitExprBinding v (fun vv ->
                let name = freshName "addrset"
                C.LetBuiltin(name, "address_set", [ev; vv], TUnit, cont())))

/// Emit a list of stmts as nested CPS
let rec private emitStmts (stmts: S.Stmt list) (cont: unit -> C.Expr) : C.Expr =
    match stmts with
    | [] -> cont()
    | s :: rest ->
        emitStmt s (fun () -> emitStmts rest cont)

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
        // try/finally without catch: just run body for now (finally semantics TODO)
        emitFromSTX body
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
