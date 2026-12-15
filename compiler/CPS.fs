/// CPS (Continuation-Passing Style) IR definition
module Fsc.CPS

open Fsc.Types

type Value =
    | VVar of string
    | VLit of LIR.Literal

type Expr =
    // Binding
    | LetVal of name:string * Value * Expr
    | LetPrim of name:string * Op * Value list * Expr
    | LetCall of name:string * target:Value option * funcName:string * typeArgs:Ty list * returnTy:Ty * args:Value list * Expr
    | LetClosureCall of name:string * closure:Value * args:Value list * returnTy:Ty * Expr
    | LetBuiltin of name:string * builtinName:string * args:Value list * returnTy:Ty * Expr
    | LetAlloc of name:string * typeName:string * tag:int * fields:Value list * Expr
    | LetField of name:string * Value * int * Expr
    | LetTag of name:string * Value * Expr
    | LetNewArray of name:string * Ty * Value list * Expr
    | LetNewObj of name:string * Ty * Value list * Expr
    | LetMakeClosure of name:string * funcName:string * env:Value list * Expr

    // Continuations
    | LetCont of name:string * params_:string list * body:Expr * inExpr:Expr
    | LetRec of funDefs:FunDef list * Expr
    | AppCont of name:string * args:Value list
    | If of Value * Expr * Expr
    | Halt of Value

    // Exceptions
    | LetTry of body:Expr * catchVar:string * catchCont:string * Expr
    | Throw of Value

and FunDef = {
    Name: string
    Params: string list
    Body: Expr
}

// ============================================================================
// Pretty printing
// ============================================================================

let private indent s =
    s |> String.collect (fun c -> if c = '\n' then "\n  " else string c)

let prettyValue (v: Value) : string =
    match v with
    | VVar name -> name
    | VLit(LIR.LInt n) -> sprintf "%d" n
    | VLit(LIR.LFloat f) -> sprintf "%f" f
    | VLit(LIR.LBool b) -> if b then "true" else "false"
    | VLit(LIR.LString s) -> sprintf "\"%s\"" s
    | VLit LIR.LUnit -> "()"
    | VLit(LIR.LChar c) -> sprintf "'%c'" c

let rec prettyPrint (expr: Expr) : string =
    match expr with
    | LetVal(name, v, body) ->
        sprintf "let %s = %s in\n%s" name (prettyValue v) (prettyPrint body)

    | LetPrim(name, op, args, body) ->
        sprintf "let %s = %A(%s) in\n%s" name op
            (args |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LetCall(name, target, funcName, typeArgs, _retTy, args, body) ->
        let targetStr = target |> Option.map (fun t -> sprintf "(%s)." (prettyValue t)) |> Option.defaultValue ""
        let typeStr = if typeArgs.IsEmpty then "" else sprintf "<%s>" (typeArgs |> List.map prettyTy |> String.concat ", ")
        sprintf "let %s = %s%s%s(%s) in\n%s" name targetStr funcName typeStr
            (args |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LetClosureCall(name, closure, args, _, body) ->
        sprintf "let %s = closurecall(%s)(%s) in\n%s" name (prettyValue closure)
            (args |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LetBuiltin(name, builtinName, args, _, body) ->
        sprintf "let %s = @%s(%s) in\n%s" name builtinName
            (args |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LetAlloc(name, typeName, tag, fields, body) ->
        sprintf "let %s = alloc %s#%d(%s) in\n%s" name typeName tag
            (fields |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LetField(name, v, idx, body) ->
        sprintf "let %s = (%s).%d in\n%s" name (prettyValue v) idx (prettyPrint body)

    | LetTag(name, v, body) ->
        sprintf "let %s = tag(%s) in\n%s" name (prettyValue v) (prettyPrint body)

    | LetNewArray(name, _ty, elems, body) ->
        sprintf "let %s = [|%s|] in\n%s" name
            (elems |> List.map prettyValue |> String.concat "; ")
            (prettyPrint body)

    | LetNewObj(name, ty, args, body) ->
        sprintf "let %s = new %s(%s) in\n%s" name (prettyTy ty)
            (args |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LetMakeClosure(name, funcName, env, body) ->
        sprintf "let %s = mkclosure %s(%s) in\n%s" name funcName
            (env |> List.map prettyValue |> String.concat ", ")
            (prettyPrint body)

    | LetCont(name, parms, contBody, inExpr) ->
        let parmsStr = String.concat ", " parms
        sprintf "letcont %s(%s) =\n  %s\nin\n%s" name parmsStr
            (indent (prettyPrint contBody))
            (prettyPrint inExpr)

    | LetRec(defs, body) ->
        let defStrs = defs |> List.map (fun d ->
            let parmsStr = String.concat ", " d.Params
            sprintf "%s(%s) =\n  %s" d.Name parmsStr (indent (prettyPrint d.Body)))
        sprintf "letrec %s in\n%s" (String.concat "\nand " defStrs) (prettyPrint body)

    | AppCont(name, args) ->
        sprintf "%s(%s)" name (args |> List.map prettyValue |> String.concat ", ")

    | If(cond, thenExpr, elseExpr) ->
        sprintf "if %s then\n  %s\nelse\n  %s" (prettyValue cond)
            (indent (prettyPrint thenExpr))
            (indent (prettyPrint elseExpr))

    | Halt v ->
        sprintf "halt %s" (prettyValue v)

    | LetTry(body, catchVar, catchCont, inExpr) ->
        sprintf "lettry\n  %s\ncatch %s -> %s\nin\n%s"
            (indent (prettyPrint body)) catchVar catchCont (prettyPrint inExpr)

    | Throw v ->
        sprintf "throw %s" (prettyValue v)
