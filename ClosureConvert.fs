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
// Closure conversion
// ============================================================================

type private ConvertState = {
    mutable Counter: int
    mutable LiftedFuncs: (string * (string * Ty) list * Ty * L.Expr) list
    ModifiedVars: Set<string>
    /// Names bound to MakeClosure values — Call to these should become ClosureCall
    ClosureNames: System.Collections.Generic.HashSet<string>
}

let private freshName (state: ConvertState) (prefix: string) =
    state.Counter <- state.Counter + 1
    sprintf "%s_%d" prefix state.Counter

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

        let envParam = "__env"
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
        let bindings' = bindings |> List.map (fun (n, ps, retTy, b) ->
            let paramBound = ps |> List.map fst |> Set.ofList
            (n, ps, retTy, convertExpr state (Set.union bound' paramBound) b))
        L.LetRec(bindings', convertExpr state bound' body)

    | L.Seq(a, b) -> L.Seq(convertExpr state bound a, convertExpr state bound b)
    | L.If(c, t, e) ->
        L.If(convertExpr state bound c, convertExpr state bound t, convertExpr state bound e)
    | L.Block body -> L.Block(convertExpr state bound body)
    | L.Loop body -> L.Loop(convertExpr state bound body)
    | L.Break(d, vs) -> L.Break(d, vs |> List.map (convertExpr state bound))
    | L.Return vs -> L.Return(vs |> List.map (convertExpr state bound))
    | L.Op(op, args) -> L.Op(op, args |> List.map (convertExpr state bound))

    | L.Call(target, name, typeArgs, returnTy, args) ->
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
    | L.ObjectExpr(baseTy, baseCall, overrides) ->
        let overrides' = overrides |> List.map (fun (n, ps, b) ->
            let paramBound = ps |> List.map fst |> Set.ofList
            (n, ps, convertExpr state (Set.union bound paramBound) b))
        L.ObjectExpr(baseTy, convertExpr state bound baseCall, overrides')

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
    let state = {
        Counter = 0
        LiftedFuncs = []
        ModifiedVars = modifiedVars expr
        ClosureNames = System.Collections.Generic.HashSet<string>()
    }
    let converted = convertExpr state Set.empty expr
    if state.LiftedFuncs.IsEmpty then
        converted
    else
        L.LetRec(List.rev state.LiftedFuncs, converted)
