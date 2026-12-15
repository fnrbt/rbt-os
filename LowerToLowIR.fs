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

    member _.SnapshotVars() =
        System.Collections.Generic.Dictionary<string, Low.VReg>(vars)

    member _.RestoreVars(snapshot: System.Collections.Generic.Dictionary<string, Low.VReg>) =
        vars.Clear()
        for kvp in snapshot do
            vars.[kvp.Key] <- kvp.Value

    member _.PushLoop(k, parms, vregs) = loopContStack <- (k, parms, vregs) :: loopContStack
    member _.PopLoop() = loopContStack <- loopContStack.Tail
    member _.FindLoop(name) = loopContStack |> List.tryFind (fun (k, _, _) -> k = name)

    member _.AddPendingCont(name, parms, body) = pendingConts.[name] <- (parms, body)
    member _.RemovePendingCont(name) = pendingConts.Remove(name) |> ignore
    member _.TryGetPendingCont(name) =
        match pendingConts.TryGetValue(name) with
        | true, v -> Some v
        | _ -> None

    /// Get all pending cont bodies for counting AppCont references
    member _.PendingContBodies() =
        [ for kvp in pendingConts -> snd kvp.Value ]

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

/// Count how many times AppCont(k, ...) appears in an expression (not counting inside nested LetConts that shadow k)
let rec private countAppCont (k: string) (e: L.LExpr) : int =
    match e with
    | L.LAppCont(name, _) when name = k -> 1
    | L.LAppCont _ -> 0
    | L.LLetVal(_, _, body) | L.LLetPrim(_, _, _, body) | L.LLetDup(_, _, _, body)
    | L.LDrop(_, body) | L.LLetCall(_, _, _, _, _, _, body) | L.LLetClosureCall(_, _, _, _, body)
    | L.LLetBuiltin(_, _, _, _, body) | L.LLetAlloc(_, _, _, _, body) | L.LLetField(_, _, _, body)
    | L.LLetTag(_, _, body) | L.LLetNewArray(_, _, _, body) | L.LLetNewObj(_, _, _, body)
    | L.LLetMakeClosure(_, _, _, body) ->
        countAppCont k body
    | L.LIf(_, thn, els) -> countAppCont k thn + countAppCont k els
    | L.LLetCont(name, _, cb, b) ->
        if name = k then 0  // shadowed
        else countAppCont k cb + countAppCont k b
    | L.LLetRec(_, body) -> countAppCont k body
    | L.LLetTry(body, _, _, inExpr) -> countAppCont k body + countAppCont k inExpr
    | _ -> 0

/// Count total AppCont(k, ...) uses in kBody plus all currently pending cont bodies
let private countTotalUses (st: LowerState) (k: string) (kBody: L.LExpr) : int =
    let inBody = countAppCont k kBody
    let inPending = st.PendingContBodies() |> List.sumBy (countAppCont k)
    inBody + inPending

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
/// Lower a loop's straight-line init chain ending in the AppCont that enters
/// the loop. Iterative: the chain can be thousands of bindings long (e.g. a
/// module-init function), which overflowed the stack when done recursively.
let private lowerLoopInit (st: LowerState) (paramVregs: Low.VReg list) (loopBody: Low.Expr) (e: L.LExpr) : Low.Expr =
    let frames = System.Collections.Generic.Stack<Low.Expr -> Low.Expr>()
    let mutable cur = e
    let mutable result = None
    while result.IsNone do
        match cur with
        | L.LAppCont(_, initArgs) ->
            let argAtoms = initArgs |> List.map (atomOf st)
            let rec wrap vs atoms inner =
                match vs, atoms with
                | [], [] -> inner
                | v :: vrest, a :: arest -> Low.LetAtom(v, a, wrap vrest arest inner)
                | _ -> failwith "Mismatched"
            result <- Some(wrap paramVregs argAtoms loopBody)
        | L.LLetVal(var, value, body) ->
            let r = st.BindOrReuse(var)
            let a = atomOf st value
            frames.Push(fun k -> Low.LetAtom(r, a, k))
            cur <- body
        | L.LLetPrim(var, op, args, body) ->
            let r = st.BindOrReuse(var)
            let a = atomsOf st args
            frames.Push(fun k -> Low.LetPrim(r, op, a, k))
            cur <- body
        | L.LLetDup(v1, v2, src, body) ->
            let srcAtom = atomOf st src
            let r1 = st.BindOrReuse(v1)
            let r2 = st.BindOrReuse(v2)
            frames.Push(fun k -> Low.LetAtom(r1, srcAtom, Low.LetAtom(r2, Low.Vreg r1, k)))
            cur <- body
        | L.LDrop(_, body) ->
            cur <- body
        | L.LLetNewArray(var, ty, elems, body) ->
            let lelems = atomsOf st elems
            let r = st.BindOrReuse(var)
            frames.Push(fun k -> Low.LetNewArray(r, ty, lelems, k))
            cur <- body
        | L.LLetAlloc(var, typeName, tag, fields, body) ->
            let lfields = atomsOf st fields
            let r = st.BindOrReuse(var)
            frames.Push(fun k -> Low.LetAlloc(r, typeName, tag, lfields, k))
            cur <- body
        | L.LLetCall(var, target, funcName, typeArgs, retTy, args, body) ->
            let r = st.BindOrReuse(var)
            let t = optAtomOf st target
            let a = atomsOf st args
            frames.Push(fun k -> Low.LetCall(r, t, funcName, typeArgs, retTy, a, k))
            cur <- body
        | L.LLetClosureCall(var, closure, args, retTy, body) ->
            let r = st.BindOrReuse(var)
            let c = atomOf st closure
            let a = atomsOf st args
            frames.Push(fun k -> Low.LetClosureCall(r, c, a, retTy, k))
            cur <- body
        | L.LLetBuiltin(var, builtinName, args, retTy, body) ->
            let r = st.BindOrReuse(var)
            let a = atomsOf st args
            frames.Push(fun k -> Low.LetBuiltin(r, builtinName, a, retTy, k))
            cur <- body
        | L.LLetField(var, obj, idx, body) ->
            let r = st.BindOrReuse(var)
            let o = atomOf st obj
            frames.Push(fun k -> Low.LetField(r, o, idx, k))
            cur <- body
        | L.LLetTag(var, obj, body) ->
            let r = st.BindOrReuse(var)
            let o = atomOf st obj
            frames.Push(fun k -> Low.LetTag(r, o, k))
            cur <- body
        | L.LLetNewObj(var, ty, args, body) ->
            let r = st.BindOrReuse(var)
            let a = atomsOf st args
            frames.Push(fun k -> Low.LetNewObj(r, ty, a, k))
            cur <- body
        | L.LLetMakeClosure(var, funcName, env, body) ->
            let r = st.BindOrReuse(var)
            let a = atomsOf st env
            frames.Push(fun k -> Low.LetMakeClosure(r, funcName, a, k))
            cur <- body
        | _ -> failwithf "Unexpected node in loop init: %A" cur
    let mutable r = result.Value
    while frames.Count > 0 do
        r <- frames.Pop() r
    r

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
/// Iterates the linear body chain to avoid stack overflow.
let rec private lowerWithCont (st: LowerState) (go: L.LExpr -> Low.Expr) (contName: string) (contParams: string list) (contBody: L.LExpr) (root: L.LExpr) : Low.Expr =
    let mutable accFrames : (Low.Expr -> Low.Expr) list = []
    let mutable current = root
    let mutable result : Low.Expr option = None

    while result.IsNone do
        match current with
        | L.LAppCont(name, args) when name = contName ->
            result <- Some(bindParamsAndLower st go contParams args contBody)

        | L.LAppCont(name, args) ->
            match st.TryGetPendingCont(name) with
            | Some(kParams, kBody) ->
                result <- Some(bindParamsAndLower st (fun body -> lowerWithCont st go contName contParams contBody body) kParams args kBody)
            | None ->
                result <- Some(go current)

        | L.LLetVal(var, value, body) ->
            let r = st.Bind(var)
            let a = atomOf st value
            accFrames <- (fun b -> Low.LetAtom(r, a, b)) :: accFrames
            current <- body

        | L.LLetPrim(var, op, args, body) ->
            let r = st.Bind(var)
            let la = atomsOf st args
            accFrames <- (fun b -> Low.LetPrim(r, op, la, b)) :: accFrames
            current <- body

        | L.LLetCall(var, target, funcName, typeArgs, retTy, args, body) ->
            let r = st.Bind(var)
            let lt = optAtomOf st target
            let la = atomsOf st args
            accFrames <- (fun b -> Low.LetCall(r, lt, funcName, typeArgs, retTy, la, b)) :: accFrames
            current <- body

        | L.LLetClosureCall(var, closure, args, retTy, body) ->
            let r = st.Bind(var)
            let lc = atomOf st closure
            let la = atomsOf st args
            accFrames <- (fun b -> Low.LetClosureCall(r, lc, la, retTy, b)) :: accFrames
            current <- body

        | L.LLetBuiltin(var, builtinName, args, retTy, body) ->
            let r = st.Bind(var)
            let la = atomsOf st args
            accFrames <- (fun b -> Low.LetBuiltin(r, builtinName, la, retTy, b)) :: accFrames
            current <- body

        | L.LLetAlloc(var, typeName, tag, fields, body) ->
            let r = st.Bind(var)
            let lf = atomsOf st fields
            accFrames <- (fun b -> Low.LetAlloc(r, typeName, tag, lf, b)) :: accFrames
            current <- body

        | L.LLetField(var, obj, idx, body) ->
            let r = st.Bind(var)
            let lo = atomOf st obj
            accFrames <- (fun b -> Low.LetField(r, lo, idx, b)) :: accFrames
            current <- body

        | L.LLetTag(var, obj, body) ->
            let r = st.Bind(var)
            let lo = atomOf st obj
            accFrames <- (fun b -> Low.LetTag(r, lo, b)) :: accFrames
            current <- body

        | L.LLetNewArray(var, ty, elems, body) ->
            let r = st.Bind(var)
            let le = atomsOf st elems
            accFrames <- (fun b -> Low.LetNewArray(r, ty, le, b)) :: accFrames
            current <- body

        | L.LLetNewObj(var, ty, args, body) ->
            let r = st.Bind(var)
            let la = atomsOf st args
            accFrames <- (fun b -> Low.LetNewObj(r, ty, la, b)) :: accFrames
            current <- body

        | L.LLetMakeClosure(var, funcName, env, body) ->
            let r = st.Bind(var)
            let le = atomsOf st env
            accFrames <- (fun b -> Low.LetMakeClosure(r, funcName, le, b)) :: accFrames
            current <- body

        | L.LLetDup(v1, v2, src, body) ->
            let srcAtom = atomOf st src
            let r1 = st.Bind(v1)
            let r2 = st.Bind(v2)
            accFrames <- (fun b -> Low.LetAtom(r1, srcAtom, Low.LetAtom(r2, Low.Vreg r1, b))) :: accFrames
            current <- body

        | L.LDrop(_, body) ->
            current <- body

        | L.LIf(cond, thn, els) ->
            let branchVars = st.SnapshotVars()
            let lowThen = lowerWithCont st go contName contParams contBody thn
            st.RestoreVars(branchVars)
            let lowElse = lowerWithCont st go contName contParams contBody els
            result <- Some(Low.Case(atomOf st cond, lowThen, lowElse))

        | L.LLetCont(k, kParams, kCbody, kBody) ->
            if trailingAppContTo k kBody && hasLoopBack k kCbody then
                let paramVregs = kParams |> List.map (fun p -> st.Bind(p))
                st.PushLoop(k, kParams, paramVregs)
                preBindInitVars st kBody
                let loopLabel = sprintf "loop_%s" k
                let loopBody = Low.Label(loopLabel, lowerWithCont st go contName contParams contBody kCbody)
                let r = lowerLoopInit st paramVregs loopBody kBody
                st.PopLoop()
                result <- Some r
            else
                let uses = countTotalUses st k kBody
                if uses > 1 then
                    let paramVregs = kParams |> List.map (fun p -> st.Bind(p))
                    st.PushLoop(k, kParams, paramVregs)
                    let loweredBody = lowerWithCont st go contName contParams contBody kBody
                    st.PopLoop()
                    let loweredJoinBody = lowerWithCont st go contName contParams contBody kCbody
                    let joinLabel = sprintf "loop_%s" k
                    let entryLabel = sprintf "entry_%s" k
                    result <- Some(Low.MultiLabel [(entryLabel, [], loweredBody); (joinLabel, paramVregs, loweredJoinBody)])
                else
                    st.AddPendingCont(k, kParams, kCbody)
                    let r = lowerWithCont st go contName contParams contBody kBody
                    st.RemovePendingCont(k)
                    result <- Some r

        | _ -> result <- Some(go current)

    accFrames |> List.fold (fun b frame -> frame b) result.Value

/// Top-level lowering function
/// Iterates the linear body chain to avoid stack overflow on deeply nested let-chains.
let rec private lower (st: LowerState) (root: L.LExpr) : Low.Expr =
    let mutable accFrames : (Low.Expr -> Low.Expr) list = []
    let mutable current = root
    let mutable result : Low.Expr option = None

    while result.IsNone do
        match current with
        | L.LLetVal(var, value, body) ->
            let r = st.Bind(var)
            let a = atomOf st value
            accFrames <- (fun b -> Low.LetAtom(r, a, b)) :: accFrames
            current <- body

        | L.LLetPrim(var, op, args, body) ->
            let r = st.Bind(var)
            let la = atomsOf st args
            accFrames <- (fun b -> Low.LetPrim(r, op, la, b)) :: accFrames
            current <- body

        | L.LLetDup(v1, v2, src, body) ->
            let srcAtom = atomOf st src
            let r1 = st.Bind(v1)
            let r2 = st.Bind(v2)
            accFrames <- (fun b -> Low.LetAtom(r1, srcAtom, Low.LetAtom(r2, Low.Vreg r1, b))) :: accFrames
            current <- body

        | L.LDrop(_, body) ->
            current <- body

        | L.LLetCall(var, target, funcName, typeArgs, retTy, args, body) ->
            let ltarget = optAtomOf st target
            let largs = atomsOf st args
            let r = st.Bind(var)
            accFrames <- (fun b -> Low.LetCall(r, ltarget, funcName, typeArgs, retTy, largs, b)) :: accFrames
            current <- body

        | L.LLetClosureCall(var, closure, args, retTy, body) ->
            let lclosure = atomOf st closure
            let largs = atomsOf st args
            let r = st.Bind(var)
            accFrames <- (fun b -> Low.LetClosureCall(r, lclosure, largs, retTy, b)) :: accFrames
            current <- body

        | L.LLetBuiltin(var, builtinName, args, retTy, body) ->
            let largs = atomsOf st args
            let r = st.Bind(var)
            accFrames <- (fun b -> Low.LetBuiltin(r, builtinName, largs, retTy, b)) :: accFrames
            current <- body

        | L.LLetAlloc(var, typeName, tag, fields, body) ->
            let lfields = atomsOf st fields
            let r = st.Bind(var)
            accFrames <- (fun b -> Low.LetAlloc(r, typeName, tag, lfields, b)) :: accFrames
            current <- body

        | L.LLetField(var, obj, idx, body) ->
            let lobj = atomOf st obj
            let r = st.Bind(var)
            accFrames <- (fun b -> Low.LetField(r, lobj, idx, b)) :: accFrames
            current <- body

        | L.LLetTag(var, obj, body) ->
            let lobj = atomOf st obj
            let r = st.Bind(var)
            accFrames <- (fun b -> Low.LetTag(r, lobj, b)) :: accFrames
            current <- body

        | L.LLetNewArray(var, ty, elems, body) ->
            let lelems = atomsOf st elems
            let r = st.Bind(var)
            accFrames <- (fun b -> Low.LetNewArray(r, ty, lelems, b)) :: accFrames
            current <- body

        | L.LLetNewObj(var, ty, args, body) ->
            let largs = atomsOf st args
            let r = st.Bind(var)
            accFrames <- (fun b -> Low.LetNewObj(r, ty, largs, b)) :: accFrames
            current <- body

        | L.LLetMakeClosure(var, funcName, env, body) ->
            let lenv = atomsOf st env
            let r = st.Bind(var)
            accFrames <- (fun b -> Low.LetMakeClosure(r, funcName, lenv, b)) :: accFrames
            current <- body

        | L.LIf(cond, thn, els) ->
            let branchVars = st.SnapshotVars()
            let lowThen = lower st thn
            st.RestoreVars(branchVars)
            let lowElse = lower st els
            result <- Some(Low.Case(atomOf st cond, lowThen, lowElse))

        | L.LHalt v ->
            result <- Some(Low.Return(atomOf st v))

        | L.LThrow v ->
            result <- Some(Low.Throw(atomOf st v))

        | L.LAppCont(name, args) ->
            match st.TryGetPendingCont(name) with
            | Some(parms, body) ->
                result <- Some(bindParamsAndLower st (lower st) parms args body)
            | None ->
                match st.FindLoop(name) with
                | Some(_, _, loopVregs) ->
                    let argAtoms = args |> List.map (atomOf st)
                    let loopLabel = sprintf "loop_%s" name
                    let rec wrap vs atoms inner =
                        match vs, atoms with
                        | [], [] -> inner
                        | v :: vrest, a :: arest -> Low.LetAtom(v, a, wrap vrest arest inner)
                        | _ -> failwith "Mismatched"
                    result <- Some(wrap loopVregs argAtoms (Low.Goto loopLabel))
                | None ->
                    failwithf "Unexpected AppCont to %s (not inlined or loop)" name

        | L.LLetCont(k, kParams, kCbody, kBody) ->
            if trailingAppContTo k kBody && hasLoopBack k kCbody then
                let paramVregs = kParams |> List.map (fun p -> st.Bind(p))
                st.PushLoop(k, kParams, paramVregs)
                preBindInitVars st kBody
                let loopLabel = sprintf "loop_%s" k
                let loopBody = Low.Label(loopLabel, lower st kCbody)
                let r = lowerLoopInit st paramVregs loopBody kBody
                st.PopLoop()
                result <- Some r
            else
                let uses = countTotalUses st k kBody
                if uses > 1 then
                    let paramVregs = kParams |> List.map (fun p -> st.Bind(p))
                    st.PushLoop(k, kParams, paramVregs)
                    let loweredBody = lower st kBody
                    st.PopLoop()
                    let loweredJoinBody = lower st kCbody
                    let joinLabel = sprintf "loop_%s" k
                    let entryLabel = sprintf "entry_%s" k
                    result <- Some(Low.MultiLabel [(entryLabel, [], loweredBody); (joinLabel, paramVregs, loweredJoinBody)])
                else
                    st.AddPendingCont(k, kParams, kCbody)
                    let r = lowerWithCont st (lower st) k kParams kCbody kBody
                    st.RemovePendingCont(k)
                    result <- Some r

        | L.LLetRec(funs, body) ->
            current <- body

        | L.LLetTry(body, _catchVar, catchCont, inExpr) ->
            match st.TryGetPendingCont(catchCont) with
            | Some([catchParam], catchBody) ->
                let catchVreg = st.Bind(catchParam)
                let lowCatch = lower st catchBody
                let lowBody = lower st body
                accFrames <- (fun ie -> Low.LetTry(lowBody, catchVreg, lowCatch, ie)) :: accFrames
                current <- inExpr
            | _ ->
                let catchVreg = st.Fresh()
                let lowBody = lower st body
                accFrames <- (fun ie -> Low.LetTry(lowBody, catchVreg, Low.Return(Low.Lit(LIR.LInt 0L)), ie)) :: accFrames
                current <- inExpr

    accFrames |> List.fold (fun b frame -> frame b) result.Value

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
/// Iterates the linear chain to avoid stack overflow on deeply nested let-chains.
let private optimizeTCO (funcName: string) (paramVregs: Low.VReg list) (nextVreg: ref<int>) (body: Low.Expr) : Low.Expr =
    let tcoLabel = sprintf "$tco_%s" funcName
    let fresh() = let v = !nextVreg in nextVreg := v + 1; v
    let mutable hasTCO = false

    let rec go (root: Low.Expr) : Low.Expr =
        let mutable accFrames : (Low.Expr -> Low.Expr) list = []
        let mutable current = root
        let mutable isDone = false

        while not isDone do
            match current with
            | Low.LetCall(r, t, fn, ta, rt, args, cbody) ->
                if t = None && fn = funcName && isEffectiveReturn r cbody && List.length args = List.length paramVregs then
                    hasTCO <- true
                    let temps = paramVregs |> List.map (fun _ -> fresh())
                    let gotoInstr = Low.Goto tcoLabel
                    let copyToParams =
                        List.foldBack2 (fun p t acc -> Low.LetAtom(p, Low.Vreg t, acc))
                            paramVregs temps gotoInstr
                    current <- List.foldBack2 (fun t a acc -> Low.LetAtom(t, a, acc))
                        temps args copyToParams
                    isDone <- true
                else
                    accFrames <- (fun b -> Low.LetCall(r, t, fn, ta, rt, args, b)) :: accFrames
                    current <- cbody
            | Low.LetAtom(r, a, cbody) ->
                accFrames <- (fun b -> Low.LetAtom(r, a, b)) :: accFrames
                current <- cbody
            | Low.LetPrim(r, op, args, cbody) ->
                accFrames <- (fun b -> Low.LetPrim(r, op, args, b)) :: accFrames
                current <- cbody
            | Low.LetClosureCall(r, c, args, rt, cbody) ->
                accFrames <- (fun b -> Low.LetClosureCall(r, c, args, rt, b)) :: accFrames
                current <- cbody
            | Low.LetBuiltin(r, bn, args, rt, cbody) ->
                accFrames <- (fun b -> Low.LetBuiltin(r, bn, args, rt, b)) :: accFrames
                current <- cbody
            | Low.LetAlloc(r, tn, tag, fields, cbody) ->
                accFrames <- (fun b -> Low.LetAlloc(r, tn, tag, fields, b)) :: accFrames
                current <- cbody
            | Low.LetField(r, obj, idx, cbody) ->
                accFrames <- (fun b -> Low.LetField(r, obj, idx, b)) :: accFrames
                current <- cbody
            | Low.LetTag(r, obj, cbody) ->
                accFrames <- (fun b -> Low.LetTag(r, obj, b)) :: accFrames
                current <- cbody
            | Low.LetNewArray(r, ty, elems, cbody) ->
                accFrames <- (fun b -> Low.LetNewArray(r, ty, elems, b)) :: accFrames
                current <- cbody
            | Low.LetNewObj(r, ty, args, cbody) ->
                accFrames <- (fun b -> Low.LetNewObj(r, ty, args, b)) :: accFrames
                current <- cbody
            | Low.LetMakeClosure(r, fn, env, cbody) ->
                accFrames <- (fun b -> Low.LetMakeClosure(r, fn, env, b)) :: accFrames
                current <- cbody
            | Low.Label(name, cbody) ->
                accFrames <- (fun b -> Low.Label(name, b)) :: accFrames
                current <- cbody
            | Low.Case(cond, thn, els) ->
                current <- Low.Case(cond, go thn, go els)
                isDone <- true
            | Low.LetTry(tbody, cv, cb, ie) ->
                current <- Low.LetTry(go tbody, cv, go cb, go ie)
                isDone <- true
            | Low.MultiLabel(blocks) ->
                current <- Low.MultiLabel(blocks |> List.map (fun (n, ps, b) -> (n, ps, go b)))
                isDone <- true
            | Low.Return _ | Low.Goto _ | Low.Throw _ ->
                isDone <- true

        accFrames |> List.fold (fun b frame -> frame b) current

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
