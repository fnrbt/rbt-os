/// Three-category IR: Stmt/Term/Expr
/// Exprs are pure trees, Stmts are effectful, Terms contain control flow
module Fsc.STX

open Fsc.Types

type Expr =
    | ELit of LIR.Literal
    | EVar of string * Ty
    | ENull of Ty
    | EOp of Op * Expr list
    | EAlloc of typeName:string * tag:int * fields:Expr list
    | EField of Expr * int
    | ETag of Expr
    | ETagTest of Expr * int
    | EArrayGet of Expr * Expr
    | EMakeClosure of funcName:string * env:Expr list
    | EEnvGet of int
    | ELoadBox of Expr
    | ECall of target:Expr option * name:string * typeArgs:Ty list * returnTy:Ty * args:Expr list
    | EClosureCall of Expr * Expr list
    | EBuiltin of string * Expr list
    | ENewArray of Ty * Expr list
    | ENewObj of Ty * Expr list
    | ETypeTest of Expr * Ty
    | EUpcast of Expr * Ty
    | EDowncast of Expr * Ty
    | EDefaultValue of Ty
    | EILFieldGet of Expr option * string * string
    | EAllocBox of Expr
    | EAddressOf of Expr

type Stmt =
    | SLet of name:string * ty:Ty * Expr
    | SSet of name:string * Expr
    | SDo of Expr
    | SFieldSet of Expr * int * Expr
    | SArraySet of Expr * Expr * Expr
    | SStoreBox of Expr * Expr
    | SILFieldSet of Expr option * string * string * Expr
    | SAddressSet of Expr * Expr

type Term =
    | TSeq of Stmt list * Term
    | TIf of Expr * Term * Term
    | TBlock of body:Term * after:Term option
    | TLoop of body:Term * after:Term option
    | TBreak of depth:int * Expr list
    | TContinue of depth:int
    | TReturn of Expr list
    | THalt of Expr
    | TLetRec of funDefs:FunDef list * Term
    | TTry of body:Term * catch:(string * Ty * Term) option * finally_:Term option
    | TThrow of Expr
    | TRethrow

and FunDef = {
    Name: string
    Params: (string * Ty) list
    ReturnTy: Ty
    Body: Term
}

// ============================================================================
// Pretty printing
// ============================================================================

let private indent s =
    s |> String.collect (fun c -> if c = '\n' then "\n  " else string c)

let rec prettyExpr (e: Expr) : string =
    match e with
    | ELit(LIR.LInt n) -> sprintf "%d" n
    | ELit(LIR.LFloat f) -> sprintf "%f" f
    | ELit(LIR.LBool b) -> if b then "true" else "false"
    | ELit(LIR.LString s) -> sprintf "\"%s\"" s
    | ELit LIR.LUnit -> "()"
    | ELit(LIR.LChar c) -> sprintf "'%c'" c
    | EVar(v, _) -> v
    | ENull ty -> sprintf "null<%s>" (prettyTy ty)
    | EOp(op, args) -> sprintf "%A(%s)" op (args |> List.map prettyExpr |> String.concat ", ")
    | EAlloc(tn, tag, fields) ->
        sprintf "alloc %s#%d(%s)" tn tag (fields |> List.map prettyExpr |> String.concat ", ")
    | EField(e, i) -> sprintf "(%s).%d" (prettyExpr e) i
    | ETag e -> sprintf "tag(%s)" (prettyExpr e)
    | ETagTest(e, t) -> sprintf "tag(%s) == %d" (prettyExpr e) t
    | EArrayGet(a, i) -> sprintf "(%s).[%s]" (prettyExpr a) (prettyExpr i)
    | EMakeClosure(name, env) ->
        sprintf "mkclosure %s(%s)" name (env |> List.map prettyExpr |> String.concat ", ")
    | EEnvGet i -> sprintf "env[%d]" i
    | ELoadBox e -> sprintf "loadbox(%s)" (prettyExpr e)
    | ECall(target, name, typeArgs, _, args) ->
        let targetStr = target |> Option.map (fun t -> sprintf "(%s)." (prettyExpr t)) |> Option.defaultValue ""
        let typeStr = if typeArgs.IsEmpty then "" else sprintf "<%s>" (typeArgs |> List.map prettyTy |> String.concat ", ")
        sprintf "%s%s%s(%s)" targetStr name typeStr (args |> List.map prettyExpr |> String.concat ", ")
    | EClosureCall(closure, args) ->
        sprintf "closurecall(%s)(%s)" (prettyExpr closure) (args |> List.map prettyExpr |> String.concat ", ")
    | EBuiltin(name, args) ->
        sprintf "@%s(%s)" name (args |> List.map prettyExpr |> String.concat ", ")
    | ENewArray(_, elems) ->
        sprintf "[|%s|]" (elems |> List.map prettyExpr |> String.concat "; ")
    | ENewObj(ty, args) ->
        sprintf "new %s(%s)" (prettyTy ty) (args |> List.map prettyExpr |> String.concat ", ")
    | ETypeTest(e, ty) -> sprintf "(%s) :? %s" (prettyExpr e) (prettyTy ty)
    | EUpcast(e, ty) -> sprintf "(%s) :> %s" (prettyExpr e) (prettyTy ty)
    | EDowncast(e, ty) -> sprintf "(%s) :?> %s" (prettyExpr e) (prettyTy ty)
    | EDefaultValue ty -> sprintf "default<%s>" (prettyTy ty)
    | EILFieldGet(Some e, tn, fn) -> sprintf "(%s).%s::%s" (prettyExpr e) tn fn
    | EILFieldGet(None, tn, fn) -> sprintf "%s::%s" tn fn
    | EAllocBox e -> sprintf "allocbox(%s)" (prettyExpr e)
    | EAddressOf e -> sprintf "&(%s)" (prettyExpr e)

let rec prettyStmt (s: Stmt) : string =
    match s with
    | SLet(name, ty, e) -> sprintf "let %s : %s = %s" name (prettyTy ty) (prettyExpr e)
    | SSet(name, e) -> sprintf "%s := %s" name (prettyExpr e)
    | SDo e -> prettyExpr e
    | SFieldSet(e, i, v) -> sprintf "(%s).%d <- %s" (prettyExpr e) i (prettyExpr v)
    | SArraySet(a, i, v) -> sprintf "(%s).[%s] <- %s" (prettyExpr a) (prettyExpr i) (prettyExpr v)
    | SStoreBox(e, v) -> sprintf "storebox(%s, %s)" (prettyExpr e) (prettyExpr v)
    | SILFieldSet(Some e, tn, fn, v) -> sprintf "(%s).%s::%s <- %s" (prettyExpr e) tn fn (prettyExpr v)
    | SILFieldSet(None, tn, fn, v) -> sprintf "%s::%s <- %s" tn fn (prettyExpr v)
    | SAddressSet(e, v) -> sprintf "*(%s) <- %s" (prettyExpr e) (prettyExpr v)

let rec prettyTerm (t: Term) : string =
    match t with
    | TSeq(stmts, term) ->
        let stmtStrs = stmts |> List.map prettyStmt
        let termStr = prettyTerm term
        (stmtStrs @ [termStr]) |> String.concat ";\n"
    | TIf(c, t, e) ->
        sprintf "if %s then\n  %s\nelse\n  %s" (prettyExpr c) (indent (prettyTerm t)) (indent (prettyTerm e))
    | TBlock(body, after) ->
        let blockStr = sprintf "block {\n  %s\n}" (indent (prettyTerm body))
        match after with
        | Some a -> sprintf "%s;\n%s" blockStr (prettyTerm a)
        | None -> blockStr
    | TLoop(body, after) ->
        let loopStr = sprintf "loop {\n  %s\n}" (indent (prettyTerm body))
        match after with
        | Some a -> sprintf "%s;\n%s" loopStr (prettyTerm a)
        | None -> loopStr
    | TBreak(d, vs) ->
        if vs.IsEmpty then sprintf "break %d" d
        else sprintf "break %d (%s)" d (vs |> List.map prettyExpr |> String.concat ", ")
    | TContinue d -> sprintf "continue %d" d
    | TReturn vs ->
        sprintf "return (%s)" (vs |> List.map prettyExpr |> String.concat ", ")
    | THalt e -> sprintf "halt %s" (prettyExpr e)
    | TLetRec(defs, body) ->
        let defStrs = defs |> List.map (fun d ->
            let psStr = d.Params |> List.map (fun (p, t) -> sprintf "%s: %s" p (prettyTy t)) |> String.concat ", "
            sprintf "%s(%s) : %s =\n  %s" d.Name psStr (prettyTy d.ReturnTy) (indent (prettyTerm d.Body)))
        sprintf "letrec %s in\n%s" (String.concat "\nand " defStrs) (prettyTerm body)
    | TTry(body, catch, finally_) ->
        let tryStr = sprintf "try {\n  %s\n}" (indent (prettyTerm body))
        let catchStr =
            match catch with
            | Some(v, ty, b) -> sprintf " catch (%s : %s) ->\n  %s" v (prettyTy ty) (indent (prettyTerm b))
            | None -> ""
        let finallyStr =
            match finally_ with
            | Some f -> sprintf " finally {\n  %s\n}" (indent (prettyTerm f))
            | None -> ""
        tryStr + catchStr + finallyStr
    | TThrow e -> sprintf "throw %s" (prettyExpr e)
    | TRethrow -> "rethrow"
