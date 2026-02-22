/// Low-level IR — data representation lowered to tagged products with indexed fields
module Fsc.LIR

open Fsc.Types

// ============================================================================
// Value types (for layout field descriptions)
// ============================================================================

type ValType =
    | TInt of Width
    | TFloat
    | TBool
    | TString
    | TUnit
    | TRef of typeName:string

// ============================================================================
// Layouts — type representations with field types but no names
// ============================================================================

type Layout =
    | Product of fields:ValType list                // records, tuples
    | Tagged of cases:ValType list list              // unions: field types per case
    | Enum of baseType:ValType                       // enums

// ============================================================================
// Literals
// ============================================================================

type Literal =
    | LInt of int64
    | LFloat of float
    | LBool of bool
    | LString of string
    | LUnit
    | LChar of char

// ============================================================================
// Expressions
// ============================================================================

type Expr =
    // ── Values ──
    | Lit of Literal
    | Var of name:string * ty:Ty
    | Null of Ty

    // ── Bindings ──
    | Let of name:string * ty:Ty * value:Expr * body:Expr
    | LetRec of bindings:(string * (string * Ty) list * Ty * Expr) list * body:Expr
    | Set of name:string * value:Expr
    | Lambda of param:string * paramTy:Ty * body:Expr

    // ── Sequence ──
    | Seq of Expr * Expr

    // ── Control flow ──
    | If of cond:Expr * thn:Expr * els:Expr
    | Block of body:Expr
    | Loop of body:Expr
    | Break of depth:int * values:Expr list
    | Continue of depth:int
    | Return of values:Expr list

    // ── Ops ──
    | Op of Op * Expr list

    // ── Calls ──
    | Call of target:Expr option * name:string * typeArgs:Ty list * returnTy:Ty * args:Expr list
    | Apply of func:Expr * arg:Expr
    | Builtin of name:string * args:Expr list

    // ── Data (unified: tuples, records, unions all become Alloc/Field/Tag) ──
    | Alloc of typeName:string * tag:int * fields:Expr list
    | Field of Expr * index:int
    | Tag of Expr
    | TagTest of Expr * tag:int
    | FieldSet of Expr * index:int * Expr
    | NewArray of elemTy:Ty * Expr list
    | ArrayGet of Expr * Expr
    | ArraySet of Expr * Expr * Expr

    // ── Exceptions ──
    | Throw of Expr
    | Try of body:Expr * catch:(string * Ty * Expr) option * finallyBody:Expr option
    | Rethrow

    // ── Type ops ──
    | TypeTest of Expr * Ty
    | NewObj of Ty * args:Expr list
    | Upcast of Expr * Ty
    | Downcast of Expr * Ty

    // ── .NET interop ──
    | ILFieldGet of Expr option * typeName:string * fieldName:string
    | ILFieldSet of Expr option * typeName:string * fieldName:string * Expr
    | DefaultValue of Ty
    | AddressOf of Expr
    | AddressSet of Expr * Expr
    | NewDelegate of Ty * Expr
    | ObjectExpr of baseType:Ty * baseCall:Expr * overrides:(string * (string * Ty) list * Expr) list

    // ── Closures ──
    | MakeClosure of funcName:string * env:Expr list
    | ClosureCall of closure:Expr * args:Expr list
    | EnvGet of index:int
    | AllocBox of initial:Expr
    | LoadBox of Expr
    | StoreBox of Expr * value:Expr

    // ── Type binding ──
    | LetType of name:string * Layout * body:Expr

// ============================================================================
// Pretty printing
// ============================================================================

let private indent s =
    s |> String.collect (fun c -> if c = '\n' then "\n  " else string c)

let prettyPrintValType = function
    | TInt w -> sprintf "i%A" w
    | TFloat -> "f64"
    | TBool -> "bool"
    | TString -> "string"
    | TUnit -> "unit"
    | TRef t -> sprintf "ref<%s>" t

let prettyPrintLayout (name: string) (layout: Layout) =
    match layout with
    | Product fields ->
        let fs = fields |> List.mapi (fun i t -> sprintf "  %d: %s" i (prettyPrintValType t))
        sprintf "type %s = product {\n%s\n}" name (String.concat "\n" fs)
    | Tagged cases ->
        let cs = cases |> List.mapi (fun tag fields ->
            let fs = fields |> List.map prettyPrintValType |> String.concat ", "
            sprintf "  | #%d(%s)" tag fs)
        sprintf "type %s = tagged {\n%s\n}" name (String.concat "\n" cs)
    | Enum baseType ->
        sprintf "type %s = enum<%s>" name (prettyPrintValType baseType)

let rec prettyPrint (expr: Expr) : string =
    match expr with
    | Lit(LInt n) -> sprintf "%d" n
    | Lit(LFloat f) -> sprintf "%f" f
    | Lit(LBool b) -> if b then "true" else "false"
    | Lit(LString s) -> sprintf "\"%s\"" s
    | Lit LUnit -> "()"
    | Lit(LChar c) -> sprintf "'%c'" c
    | Var(v, _) -> v
    | Null ty -> sprintf "null<%s>" (prettyTy ty)
    | Let(name, ty, value, body) ->
        sprintf "let (%s : %s) = %s in\n%s" name (prettyTy ty) (prettyPrint value) (prettyPrint body)
    | Set(name, value) ->
        sprintf "%s := %s" name (prettyPrint value)
    | LetRec(bindings, body) ->
        let bindStr = bindings |> List.map (fun (n, ps, retTy, b) ->
            let psStr = ps |> List.map (fun (p, t) -> sprintf "%s: %s" p (prettyTy t)) |> String.concat ", "
            sprintf "%s(%s) : %s = %s" n psStr (prettyTy retTy) (prettyPrint b))
        sprintf "letrec %s in\n%s" (String.concat "\nand " bindStr) (prettyPrint body)
    | Lambda(param, paramTy, body) ->
        sprintf "fun(%s : %s) ->\n  %s" param (prettyTy paramTy) (indent (prettyPrint body))
    | Seq(a, b) ->
        sprintf "%s;\n%s" (prettyPrint a) (prettyPrint b)
    | If(c, t, e) ->
        sprintf "if %s then\n  %s\nelse\n  %s" (prettyPrint c) (indent (prettyPrint t)) (indent (prettyPrint e))
    | Block body ->
        sprintf "block {\n  %s\n}" (indent (prettyPrint body))
    | Loop body ->
        sprintf "loop {\n  %s\n}" (indent (prettyPrint body))
    | Break(d, vs) ->
        if vs.IsEmpty then sprintf "break %d" d
        else sprintf "break %d (%s)" d (vs |> List.map prettyPrint |> String.concat ", ")
    | Continue d ->
        sprintf "continue %d" d
    | Return vs ->
        sprintf "return (%s)" (vs |> List.map prettyPrint |> String.concat ", ")
    | Op(op, args) ->
        sprintf "%A(%s)" op (args |> List.map prettyPrint |> String.concat ", ")
    | Call(target, name, typeArgs, _returnTy, args) ->
        let targetStr = target |> Option.map (fun t -> sprintf "(%s)." (prettyPrint t)) |> Option.defaultValue ""
        let typeStr = if typeArgs.IsEmpty then "" else sprintf "<%s>" (typeArgs |> List.map prettyTy |> String.concat ", ")
        sprintf "%s%s%s(%s)" targetStr name typeStr (args |> List.map prettyPrint |> String.concat ", ")
    | Apply(f, arg) ->
        sprintf "(%s)(%s)" (prettyPrint f) (prettyPrint arg)
    | Builtin(name, args) ->
        sprintf "@%s(%s)" name (args |> List.map prettyPrint |> String.concat ", ")
    | Alloc(typeName, tag, fields) ->
        sprintf "alloc %s#%d(%s)" typeName tag (fields |> List.map prettyPrint |> String.concat ", ")
    | Field(e, i) ->
        sprintf "(%s).%d" (prettyPrint e) i
    | Tag e ->
        sprintf "tag(%s)" (prettyPrint e)
    | TagTest(e, t) ->
        sprintf "tag(%s) == %d" (prettyPrint e) t
    | FieldSet(e, i, v) ->
        sprintf "(%s).%d <- %s" (prettyPrint e) i (prettyPrint v)
    | NewArray(_elemTy, elems) ->
        sprintf "[|%s|]" (elems |> List.map prettyPrint |> String.concat "; ")
    | ArrayGet(arr, idx) ->
        sprintf "(%s).[%s]" (prettyPrint arr) (prettyPrint idx)
    | ArraySet(arr, idx, v) ->
        sprintf "(%s).[%s] <- %s" (prettyPrint arr) (prettyPrint idx) (prettyPrint v)
    | Throw e ->
        sprintf "throw %s" (prettyPrint e)
    | Try(body, catch, finallyBody) ->
        let tryStr = sprintf "try {\n  %s\n}" (indent (prettyPrint body))
        let catchStr =
            match catch with
            | Some(v, ty, b) -> sprintf " catch (%s : %s) ->\n  %s" v (prettyTy ty) (indent (prettyPrint b))
            | None -> ""
        let finallyStr =
            match finallyBody with
            | Some f -> sprintf " finally {\n  %s\n}" (indent (prettyPrint f))
            | None -> ""
        tryStr + catchStr + finallyStr
    | Rethrow ->
        "rethrow"
    | TypeTest(e, t) ->
        sprintf "(%s) :? %s" (prettyPrint e) (prettyTy t)
    | NewObj(ty, args) ->
        sprintf "new %s(%s)" (prettyTy ty) (args |> List.map prettyPrint |> String.concat ", ")
    | Upcast(e, ty) ->
        sprintf "(%s) :> %s" (prettyPrint e) (prettyTy ty)
    | Downcast(e, ty) ->
        sprintf "(%s) :?> %s" (prettyPrint e) (prettyTy ty)
    | ILFieldGet(Some e, tn, fn) ->
        sprintf "(%s).%s::%s" (prettyPrint e) tn fn
    | ILFieldGet(None, tn, fn) ->
        sprintf "%s::%s" tn fn
    | ILFieldSet(Some e, tn, fn, v) ->
        sprintf "(%s).%s::%s <- %s" (prettyPrint e) tn fn (prettyPrint v)
    | ILFieldSet(None, tn, fn, v) ->
        sprintf "%s::%s <- %s" tn fn (prettyPrint v)
    | DefaultValue ty ->
        sprintf "default<%s>" (prettyTy ty)
    | AddressOf e ->
        sprintf "&(%s)" (prettyPrint e)
    | AddressSet(e, v) ->
        sprintf "*(%s) <- %s" (prettyPrint e) (prettyPrint v)
    | NewDelegate(ty, e) ->
        sprintf "delegate<%s>(%s)" (prettyTy ty) (prettyPrint e)
    | ObjectExpr(baseTy, baseCall, overrides) ->
        let ovStrs = overrides |> List.map (fun (n, ps, b) ->
            let psStr = ps |> List.map (fun (p, t) -> sprintf "%s: %s" p (prettyTy t)) |> String.concat ", "
            sprintf "  override %s(%s) =\n    %s" n psStr (indent (indent (prettyPrint b))))
        sprintf "{ new %s(%s) with\n%s }" (prettyTy baseTy) (prettyPrint baseCall) (String.concat "\n" ovStrs)
    | MakeClosure(name, env) ->
        sprintf "mkclosure %s(%s)" name (env |> List.map prettyPrint |> String.concat ", ")
    | ClosureCall(closure, args) ->
        sprintf "closurecall(%s)(%s)" (prettyPrint closure) (args |> List.map prettyPrint |> String.concat ", ")
    | EnvGet i ->
        sprintf "env[%d]" i
    | AllocBox initial ->
        sprintf "allocbox(%s)" (prettyPrint initial)
    | LoadBox e ->
        sprintf "loadbox(%s)" (prettyPrint e)
    | StoreBox(e, v) ->
        sprintf "storebox(%s, %s)" (prettyPrint e) (prettyPrint v)
    | LetType(name, layout, body) ->
        sprintf "%s\nin\n%s" (prettyPrintLayout name layout) (prettyPrint body)
