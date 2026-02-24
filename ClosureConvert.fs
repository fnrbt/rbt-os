/// Closure conversion: Lambda/Apply → MakeClosure/ClosureCall/EnvGet
/// Input/Output: LIR.Expr → LIR.Expr
module Fsc.ClosureConvert

open Fsc.Types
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
// Modified variable analysis for LIR
// ============================================================================

let rec modifiedVars (expr: L.Expr) : Set<string> =
    match expr with
    | L.Lit _ | L.Var _ | L.Null _ | L.Continue _ | L.Rethrow
    | L.DefaultValue _ | L.EnvGet _ -> Set.empty
    | L.Let(_, _, value, body) -> Set.union (modifiedVars value) (modifiedVars body)
    | L.Set(name, value) -> Set.add name (modifiedVars value)
    | L.LetRec(bindings, body) ->
        let bindingMods = bindings |> List.map (fun (_, _, _, b) -> modifiedVars b) |> Set.unionMany
        Set.union bindingMods (modifiedVars body)
    | L.Lambda(_, _, body) -> modifiedVars body
    | L.Seq(a, b) -> Set.union (modifiedVars a) (modifiedVars b)
    | L.If(c, t, e) -> Set.unionMany [modifiedVars c; modifiedVars t; modifiedVars e]
    | L.Block body | L.Loop body -> modifiedVars body
    | L.Break(_, vs) | L.Return vs -> vs |> List.map modifiedVars |> Set.unionMany
    | L.Op(_, args) | L.Builtin(_, args) | L.NewArray(_, args) | L.NewObj(_, args) ->
        args |> List.map modifiedVars |> Set.unionMany
    | L.Call(target, _, _, _, args) ->
        let targetMods = target |> Option.map modifiedVars |> Option.defaultValue Set.empty
        Set.union targetMods (args |> List.map modifiedVars |> Set.unionMany)
    | L.Apply(f, arg) -> Set.union (modifiedVars f) (modifiedVars arg)
    | L.Alloc(_, _, fields) -> fields |> List.map modifiedVars |> Set.unionMany
    | L.Field(e, _) | L.Tag e | L.Throw e | L.AddressOf e
    | L.TypeTest(e, _) | L.Upcast(e, _) | L.Downcast(e, _)
    | L.NewDelegate(_, e) | L.LoadBox e | L.AllocBox e -> modifiedVars e
    | L.TagTest(e, _) -> modifiedVars e
    | L.FieldSet(e, _, v) | L.ArrayGet(e, v) | L.AddressSet(e, v) | L.StoreBox(e, v) ->
        Set.union (modifiedVars e) (modifiedVars v)
    | L.ArraySet(a, i, v) -> Set.unionMany [modifiedVars a; modifiedVars i; modifiedVars v]
    | L.Try(body, catch, fb) ->
        Set.unionMany [
            modifiedVars body
            catch |> Option.map (fun (_, _, b) -> modifiedVars b) |> Option.defaultValue Set.empty
            fb |> Option.map modifiedVars |> Option.defaultValue Set.empty
        ]
    | L.ILFieldGet(e, _, _) -> e |> Option.map modifiedVars |> Option.defaultValue Set.empty
    | L.ILFieldSet(e, _, _, v) ->
        Set.union (e |> Option.map modifiedVars |> Option.defaultValue Set.empty) (modifiedVars v)
    | L.ObjectExpr(_, baseCall, overrides) ->
        let ovMods = overrides |> List.map (fun (_, _, b) -> modifiedVars b) |> Set.unionMany
        Set.union (modifiedVars baseCall) ovMods
    | L.LetType(_, _, body) -> modifiedVars body
    | L.MakeClosure(_, env) -> env |> List.map modifiedVars |> Set.unionMany
    | L.ClosureCall(closure, args) ->
        Set.union (modifiedVars closure) (args |> List.map modifiedVars |> Set.unionMany)

// ============================================================================
// Pre-boxing: box mutable variables captured by LetRec before closure conversion
// ============================================================================

/// Find all mutable variables captured by any LetRec binding or Lambda
let private collectCapturedMutables (mutVars: Set<string>) (expr: L.Expr) : Set<string> =
    let result = System.Collections.Generic.HashSet<string>()
    let rec walk (e: L.Expr) =
        match e with
        | L.LetRec(bindings, body) ->
            let funcNames = bindings |> List.map (fun (n, _, _, _) -> n) |> Set.ofList
            for (_, ps, _, b) in bindings do
                let paramNames = ps |> List.map fst |> Set.ofList
                let free = Set.difference (freeVars b) (Set.union funcNames paramNames)
                for v in Set.intersect free mutVars do
                    result.Add(v) |> ignore
                walk b
            walk body
        | L.Lambda(param, _, b) ->
            // Lambda captures: check if any mutable vars from outer scope are free in the body
            let free = Set.difference (freeVars b) (Set.singleton param)
            for v in Set.intersect free mutVars do
                result.Add(v) |> ignore
            walk b
        | L.Let(_, _, v, b) -> walk v; walk b
        | L.Seq(a, b) -> walk a; walk b
        | L.If(c, t, e2) -> walk c; walk t; walk e2
        | L.Block b | L.Loop b -> walk b
        | L.Break(_, vs) | L.Return vs -> vs |> List.iter walk
        | L.Try(b, c, f) ->
            walk b
            c |> Option.iter (fun (_, _, cb) -> walk cb)
            f |> Option.iter walk
        | L.ObjectExpr(_, bc, ovs) ->
            // ObjectExpr overrides are closures that capture from outer scope
            for (_, ps, b) in ovs do
                let paramNames = ps |> List.map fst |> Set.ofList
                let free = Set.difference (freeVars b) paramNames
                for v in Set.intersect free mutVars do
                    result.Add(v) |> ignore
            walk bc; ovs |> List.iter (fun (_, _, b) -> walk b)
        | L.LetType(_, _, b) -> walk b
        | _ -> ()
    walk expr
    Set.ofSeq result

/// Rewrite expression to box mutable variables: wrap definitions in AllocBox,
/// reads in LoadBox, writes in StoreBox
let rec private preBoxMutables (toBox: Set<string>) (e: L.Expr) : L.Expr =
    let go e = preBoxMutables toBox e
    match e with
    | L.Var(name, ty) when Set.contains name toBox -> L.LoadBox(L.Var(name, ty))
    | L.Set(name, value) when Set.contains name toBox ->
        L.StoreBox(L.Var(name, TUnknown), go value)
    | L.Let(name, ty, value, body) when Set.contains name toBox ->
        L.Let(name, ty, L.AllocBox(go value), go body)
    | L.Let(name, ty, value, body) -> L.Let(name, ty, go value, go body)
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
    | L.Lambda(p, ty, b) -> L.Lambda(p, ty, go b)
    | L.LetRec(bs, b) ->
        let bs' = bs |> List.map (fun (n, ps, rt, body) -> (n, ps, rt, go body))
        L.LetRec(bs', go b)
    | L.Try(b, c, fb) ->
        L.Try(go b,
              c |> Option.map (fun (v, ty, cb) -> (v, ty, go cb)),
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
        let ovs' = ovs |> List.map (fun (n, ps, b) -> (n, ps, go b))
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
    ModifiedVars: Set<string>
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
        // Convert the body first, so Call→ClosureCall conversions happen
        let innerBound = Set.add param bound
        let convertedBody = convertExpr state innerBound body

        // Compute free vars on the CONVERTED body (ClosureCall has proper Var refs)
        let bodyFree = Set.difference (freeVars convertedBody) (Set.singleton param)
        let captured = Set.intersect bodyFree bound |> Set.toList

        // Build the lifted function's body, replacing captured vars with EnvGet
        let funcName = freshName state "closure"

        let envParam = "$env"
        let bodyWithEnvAccess =
            captured |> List.mapi (fun i v -> (v, i))
            |> List.fold (fun acc (v, i) ->
                let access =
                    if Set.contains v state.ModifiedVars then
                        L.LoadBox(L.EnvGet i)
                    else
                        L.EnvGet i
                L.Let(v, TUnknown, access, acc)
            ) convertedBody

        // The lifted function takes (envParam, original param)
        let liftedParams = [(envParam, TUnknown); (param, paramTy)]
        state.LiftedFuncs <- (funcName, liftedParams, TUnknown, bodyWithEnvAccess) :: state.LiftedFuncs

        // Build the environment: capture values (box mutable ones)
        let envExprs = captured |> List.map (fun v ->
            if Set.contains v state.ModifiedVars then
                L.AllocBox(L.Var(v, TUnknown))
            else
                L.Var(v, TUnknown))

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
            let f' = convertExpr state bound f
            let arg' = convertExpr state bound arg
            L.ClosureCall(f', [arg'])

    | L.Let(name, ty, value, body) ->
        let value' = convertExpr state bound value
        // If value is a closure, record so Call(name,...) → ClosureCall
        match value' with
        | L.MakeClosure _ -> state.ClosureNames.Add(name) |> ignore
        | _ -> ()
        let body' = convertExpr state (Set.add name bound) body
        L.Let(name, ty, value', body')

    | L.Set(name, value) ->
        L.Set(name, convertExpr state bound value)

    | L.LetRec(bindings, body) ->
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
            L.LetRec(bindings', convertExpr state bound' body)
        else
            state.DidLetRecLift <- true
            // Lambda-lift: add free variables as extra parameters to ALL functions
            // in the group, and add them as extra arguments at all call sites.
            // Mutable variables are already pre-boxed before closure conversion.
            let extraParams = captured |> List.map (fun v -> (v, TUnknown))

            // Helper: rewrite calls to LetRec functions adding extra args
            let rec addExtraArgs (e: L.Expr) : L.Expr =
                match e with
                | L.Call(None, name, tyArgs, retTy, args) when Set.contains name funcNames ->
                    let extraArgs = captured |> List.map (fun v -> L.Var(v, TUnknown))
                    L.Call(None, name, tyArgs, retTy, extraArgs @ (args |> List.map addExtraArgs))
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
                | L.Apply(f, arg) -> L.Apply(addExtraArgs f, addExtraArgs arg)
                | L.Lambda(p, ty, b) -> L.Lambda(p, ty, addExtraArgs b)
                | L.MakeClosure(n, env) -> L.MakeClosure(n, env |> List.map addExtraArgs)
                | L.ClosureCall(cl, args) -> L.ClosureCall(addExtraArgs cl, args |> List.map addExtraArgs)
                | L.Try(b, c, fb) ->
                    L.Try(addExtraArgs b,
                          c |> Option.map (fun (v, ty, cb) -> (v, ty, addExtraArgs cb)),
                          fb |> Option.map addExtraArgs)
                | _ -> e

            // Rewrite bindings: add extra params, add extra call args
            let bindings' = bindings |> List.map (fun (n, ps, retTy, b) ->
                let newParams = extraParams @ ps
                let paramBound = newParams |> List.map fst |> Set.ofList
                let convertedBody = convertExpr state (Set.union bound' paramBound) b
                let rewritten = addExtraArgs convertedBody
                (n, newParams, retTy, rewritten))

            // Rewrite the body after the LetRec
            let convertedBody = convertExpr state bound' body
            let bodyRewritten = addExtraArgs convertedBody

            L.LetRec(bindings', bodyRewritten)

    | L.Seq(a, b) -> L.Seq(convertExpr state bound a, convertExpr state bound b)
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
                    let access =
                        if Set.contains v state.ModifiedVars then
                            L.LoadBox(L.EnvGet i)
                        else
                            L.EnvGet i
                    L.Let(v, TUnknown, access, acc)
                ) convertedBody

            // Lifted function params: $env + override params (which include "this" from FCS)
            let liftedParams = (envParam, TUnknown) :: parms
            state.LiftedFuncs <- (funcName, liftedParams, TUnknown, bodyWithEnvAccess) :: state.LiftedFuncs

            // Build environment captures
            let envExprs = captured |> List.map (fun v ->
                if Set.contains v state.ModifiedVars then
                    L.AllocBox(L.Var(v, TUnknown))
                else
                    L.Var(v, TUnknown))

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

    | L.LetType(name, layout, body) ->
        L.LetType(name, layout, convertExpr state bound body)

    | L.MakeClosure(name, env) ->
        L.MakeClosure(name, env |> List.map (convertExpr state bound))
    | L.ClosureCall(closure, args) ->
        L.ClosureCall(convertExpr state bound closure, args |> List.map (convertExpr state bound))
    | L.AllocBox initial -> L.AllocBox(convertExpr state bound initial)
    | L.LoadBox e -> L.LoadBox(convertExpr state bound e)
    | L.StoreBox(e, v) -> L.StoreBox(convertExpr state bound e, convertExpr state bound v)

// ============================================================================
// Entry point
// ============================================================================

let convert (expr: L.Expr) : L.Expr =
    // Pre-box mutable variables captured by LetRec bindings.
    // This must happen before closure conversion so boxes are shared across all functions.
    let mutVars = modifiedVars expr
    let capturedMuts = collectCapturedMutables mutVars expr
    let preBoxed = if Set.isEmpty capturedMuts then expr else preBoxMutables capturedMuts expr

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
            ModifiedVars = modifiedVars result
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
