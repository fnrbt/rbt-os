/// Convert LIR.Expr → STX.Term
/// Value-position expressions produce (Stmt list * STX.Expr)
/// Tail-position expressions produce STX.Term
module Fsc.LIRToSTX

open Fsc.Types
module L = Fsc.LIR
module S = Fsc.STX

// ============================================================================
// Helpers
// ============================================================================

let private counter = ref 0
let private freshName prefix =
    counter.Value <- counter.Value + 1
    sprintf "$%s_%d" prefix counter.Value

/// Does the expression contain control flow that prevents it from being a pure Expr?
let rec private hasControlFlow (e: L.Expr) : bool =
    match e with
    | L.If _ | L.Block _ | L.Loop _ | L.Break _ | L.Continue _
    | L.Return _ | L.Try _ | L.Throw _ | L.Rethrow -> true
    | L.Lit _ | L.Var _ | L.Null _ | L.EnvGet _ | L.DefaultValue _ -> false
    | L.Let(_, _, v, b) -> hasControlFlow v || hasControlFlow b
    | L.LetRec _ -> true
    | L.Set(_, v) -> hasControlFlow v
    | L.Lambda _ -> false
    | L.Seq(a, b) -> hasControlFlow a || hasControlFlow b
    | L.Op(_, args) -> args |> List.exists hasControlFlow
    | L.Call(target, _, _, _, args) ->
        (target |> Option.map hasControlFlow |> Option.defaultValue false) ||
        args |> List.exists hasControlFlow
    | L.Apply(f, arg) -> hasControlFlow f || hasControlFlow arg
    | L.Builtin(_, args) -> args |> List.exists hasControlFlow
    | L.Alloc(_, _, fields) -> fields |> List.exists hasControlFlow
    | L.Field(e, _) | L.Tag e | L.TagTest(e, _) | L.TypeTest(e, _)
    | L.Upcast(e, _) | L.Downcast(e, _) | L.LoadBox e | L.AllocBox e
    | L.AddressOf e | L.NewDelegate(_, e) -> hasControlFlow e
    | L.FieldSet(e, _, v) | L.ArrayGet(e, v) | L.AddressSet(e, v) | L.StoreBox(e, v) ->
        hasControlFlow e || hasControlFlow v
    | L.ArraySet(a, i, v) -> hasControlFlow a || hasControlFlow i || hasControlFlow v
    | L.NewArray(_, elems) | L.NewObj(_, elems) -> elems |> List.exists hasControlFlow
    | L.MakeClosure(_, env) -> env |> List.exists hasControlFlow
    | L.ClosureCall(c, args) -> hasControlFlow c || args |> List.exists hasControlFlow
    | L.ILFieldGet(e, _, _) -> e |> Option.map hasControlFlow |> Option.defaultValue false
    | L.ILFieldSet(e, _, _, v) ->
        (e |> Option.map hasControlFlow |> Option.defaultValue false) || hasControlFlow v
    | L.ObjectExpr(_, baseCall, overrides) ->
        hasControlFlow baseCall || overrides |> List.exists (fun (_, _, b) -> hasControlFlow b)
    | L.LetType(_, _, body) -> hasControlFlow body

/// Replace TBreak(depth, []) with TBreak(depth, [expr]) in a Term,
/// adjusting depth as we enter nested blocks/loops.
let rec private replaceBreakAt (targetDepth: int) (expr: S.Expr) (t: S.Term) : S.Term =
    match t with
    | S.TBreak(d, []) when d = targetDepth -> S.TBreak(d, [expr])
    | S.TSeq(ss, term) -> S.TSeq(ss, replaceBreakAt targetDepth expr term)
    | S.TIf(c, t1, t2) -> S.TIf(c, replaceBreakAt targetDepth expr t1, replaceBreakAt targetDepth expr t2)
    | S.TBlock(body, after) -> S.TBlock(replaceBreakAt (targetDepth + 1) expr body, after |> Option.map (replaceBreakAt targetDepth expr))
    | S.TLoop(body, after) -> S.TLoop(replaceBreakAt (targetDepth + 1) expr body, after)
    | S.TLetRec(defs, body) -> S.TLetRec(defs, replaceBreakAt targetDepth expr body)
    | S.TTry(body, catch, finally_) ->
        let body' = replaceBreakAt targetDepth expr body
        let catch' = catch |> Option.map (fun (v, ty, b) -> (v, ty, replaceBreakAt targetDepth expr b))
        S.TTry(body', catch', finally_)
    | _ -> t

/// Replace THalt with a fixed continuation term
let rec private replaceHaltWith (cont: S.Term) (t: S.Term) : S.Term =
    match t with
    | S.THalt(S.ELit _ | S.EVar _ | S.ENull _ | S.EEnvGet _ | S.EDefaultValue _) -> cont
    // A non-trivial halted value (e.g. a unit-returning builtin call such as
    // `if c then memCopyWords a b n else (while ...)`) still has to run.
    | S.THalt e -> S.TSeq([S.SDo e], cont)
    | S.TSeq(stmts, term) -> S.TSeq(stmts, replaceHaltWith cont term)
    | S.TIf(c, t1, t2) -> S.TIf(c, replaceHaltWith cont t1, replaceHaltWith cont t2)
    | S.TBlock(body, after) -> S.TBlock(replaceHaltWith cont body, after |> Option.map (replaceHaltWith cont))
    | S.TLoop(body, after) ->
        let after' = after |> Option.map (replaceHaltWith cont)
        S.TLoop(replaceHaltWith cont body, after')
    | S.TLetRec(defs, body) -> S.TLetRec(defs, replaceHaltWith cont body)
    | S.TTry(body, catch, finally_) ->
        let body' = replaceHaltWith cont body
        let catch' = catch |> Option.map (fun (v, ty, b) -> (v, ty, replaceHaltWith cont b))
        S.TTry(body', catch', finally_)
    | S.TBreak _ | S.TContinue _ | S.TReturn _ | S.TThrow _ | S.TRethrow -> t

/// Find the tail-position TLoop(body, None) in an STX term and attach afterTerm.
/// Returns Some if a loop was found and modified, None otherwise.
let rec private attachLoopAfter (afterTerm: S.Term) (t: S.Term) : S.Term option =
    match t with
    | S.TLoop(body, None) -> Some(S.TLoop(body, Some afterTerm))
    | S.TLoop(body, Some existingAfter) ->
        // The loop already has an after - recurse into it to find a deeper loop
        match attachLoopAfter afterTerm existingAfter with
        | Some after' -> Some(S.TLoop(body, Some after'))
        | None -> None
    | S.TSeq(stmts, inner) ->
        match attachLoopAfter afterTerm inner with
        | Some inner' -> Some(S.TSeq(stmts, inner'))
        | None -> None
    | S.TIf(c, t1, t2) ->
        let r1 = attachLoopAfter afterTerm t1
        let r2 = attachLoopAfter afterTerm t2
        match r1, r2 with
        | Some t1', Some t2' -> Some(S.TIf(c, t1', t2'))
        | Some t1', None -> Some(S.TIf(c, t1', replaceHaltWith afterTerm t2))
        | None, Some t2' -> Some(S.TIf(c, replaceHaltWith afterTerm t1, t2'))
        | None, None -> None
    | S.TBlock(body, Some existingAfter) ->
        match attachLoopAfter afterTerm existingAfter with
        | Some after' -> Some(S.TBlock(body, Some after'))
        | None -> None
    | S.TBlock(body, None) ->
        match attachLoopAfter afterTerm body with
        | Some body' -> Some(S.TBlock(body', None))
        | None -> None
    | _ -> None

/// Replace all THalt(v) in a Term with cont(v)
let rec replaceHalt (cont: S.Expr -> S.Term) (t: S.Term) : S.Term =
    match t with
    | S.THalt e -> cont e
    | S.TSeq(stmts, term) -> S.TSeq(stmts, replaceHalt cont term)
    | S.TIf(c, t1, t2) -> S.TIf(c, replaceHalt cont t1, replaceHalt cont t2)
    | S.TBlock(body, after) -> S.TBlock(replaceHalt cont body, after |> Option.map (replaceHalt cont))
    | S.TLoop(body, after) ->
        let after' = after |> Option.map (replaceHalt cont)
        S.TLoop(replaceHalt cont body, after')
    | S.TLetRec(defs, body) -> S.TLetRec(defs, replaceHalt cont body)
    | S.TTry(body, catch, finally_) ->
        let body' = replaceHalt cont body
        let catch' = catch |> Option.map (fun (v, ty, b) -> (v, ty, replaceHalt cont b))
        S.TTry(body', catch', finally_)
    | S.TBreak _ | S.TContinue _ | S.TReturn _ | S.TThrow _ | S.TRethrow -> t

/// Wrap stmts around a term
let private wrapStmts (stmts: S.Stmt list) (term: S.Term) : S.Term =
    if stmts.IsEmpty then term
    else S.TSeq(stmts, term)

/// Operands of a value-position node, in evaluation order, plus a function to
/// rebuild the node from (possibly replaced) operands. None for binding/control
/// nodes (Let, Seq, If, ...) and leaves, which convertTerm handles itself.
let private valueChildren (e: L.Expr) : (L.Expr list * (L.Expr list -> L.Expr)) option =
    let one f = fun (xs: L.Expr list) -> f (List.exactlyOne xs)
    let two f = fun (xs: L.Expr list) -> match xs with [a; b] -> f a b | _ -> failwith "valueChildren"
    match e with
    | L.Op(op, args) -> Some(args, fun xs -> L.Op(op, xs))
    | L.Builtin(n, args) -> Some(args, fun xs -> L.Builtin(n, xs))
    | L.Alloc(tn, tag, fs) -> Some(fs, fun xs -> L.Alloc(tn, tag, xs))
    | L.NewArray(ty, es) -> Some(es, fun xs -> L.NewArray(ty, xs))
    | L.NewObj(ty, es) -> Some(es, fun xs -> L.NewObj(ty, xs))
    | L.MakeClosure(n, env) -> Some(env, fun xs -> L.MakeClosure(n, xs))
    | L.Call(None, n, ta, rt, args) -> Some(args, fun xs -> L.Call(None, n, ta, rt, xs))
    | L.Call(Some t, n, ta, rt, args) ->
        Some(t :: args, fun xs -> L.Call(Some(List.head xs), n, ta, rt, List.tail xs))
    | L.Apply(f, a) -> Some([f; a], two (fun f a -> L.Apply(f, a)))
    | L.ClosureCall(c, args) -> Some(c :: args, fun xs -> L.ClosureCall(List.head xs, List.tail xs))
    | L.Field(x, i) -> Some([x], one (fun x -> L.Field(x, i)))
    | L.Tag x -> Some([x], one L.Tag)
    | L.TagTest(x, t) -> Some([x], one (fun x -> L.TagTest(x, t)))
    | L.LoadBox x -> Some([x], one L.LoadBox)
    | L.AllocBox x -> Some([x], one L.AllocBox)
    | L.TypeTest(x, ty) -> Some([x], one (fun x -> L.TypeTest(x, ty)))
    | L.Upcast(x, ty) -> Some([x], one (fun x -> L.Upcast(x, ty)))
    | L.Downcast(x, ty) -> Some([x], one (fun x -> L.Downcast(x, ty)))
    | L.AddressOf x -> Some([x], one L.AddressOf)
    | L.NewDelegate(ty, x) -> Some([x], one (fun x -> L.NewDelegate(ty, x)))
    | L.ILFieldGet(Some x, tn, fn) -> Some([x], one (fun x -> L.ILFieldGet(Some x, tn, fn)))
    | L.ArrayGet(a, i) -> Some([a; i], two (fun a i -> L.ArrayGet(a, i)))
    | L.FieldSet(x, i, v) -> Some([x; v], two (fun x v -> L.FieldSet(x, i, v)))
    | L.StoreBox(x, v) -> Some([x; v], two (fun x v -> L.StoreBox(x, v)))
    | L.AddressSet(x, v) -> Some([x; v], two (fun x v -> L.AddressSet(x, v)))
    | L.ArraySet(a, i, v) ->
        Some([a; i; v], fun xs -> match xs with [a; i; v] -> L.ArraySet(a, i, v) | _ -> failwith "valueChildren")
    | L.ILFieldSet(None, tn, fn, v) -> Some([v], one (fun v -> L.ILFieldSet(None, tn, fn, v)))
    | L.ILFieldSet(Some x, tn, fn, v) -> Some([x; v], two (fun x v -> L.ILFieldSet(Some x, tn, fn, v)))
    | L.Break(d, vs) -> Some(vs, fun xs -> L.Break(d, xs))
    | L.Return vs -> Some(vs, fun xs -> L.Return xs)
    | _ -> None

// ============================================================================
// exprOf: value-position conversion → (Stmt list * STX.Expr)
// Only for expressions WITHOUT control flow.
// ============================================================================

let rec exprOf (e: L.Expr) : S.Stmt list * S.Expr =
    match e with
    | L.Lit lit -> [], S.ELit lit
    | L.Var(v, ty) -> [], S.EVar(v, ty)
    | L.Null ty -> [], S.ENull ty
    | L.EnvGet i -> [], S.EEnvGet i
    | L.DefaultValue ty -> [], S.EDefaultValue ty

    | L.Op(op, args) ->
        let stmts, exprs = exprOfList args
        stmts, S.EOp(op, exprs)

    | L.Alloc(tn, tag, fields) ->
        let stmts, exprs = exprOfList fields
        stmts, S.EAlloc(tn, tag, exprs)

    | L.Field(e, i) ->
        let stmts, e' = exprOf e
        stmts, S.EField(e', i)

    | L.Tag e ->
        let stmts, e' = exprOf e
        stmts, S.ETag e'

    | L.TagTest(e, t) ->
        let stmts, e' = exprOf e
        stmts, S.ETagTest(e', t)

    | L.ArrayGet(a, i) ->
        let s1, a' = exprOf a
        let s2, i' = exprOf i
        s1 @ s2, S.EArrayGet(a', i')

    | L.MakeClosure(name, env) ->
        let stmts, exprs = exprOfList env
        stmts, S.EMakeClosure(name, exprs)

    | L.LoadBox e ->
        let stmts, e' = exprOf e
        stmts, S.ELoadBox e'

    | L.AllocBox e ->
        let stmts, e' = exprOf e
        stmts, S.EAllocBox e'

    | L.Call(target, name, typeArgs, returnTy, args) ->
        let s1, target' = exprOfOpt target
        let s2, args' = exprOfList args
        s1 @ s2, S.ECall(target', name, typeArgs, returnTy, args')

    | L.ClosureCall(closure, args) ->
        let s1, c' = exprOf closure
        let s2, args' = exprOfList args
        s1 @ s2, S.EClosureCall(c', args')

    | L.Apply(f, arg) ->
        let s1, f' = exprOf f
        let s2, arg' = exprOf arg
        s1 @ s2, S.EClosureCall(f', [arg'])

    | L.Builtin(name, args) ->
        let stmts, args' = exprOfList args
        stmts, S.EBuiltin(name, args')

    | L.NewArray(ty, elems) ->
        let stmts, elems' = exprOfList elems
        stmts, S.ENewArray(ty, elems')

    | L.NewObj(ty, args) ->
        let stmts, args' = exprOfList args
        stmts, S.ENewObj(ty, args')

    | L.TypeTest(e, ty) ->
        let stmts, e' = exprOf e
        stmts, S.ETypeTest(e', ty)

    | L.Upcast(e, ty) ->
        let stmts, e' = exprOf e
        stmts, S.EUpcast(e', ty)

    | L.Downcast(e, ty) ->
        let stmts, e' = exprOf e
        stmts, S.EDowncast(e', ty)

    | L.ILFieldGet(e, tn, fn) ->
        let stmts, e' = exprOfOpt e
        stmts, S.EILFieldGet(e', tn, fn)

    | L.AddressOf e ->
        let stmts, e' = exprOf e
        stmts, S.EAddressOf e'

    | L.Let(name, ty, value, body) when not (hasControlFlow value) ->
        let s1, v' = exprOf value
        let s2, b' = exprOf body
        s1 @ [S.SLet(name, ty, v')] @ s2, b'

    | L.Set(name, value) when not (hasControlFlow value) ->
        let stmts, v' = exprOf value
        stmts @ [S.SSet(name, v')], S.ELit LIR.LUnit

    | L.Seq(a, b) when not (hasControlFlow a) ->
        let sa = stmtsOf a
        let sb, be = exprOf b
        sa @ sb, be

    | L.FieldSet(e, i, v) ->
        let s1, e' = exprOf e
        let s2, v' = exprOf v
        s1 @ s2 @ [S.SFieldSet(e', i, v')], S.ELit LIR.LUnit

    | L.ArraySet(a, i, v) ->
        let s1, a' = exprOf a
        let s2, i' = exprOf i
        let s3, v' = exprOf v
        s1 @ s2 @ s3 @ [S.SArraySet(a', i', v')], S.ELit LIR.LUnit

    | L.StoreBox(e, v) ->
        let s1, e' = exprOf e
        let s2, v' = exprOf v
        s1 @ s2 @ [S.SStoreBox(e', v')], S.ELit LIR.LUnit

    | L.ILFieldSet(e, tn, fn, v) ->
        let s1, e' = exprOfOpt e
        let s2, v' = exprOf v
        s1 @ s2 @ [S.SILFieldSet(e', tn, fn, v')], S.ELit LIR.LUnit

    | L.AddressSet(e, v) ->
        let s1, e' = exprOf e
        let s2, v' = exprOf v
        s1 @ s2 @ [S.SAddressSet(e', v')], S.ELit LIR.LUnit

    // LetType: skip the type binding, just process the body
    | L.LetType(_, _, body) -> exprOf body

    // Lambda: should not appear after closure conversion, treat as opaque
    | L.Lambda _ -> [], S.ELit LIR.LUnit

    // NewDelegate/ObjectExpr: opaque for now
    | L.NewDelegate(_, e) ->
        let stmts, e' = exprOf e
        stmts, e'

    | L.ObjectExpr _ -> failwith "ObjectExpr should have been lowered in ClosureConvert"

    // Control-flow expressions that ended up in value position:
    // Wrap in a tmp var via convertTerm + replaceHalt
    | L.Let _ | L.Seq _ | L.Set _ | L.LetRec _
    | L.If _ | L.Block _ | L.Loop _ | L.Break _ | L.Continue _
    | L.Return _ | L.Try _ | L.Throw _ | L.Rethrow ->
        // convertTerm hoists every control-flow operand out of value position
        // before calling exprOf, so this is unreachable. Silently returning unit
        // here used to miscompile e.g. `gW <- if c then a else b` to `gW <- ()`.
        failwithf "LIRToSTX.exprOf: control flow in value position: %A" e

and private exprOfList (es: L.Expr list) : S.Stmt list * S.Expr list =
    let pairs = es |> List.map exprOf
    let stmts = pairs |> List.collect fst
    let exprs = pairs |> List.map snd
    stmts, exprs

and private exprOfOpt (e: L.Expr option) : S.Stmt list * S.Expr option =
    match e with
    | None -> [], None
    | Some e ->
        let stmts, e' = exprOf e
        stmts, Some e'

/// Convert for effect only: returns stmts
and stmtsOf (e: L.Expr) : S.Stmt list =
    match e with
    | L.Lit _ | L.Var _ | L.Null _ | L.EnvGet _ | L.DefaultValue _ -> []
    | L.Seq(a, b) -> stmtsOf a @ stmtsOf b
    | L.Set(name, value) when not (hasControlFlow value) ->
        let stmts, v' = exprOf value
        stmts @ [S.SSet(name, v')]
    | L.Let(name, ty, value, body) when not (hasControlFlow value) ->
        let s1, v' = exprOf value
        s1 @ [S.SLet(name, ty, v')] @ stmtsOf body
    | L.FieldSet(e, i, v) ->
        let s1, e' = exprOf e
        let s2, v' = exprOf v
        s1 @ s2 @ [S.SFieldSet(e', i, v')]
    | L.ArraySet(a, i, v) ->
        let s1, a' = exprOf a
        let s2, i' = exprOf i
        let s3, v' = exprOf v
        s1 @ s2 @ s3 @ [S.SArraySet(a', i', v')]
    | L.StoreBox(e, v) ->
        let s1, e' = exprOf e
        let s2, v' = exprOf v
        s1 @ s2 @ [S.SStoreBox(e', v')]
    | L.ILFieldSet(e, tn, fn, v) ->
        let s1, e' = exprOfOpt e
        let s2, v' = exprOf v
        s1 @ s2 @ [S.SILFieldSet(e', tn, fn, v')]
    | L.AddressSet(e, v) ->
        let s1, e' = exprOf e
        let s2, v' = exprOf v
        s1 @ s2 @ [S.SAddressSet(e', v')]
    | L.LetType(_, _, body) -> stmtsOf body
    | _ ->
        if not (hasControlFlow e) then
            let stmts, e' = exprOf e
            stmts @ [S.SDo e']
        else
            // CF expression in stmt position: convertTerm must handle these.
            failwithf "LIRToSTX.stmtsOf: control flow in statement position: %A" e

// ============================================================================
// convertTerm: tail-position conversion → STX.Term
// ============================================================================

/// True if t has at most n THalt exits.
and private haltCountAtMost (n: int) (t: S.Term) : bool =
    let stack = System.Collections.Generic.Stack<S.Term>()
    stack.Push t
    let mutable count = 0
    while stack.Count > 0 && count <= n do
        match stack.Pop() with
        | S.THalt _ -> count <- count + 1
        | S.TSeq(_, x) -> stack.Push x
        | S.TIf(_, a, b) -> stack.Push a; stack.Push b
        | S.TBlock(b, a) | S.TLoop(b, a) -> stack.Push b; Option.iter stack.Push a
        | S.TLetRec(_, b) -> stack.Push b
        | S.TTry(b, c, _) -> stack.Push b; Option.iter (fun (_, _, x) -> stack.Push x) c
        | S.TBreak _ | S.TContinue _ | S.TReturn _ | S.TThrow _ | S.TRethrow -> ()
    count <= n

/// True if e has at most n nodes (counted iteratively, stops early).
and private exprSizeAtMost (n: int) (e: L.Expr) : bool =
    let stack = System.Collections.Generic.Stack<L.Expr>()
    stack.Push e
    let mutable count = 0
    while stack.Count > 0 && count <= n do
        let x = stack.Pop()
        count <- count + 1
        match valueChildren x with
        | Some(kids, _) -> for k in kids do stack.Push k
        | None ->
            match x with
            | L.Let(_, _, v, b) -> stack.Push v; stack.Push b
            | L.Seq(a, b) -> stack.Push a; stack.Push b
            | L.If(a, b, c) -> stack.Push a; stack.Push b; stack.Push c
            | L.Set(_, v) -> stack.Push v
            | L.Block b | L.Loop b -> stack.Push b
            | L.Break(_, vs) | L.Return vs -> for v in vs do stack.Push v
            | L.Lit _ | L.Var _ | L.Null _ | L.Continue _ | L.DefaultValue _ | L.EnvGet _ -> ()
            | _ -> count <- n + 1   // anything else: treat as large
    count <= n

and convertTerm (e: L.Expr) : S.Term =
    match e with
    | L.If(c, t, el) ->
        if hasControlFlow c then
            let cTerm = convertTerm c
            let tmp = freshName "cond"
            if exprSizeAtMost 24 t && exprSizeAtMost 24 el && haltCountAtMost 4 cTerm then
                // Small branches, few condition exits: substitute the `if` at
                // every exit of the condition (no bool materialised; best code
                // for `a && b` tests). Bounded so it cannot blow up.
                replaceHalt (fun cv ->
                    S.TSeq([S.SLet(tmp, TBool, cv)],
                        S.TIf(S.EVar(tmp, TBool), convertTerm t, convertTerm el))) cTerm
            else
                // Otherwise evaluate the condition into a bool at a join
                // point and branch once. (Substituting at every exit copied t
                // and el per exit: exponential in the number of &&/||, and in
                // statement position a copy of the rest of the function per
                // alternative.)
                let cWithBreak = replaceHalt (fun cv ->
                    S.TSeq([S.SLet(tmp, TBool, cv)], S.TBreak(0, [S.ELit LIR.LUnit]))) cTerm
                S.TBlock(cWithBreak, Some (S.TIf(S.EVar(tmp, TBool), convertTerm t, convertTerm el)))
        else
            let stmts, c' = exprOf c
            wrapStmts stmts (S.TIf(c', convertTerm t, convertTerm el))

    | L.Block body ->
        S.TBlock(convertTerm body, None)

    | L.Loop body ->
        S.TLoop(convertTerm body, None)

    | L.Break(d, vs) when not (vs |> List.exists hasControlFlow) ->
        let stmts, vs' = exprOfList vs
        wrapStmts stmts (S.TBreak(d, vs'))

    | L.Continue d ->
        S.TContinue d

    | L.Return vs when not (vs |> List.exists hasControlFlow) ->
        let stmts, vs' = exprOfList vs
        wrapStmts stmts (S.TReturn vs')

    | L.Let(name, ty, value, body) ->
        if hasControlFlow value then
            let valueTerm = convertTerm value
            let bodyTerm = convertTerm body
            // Wrap in TBlock: each branch binds name=value then breaks; body continues after
            let valueWithBreak = replaceHalt (fun v ->
                S.TSeq([S.SLet(name, ty, v)], S.TBreak(0, [S.ELit LIR.LUnit]))) valueTerm
            S.TBlock(valueWithBreak, Some bodyTerm)
        else
            let stmts, v' = exprOf value
            wrapStmts (stmts @ [S.SLet(name, ty, v')]) (convertTerm body)

    | L.LetRec(bindings, body) ->
        let funDefs = bindings |> List.map (fun (n, ps, retTy, b) ->
            { S.Name = n; S.Params = ps; S.ReturnTy = retTy; S.Body = convertTerm b })
        S.TLetRec(funDefs, convertTerm body)

    | L.Seq(a, b) ->
        if hasControlFlow a then
            let aTerm = convertTerm a
            let bTerm = convertTerm b
            // Try to attach b as the loop's "after" continuation
            match attachLoopAfter bTerm aTerm with
            | Some result -> result
            | None ->
                // Wrap aTerm in a TBlock: replace THalt → TBreak to create join point,
                // then continue with bTerm after the block (avoids duplicating bTerm into branches)
                let aWithBreak = replaceHalt (fun v ->
                    match v with
                    | S.ELit _ | S.EVar _ | S.ENull _ | S.EEnvGet _ | S.EDefaultValue _ ->
                        S.TBreak(0, [v])
                    | _ -> S.TSeq([S.SDo v], S.TBreak(0, [S.ELit LIR.LUnit]))) aTerm
                S.TBlock(aWithBreak, Some bTerm)
        else
            let sa = stmtsOf a
            wrapStmts sa (convertTerm b)

    | L.Set(name, value) ->
        if hasControlFlow value then
            let valueTerm = convertTerm value
            replaceHalt (fun v ->
                S.TSeq([S.SSet(name, v)], S.THalt(S.ELit LIR.LUnit))) valueTerm
        else
            let stmts, v' = exprOf value
            wrapStmts (stmts @ [S.SSet(name, v')]) (S.THalt(S.ELit LIR.LUnit))

    | L.Try(body, catch, fb) ->
        let body' = convertTerm body
        let catch' = catch |> Option.map (fun (v, ty, b) -> (v, ty, convertTerm b))
        let fb' = fb |> Option.map convertTerm
        S.TTry(body', catch', fb')

    | L.Throw e ->
        if hasControlFlow e then
            let term = convertTerm e
            replaceHalt (fun v -> S.TThrow v) term
        else
            let stmts, e' = exprOf e
            wrapStmts stmts (S.TThrow e')

    | L.Rethrow -> S.TRethrow

    | L.LetType(_, _, body) -> convertTerm body

    // Value-position node with control flow in one of its operands
    // (e.g. `gW <- if c then a else b` → StoreBox(gW, If ...), `arr.[i] <- match ...`,
    // `f (if ...)`). Hoist the operands into let-bindings so the CF operand goes
    // through convertTerm's Let path, then convert the now-CF-free node.
    // All non-trivial operands up to and including the last CF operand are hoisted,
    // so left-to-right evaluation order is preserved.
    | _ when (match valueChildren e with
              | Some(kids, _) -> kids |> List.exists hasControlFlow
              | None -> false) ->
        let kids, rebuild = (valueChildren e).Value
        let lastCf = kids |> List.findIndexBack hasControlFlow
        let mutable binds = []
        let kids' = kids |> List.mapi (fun i k ->
            match k with
            | _ when i > lastCf -> k
            | L.Lit _ | L.Var _ | L.Null _ | L.EnvGet _ | L.DefaultValue _ -> k
            | _ ->
                let tmp = freshName "cfArg"
                binds <- (tmp, k) :: binds
                L.Var(tmp, TUnknown))
        let result = binds |> List.fold (fun body (n, v) -> L.Let(n, TUnknown, v, body)) (rebuild kids')
        convertTerm result

    // Everything else: convert to expr and wrap in THalt
    | _ ->
        let stmts, e' = exprOf e
        wrapStmts stmts (S.THalt e')

// ============================================================================
// Entry point
// ============================================================================

let convert (e: L.Expr) : S.Term =
    counter.Value <- 0
    convertTerm e
