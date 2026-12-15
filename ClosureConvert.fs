/// Closure conversion: Lambda/Apply → MakeClosure/ClosureCall/EnvGet
/// Input/Output: LIR.Expr → LIR.Expr
module Fsc.ClosureConvert

open Fsc.Types
open System.Collections.Generic
module L = Fsc.LIR

// ============================================================================
// Free variable analysis for LIR
// ============================================================================

let rec freeVars (expr: L.Expr) : Set<string> =
    match expr with
    | L.Lit _ | L.Null _ | L.Continue _ | L.Rethrow | L.DefaultValue _ | L.EnvGet _ -> Set.empty
    | L.Var(v, _) -> Set.singleton v
    | L.Let(name, _, value, body) ->
        Set.union (freeVars value) (Set.difference (freeVars body) (Set.singleton name))
    | L.Set(name, value) -> Set.add name (freeVars value)
    | L.LetRec(bindings, body) ->
        let funcNames = bindings |> List.map (fun (n, _, _, _) -> n) |> Set.ofList
        let bindingFree = bindings |> List.map (fun (_, parms, _, b) ->
            Set.difference (freeVars b) (parms |> List.map fst |> Set.ofList)) |> Set.unionMany
        Set.difference (Set.union bindingFree (freeVars body)) funcNames
    | L.Lambda(param, _, body) ->
        Set.difference (freeVars body) (Set.singleton param)
    | L.Seq(a, b) -> Set.union (freeVars a) (freeVars b)
    | L.If(c, t, e) -> Set.unionMany [freeVars c; freeVars t; freeVars e]
    | L.Block body | L.Loop body -> freeVars body
    | L.Break(_, vs) | L.Return vs -> vs |> List.map freeVars |> Set.unionMany
    | L.Op(_, args) | L.Builtin(_, args) | L.NewArray(_, args) | L.NewObj(_, args) ->
        args |> List.map freeVars |> Set.unionMany
    | L.Call(target, _, _, _, args) ->
        let targetFree = target |> Option.map freeVars |> Option.defaultValue Set.empty
        Set.union targetFree (args |> List.map freeVars |> Set.unionMany)
    | L.Apply(f, arg) -> Set.union (freeVars f) (freeVars arg)
    | L.Alloc(_, _, fields) -> fields |> List.map freeVars |> Set.unionMany
    | L.Field(e, _) | L.Tag e | L.Throw e | L.AddressOf e
    | L.TypeTest(e, _) | L.Upcast(e, _) | L.Downcast(e, _)
    | L.NewDelegate(_, e) | L.LoadBox e | L.AllocBox e -> freeVars e
    | L.TagTest(e, _) -> freeVars e
    | L.FieldSet(e, _, v) | L.ArrayGet(e, v) | L.AddressSet(e, v) | L.StoreBox(e, v) ->
        Set.union (freeVars e) (freeVars v)
    | L.ArraySet(a, i, v) -> Set.unionMany [freeVars a; freeVars i; freeVars v]
    | L.Try(body, catch, fb) ->
        let bodyFree = freeVars body
        let catchFree =
            match catch with
            | Some(v, _, b) -> Set.difference (freeVars b) (Set.singleton v)
            | None -> Set.empty
        let finallyFree = fb |> Option.map freeVars |> Option.defaultValue Set.empty
        Set.unionMany [bodyFree; catchFree; finallyFree]
    | L.ILFieldGet(e, _, _) -> e |> Option.map freeVars |> Option.defaultValue Set.empty
    | L.ILFieldSet(e, _, _, v) ->
        Set.union (e |> Option.map freeVars |> Option.defaultValue Set.empty) (freeVars v)
    | L.ObjectExpr(_, baseCall, overrides) ->
        let ovFree = overrides |> List.map (fun (_, parms, b) ->
            Set.difference (freeVars b) (parms |> List.map fst |> Set.ofList)) |> Set.unionMany
        Set.union (freeVars baseCall) ovFree
    | L.LetType(_, _, body) -> freeVars body
    | L.MakeClosure(_, env) -> env |> List.map freeVars |> Set.unionMany
    | L.ClosureCall(closure, args) ->
        Set.union (freeVars closure) (args |> List.map freeVars |> Set.unionMany)

// ============================================================================
// Scope-aware mutability analysis for LIR
// ============================================================================

/// Check whether L.Set(name, ...) appears in expr without name being
/// shadowed by an inner binding (Let, Lambda param, LetRec, Try catch, etc.)
let rec private hasSetInScope (name: string) (expr: L.Expr) : bool =
    match expr with
    | L.Set(n, v) -> n = name || hasSetInScope name v
    | L.Let(n, _, v, b) ->
        hasSetInScope name v || (n <> name && hasSetInScope name b)
    | L.Lambda(p, _, b) -> p <> name && hasSetInScope name b
    | L.LetRec(bs, b) ->
        let funcNames = bs |> List.map (fun (n, _, _, _) -> n)
        if List.contains name funcNames then false
        else
            bs |> List.exists (fun (_, ps, _, body) ->
                let paramNames = ps |> List.map fst
                if List.contains name paramNames then false
                else hasSetInScope name body)
            || hasSetInScope name b
    | L.Seq(a, b) -> hasSetInScope name a || hasSetInScope name b
    | L.If(c, t, e) -> hasSetInScope name c || hasSetInScope name t || hasSetInScope name e
    | L.Block b | L.Loop b -> hasSetInScope name b
    | L.Break(_, vs) | L.Return vs -> vs |> List.exists (hasSetInScope name)
    | L.Op(_, args) | L.Builtin(_, args) | L.NewArray(_, args) | L.NewObj(_, args) ->
        args |> List.exists (hasSetInScope name)
    | L.Call(target, _, _, _, args) ->
        (target |> Option.map (hasSetInScope name) |> Option.defaultValue false)
        || args |> List.exists (hasSetInScope name)
    | L.Apply(f, arg) -> hasSetInScope name f || hasSetInScope name arg
    | L.Alloc(_, _, fields) -> fields |> List.exists (hasSetInScope name)
    | L.Field(e, _) | L.Tag e | L.Throw e | L.AddressOf e
    | L.TypeTest(e, _) | L.Upcast(e, _) | L.Downcast(e, _)
    | L.NewDelegate(_, e) | L.LoadBox e | L.AllocBox e -> hasSetInScope name e
    | L.TagTest(e, _) -> hasSetInScope name e
    | L.FieldSet(e, _, v) | L.ArrayGet(e, v) | L.AddressSet(e, v) | L.StoreBox(e, v) ->
        hasSetInScope name e || hasSetInScope name v
    | L.ArraySet(a, i, v) -> hasSetInScope name a || hasSetInScope name i || hasSetInScope name v
    | L.Try(b, c, fb) ->
        hasSetInScope name b
        || (match c with Some(v, _, cb) -> v <> name && hasSetInScope name cb | None -> false)
        || (match fb with Some f -> hasSetInScope name f | None -> false)
    | L.ILFieldGet(e, _, _) -> e |> Option.map (hasSetInScope name) |> Option.defaultValue false
    | L.ILFieldSet(e, _, _, v) ->
        (e |> Option.map (hasSetInScope name) |> Option.defaultValue false) || hasSetInScope name v
    | L.ObjectExpr(_, bc, ovs) ->
        hasSetInScope name bc
        || ovs |> List.exists (fun (_, ps, b) ->
            not (List.contains name (ps |> List.map fst)) && hasSetInScope name b)
    | L.LetType(_, _, b) -> hasSetInScope name b
    | L.MakeClosure(_, env) -> env |> List.exists (hasSetInScope name)
    | L.ClosureCall(closure, args) ->
        hasSetInScope name closure || args |> List.exists (hasSetInScope name)
    | _ -> false

// ============================================================================
// Pre-boxing: box mutable variables captured by LetRec before closure conversion
// ============================================================================

/// Walk expression with a mutable-env tracking which names are mutable in scope.
/// At closure boundaries, collect names that are both mutable-in-scope and free.
let private findCapturedMutables (expr: L.Expr) : Set<string> =
    let result = System.Collections.Generic.HashSet<string>()
    let rec walk (mutEnv: Set<string>) (e: L.Expr) =
        match e with
        | L.Let(name, _, value, body) ->
            walk mutEnv value
            let mutEnv' =
                if hasSetInScope name body then Set.add name mutEnv
                else Set.remove name mutEnv
            walk mutEnv' body
        | L.Lambda(param, _, body) ->
            let mutEnv' = Set.remove param mutEnv
            let free = freeVars body |> Set.remove param
            for v in Set.intersect free mutEnv do result.Add(v) |> ignore
            walk mutEnv' body
        | L.LetRec(bindings, body) ->
            let funcNames = bindings |> List.map (fun (n, _, _, _) -> n) |> Set.ofList
            let mutEnv' = Set.difference mutEnv funcNames
            for (_, ps, _, b) in bindings do
                let paramNames = ps |> List.map fst |> Set.ofList
                let innerEnv = Set.difference mutEnv' paramNames
                let free = Set.difference (freeVars b) (Set.union funcNames paramNames)
                for v in Set.intersect free innerEnv do result.Add(v) |> ignore
                walk innerEnv b
            walk mutEnv' body
        | L.ObjectExpr(_, baseCall, overrides) ->
            walk mutEnv baseCall
            for (_, ps, b) in overrides do
                let paramNames = ps |> List.map fst |> Set.ofList
                let innerEnv = Set.difference mutEnv paramNames
                let free = Set.difference (freeVars b) paramNames
                for v in Set.intersect free innerEnv do result.Add(v) |> ignore
                walk innerEnv b
        | L.Try(b, c, fb) ->
            walk mutEnv b
            c |> Option.iter (fun (v, _, cb) -> walk (Set.remove v mutEnv) cb)
            fb |> Option.iter (walk mutEnv)
        | L.Seq(a, b) -> walk mutEnv a; walk mutEnv b
        | L.If(c, t, e2) -> walk mutEnv c; walk mutEnv t; walk mutEnv e2
        | L.Block b | L.Loop b -> walk mutEnv b
        | L.LetType(_, _, b) -> walk mutEnv b
        // Recurse through every other node that can hold sub-expressions — a
        // closure may be nested inside a record literal (Alloc), a call argument,
        // etc., and we must still find the mutables it captures.
        | L.Op(_, args) | L.Builtin(_, args) | L.NewArray(_, args) | L.NewObj(_, args)
        | L.Alloc(_, _, args) -> args |> List.iter (walk mutEnv)
        | L.Call(target, _, _, _, args) ->
            target |> Option.iter (walk mutEnv); args |> List.iter (walk mutEnv)
        | L.Apply(f, arg) -> walk mutEnv f; walk mutEnv arg
        | L.Set(_, v) -> walk mutEnv v
        | L.Return vs | L.Break(_, vs) -> vs |> List.iter (walk mutEnv)
        | L.Field(e2, _) | L.Tag e2 | L.TagTest(e2, _) | L.Throw e2 | L.AddressOf e2
        | L.TypeTest(e2, _) | L.Upcast(e2, _) | L.Downcast(e2, _) | L.NewDelegate(_, e2)
        | L.LoadBox e2 | L.AllocBox e2 -> walk mutEnv e2
        | L.FieldSet(e2, _, v) | L.ArrayGet(e2, v) | L.AddressSet(e2, v) | L.StoreBox(e2, v) ->
            walk mutEnv e2; walk mutEnv v
        | L.ArraySet(a, i, v) -> walk mutEnv a; walk mutEnv i; walk mutEnv v
        | L.MakeClosure(_, env) -> env |> List.iter (walk mutEnv)
        | L.ClosureCall(cl, args) -> walk mutEnv cl; args |> List.iter (walk mutEnv)
        | L.ILFieldGet(e2, _, _) -> e2 |> Option.iter (walk mutEnv)
        | L.ILFieldSet(e2, _, _, v) -> e2 |> Option.iter (walk mutEnv); walk mutEnv v
        | _ -> ()
    walk Set.empty expr
    Set.ofSeq result

/// Is this binding of `name` referenced from inside a closure (Lambda, LetRec
/// function, object-expression override) within `e`, respecting shadowing?
/// findCapturedMutables works on names, so one captured `s` used to box every
/// mutable called `s` in the program; this decides per binding.
let rec private capturedIn (name: string) (inClo: bool) (e: L.Expr) : bool =
    let go = capturedIn name inClo
    let goC = capturedIn name true
    let binds (ps: (string * _) list) = ps |> List.exists (fun (p, _) -> p = name)
    match e with
    | L.Var(v, _) -> inClo && v = name
    | L.Set(v, value) -> (inClo && v = name) || go value
    | L.Let(n, _, value, body) -> go value || (n <> name && go body)
    | L.Lambda(p, _, body) -> p <> name && goC body
    | L.LetRec(bs, body) ->
        if bs |> List.exists (fun (n, _, _, _) -> n = name) then false
        else
            bs |> List.exists (fun (_, ps, _, b) -> not (binds ps) && goC b) || go body
    | L.ObjectExpr(_, bc, ovs) ->
        go bc || ovs |> List.exists (fun (_, ps, b) -> not (binds ps) && goC b)
    | L.Try(b, c, fb) ->
        go b
        || (match c with Some(v, _, cb) -> v <> name && go cb | None -> false)
        || (match fb with Some f -> go f | None -> false)
    | L.Seq(a, b) -> go a || go b
    | L.If(c, t, e2) -> go c || go t || go e2
    | L.Block b | L.Loop b | L.LetType(_, _, b) -> go b
    | L.Break(_, vs) | L.Return vs -> List.exists go vs
    | L.Op(_, args) | L.Builtin(_, args) | L.NewArray(_, args) | L.NewObj(_, args)
    | L.Alloc(_, _, args) -> List.exists go args
    | L.Call(target, _, _, _, args) ->
        (match target with Some t -> go t | None -> false) || List.exists go args
    | L.Apply(f, arg) -> go f || go arg
    | L.Field(e2, _) | L.Tag e2 | L.TagTest(e2, _) | L.Throw e2 | L.AddressOf e2
    | L.TypeTest(e2, _) | L.Upcast(e2, _) | L.Downcast(e2, _) | L.NewDelegate(_, e2)
    | L.LoadBox e2 | L.AllocBox e2 -> go e2
    | L.FieldSet(e2, _, v) | L.ArrayGet(e2, v) | L.AddressSet(e2, v) | L.StoreBox(e2, v) ->
        go e2 || go v
    | L.ArraySet(a, i, v) -> go a || go i || go v
    | L.MakeClosure(_, env) -> List.exists go env
    | L.ClosureCall(cl, args) -> go cl || List.exists go args
    | L.ILFieldGet(e2, _, _) -> (match e2 with Some x -> go x | None -> false)
    | L.ILFieldSet(e2, _, _, v) -> (match e2 with Some x -> go x | None -> false) || go v
    | _ -> false

/// Bindings boxed by preBoxMutables (FSC_BOXSTATS=1 prints them)
let private boxedNames = ResizeArray<string>()
/// Lets whose name matched a captured mutable but which were left unboxed
/// (the old name-based rule boxed these too)
let mutable private unboxedCandidates = 0

/// Rewrite expression to box mutable variables: wrap definitions in AllocBox,
/// reads in LoadBox, writes in StoreBox
let rec private preBoxMutables (toBox: Set<string>) (e: L.Expr) : L.Expr =
    let go e = preBoxMutables toBox e
    match e with
    | L.Var(name, ty) when Set.contains name toBox -> L.LoadBox(L.Var(name, ty))
    | L.Set(name, value) when Set.contains name toBox ->
        L.StoreBox(L.Var(name, TUnknown), go value)
    | L.Let(name, ty, value, body)
        when Set.contains name toBox && hasSetInScope name body && capturedIn name false body ->
        boxedNames.Add(name)
        L.Let(name, ty, L.AllocBox(go value), preBoxMutables toBox body)
    | L.Let(name, ty, value, body) ->
        // Not boxed (immutable, or no closure captures this binding): the
        // name shadows any outer boxed variable with the same name
        if Set.contains name toBox then unboxedCandidates <- unboxedCandidates + 1
        L.Let(name, ty, go value, preBoxMutables (Set.remove name toBox) body)
    | L.Seq(a, b) -> L.Seq(go a, go b)
    | L.If(c, t, e2) -> L.If(go c, go t, go e2)
    | L.Block body -> L.Block(go body)
    | L.Loop body -> L.Loop(go body)
    | L.Break(d, vs) -> L.Break(d, vs |> List.map go)
    | L.Return vs -> L.Return(vs |> List.map go)
    | L.Op(op, args) -> L.Op(op, args |> List.map go)
    | L.Call(target, name, tyArgs, retTy, args) ->
        L.Call(target |> Option.map go, name, tyArgs, retTy, args |> List.map go)
    | L.Builtin(name, args) -> L.Builtin(name, args |> List.map go)
    | L.Alloc(tn, tag, fields) -> L.Alloc(tn, tag, fields |> List.map go)
    | L.Field(e2, i) -> L.Field(go e2, i)
    | L.Tag e2 -> L.Tag(go e2)
    | L.TagTest(e2, t) -> L.TagTest(go e2, t)
    | L.FieldSet(e2, i, v) -> L.FieldSet(go e2, i, go v)
    | L.NewArray(ty, elems) -> L.NewArray(ty, elems |> List.map go)
    | L.ArrayGet(a, i) -> L.ArrayGet(go a, go i)
    | L.ArraySet(a, i, v) -> L.ArraySet(go a, go i, go v)
    | L.Set(n, v) -> L.Set(n, go v)
    | L.Apply(f, arg) -> L.Apply(go f, go arg)
    | L.Lambda(p, ty, b) ->
        // Lambda parameter shadows any outer boxed variable with the same name
        L.Lambda(p, ty, preBoxMutables (Set.remove p toBox) b)
    | L.LetRec(bs, b) ->
        let funcNames = bs |> List.map (fun (n, _, _, _) -> n) |> Set.ofList
        let bs' = bs |> List.map (fun (n, ps, rt, body) ->
            // Function parameters shadow any outer boxed variable with the same name
            let paramNames = ps |> List.map fst |> Set.ofList
            let innerToBox = Set.difference toBox (Set.union funcNames paramNames)
            (n, ps, rt, preBoxMutables innerToBox body))
        L.LetRec(bs', go b)
    | L.Try(b, c, fb) ->
        L.Try(go b,
              c |> Option.map (fun (v, ty, cb) -> (v, ty, preBoxMutables (Set.remove v toBox) cb)),
              fb |> Option.map go)
    | L.Throw e2 -> L.Throw(go e2)
    | L.NewObj(ty, args) -> L.NewObj(ty, args |> List.map go)
    | L.TypeTest(e2, ty) -> L.TypeTest(go e2, ty)
    | L.Upcast(e2, ty) -> L.Upcast(go e2, ty)
    | L.Downcast(e2, ty) -> L.Downcast(go e2, ty)
    | L.AddressOf e2 -> L.AddressOf(go e2)
    | L.AddressSet(e2, v) -> L.AddressSet(go e2, go v)
    | L.NewDelegate(ty, e2) -> L.NewDelegate(ty, go e2)
    | L.ObjectExpr(bt, bc, ovs) ->
        let ovs' = ovs |> List.map (fun (n, ps, b) ->
            let paramNames = ps |> List.map fst |> Set.ofList
            (n, ps, preBoxMutables (Set.difference toBox paramNames) b))
        L.ObjectExpr(bt, go bc, ovs')
    | L.LetType(name, layout, body) -> L.LetType(name, layout, go body)
    | L.MakeClosure(name, env) -> L.MakeClosure(name, env |> List.map go)
    | L.ClosureCall(cl, args) -> L.ClosureCall(go cl, args |> List.map go)
    | L.AllocBox initial -> L.AllocBox(go initial)
    | L.LoadBox e2 -> L.LoadBox(go e2)
    | L.StoreBox(e2, v) -> L.StoreBox(go e2, go v)
    | L.ILFieldGet(e2, tn, fn) -> L.ILFieldGet(e2 |> Option.map go, tn, fn)
    | L.ILFieldSet(e2, tn, fn, v) -> L.ILFieldSet(e2 |> Option.map go, tn, fn, go v)
    | _ -> e  // Lit, Var (not in toBox), Null, Continue, Rethrow, DefaultValue, EnvGet

// ============================================================================
// Method slot collection for interface dispatch
// ============================================================================

/// Scan expression tree to collect method names from ObjectExpr overrides and
/// instance Call sites. Returns a set of unique method names.
let rec private collectMethodNames (expr: L.Expr) (acc: Set<string>) : Set<string> =
    match expr with
    | L.ObjectExpr(_, baseCall, overrides) ->
        let acc = collectMethodNames baseCall acc
        overrides |> List.fold (fun a (name, _, body) ->
            collectMethodNames body (Set.add name a)) acc
    | L.Call(Some target, name, _, _, args) ->
        let acc = Set.add name acc
        let acc = collectMethodNames target acc
        args |> List.fold (fun a arg -> collectMethodNames arg a) acc
    | L.Lit _ | L.Null _ | L.Continue _ | L.Rethrow | L.DefaultValue _ | L.EnvGet _ -> acc
    | L.Var _ -> acc
    | L.Let(_, _, value, body) -> collectMethodNames body (collectMethodNames value acc)
    | L.Set(_, value) -> collectMethodNames value acc
    | L.LetRec(bindings, body) ->
        let acc = bindings |> List.fold (fun a (_, _, _, b) -> collectMethodNames b a) acc
        collectMethodNames body acc
    | L.Lambda(_, _, body) -> collectMethodNames body acc
    | L.Seq(a, b) -> collectMethodNames b (collectMethodNames a acc)
    | L.If(c, t, e) -> collectMethodNames e (collectMethodNames t (collectMethodNames c acc))
    | L.Block body | L.Loop body -> collectMethodNames body acc
    | L.Break(_, vs) | L.Return vs -> vs |> List.fold (fun a v -> collectMethodNames v a) acc
    | L.Op(_, args) | L.Builtin(_, args) | L.NewArray(_, args) | L.NewObj(_, args) ->
        args |> List.fold (fun a arg -> collectMethodNames arg a) acc
    | L.Call(None, _, _, _, args) ->
        args |> List.fold (fun a arg -> collectMethodNames arg a) acc
    | L.Apply(f, arg) -> collectMethodNames arg (collectMethodNames f acc)
    | L.Alloc(_, _, fields) -> fields |> List.fold (fun a f -> collectMethodNames f a) acc
    | L.Field(e, _) | L.Tag e | L.Throw e | L.AddressOf e
    | L.TypeTest(e, _) | L.Upcast(e, _) | L.Downcast(e, _)
    | L.NewDelegate(_, e) | L.LoadBox e | L.AllocBox e -> collectMethodNames e acc
    | L.TagTest(e, _) -> collectMethodNames e acc
    | L.FieldSet(e, _, v) | L.ArrayGet(e, v) | L.AddressSet(e, v) | L.StoreBox(e, v) ->
        collectMethodNames v (collectMethodNames e acc)
    | L.ArraySet(a, i, v) ->
        collectMethodNames v (collectMethodNames i (collectMethodNames a acc))
    | L.Try(body, catch, fb) ->
        let acc = collectMethodNames body acc
        let acc = match catch with Some(_, _, b) -> collectMethodNames b acc | None -> acc
        fb |> Option.map (fun f -> collectMethodNames f acc) |> Option.defaultValue acc
    | L.ILFieldGet(e, _, _) -> e |> Option.map (fun e -> collectMethodNames e acc) |> Option.defaultValue acc
    | L.ILFieldSet(e, _, _, v) ->
        let acc = e |> Option.map (fun e -> collectMethodNames e acc) |> Option.defaultValue acc
        collectMethodNames v acc
    | L.LetType(_, _, body) -> collectMethodNames body acc
    | L.MakeClosure(_, env) -> env |> List.fold (fun a e -> collectMethodNames e a) acc
    | L.ClosureCall(closure, args) ->
        let acc = collectMethodNames closure acc
        args |> List.fold (fun a arg -> collectMethodNames arg a) acc

// ============================================================================
// Closure conversion
// ============================================================================

type private ConvertState = {
    mutable Counter: int
    mutable LiftedFuncs: (string * (string * Ty) list * Ty * L.Expr) list
    /// Names bound to MakeClosure values — Call to these should become ClosureCall
    ClosureNames: System.Collections.Generic.HashSet<string>
    /// Names bound by LetRec groups — these are callable function names, not data values.
    /// Excluded from captured variable sets since their call sites are rewritten by addExtraArgs.
    LetRecNames: System.Collections.Generic.HashSet<string>
    /// Whether any LetRec group was lambda-lifted in this pass
    mutable DidLetRecLift: bool
    /// Method name → slot index for interface dispatch
    MethodSlots: Map<string, int>
}

let private freshName (state: ConvertState) (prefix: string) =
    state.Counter <- state.Counter + 1
    sprintf "$%s_%d" prefix state.Counter

/// Convert a single expression, replacing lambdas and applies
let rec private convertExpr (state: ConvertState) (bound: Set<string>) (expr: L.Expr) : L.Expr =
    match expr with
    | L.Lit _ | L.Null _ | L.Continue _ | L.Rethrow | L.DefaultValue _ | L.EnvGet _ -> expr
    | L.Var _ -> expr

    | L.Lambda(param, paramTy, body) ->
        // Flatten consecutive Lambda nodes: fun a b c -> body → params [(a,ta);(b,tb);(c,tc)], innerBody
        let rec collectLambdaParams (e: L.Expr) (ps: (string * Ty) list) =
            match e with
            | L.Lambda(p, t, b) -> collectLambdaParams b ((p, t) :: ps)
            | _ -> (List.rev ps, e)
        let (allParams, innerBody) = collectLambdaParams body [(param, paramTy)]

        // Convert the body first, so Call→ClosureCall conversions happen
        let allParamNames = allParams |> List.map fst |> Set.ofList
        let innerBound = Set.union bound allParamNames
        let convertedBody = convertExpr state innerBound innerBody

        // Compute free vars on the CONVERTED body
        let bodyFree = Set.difference (freeVars convertedBody) allParamNames
        let captured = Set.intersect bodyFree bound |> Set.toList

        // Build the lifted function's body, replacing captured vars with EnvGet
        let funcName = freshName state "closure"

        let envParam = "$env"
        let bodyWithEnvAccess =
            captured |> List.mapi (fun i v -> (v, i))
            |> List.fold (fun acc (v, i) ->
                L.Let(v, TUnknown, L.EnvGet i, acc)
            ) convertedBody

        // The lifted function takes (envParam, param1, param2, ...)
        let liftedParams = (envParam, TUnknown) :: allParams
        state.LiftedFuncs <- (funcName, liftedParams, TUnknown, bodyWithEnvAccess) :: state.LiftedFuncs

        // Build the environment: capture values
        let envExprs = captured |> List.map (fun v -> L.Var(v, TUnknown))

        L.MakeClosure(funcName, envExprs)

    | L.Apply(f, arg) ->
        // Collect chained Apply nodes: Apply(Apply(f, a), b) → (f, [a; b])
        let rec collectApplyChain expr acc =
            match expr with
            | L.Apply(inner, a) -> collectApplyChain inner (a :: acc)
            | _ -> (expr, acc)
        let (target, allArgs) = collectApplyChain f [arg]
        match target with
        | L.Var(name, _) when state.LetRecNames.Contains(name) && not (state.ClosureNames.Contains(name)) ->
            // Direct call to a LetRec-bound function (not closure-converted)
            let args' = allArgs |> List.map (convertExpr state bound)
            L.Call(None, name, [], TUnknown, args')
        | _ ->
            // Pass all collected args at once to avoid curried ClosureCall chains
            let target' = convertExpr state bound target
            let args' = allArgs |> List.map (convertExpr state bound)
            L.ClosureCall(target', args')

    // Binding/sequence spine (Let/Seq/LetRec/LetType chains). A whole program
    // is one long chain of these, so walk it iteratively; recursing on each
    // body overflowed the stack on the full OS build.
    | L.Let _ | L.Seq _ | L.LetRec _ | L.LetType _ ->
        convertSpine state bound expr


    | L.Set(name, value) ->
        L.Set(name, convertExpr state bound value)

    | L.If(c, t, e) ->
        L.If(convertExpr state bound c, convertExpr state bound t, convertExpr state bound e)
    | L.Block body -> L.Block(convertExpr state bound body)
    | L.Loop body -> L.Loop(convertExpr state bound body)
    | L.Break(d, vs) -> L.Break(d, vs |> List.map (convertExpr state bound))
    | L.Return vs -> L.Return(vs |> List.map (convertExpr state bound))
    | L.Op(op, args) -> L.Op(op, args |> List.map (convertExpr state bound))

    | L.Call(Some target, name, _, _, args) when state.MethodSlots.ContainsKey(name) ->
        // Interface dispatch: load closure from object slot, call with obj as "this"
        let slotIdx = state.MethodSlots.[name]
        let target' = convertExpr state bound target
        let args' = args |> List.map (convertExpr state bound)
        let objVar = freshName state "obj"
        let closureVar = freshName state "meth"
        L.Let(objVar, TUnknown, target',
            L.Let(closureVar, TUnknown, L.Field(L.Var(objVar, TUnknown), slotIdx),
                L.ClosureCall(L.Var(closureVar, TUnknown), L.Var(objVar, TUnknown) :: args')))

    | L.Call(target, name, typeArgs, returnTy, args) ->
        // If this calls a closure-converted function, convert to ClosureCall
        if target.IsNone && state.ClosureNames.Contains(name) then
            L.ClosureCall(L.Var(name, TUnknown), args |> List.map (convertExpr state bound))
        else
            L.Call(target |> Option.map (convertExpr state bound), name, typeArgs, returnTy,
                   args |> List.map (convertExpr state bound))
    | L.Builtin(name, args) -> L.Builtin(name, args |> List.map (convertExpr state bound))

    | L.Alloc(tn, tag, fields) -> L.Alloc(tn, tag, fields |> List.map (convertExpr state bound))
    | L.Field(e, i) -> L.Field(convertExpr state bound e, i)
    | L.Tag e -> L.Tag(convertExpr state bound e)
    | L.TagTest(e, t) -> L.TagTest(convertExpr state bound e, t)
    | L.FieldSet(e, i, v) -> L.FieldSet(convertExpr state bound e, i, convertExpr state bound v)
    | L.NewArray(ty, elems) -> L.NewArray(ty, elems |> List.map (convertExpr state bound))
    | L.ArrayGet(a, i) -> L.ArrayGet(convertExpr state bound a, convertExpr state bound i)
    | L.ArraySet(a, i, v) ->
        L.ArraySet(convertExpr state bound a, convertExpr state bound i, convertExpr state bound v)

    | L.Throw e -> L.Throw(convertExpr state bound e)
    | L.Try(body, catch, fb) ->
        let body' = convertExpr state bound body
        let catch' = catch |> Option.map (fun (v, ty, b) ->
            (v, ty, convertExpr state (Set.add v bound) b))
        let fb' = fb |> Option.map (convertExpr state bound)
        L.Try(body', catch', fb')

    | L.TypeTest(e, ty) -> L.TypeTest(convertExpr state bound e, ty)
    | L.NewObj(ty, args) -> L.NewObj(ty, args |> List.map (convertExpr state bound))
    | L.Upcast(e, ty) -> L.Upcast(convertExpr state bound e, ty)
    | L.Downcast(e, ty) -> L.Downcast(convertExpr state bound e, ty)

    | L.ILFieldGet(e, tn, fn) -> L.ILFieldGet(e |> Option.map (convertExpr state bound), tn, fn)
    | L.ILFieldSet(e, tn, fn, v) ->
        L.ILFieldSet(e |> Option.map (convertExpr state bound), tn, fn, convertExpr state bound v)
    | L.AddressOf e -> L.AddressOf(convertExpr state bound e)
    | L.AddressSet(e, v) -> L.AddressSet(convertExpr state bound e, convertExpr state bound v)
    | L.NewDelegate(ty, e) -> L.NewDelegate(ty, convertExpr state bound e)
    | L.ObjectExpr(_baseTy, baseCall, overrides) ->
        // Compile object expression as a record of closures.
        // Each override becomes a lifted function + MakeClosure, assembled into Alloc(Product).

        // Evaluate base call for side effects (typically unit for interfaces)
        let baseCall' = convertExpr state bound baseCall

        // Determine total slot count from global method slots
        let totalSlots =
            if Map.isEmpty state.MethodSlots then 0
            else (state.MethodSlots |> Map.toSeq |> Seq.map snd |> Seq.max) + 1

        // Build a closure for each override, mirroring the Lambda lifting pattern
        let slotClosures = System.Collections.Generic.Dictionary<int, L.Expr>()
        let mutable closureBindings = []

        for (name, parms, body) in overrides do
            // Convert the body with params bound
            let paramBound = parms |> List.map fst |> Set.ofList
            let convertedBody = convertExpr state (Set.union bound paramBound) body

            // Compute free variables (same pattern as Lambda case)
            let bodyFree = Set.difference (freeVars convertedBody) paramBound
            let captured = Set.intersect bodyFree bound |> Set.toList

            // Generate lifted function
            let funcName = freshName state "objmethod"
            let envParam = "$env"

            // Build body with env-access for captured variables
            let bodyWithEnvAccess =
                captured |> List.mapi (fun i v -> (v, i))
                |> List.fold (fun acc (v, i) ->
                    L.Let(v, TUnknown, L.EnvGet i, acc)
                ) convertedBody

            // Lifted function params: $env + override params (which include "this" from FCS)
            let liftedParams = (envParam, TUnknown) :: parms
            state.LiftedFuncs <- (funcName, liftedParams, TUnknown, bodyWithEnvAccess) :: state.LiftedFuncs

            // Build environment captures
            let envExprs = captured |> List.map (fun v -> L.Var(v, TUnknown))

            let closureExpr = L.MakeClosure(funcName, envExprs)
            let closureVar = freshName state "ovclosure"
            closureBindings <- (closureVar, closureExpr) :: closureBindings

            // Place closure in the appropriate slot
            match Map.tryFind name state.MethodSlots with
            | Some idx -> slotClosures.[idx] <- L.Var(closureVar, TUnknown)
            | None -> ()

        // Build slot array: closure for implemented slots, LUnit for unused
        let slotExprs =
            [ for i in 0 .. totalSlots - 1 ->
                if slotClosures.ContainsKey(i) then slotClosures.[i]
                else L.Lit L.LUnit ]

        // Assemble: evaluate base call, bind closures, allocate product
        let objTypeName = freshName state "ObjType"
        let allocExpr = L.Alloc(objTypeName, 0, slotExprs)

        // Wrap in Let bindings for closures (in reverse order so first-declared is outermost)
        let result =
            closureBindings |> List.fold (fun acc (varName, closureExpr) ->
                L.Let(varName, TUnknown, closureExpr, acc)
            ) allocExpr

        // Sequence base call (for side effects) before the object allocation
        L.Seq(baseCall', result)


    | L.MakeClosure(name, env) ->
        L.MakeClosure(name, env |> List.map (convertExpr state bound))
    | L.ClosureCall(closure, args) ->
        L.ClosureCall(convertExpr state bound closure, args |> List.map (convertExpr state bound))
    | L.AllocBox initial -> L.AllocBox(convertExpr state bound initial)
    | L.LoadBox e -> L.LoadBox(convertExpr state bound e)
    | L.StoreBox(e, v) -> L.StoreBox(convertExpr state bound e, convertExpr state bound v)

/// Convert one LetRec group's bindings. Returns the converted bindings plus
/// the scope and (rewritten, not yet converted) body the group scopes over.
and private convertLetRecHead (state: ConvertState) (bound: Set<string>)
                              (bindings: (string * (string * Ty) list * Ty * L.Expr) list) (body: L.Expr)
                              : (string * (string * Ty) list * Ty * L.Expr) list * Set<string> * L.Expr =
    let funcNames = bindings |> List.map (fun (n, _, _, _) -> n) |> Set.ofList
    let bound' = Set.union bound funcNames

    // Register these as LetRec-bound function names
    for n in funcNames do state.LetRecNames.Add(n) |> ignore

    // Compute free variables across the entire LetRec group
    let allFreeVars =
        bindings |> List.map (fun (_, ps, _, b) ->
            let paramNames = ps |> List.map fst |> Set.ofList
            Set.difference (freeVars b) (Set.union funcNames paramNames))
        |> Set.unionMany
    // Exclude LetRec-bound function names from captured — they remain callable
    // and their call sites will be rewritten by addExtraArgs from their own groups
    let capturedSet = Set.difference (Set.intersect allFreeVars bound) (Set.ofSeq state.LetRecNames)
    let captured = Set.toList capturedSet

    if List.isEmpty captured then
        // No free variables — keep as plain LetRec
        let bindings' = bindings |> List.map (fun (n, ps, retTy, b) ->
            let paramBound = ps |> List.map fst |> Set.ofList
            (n, ps, retTy, convertExpr state (Set.union bound' paramBound) b))
        bindings', bound', body
    else
        state.DidLetRecLift <- true
        // Lambda-lift with shared env: pack all captured variables into a single
        // tuple, pass ONE extra param instead of N. This avoids O(N*M) parameter
        // cascade when many LetRec groups each capture from outer scope.
        //
        // But only the functions that actually need the env get it. A function
        // needs the env iff it references a captured variable directly, OR it
        // references a sibling function that needs the env (so it can forward
        // it). Functions that need neither keep their original signature — this
        // matters for code called "cold" through a raw pointer (e.g. a WndProc
        // invoked by the OS), where no env argument can be supplied.
        let envName = freshName state "lenv"
        // A function initially needs the env iff it references a captured var.
        // `needs` grows in the fixpoint below as call-site rewriting reveals
        // transitive forwarding. addExtraArgs reads this mutable set.
        let directNeed (b: L.Expr) =
            not (Set.isEmpty (Set.intersect (freeVars b) capturedSet))
        let mutable needs =
            bindings |> List.choose (fun (n, _, _, b) -> if directNeed b then Some n else None) |> Set.ofList

        // Helper: rewrite Apply chains and Call nodes targeting env-needing
        // LetRec functions to include the env as a single extra argument.
        let extraVarExprs = [L.Var(envName, TUnknown)]
        let rec addExtraArgs (e: L.Expr) : L.Expr =
            match e with
            // Rewrite Apply chains: Apply(Var("f"), arg) → Apply(Apply(Var("f"), $env), arg)
            | L.Apply _ ->
                let rec collectApply expr acc =
                    match expr with
                    | L.Apply(inner, a) -> collectApply inner (a :: acc)
                    | _ -> (expr, acc)
                let (target, allArgs) = collectApply e []
                match target with
                | L.Var(name, _) when Set.contains name needs ->
                    let allArgs' = allArgs |> List.map addExtraArgs
                    (extraVarExprs @ allArgs') |> List.fold (fun f a -> L.Apply(f, a)) target
                | _ ->
                    let target' = addExtraArgs target
                    let allArgs' = allArgs |> List.map addExtraArgs
                    allArgs' |> List.fold (fun f a -> L.Apply(f, a)) target'
            // Rewrite direct Call nodes (from previous closure-conversion passes)
            | L.Call(None, name, tyArgs, retTy, args) when Set.contains name needs ->
                L.Call(None, name, tyArgs, retTy, extraVarExprs @ (args |> List.map addExtraArgs))
            | L.Let(n, ty, v, b) -> L.Let(n, ty, addExtraArgs v, addExtraArgs b)
            | L.Seq(a, b) -> L.Seq(addExtraArgs a, addExtraArgs b)
            | L.If(c, t, e2) -> L.If(addExtraArgs c, addExtraArgs t, addExtraArgs e2)
            | L.LetRec(bs, b) ->
                let bs' = bs |> List.map (fun (n, ps, rt, body) -> (n, ps, rt, addExtraArgs body))
                L.LetRec(bs', addExtraArgs b)
            | L.Block body -> L.Block(addExtraArgs body)
            | L.Loop body -> L.Loop(addExtraArgs body)
            | L.Break(d, vs) -> L.Break(d, vs |> List.map addExtraArgs)
            | L.Return vs -> L.Return(vs |> List.map addExtraArgs)
            | L.Op(op, args) -> L.Op(op, args |> List.map addExtraArgs)
            | L.Call(target, name, tyArgs, retTy, args) ->
                L.Call(target |> Option.map addExtraArgs, name, tyArgs, retTy, args |> List.map addExtraArgs)
            | L.Builtin(name, args) -> L.Builtin(name, args |> List.map addExtraArgs)
            | L.Alloc(tn, tag, fields) -> L.Alloc(tn, tag, fields |> List.map addExtraArgs)
            | L.Field(e2, i) -> L.Field(addExtraArgs e2, i)
            | L.ArrayGet(a, i) -> L.ArrayGet(addExtraArgs a, addExtraArgs i)
            | L.ArraySet(a, i, v) -> L.ArraySet(addExtraArgs a, addExtraArgs i, addExtraArgs v)
            | L.Set(n, v) -> L.Set(n, addExtraArgs v)
            | L.Lambda(p, ty, b) -> L.Lambda(p, ty, addExtraArgs b)
            | L.MakeClosure(n, env) -> L.MakeClosure(n, env |> List.map addExtraArgs)
            | L.ClosureCall(cl, args) -> L.ClosureCall(addExtraArgs cl, args |> List.map addExtraArgs)
            | L.Try(b, c, fb) ->
                L.Try(addExtraArgs b,
                      c |> Option.map (fun (v, ty, cb) -> (v, ty, addExtraArgs cb)),
                      fb |> Option.map addExtraArgs)
            | L.NewDelegate(ty, e2) -> L.NewDelegate(ty, addExtraArgs e2)
            | L.LoadBox e2 -> L.LoadBox(addExtraArgs e2)
            | L.AllocBox e2 -> L.AllocBox(addExtraArgs e2)
            | L.StoreBox(e2, v) -> L.StoreBox(addExtraArgs e2, addExtraArgs v)
            | L.LetType(name, layout, b) -> L.LetType(name, layout, addExtraArgs b)
            // Remaining sub-expression-bearing nodes. Without these, an
            // env-needing Call/Apply nested inside (e.g.) a FieldSet value
            // — `record.field <- f x` — would fall through to `| _ -> e`
            // and never get the env argument prepended, so f runs with a
            // garbage env and faults on its first captured-var access.
            | L.FieldSet(e2, i, v) -> L.FieldSet(addExtraArgs e2, i, addExtraArgs v)
            | L.AddressSet(e2, v) -> L.AddressSet(addExtraArgs e2, addExtraArgs v)
            | L.Tag e2 -> L.Tag(addExtraArgs e2)
            | L.TagTest(e2, t) -> L.TagTest(addExtraArgs e2, t)
            | L.Throw e2 -> L.Throw(addExtraArgs e2)
            | L.AddressOf e2 -> L.AddressOf(addExtraArgs e2)
            | L.TypeTest(e2, t) -> L.TypeTest(addExtraArgs e2, t)
            | L.Upcast(e2, t) -> L.Upcast(addExtraArgs e2, t)
            | L.Downcast(e2, t) -> L.Downcast(addExtraArgs e2, t)
            | L.NewArray(t, args) -> L.NewArray(t, args |> List.map addExtraArgs)
            | L.NewObj(t, args) -> L.NewObj(t, args |> List.map addExtraArgs)
            | L.ILFieldGet(e2, tn, fn) -> L.ILFieldGet(e2 |> Option.map addExtraArgs, tn, fn)
            | L.ILFieldSet(e2, tn, fn, v) ->
                L.ILFieldSet(e2 |> Option.map addExtraArgs, tn, fn, addExtraArgs v)
            | L.ObjectExpr(ty, baseCall, overrides) ->
                L.ObjectExpr(ty, addExtraArgs baseCall,
                             overrides |> List.map (fun (mn, ps, b) -> (mn, ps, addExtraArgs b)))
            | _ -> e

        // Grow `needs` to a fixpoint: a function needs the env if rewriting its
        // body (passing the env to already-needing callees) introduces an
        // envName reference — i.e. it must forward the env. addExtraArgs handles
        // both Call and Apply targets, so this catches direct calls that
        // freeVars alone would miss.
        let mutable changed = true
        while changed do
            changed <- false
            for (n, _, _, b) in bindings do
                if not (Set.contains n needs) && Set.contains envName (freeVars (addExtraArgs b)) then
                    needs <- Set.add n needs
                    changed <- true

        // Build Field extractions only for vars actually used by a specific body
        let capturedWithIndex = captured |> List.mapi (fun i v -> (i, v))
        let prependExtracts (usedVars: Set<string>) (b: L.Expr) : L.Expr =
            let needed = capturedWithIndex |> List.filter (fun (_, v) -> Set.contains v usedVars)
            List.foldBack (fun (i, v) acc ->
                L.Let(v, TUnknown, L.Field(L.Var(envName, TUnknown), i), acc))
                needed b

        // Rewrite bindings. Env-needing functions get the env param + captured
        // var extractions; the rest keep their original signature.
        let envParam = [(envName, TUnknown)]
        let bindings' = bindings |> List.map (fun (n, ps, retTy, b) ->
            let rewritten = addExtraArgs b
            if Set.contains n needs then
                let newParams = envParam @ ps
                let paramBound = newParams |> List.map fst |> Set.ofList
                // Only extract captured vars that are free in this function's rewritten body
                let bodyFree = freeVars rewritten
                let bodyWithExtracts = prependExtracts bodyFree rewritten
                (n, newParams, retTy, convertExpr state (Set.union bound' paramBound) bodyWithExtracts)
            else
                let paramBound = ps |> List.map fst |> Set.ofList
                (n, ps, retTy, convertExpr state (Set.union bound' paramBound) rewritten))

        // Rewrite the body: create env tuple, rewrite call sites, then convert
        let rewrittenBody = addExtraArgs body
        let envTypeName = freshName state "LEnvT"
        let envTuple = L.Alloc(envTypeName, 0, captured |> List.map (fun v -> L.Var(v, TUnknown)))
        let bodyWithEnv = L.Let(envName, TUnknown, envTuple, rewrittenBody)
        // bodyWithEnv is a Let binding envName; the spine walker adds it to `bound`.
        bindings', bound', bodyWithEnv

/// Iteratively convert a chain of Let/Seq/LetRec/LetType nodes along their
/// body position, then rebuild it innermost-first. Same evaluation order and
/// scoping as converting each node recursively.
and private convertSpine (state: ConvertState) (bound: Set<string>) (expr: L.Expr) : L.Expr =
    let frames = System.Collections.Generic.Stack<L.Expr -> L.Expr>()
    let mutable cur = expr
    let mutable bound = bound
    let mutable result = None
    while result.IsNone do
        match cur with
        | L.Let(name, ty, value, body) ->
            let value' = convertExpr state bound value
            // If value is a closure, record so Call(name,...) → ClosureCall
            match value' with
            | L.MakeClosure _ -> state.ClosureNames.Add(name) |> ignore
            | _ -> ()
            frames.Push(fun b -> L.Let(name, ty, value', b))
            bound <- Set.add name bound
            cur <- body
        | L.Seq(a, b) ->
            let a' = convertExpr state bound a
            frames.Push(fun b' -> L.Seq(a', b'))
            cur <- b
        | L.LetType(name, layout, body) ->
            frames.Push(fun b -> L.LetType(name, layout, b))
            cur <- body
        | L.LetRec(bindings, body) ->
            let bindings', bodyBound, body' = convertLetRecHead state bound bindings body
            frames.Push(fun b -> L.LetRec(bindings', b))
            bound <- bodyBound
            cur <- body'
        | _ ->
            result <- Some(convertExpr state bound cur)
    let mutable r = result.Value
    while frames.Count > 0 do
        r <- frames.Pop() r
    r

// ============================================================================
// Constant propagation of immutable literal bindings
// ============================================================================

/// Names that are ever assigned (Set) or have their address taken anywhere.
/// Bindings with these names are never treated as constants.
let private collectAssignedNames (expr: L.Expr) : HashSet<string> =
    let names = HashSet<string>()
    let stack = Stack<L.Expr>()
    stack.Push expr
    let pushAll (es: L.Expr list) = for e in es do stack.Push e
    while stack.Count > 0 do
        match stack.Pop() with
        | L.Set(n, v) -> names.Add n |> ignore; stack.Push v
        | L.AddressOf(L.Var(n, _)) -> names.Add n |> ignore
        | L.AddressSet(L.Var(n, _), v) -> names.Add n |> ignore; stack.Push v
        | L.Lit _ | L.Var _ | L.Null _ | L.Continue _ | L.Rethrow | L.DefaultValue _ | L.EnvGet _ -> ()
        | L.Let(_, _, v, b) -> stack.Push v; stack.Push b
        | L.LetRec(bs, b) -> for (_, _, _, e) in bs do stack.Push e
                             stack.Push b
        | L.Lambda(_, _, b) | L.Block b | L.Loop b | L.LetType(_, _, b) -> stack.Push b
        | L.Seq(a, b) | L.Apply(a, b) | L.ArrayGet(a, b) | L.FieldSet(a, _, b)
        | L.StoreBox(a, b) | L.AddressSet(a, b) -> stack.Push a; stack.Push b
        | L.If(c, t, e) | L.ArraySet(c, t, e) -> stack.Push c; stack.Push t; stack.Push e
        | L.Break(_, vs) | L.Return vs | L.Op(_, vs) | L.Builtin(_, vs) | L.Alloc(_, _, vs)
        | L.NewArray(_, vs) | L.NewObj(_, vs) | L.MakeClosure(_, vs) -> pushAll vs
        | L.Call(t, _, _, _, args) -> Option.iter stack.Push t; pushAll args
        | L.ClosureCall(c, args) -> stack.Push c; pushAll args
        | L.Field(e, _) | L.Tag e | L.TagTest(e, _) | L.Throw e | L.TypeTest(e, _)
        | L.Upcast(e, _) | L.Downcast(e, _) | L.AddressOf e | L.NewDelegate(_, e)
        | L.LoadBox e | L.AllocBox e -> stack.Push e
        | L.Try(b, c, f) -> stack.Push b; Option.iter (fun (_, _, cb) -> stack.Push cb) c; Option.iter stack.Push f
        | L.ILFieldGet(e, _, _) -> Option.iter stack.Push e
        | L.ILFieldSet(e, _, _, v) -> Option.iter stack.Push e; stack.Push v
        | L.ObjectExpr(_, bc, ovs) -> stack.Push bc; for (_, _, b) in ovs do stack.Push b
    names

let private isInlinableLit (lit: L.Literal) =
    match lit with
    | L.LInt _ | L.LBool _ | L.LChar _ | L.LFloat _ -> true
    | L.LString _ | L.LUnit -> false

/// Replace references to immutable variables bound directly to a scalar
/// literal (e.g. module-level `let stride = 256`) with the literal. Otherwise
/// every function using such a constant captures it through its closure /
/// lambda-lifted environment and loads it from memory on each use. The
/// binding itself is kept. Scoping: a rebinding of the same name (Let, lambda
/// or function parameter, LetRec name, catch variable) shadows the constant.
let private propagateConstants (expr: L.Expr) : L.Expr =
    let assigned = collectAssignedNames expr
    let rec go (env: Map<string, L.Literal>) (e: L.Expr) : L.Expr =
        if env.IsEmpty then goNoEnv env e else goNoEnv env e
    and goNoEnv (env: Map<string, L.Literal>) (e: L.Expr) : L.Expr =
        let g = go env
        let shadow (names: string seq) = names |> Seq.fold (fun (m: Map<string, L.Literal>) n -> m.Remove n) env
        match e with
        | L.Var(n, _) ->
            match env.TryFind n with
            | Some lit -> L.Lit lit
            | None -> e
        | L.Lit _ | L.Null _ | L.Continue _ | L.Rethrow | L.DefaultValue _ | L.EnvGet _ -> e
        | L.Let _ | L.Seq _ | L.LetRec _ | L.LetType _ -> goSpine env e
        | L.Set(n, v) -> L.Set(n, g v)
        | L.Lambda(p, ty, b) -> L.Lambda(p, ty, go (shadow [p]) b)
        | L.If(c, t, el) -> L.If(g c, g t, g el)
        | L.Block b -> L.Block(g b)
        | L.Loop b -> L.Loop(g b)
        | L.Break(d, vs) -> L.Break(d, List.map g vs)
        | L.Return vs -> L.Return(List.map g vs)
        | L.Op(op, args) -> L.Op(op, List.map g args)
        | L.Call(t, n, ta, rt, args) -> L.Call(Option.map g t, n, ta, rt, List.map g args)
        | L.Apply(f, a) -> L.Apply(g f, g a)
        | L.Builtin(n, args) -> L.Builtin(n, List.map g args)
        | L.Alloc(tn, tag, fs) -> L.Alloc(tn, tag, List.map g fs)
        | L.Field(x, i) -> L.Field(g x, i)
        | L.Tag x -> L.Tag(g x)
        | L.TagTest(x, t) -> L.TagTest(g x, t)
        | L.FieldSet(x, i, v) -> L.FieldSet(g x, i, g v)
        | L.NewArray(ty, es) -> L.NewArray(ty, List.map g es)
        | L.ArrayGet(a, i) -> L.ArrayGet(g a, g i)
        | L.ArraySet(a, i, v) -> L.ArraySet(g a, g i, g v)
        | L.Throw x -> L.Throw(g x)
        | L.Try(b, c, f) ->
            L.Try(g b, c |> Option.map (fun (v, ty, cb) -> (v, ty, go (shadow [v]) cb)), Option.map g f)
        | L.TypeTest(x, ty) -> L.TypeTest(g x, ty)
        | L.NewObj(ty, args) -> L.NewObj(ty, List.map g args)
        | L.Upcast(x, ty) -> L.Upcast(g x, ty)
        | L.Downcast(x, ty) -> L.Downcast(g x, ty)
        | L.ILFieldGet(x, tn, fn) -> L.ILFieldGet(Option.map g x, tn, fn)
        | L.ILFieldSet(x, tn, fn, v) -> L.ILFieldSet(Option.map g x, tn, fn, g v)
        | L.AddressOf _ -> e          // never substitute under address-of
        | L.AddressSet(x, v) -> L.AddressSet(x, g v)
        | L.NewDelegate(ty, x) -> L.NewDelegate(ty, g x)
        | L.ObjectExpr(ty, bc, ovs) ->
            L.ObjectExpr(ty, g bc, ovs |> List.map (fun (n, ps, b) -> (n, ps, go (shadow (List.map fst ps)) b)))
        | L.MakeClosure(n, envs) -> L.MakeClosure(n, List.map g envs)
        | L.ClosureCall(c, args) -> L.ClosureCall(g c, List.map g args)
        | L.AllocBox x -> L.AllocBox(g x)
        | L.LoadBox x -> L.LoadBox(g x)
        | L.StoreBox(x, v) -> L.StoreBox(g x, g v)
    /// Binding spine walked iteratively (the whole program is one long chain).
    and goSpine (env0: Map<string, L.Literal>) (e0: L.Expr) : L.Expr =
        let frames = Stack<L.Expr -> L.Expr>()
        let mutable env = env0
        let mutable cur = e0
        let mutable result = None
        while result.IsNone do
            match cur with
            | L.Let(n, ty, v, b) ->
                let v' = go env v
                frames.Push(fun b' -> L.Let(n, ty, v', b'))
                env <-
                    match v' with
                    | L.Lit lit when isInlinableLit lit && not (assigned.Contains n) -> env.Add(n, lit)
                    | _ -> env.Remove n
                cur <- b
            | L.Seq(a, b) ->
                let a' = go env a
                frames.Push(fun b' -> L.Seq(a', b'))
                cur <- b
            | L.LetRec(bs, b) ->
                env <- bs |> List.fold (fun (m: Map<string, L.Literal>) (n, _, _, _) -> m.Remove n) env
                let bs' = bs |> List.map (fun (n, ps, rt, body) ->
                    let inner = ps |> List.fold (fun (m: Map<string, L.Literal>) (p, _) -> m.Remove p) env
                    (n, ps, rt, go inner body))
                frames.Push(fun b' -> L.LetRec(bs', b'))
                cur <- b
            | L.LetType(n, layout, b) ->
                frames.Push(fun b' -> L.LetType(n, layout, b'))
                cur <- b
            | _ -> result <- Some(go env cur)
        let mutable r = result.Value
        while frames.Count > 0 do
            r <- frames.Pop() r
        r
    if System.Environment.GetEnvironmentVariable("FSC_NO_CONSTPROP") = "1" then expr
    else go Map.empty expr

// ============================================================================
// Entry point
// ============================================================================

let convert (expr: L.Expr) : L.Expr =
    // Pre-box mutable variables captured by LetRec bindings.
    // This must happen before closure conversion so boxes are shared across all functions.
    let expr = propagateConstants expr
    let capturedMuts = findCapturedMutables expr
    let preBoxed = if Set.isEmpty capturedMuts then expr else preBoxMutables capturedMuts expr
    if System.Environment.GetEnvironmentVariable("FSC_BOXSTATS") = "1" then
        eprintfn "[boxstats] candidates=%d boxed=%d unboxed-same-name=%d: %s" capturedMuts.Count
            boxedNames.Count unboxedCandidates (String.concat " " boxedNames)
    boxedNames.Clear()
    unboxedCandidates <- 0

    // Collect method names from ObjectExpr overrides and instance Call sites
    let methodNames = collectMethodNames preBoxed Set.empty
    let methodSlots =
        methodNames |> Set.toList |> List.sort
        |> List.mapi (fun i n -> n, i) |> Map.ofList

    let mutable result = preBoxed
    let mutable counter = 0
    let mutable keepGoing = true
    while keepGoing do
        let state = {
            Counter = counter
            LiftedFuncs = []
            ClosureNames = System.Collections.Generic.HashSet<string>()
            LetRecNames = System.Collections.Generic.HashSet<string>()
            DidLetRecLift = false
            MethodSlots = methodSlots
        }
        let converted = convertExpr state Set.empty result
        result <-
            if state.LiftedFuncs.IsEmpty then converted
            else L.LetRec(List.rev state.LiftedFuncs, converted)
        counter <- state.Counter
        keepGoing <- state.DidLetRecLift
    result
