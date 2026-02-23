/// Lower Linear CPS to Low IR
/// Eliminates: LetDup (becomes copy), Drop (eliminated), string vars (becomes VRegs)
/// Converts: LetCont/AppCont → Label/Goto/MultiLabel
module Fsc.LowerToLowIR

open Fsc.Types
module L = Fsc.Linearize
module Low = Fsc.LowIR

// ============================================================================
// State
// ============================================================================

type private LowerState() =
    let mutable nextVReg = 0
    let vars = System.Collections.Generic.Dictionary<string, Low.VReg>()

    /// Stack of active loop continuations (innermost first) for nested loops
    let mutable loopContStack : (string * string list * Low.VReg list) list = []

    /// Pending one-shot continuations that should be inlined at AppCont sites
    let pendingConts = System.Collections.Generic.Dictionary<string, string list * L.LExpr>()

    member _.Fresh() =
        let v = nextVReg
        nextVReg <- nextVReg + 1
        v

    member _.Bind(name: string) =
        let r = nextVReg
        nextVReg <- nextVReg + 1
        vars.[name] <- r
        r

    /// Bind a variable, reusing the existing VReg if already bound
    member _.BindOrReuse(name: string) =
        match vars.TryGetValue(name) with
        | true, r -> r
        | _ ->
            let r = nextVReg
            nextVReg <- nextVReg + 1
            vars.[name] <- r
            r

    member _.Lookup(name: string) =
        match vars.TryGetValue(name) with
        | true, r -> r
        | _ -> failwithf "Variable %s not in scope" name

    member _.SetVar(name: string, r: Low.VReg) =
        vars.[name] <- r

    member _.PushLoop(k, parms, vregs) = loopContStack <- (k, parms, vregs) :: loopContStack
    member _.PopLoop() = loopContStack <- loopContStack.Tail
    member _.FindLoop(name) = loopContStack |> List.tryFind (fun (k, _, _) -> k = name)

    member _.AddPendingCont(name, parms, body) = pendingConts.[name] <- (parms, body)
    member _.RemovePendingCont(name) = pendingConts.Remove(name) |> ignore
    member _.TryGetPendingCont(name) =
        match pendingConts.TryGetValue(name) with
        | true, v -> Some v
        | _ -> None

    member _.NextVReg() = nextVReg

    /// Create a new state for a function body with given param names → VRegs
    static member ForParams(parms: string list) =
        let s = LowerState()
        let vregs = parms |> List.map (fun p -> s.Bind(p))
        s, vregs

// ============================================================================
// Lowering
// ============================================================================

let private atomOf (st: LowerState) (v: L.LValue) : Low.Atom =
    match v with
    | L.LLit lit -> Low.Lit lit
    | L.LVar x -> Low.Vreg(st.Lookup x)

let private atomsOf (st: LowerState) (vs: L.LValue list) : Low.Atom list =
    vs |> List.map (atomOf st)

let private optAtomOf (st: LowerState) (v: L.LValue option) : Low.Atom option =
    v |> Option.map (atomOf st)

/// Check if a continuation body contains a loop-back to the given continuation name
let rec private hasLoopBack (k: string) (e: L.LExpr) : bool =
    match e with
    | L.LAppCont(name, _) when name = k -> true
    | L.LLetVal(_, _, body) | L.LLetPrim(_, _, _, body) | L.LLetDup(_, _, _, body)
    | L.LDrop(_, body) | L.LLetCall(_, _, _, _, _, _, body) | L.LLetClosureCall(_, _, _, _, body)
    | L.LLetBuiltin(_, _, _, _, body) | L.LLetAlloc(_, _, _, _, body) | L.LLetField(_, _, _, body)
    | L.LLetTag(_, _, body) | L.LLetNewArray(_, _, _, body) | L.LLetNewObj(_, _, _, body)
    | L.LLetMakeClosure(_, _, _, body) ->
        hasLoopBack k body
    | L.LIf(_, thn, els) -> hasLoopBack k thn || hasLoopBack k els
    | L.LLetCont(_, _, cb, b) -> hasLoopBack k cb || hasLoopBack k b
    | L.LLetRec(_, body) -> hasLoopBack k body
    | L.LLetTry(body, _, _, inExpr) -> hasLoopBack k body || hasLoopBack k inExpr
    | _ -> false

/// Check if an expression ends with AppCont(k, ...) after prefix let-bindings
let rec private trailingAppContTo (k: string) (e: L.LExpr) : bool =
    match e with
    | L.LAppCont(name, _) -> name = k
    | L.LLetVal(_, _, body) | L.LLetPrim(_, _, _, body)
    | L.LLetDup(_, _, _, body) | L.LDrop(_, body)
    | L.LLetCall(_, _, _, _, _, _, body) | L.LLetClosureCall(_, _, _, _, body)
    | L.LLetBuiltin(_, _, _, _, body) | L.LLetAlloc(_, _, _, _, body)
    | L.LLetField(_, _, _, body) | L.LLetTag(_, _, body)
    | L.LLetNewArray(_, _, _, body) | L.LLetNewObj(_, _, _, body)
    | L.LLetMakeClosure(_, _, _, body) ->
        trailingAppContTo k body
    | _ -> false

/// Pre-bind all variable names in a linear chain of let-bindings (before the trailing AppCont).
/// This allows the loop body to reference variables defined in the init region.
let rec private preBindInitVars (st: LowerState) (e: L.LExpr) =
    match e with
    | L.LAppCont _ -> ()
    | L.LLetVal(var, _, body) | L.LLetPrim(var, _, _, body)
    | L.LLetCall(var, _, _, _, _, _, body) | L.LLetClosureCall(var, _, _, _, body)
    | L.LLetBuiltin(var, _, _, _, body) | L.LLetField(var, _, _, body)
    | L.LLetTag(var, _, body) | L.LLetNewArray(var, _, _, body)
    | L.LLetNewObj(var, _, _, body) | L.LLetMakeClosure(var, _, _, body)
    | L.LLetAlloc(var, _, _, _, body) ->
        st.Bind(var) |> ignore
        preBindInitVars st body
    | L.LLetDup(v1, v2, _, body) ->
        st.Bind(v1) |> ignore
        st.Bind(v2) |> ignore
        preBindInitVars st body
    | L.LDrop(_, body) -> preBindInitVars st body
    | _ -> ()

/// Lower prefix bindings in the loop init region, then at the trailing AppCont,
/// initialize loop param VRegs and splice in the loop body (Label + lowered kCbody).
let rec private lowerLoopInit (st: LowerState) (paramVregs: Low.VReg list) (loopBody: Low.Expr) (e: L.LExpr) : Low.Expr =
    match e with
    | L.LAppCont(_, initArgs) ->
        let argAtoms = initArgs |> List.map (atomOf st)
        let rec wrap vs atoms inner =
            match vs, atoms with
            | [], [] -> inner
            | v :: vrest, a :: arest -> Low.LetAtom(v, a, wrap vrest arest inner)
            | _ -> failwith "Mismatched"
        wrap paramVregs argAtoms loopBody
    | L.LLetVal(var, value, body) ->
        let r = st.BindOrReuse(var)
        Low.LetAtom(r, atomOf st value, lowerLoopInit st paramVregs loopBody body)
    | L.LLetPrim(var, op, args, body) ->
        let r = st.BindOrReuse(var)
        Low.LetPrim(r, op, atomsOf st args, lowerLoopInit st paramVregs loopBody body)
    | L.LLetDup(v1, v2, src, body) ->
        let srcAtom = atomOf st src
        let r1 = st.BindOrReuse(v1)
        let r2 = st.BindOrReuse(v2)
        Low.LetAtom(r1, srcAtom,
            Low.LetAtom(r2, Low.Vreg r1, lowerLoopInit st paramVregs loopBody body))
    | L.LDrop(_, body) ->
        lowerLoopInit st paramVregs loopBody body
    | L.LLetNewArray(var, ty, elems, body) ->
        let lelems = atomsOf st elems
        let r = st.BindOrReuse(var)
        Low.LetNewArray(r, ty, lelems, lowerLoopInit st paramVregs loopBody body)
    | L.LLetAlloc(var, typeName, tag, fields, body) ->
        let lfields = atomsOf st fields
        let r = st.BindOrReuse(var)
        Low.LetAlloc(r, typeName, tag, lfields, lowerLoopInit st paramVregs loopBody body)
    | L.LLetCall(var, target, funcName, typeArgs, retTy, args, body) ->
        let r = st.BindOrReuse(var)
        Low.LetCall(r, optAtomOf st target, funcName, typeArgs, retTy, atomsOf st args,
                    lowerLoopInit st paramVregs loopBody body)
    | L.LLetClosureCall(var, closure, args, retTy, body) ->
        let r = st.BindOrReuse(var)
        Low.LetClosureCall(r, atomOf st closure, atomsOf st args, retTy,
                          lowerLoopInit st paramVregs loopBody body)
    | L.LLetBuiltin(var, builtinName, args, retTy, body) ->
        let r = st.BindOrReuse(var)
        Low.LetBuiltin(r, builtinName, atomsOf st args, retTy,
                      lowerLoopInit st paramVregs loopBody body)
    | L.LLetField(var, obj, idx, body) ->
        let r = st.BindOrReuse(var)
        Low.LetField(r, atomOf st obj, idx, lowerLoopInit st paramVregs loopBody body)
    | L.LLetTag(var, obj, body) ->
        let r = st.BindOrReuse(var)
        Low.LetTag(r, atomOf st obj, lowerLoopInit st paramVregs loopBody body)
    | L.LLetNewObj(var, ty, args, body) ->
        let r = st.BindOrReuse(var)
        Low.LetNewObj(r, ty, atomsOf st args, lowerLoopInit st paramVregs loopBody body)
    | L.LLetMakeClosure(var, funcName, env, body) ->
        let r = st.BindOrReuse(var)
        Low.LetMakeClosure(r, funcName, atomsOf st env,
                          lowerLoopInit st paramVregs loopBody body)
    | _ -> failwithf "Unexpected node in loop init: %A" e

/// Bind continuation parameters from arguments, return the lowered continuation body
let private bindParamsAndLower (st: LowerState) (go: L.LExpr -> Low.Expr) (parms: string list) (args: L.LValue list) (body: L.LExpr) : Low.Expr =
    // Evaluate all arguments FIRST (before rebinding names)
    let argAtoms = args |> List.map (atomOf st)
    let vregs = parms |> List.map (fun p -> st.Bind(p))
    let loweredBody = go body
    // Wrap with LetAtom bindings
    let rec wrap vs atoms inner =
        match vs, atoms with
        | [], [] -> inner
        | v :: vrest, a :: arest -> Low.LetAtom(v, a, wrap vrest arest inner)
        | _ -> failwith "Mismatched args/params"
    wrap vregs argAtoms loweredBody

/// Main lowering: inlines a continuation into AppCont sites within an expression
let rec private lowerWithCont (st: LowerState) (go: L.LExpr -> Low.Expr) (contName: string) (contParams: string list) (contBody: L.LExpr) (e: L.LExpr) : Low.Expr =
    match e with
    | L.LAppCont(name, args) when name = contName ->
        bindParamsAndLower st go contParams args contBody

    | L.LAppCont(name, args) ->
        // Check pending conts
        match st.TryGetPendingCont(name) with
        | Some(kParams, kBody) ->
            bindParamsAndLower st (fun body -> lowerWithCont st go contName contParams contBody body) kParams args kBody
        | None ->
            // Maybe loop back
            go e

    | L.LLetVal(var, value, body) ->
        let r = st.Bind(var)
        Low.LetAtom(r, atomOf st value, lowerWithCont st go contName contParams contBody body)

    | L.LLetPrim(var, op, args, body) ->
        let r = st.Bind(var)
        Low.LetPrim(r, op, atomsOf st args, lowerWithCont st go contName contParams contBody body)

    | L.LLetCall(var, target, funcName, typeArgs, retTy, args, body) ->
        let r = st.Bind(var)
        Low.LetCall(r, optAtomOf st target, funcName, typeArgs, retTy, atomsOf st args,
                    lowerWithCont st go contName contParams contBody body)

    | L.LLetClosureCall(var, closure, args, retTy, body) ->
        let r = st.Bind(var)
        Low.LetClosureCall(r, atomOf st closure, atomsOf st args, retTy,
                          lowerWithCont st go contName contParams contBody body)

    | L.LLetBuiltin(var, builtinName, args, retTy, body) ->
        let r = st.Bind(var)
        Low.LetBuiltin(r, builtinName, atomsOf st args, retTy,
                      lowerWithCont st go contName contParams contBody body)

    | L.LLetAlloc(var, typeName, tag, fields, body) ->
        let r = st.Bind(var)
        Low.LetAlloc(r, typeName, tag, atomsOf st fields,
                    lowerWithCont st go contName contParams contBody body)

    | L.LLetField(var, obj, idx, body) ->
        let r = st.Bind(var)
        Low.LetField(r, atomOf st obj, idx, lowerWithCont st go contName contParams contBody body)

    | L.LLetTag(var, obj, body) ->
        let r = st.Bind(var)
        Low.LetTag(r, atomOf st obj, lowerWithCont st go contName contParams contBody body)

    | L.LLetNewArray(var, ty, elems, body) ->
        let r = st.Bind(var)
        Low.LetNewArray(r, ty, atomsOf st elems, lowerWithCont st go contName contParams contBody body)

    | L.LLetNewObj(var, ty, args, body) ->
        let r = st.Bind(var)
        Low.LetNewObj(r, ty, atomsOf st args, lowerWithCont st go contName contParams contBody body)

    | L.LLetMakeClosure(var, funcName, env, body) ->
        let r = st.Bind(var)
        Low.LetMakeClosure(r, funcName, atomsOf st env,
                          lowerWithCont st go contName contParams contBody body)

    | L.LLetDup(v1, v2, src, body) ->
        let srcAtom = atomOf st src  // evaluate BEFORE rebinding
        let r1 = st.Bind(v1)
        let r2 = st.Bind(v2)
        Low.LetAtom(r1, srcAtom,
            Low.LetAtom(r2, Low.Vreg r1, lowerWithCont st go contName contParams contBody body))

    | L.LDrop(_, body) ->
        lowerWithCont st go contName contParams contBody body

    | L.LIf(cond, thn, els) ->
        Low.Case(atomOf st cond,
                lowerWithCont st go contName contParams contBody thn,
                lowerWithCont st go contName contParams contBody els)

    | L.LLetCont(k, kParams, kCbody, kBody) ->
        // Nested LetCont while tracking outer continuation
        if trailingAppContTo k kBody && hasLoopBack k kCbody then
            // Loop pattern (possibly with prefix bindings before AppCont)
            let paramVregs = kParams |> List.map (fun p -> st.Bind(p))
            st.PushLoop(k, kParams, paramVregs)
            // Pre-bind init region variables so the loop body can reference them
            preBindInitVars st kBody
            let loopLabel = sprintf "loop_%s" k
            let loopBody = Low.Label(loopLabel, lowerWithCont st go contName contParams contBody kCbody)
            let result = lowerLoopInit st paramVregs loopBody kBody
            st.PopLoop()
            result
        else
            // Not a loop — track as pending and inline
            st.AddPendingCont(k, kParams, kCbody)
            let result = lowerWithCont st go contName contParams contBody kBody
            st.RemovePendingCont(k)
            result

    | _ -> go e

/// Top-level lowering function
let rec private lower (st: LowerState) (e: L.LExpr) : Low.Expr =
    match e with
    | L.LLetVal(var, value, body) ->
        let r = st.Bind(var)
        Low.LetAtom(r, atomOf st value, lower st body)

    | L.LLetPrim(var, op, args, body) ->
        let r = st.Bind(var)
        Low.LetPrim(r, op, atomsOf st args, lower st body)

    | L.LLetDup(v1, v2, src, body) ->
        let srcAtom = atomOf st src  // evaluate BEFORE rebinding
        let r1 = st.Bind(v1)
        let r2 = st.Bind(v2)
        Low.LetAtom(r1, srcAtom,
            Low.LetAtom(r2, Low.Vreg r1, lower st body))

    | L.LDrop(_, body) ->
        lower st body

    | L.LLetCall(var, target, funcName, typeArgs, retTy, args, body) ->
        let ltarget = optAtomOf st target
        let largs = atomsOf st args
        let r = st.Bind(var)
        Low.LetCall(r, ltarget, funcName, typeArgs, retTy, largs, lower st body)

    | L.LLetClosureCall(var, closure, args, retTy, body) ->
        let lclosure = atomOf st closure
        let largs = atomsOf st args
        let r = st.Bind(var)
        Low.LetClosureCall(r, lclosure, largs, retTy, lower st body)

    | L.LLetBuiltin(var, builtinName, args, retTy, body) ->
        let largs = atomsOf st args
        let r = st.Bind(var)
        Low.LetBuiltin(r, builtinName, largs, retTy, lower st body)

    | L.LLetAlloc(var, typeName, tag, fields, body) ->
        let lfields = atomsOf st fields
        let r = st.Bind(var)
        Low.LetAlloc(r, typeName, tag, lfields, lower st body)

    | L.LLetField(var, obj, idx, body) ->
        let lobj = atomOf st obj
        let r = st.Bind(var)
        Low.LetField(r, lobj, idx, lower st body)

    | L.LLetTag(var, obj, body) ->
        let lobj = atomOf st obj
        let r = st.Bind(var)
        Low.LetTag(r, lobj, lower st body)

    | L.LLetNewArray(var, ty, elems, body) ->
        let lelems = atomsOf st elems
        let r = st.Bind(var)
        Low.LetNewArray(r, ty, lelems, lower st body)

    | L.LLetNewObj(var, ty, args, body) ->
        let largs = atomsOf st args
        let r = st.Bind(var)
        Low.LetNewObj(r, ty, largs, lower st body)

    | L.LLetMakeClosure(var, funcName, env, body) ->
        let lenv = atomsOf st env
        let r = st.Bind(var)
        Low.LetMakeClosure(r, funcName, lenv, lower st body)

    | L.LIf(cond, thn, els) ->
        Low.Case(atomOf st cond, lower st thn, lower st els)

    | L.LHalt v ->
        Low.Return(atomOf st v)

    | L.LThrow v ->
        Low.Throw(atomOf st v)

    | L.LAppCont(name, args) ->
        // Check pending continuations
        match st.TryGetPendingCont(name) with
        | Some(parms, body) ->
            bindParamsAndLower st (lower st) parms args body
        | None ->
            // Check loop continuation stack (supports nested loops)
            match st.FindLoop(name) with
            | Some(_, _, loopVregs) ->
                let argAtoms = args |> List.map (atomOf st)
                let loopLabel = sprintf "loop_%s" name
                let rec wrap vs atoms inner =
                    match vs, atoms with
                    | [], [] -> inner
                    | v :: vrest, a :: arest -> Low.LetAtom(v, a, wrap vrest arest inner)
                    | _ -> failwith "Mismatched"
                wrap loopVregs argAtoms (Low.Goto loopLabel)
            | None ->
                failwithf "Unexpected AppCont to %s (not inlined or loop)" name

    | L.LLetCont(k, kParams, kCbody, kBody) ->
        // Check if this is a loop: body ends with AppCont(k, ...) and cbody loops back
        if trailingAppContTo k kBody && hasLoopBack k kCbody then
            // Loop pattern (possibly with prefix bindings before AppCont)
            let paramVregs = kParams |> List.map (fun p -> st.Bind(p))
            st.PushLoop(k, kParams, paramVregs)
            // Pre-bind init region variables so the loop body can reference them
            preBindInitVars st kBody
            let loopLabel = sprintf "loop_%s" k
            let loopBody = Low.Label(loopLabel, lower st kCbody)
            let result = lowerLoopInit st paramVregs loopBody kBody
            st.PopLoop()
            result
        else
            // Not a loop: register as pending continuation and inline at AppCont sites
            st.AddPendingCont(k, kParams, kCbody)
            let result = lowerWithCont st (lower st) k kParams kCbody kBody
            st.RemovePendingCont(k)
            result

    | L.LLetRec(funs, body) ->
        // Function defs are handled at top level, just lower the body
        lower st body

    | L.LLetTry(body, _catchVar, catchCont, inExpr) ->
        // Look up the catch continuation and inline its body
        match st.TryGetPendingCont(catchCont) with
        | Some([catchParam], catchBody) ->
            let catchVreg = st.Bind(catchParam)
            let lowCatch = lower st catchBody
            Low.LetTry(lower st body, catchVreg, lowCatch, lower st inExpr)
        | _ ->
            let catchVreg = st.Fresh()
            Low.LetTry(lower st body, catchVreg, Low.Return(Low.Lit(LIR.LInt 0L)), lower st inExpr)

// ============================================================================
// Tail Call Optimization
// ============================================================================

/// Check if expr effectively just returns the value of vreg r
/// Handles chains of copies: LetAtom(r2, Vreg r, LetAtom(r3, Vreg r2, Return(Vreg r3)))
let rec private isEffectiveReturn (r: Low.VReg) (e: Low.Expr) : bool =
    match e with
    | Low.Return(Low.Vreg r2) -> r = r2
    | Low.LetAtom(r2, Low.Vreg r1, body) when r1 = r -> isEffectiveReturn r2 body
    | _ -> false

/// Replace self-recursive tail calls with parameter updates + Goto
/// Pattern: LetCall(r, None, self, ..., args, <effective return of r>) → update params, Goto entry
let private optimizeTCO (funcName: string) (paramVregs: Low.VReg list) (nextVreg: ref<int>) (body: Low.Expr) : Low.Expr =
    let tcoLabel = sprintf "__tco_%s" funcName
    let fresh() = let v = !nextVreg in nextVreg := v + 1; v
    let mutable hasTCO = false

    let rec go (e: Low.Expr) : Low.Expr =
        match e with
        | Low.LetCall(r, t, fn, ta, rt, args, body) ->
            // Check for self-recursive tail call
            if t = None && fn = funcName && isEffectiveReturn r body && List.length args = List.length paramVregs then
                hasTCO <- true
                // Use temps to avoid issues when args reference param VRegs (e.g. swap)
                let temps = paramVregs |> List.map (fun _ -> fresh())
                // Assign args to temps, then temps to params, then Goto
                let gotoInstr = Low.Goto tcoLabel
                let copyToParams =
                    List.foldBack2 (fun p t acc -> Low.LetAtom(p, Low.Vreg t, acc))
                        paramVregs temps gotoInstr
                List.foldBack2 (fun t a acc -> Low.LetAtom(t, a, acc))
                    temps args copyToParams
            else
                Low.LetCall(r, t, fn, ta, rt, args, go body)
        | Low.LetAtom(r, a, body) -> Low.LetAtom(r, a, go body)
        | Low.LetPrim(r, op, args, body) -> Low.LetPrim(r, op, args, go body)
        | Low.LetClosureCall(r, c, args, rt, body) ->
            Low.LetClosureCall(r, c, args, rt, go body)
        | Low.LetBuiltin(r, bn, args, rt, body) ->
            Low.LetBuiltin(r, bn, args, rt, go body)
        | Low.LetAlloc(r, tn, tag, fields, body) ->
            Low.LetAlloc(r, tn, tag, fields, go body)
        | Low.LetField(r, obj, idx, body) -> Low.LetField(r, obj, idx, go body)
        | Low.LetTag(r, obj, body) -> Low.LetTag(r, obj, go body)
        | Low.LetNewArray(r, ty, elems, body) ->
            Low.LetNewArray(r, ty, elems, go body)
        | Low.LetNewObj(r, ty, args, body) ->
            Low.LetNewObj(r, ty, args, go body)
        | Low.LetMakeClosure(r, fn, env, body) ->
            Low.LetMakeClosure(r, fn, env, go body)
        | Low.Case(cond, thn, els) -> Low.Case(cond, go thn, go els)
        | Low.Label(name, body) -> Low.Label(name, go body)
        | Low.LetTry(body, cv, cb, ie) -> Low.LetTry(go body, cv, go cb, go ie)
        | Low.MultiLabel(blocks) ->
            Low.MultiLabel(blocks |> List.map (fun (n, ps, b) -> (n, ps, go b)))
        | Low.Return _ | Low.Goto _ | Low.Throw _ -> e

    let optimized = go body
    if hasTCO then Low.Label(tcoLabel, optimized) else optimized

// ============================================================================
// Entry points
// ============================================================================

/// Lower a single linear CPS expression to LowIR
let lowerExpr (e: L.LExpr) : Low.Expr =
    let st = LowerState()
    lower st e

/// Lower a linear CPS expression with known function parameter names
let lowerFun (funcName: string) (paramNames: string list) (e: L.LExpr) : Low.FunDef * Low.VReg list =
    let st, vregs = LowerState.ForParams(paramNames)
    let body = lower st e
    let nextVreg = ref (st.NextVReg())
    let tcoBody = optimizeTCO funcName vregs nextVreg body
    { Name = ""; Params = vregs; Body = tcoBody }, vregs
