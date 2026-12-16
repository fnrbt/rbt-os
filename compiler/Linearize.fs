/// Linearity Pass for CPS
/// Transforms CPS.Expr to enforce linear use of variables:
/// - Variables used 0 times → insert Drop
/// - Variables used 2+ times → insert LetDup
///
/// After this pass, each variable is used exactly once.
module Fsc.Linearize

open Fsc.Types
module C = Fsc.CPS

// ============================================================================
// Linear CPS IR (CPS.Expr + linearity nodes)
// ============================================================================

/// Linear CPS values
type LValue =
    | LVar of string
    | LLit of LIR.Literal

/// Linear CPS expressions
type LExpr =
    // Bind value
    | LLetVal of var:string * value:LValue * body:LExpr

    // Primitive operation
    | LLetPrim of var:string * op:Op * args:LValue list * body:LExpr

    // Linearity management
    | LLetDup of var1:string * var2:string * source:LValue * body:LExpr
    | LDrop of var:string * body:LExpr

    // Call
    | LLetCall of var:string * target:LValue option * funcName:string * typeArgs:Ty list * returnTy:Ty * args:LValue list * body:LExpr
    | LLetClosureCall of var:string * closure:LValue * args:LValue list * returnTy:Ty * body:LExpr
    | LLetBuiltin of var:string * builtinName:string * args:LValue list * returnTy:Ty * body:LExpr

    // Data
    | LLetAlloc of var:string * typeName:string * tag:int * fields:LValue list * body:LExpr
    | LLetField of var:string * obj:LValue * idx:int * body:LExpr
    | LLetTag of var:string * obj:LValue * body:LExpr
    | LLetNewArray of var:string * ty:Ty * elems:LValue list * body:LExpr
    | LLetNewObj of var:string * ty:Ty * args:LValue list * body:LExpr
    | LLetMakeClosure of var:string * funcName:string * env:LValue list * body:LExpr

    // Continuations
    | LLetCont of name:string * params_:string list * contBody:LExpr * body:LExpr
    | LLetRec of funDefs:LFunDef list * body:LExpr
    | LAppCont of name:string * args:LValue list
    | LIf of cond:LValue * thn:LExpr * els:LExpr
    | LHalt of LValue

    // Exceptions
    | LLetTry of body:LExpr * catchVar:string * catchCont:string * LExpr
    | LThrow of LValue

and LFunDef = {
    Name: string
    Params: string list
    Body: LExpr
}

// ============================================================================
// Use counting
// ============================================================================

/// Count uses of each variable in one function scope: the expression and its
/// continuation bodies, but NOT nested LetRec function bodies (those are closed
/// after closure conversion and get their own counts). Counting over the whole
/// program keyed by name made every common parameter name ("i", "p", "ip", ...)
/// get one LLetDup per use anywhere in the program: quadratic code size, stack
/// frames and compiler memory (16 GB / 81 MB image for the OS).
let countUsesLocal (e: C.Expr) : System.Collections.Generic.Dictionary<string, int> =
    let counts = System.Collections.Generic.Dictionary<string, int>()
    let inline addUse (var: string) =
        match counts.TryGetValue(var) with
        | true, n -> counts.[var] <- n + 1
        | _ -> counts.[var] <- 1
    let countValue = function C.VVar x -> addUse x | C.VLit _ -> ()
    let countValues vs = List.iter countValue vs

    let rec loop (e: C.Expr) : unit =
        match e with
        | C.LetVal(_, v, body) -> countValue v; loop body
        | C.LetPrim(_, _, args, body) -> countValues args; loop body
        | C.LetCall(_, target, _, _, _, args, body) ->
            target |> Option.iter countValue; countValues args; loop body
        | C.LetClosureCall(_, closure, args, _, body) ->
            countValue closure; countValues args; loop body
        | C.LetBuiltin(_, _, args, _, body) -> countValues args; loop body
        | C.LetAlloc(_, _, _, fields, body) -> countValues fields; loop body
        | C.LetField(_, v, _, body) -> countValue v; loop body
        | C.LetTag(_, v, body) -> countValue v; loop body
        | C.LetNewArray(_, _, elems, body) -> countValues elems; loop body
        | C.LetNewObj(_, _, args, body) -> countValues args; loop body
        | C.LetMakeClosure(_, _, env, body) -> countValues env; loop body
        | C.LetCont(_, _, contBody, body) -> loop contBody; loop body
        | C.LetRec(_, body) -> loop body
        | C.AppCont(_, args) -> countValues args
        | C.If(cond, thn, els) -> countValue cond; loop thn; loop els
        | C.Halt v -> countValue v
        | C.LetTry(body, _, _, inExpr) -> loop body; loop inExpr
        | C.Throw v -> countValue v

    loop e
    counts

// ============================================================================
// Linearization
// ============================================================================

type private FreshGen() =
    let mutable counter = 0
    member _.Fresh(prefix: string) =
        counter <- counter + 1
        sprintf "$%s_%d" prefix counter

/// Context for linearization
type private LinearCtx = {
    Fresh: FreshGen
    Copies: Map<string, string list>
}

/// Get a copy of a variable (consumes one copy)
let private getCopy (ctx: LinearCtx) (var: string) : string * LinearCtx =
    match Map.tryFind var ctx.Copies with
    | Some (copy :: rest) ->
        copy, { ctx with Copies = Map.add var rest ctx.Copies }
    | Some [] ->
        failwithf "Variable %s already consumed (no copies left)" var
    | None ->
        var, ctx

/// Convert CPS.Value to LValue, consuming a copy if needed
let private linearizeValue (ctx: LinearCtx) (v: C.Value) : LValue * LinearCtx =
    match v with
    | C.VLit lit -> LLit lit, ctx
    | C.VVar x ->
        let copy, ctx' = getCopy ctx x
        LVar copy, ctx'

/// Convert list of values
let private linearizeValues (ctx: LinearCtx) (vs: C.Value list) : LValue list * LinearCtx =
    let rec go ctx acc = function
        | [] -> List.rev acc, ctx
        | v :: rest ->
            let lv, ctx' = linearizeValue ctx v
            go ctx' (lv :: acc) rest
    go ctx [] vs

/// Convert optional value
let private linearizeOptValue (ctx: LinearCtx) (v: C.Value option) : LValue option * LinearCtx =
    match v with
    | None -> None, ctx
    | Some v ->
        let lv, ctx' = linearizeValue ctx v
        Some lv, ctx'

/// Create copies for a variable based on use count
/// Returns: list of copy names, updated context, wrapper function
let rec private createCopies (ctx: LinearCtx) (var: string) (uses: int) : string list * LinearCtx * (LExpr -> LExpr) =
    match uses with
    | 0 ->
        [], ctx, fun body -> LDrop(var, body)
    | 1 ->
        [var], ctx, id
    | n ->
        let rec makeDups prev remaining acc wrappers =
            if remaining <= 1 then
                prev :: acc, wrappers
            else
                let copy = ctx.Fresh.Fresh "dup"
                let wrapper body = LLetDup(prev, copy, LVar prev, body)
                makeDups copy (remaining - 1) (prev :: acc) (wrapper :: wrappers)
        let copies, wrappers = makeDups var n [] []
        let wrapper = wrappers |> List.fold (fun acc w -> acc >> w) id
        copies, ctx, wrapper

/// Linearize a CPS expression
let rec private linearize (ctx: LinearCtx) (useCounts: System.Collections.Generic.Dictionary<string, int>) (e: C.Expr) : LExpr =
    let rec loop (ctx: LinearCtx) (e: C.Expr) (stack: (LinearCtx * (LExpr -> LExpr)) list) : LExpr =
        match e with
        // Sequential binding cases — push frame and continue with body
        | C.LetVal(var, value, body) ->
            let lv, ctx' = linearizeValue ctx value
            let uses = match useCounts.TryGetValue var with | true, n -> n | _ -> 0
            let copies, ctx'', wrapper = createCopies ctx' var uses
            let ctx''' = { ctx'' with Copies = Map.add var copies ctx''.Copies }
            let frame = fun result -> LLetVal(var, lv, wrapper result)
            loop ctx''' body ((ctx''', frame) :: stack)

        | C.LetPrim(var, op, args, body) ->
            let largs, ctx' = linearizeValues ctx args
            let uses = match useCounts.TryGetValue var with | true, n -> n | _ -> 0
            let copies, ctx'', wrapper = createCopies ctx' var uses
            let ctx''' = { ctx'' with Copies = Map.add var copies ctx''.Copies }
            let frame = fun result -> LLetPrim(var, op, largs, wrapper result)
            loop ctx''' body ((ctx''', frame) :: stack)

        | C.LetCall(var, target, funcName, typeArgs, retTy, args, body) ->
            let ltarget, ctx' = linearizeOptValue ctx target
            let largs, ctx'' = linearizeValues ctx' args
            let uses = match useCounts.TryGetValue var with | true, n -> n | _ -> 0
            let copies, ctx''', wrapper = createCopies ctx'' var uses
            let ctx4 = { ctx''' with Copies = Map.add var copies ctx'''.Copies }
            let frame = fun result -> LLetCall(var, ltarget, funcName, typeArgs, retTy, largs, wrapper result)
            loop ctx4 body ((ctx4, frame) :: stack)

        | C.LetClosureCall(var, closure, args, retTy, body) ->
            let lclosure, ctx' = linearizeValue ctx closure
            let largs, ctx'' = linearizeValues ctx' args
            let uses = match useCounts.TryGetValue var with | true, n -> n | _ -> 0
            let copies, ctx''', wrapper = createCopies ctx'' var uses
            let ctx4 = { ctx''' with Copies = Map.add var copies ctx'''.Copies }
            let frame = fun result -> LLetClosureCall(var, lclosure, largs, retTy, wrapper result)
            loop ctx4 body ((ctx4, frame) :: stack)

        | C.LetBuiltin(var, builtinName, args, retTy, body) ->
            let largs, ctx' = linearizeValues ctx args
            let uses = match useCounts.TryGetValue var with | true, n -> n | _ -> 0
            let copies, ctx'', wrapper = createCopies ctx' var uses
            let ctx''' = { ctx'' with Copies = Map.add var copies ctx''.Copies }
            let frame = fun result -> LLetBuiltin(var, builtinName, largs, retTy, wrapper result)
            loop ctx''' body ((ctx''', frame) :: stack)

        | C.LetAlloc(var, typeName, tag, fields, body) ->
            let lfields, ctx' = linearizeValues ctx fields
            let uses = match useCounts.TryGetValue var with | true, n -> n | _ -> 0
            let copies, ctx'', wrapper = createCopies ctx' var uses
            let ctx''' = { ctx'' with Copies = Map.add var copies ctx''.Copies }
            let frame = fun result -> LLetAlloc(var, typeName, tag, lfields, wrapper result)
            loop ctx''' body ((ctx''', frame) :: stack)

        | C.LetField(var, obj, idx, body) ->
            let lobj, ctx' = linearizeValue ctx obj
            let uses = match useCounts.TryGetValue var with | true, n -> n | _ -> 0
            let copies, ctx'', wrapper = createCopies ctx' var uses
            let ctx''' = { ctx'' with Copies = Map.add var copies ctx''.Copies }
            let frame = fun result -> LLetField(var, lobj, idx, wrapper result)
            loop ctx''' body ((ctx''', frame) :: stack)

        | C.LetTag(var, obj, body) ->
            let lobj, ctx' = linearizeValue ctx obj
            let uses = match useCounts.TryGetValue var with | true, n -> n | _ -> 0
            let copies, ctx'', wrapper = createCopies ctx' var uses
            let ctx''' = { ctx'' with Copies = Map.add var copies ctx''.Copies }
            let frame = fun result -> LLetTag(var, lobj, wrapper result)
            loop ctx''' body ((ctx''', frame) :: stack)

        | C.LetNewArray(var, ty, elems, body) ->
            let lelems, ctx' = linearizeValues ctx elems
            let uses = match useCounts.TryGetValue var with | true, n -> n | _ -> 0
            let copies, ctx'', wrapper = createCopies ctx' var uses
            let ctx''' = { ctx'' with Copies = Map.add var copies ctx''.Copies }
            let frame = fun result -> LLetNewArray(var, ty, lelems, wrapper result)
            loop ctx''' body ((ctx''', frame) :: stack)

        | C.LetNewObj(var, ty, args, body) ->
            let largs, ctx' = linearizeValues ctx args
            let uses = match useCounts.TryGetValue var with | true, n -> n | _ -> 0
            let copies, ctx'', wrapper = createCopies ctx' var uses
            let ctx''' = { ctx'' with Copies = Map.add var copies ctx''.Copies }
            let frame = fun result -> LLetNewObj(var, ty, largs, wrapper result)
            loop ctx''' body ((ctx''', frame) :: stack)

        | C.LetMakeClosure(var, funcName, env, body) ->
            let lenv, ctx' = linearizeValues ctx env
            let uses = match useCounts.TryGetValue var with | true, n -> n | _ -> 0
            let copies, ctx'', wrapper = createCopies ctx' var uses
            let ctx''' = { ctx'' with Copies = Map.add var copies ctx''.Copies }
            let frame = fun result -> LLetMakeClosure(var, funcName, lenv, wrapper result)
            loop ctx''' body ((ctx''', frame) :: stack)

        // Branching / non-sequential cases — process recursively then apply stack
        | C.LetCont(name, pars, contBody, body) ->
            let contCtx = { ctx with Copies = Map.empty }
            let lcontBody = linearize contCtx useCounts contBody
            let lbody = linearize ctx useCounts body
            applyStack (LLetCont(name, pars, lcontBody, lbody)) stack

        | C.LetRec(funs, body) ->
            let lfuns = funs |> List.map (fun f ->
                let funCtx = { ctx with Copies = Map.empty }
                { Name = f.Name; Params = f.Params; Body = linearize funCtx (countUsesLocal f.Body) f.Body })
            let lbody = linearize ctx useCounts body
            applyStack (LLetRec(lfuns, lbody)) stack

        | C.If(cond, thn, els) ->
            let lcond, ctx' = linearizeValue ctx cond
            let lthn = linearize ctx' useCounts thn
            let lels = linearize ctx' useCounts els
            applyStack (LIf(lcond, lthn, lels)) stack

        | C.LetTry(body, catchVar, catchCont, inExpr) ->
            let lbody = linearize ctx useCounts body
            let linExpr = linearize ctx useCounts inExpr
            applyStack (LLetTry(lbody, catchVar, catchCont, linExpr)) stack

        // Terminal cases
        | C.AppCont(cont, args) ->
            let largs, _ = linearizeValues ctx args
            applyStack (LAppCont(cont, largs)) stack

        | C.Halt v ->
            let lv, _ = linearizeValue ctx v
            applyStack (LHalt lv) stack

        | C.Throw v ->
            let lv, _ = linearizeValue ctx v
            applyStack (LThrow lv) stack

    and applyStack (result: LExpr) (stack: (LinearCtx * (LExpr -> LExpr)) list) : LExpr =
        match stack with
        | [] -> result
        | (_, frame) :: rest -> applyStack (frame result) rest

    loop ctx e []

// ============================================================================
// Entry point
// ============================================================================

/// Linearize a CPS expression: each variable used exactly once
let linearizeExpr (e: C.Expr) : LExpr =
    let fresh = FreshGen()
    let ctx = { Fresh = fresh; Copies = Map.empty }
    linearize ctx (countUsesLocal e) e

// ============================================================================
// Pretty printing
// ============================================================================

let prettyValue (v: LValue) : string =
    match v with
    | LVar x -> x
    | LLit(LIR.LInt n) -> sprintf "%d" n
    | LLit(LIR.LFloat f) -> sprintf "%f" f
    | LLit(LIR.LBool b) -> if b then "true" else "false"
    | LLit(LIR.LString s) -> sprintf "\"%s\"" s
    | LLit LIR.LUnit -> "()"
    | LLit(LIR.LChar c) -> sprintf "'%c'" c

let private indent s =
    s |> String.collect (fun c -> if c = '\n' then "\n  " else string c)

let rec prettyPrint (e: LExpr) : string =
    match e with
    | LLetVal(x, v, body) ->
        sprintf "let %s = %s in\n%s" x (prettyValue v) (prettyPrint body)

    | LLetPrim(x, op, args, body) ->
        sprintf "let %s = %A(%s) in\n%s" x op
            (args |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LLetDup(x1, x2, src, body) ->
        sprintf "let (%s, %s) = dup(%s) in\n%s" x1 x2 (prettyValue src) (prettyPrint body)

    | LDrop(x, body) ->
        sprintf "drop %s in\n%s" x (prettyPrint body)

    | LLetCall(x, target, funcName, _, _, args, body) ->
        let targetStr = target |> Option.map (fun t -> sprintf "(%s)." (prettyValue t)) |> Option.defaultValue ""
        sprintf "let %s = %s%s(%s) in\n%s" x targetStr funcName
            (args |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LLetClosureCall(x, closure, args, _, body) ->
        sprintf "let %s = closurecall(%s)(%s) in\n%s" x (prettyValue closure)
            (args |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LLetBuiltin(x, name, args, _, body) ->
        sprintf "let %s = @%s(%s) in\n%s" x name
            (args |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LLetAlloc(x, typeName, tag, fields, body) ->
        sprintf "let %s = alloc %s#%d(%s) in\n%s" x typeName tag
            (fields |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LLetField(x, obj, idx, body) ->
        sprintf "let %s = (%s).%d in\n%s" x (prettyValue obj) idx (prettyPrint body)

    | LLetTag(x, obj, body) ->
        sprintf "let %s = tag(%s) in\n%s" x (prettyValue obj) (prettyPrint body)

    | LLetNewArray(x, _, elems, body) ->
        sprintf "let %s = [|%s|] in\n%s" x
            (elems |> List.map prettyValue |> String.concat "; ")
            (prettyPrint body)

    | LLetNewObj(x, ty, args, body) ->
        sprintf "let %s = new %s(%s) in\n%s" x (prettyTy ty)
            (args |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LLetMakeClosure(x, funcName, env, body) ->
        sprintf "let %s = mkclosure %s(%s) in\n%s" x funcName
            (env |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LLetCont(name, parms, contBody, body) ->
        let parmsStr = String.concat ", " parms
        sprintf "letcont %s(%s) =\n  %s\nin\n%s" name parmsStr
            (indent (prettyPrint contBody))
            (prettyPrint body)

    | LLetRec(defs, body) ->
        let defStrs = defs |> List.map (fun d ->
            let parmsStr = String.concat ", " d.Params
            sprintf "%s(%s) =\n  %s" d.Name parmsStr (indent (prettyPrint d.Body)))
        sprintf "letrec %s in\n%s" (String.concat "\nand " defStrs) (prettyPrint body)

    | LAppCont(name, args) ->
        sprintf "%s(%s)" name (args |> List.map prettyValue |> String.concat ", ")

    | LIf(cond, thn, els) ->
        sprintf "if %s then\n  %s\nelse\n  %s" (prettyValue cond)
            (indent (prettyPrint thn))
            (indent (prettyPrint els))

    | LHalt v ->
        sprintf "halt %s" (prettyValue v)

    | LLetTry(body, catchVar, catchCont, inExpr) ->
        sprintf "lettry\n  %s\ncatch %s -> %s\nin\n%s"
            (indent (prettyPrint body)) catchVar catchCont (prettyPrint inExpr)

    | LThrow v ->
        sprintf "throw %s" (prettyValue v)
