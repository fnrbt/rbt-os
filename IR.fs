/// Expression-oriented IR for F# compilation
module Fsc.IR

open Fsc.Types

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
// Field / Type definitions (needed by both Expr and Decl)
// ============================================================================

type FieldDef = {
    Name: string
    Ty: Ty
    IsMutable: bool
}

type StructFieldInfo = {
    Name: string
    Offset: int
    Width: int
}

// ============================================================================
// Expressions + TypeDef + MemberDecl (mutually recursive)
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

    // ── Data constructors ──
    | Tuple of Expr list
    | TupleGet of Expr * int
    | Union of typeName:string * caseName:string * tag:int * fields:Expr list
    | UnionTag of Expr
    | UnionField of Expr * caseIndex:int * fieldIndex:int
    | UnionTest of Expr * caseIndex:int
    | Record of typeName:string * fields:(string * Expr) list
    | RecordGet of Expr * fieldName:string
    | RecordSet of Expr * fieldName:string * Expr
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

    // ── Type binding ──
    | LetType of name:string * TypeDef * body:Expr

and TypeDef =
    | UnionDef of cases:(string * FieldDef list) list
    | RecordDef of fields:FieldDef list
    | StructDef of fields:StructFieldInfo list
    | ClassDef of members:MemberDecl list
    | AbbrevDef of target:Ty
    | EnumDef of cases:(string * int64) list

and MemberDecl =
    | Method of name:string * isStatic:bool * params_:(string * Ty) list * body:Expr
    | Property of name:string * isStatic:bool * getter:Expr option * setter:Expr option
    | Constructor of params_:(string * Ty) list * body:Expr
    | AbstractSlot of name:string * paramTypes:Ty list * returnType:Ty

// ============================================================================
// Declarations (high-level, source-structure preserving)
// ============================================================================

type Decl =
    | LetDecl of name:string * params_:(string * Ty) list * returnTy:Ty * body:Expr
    | LetRecDecl of (string * (string * Ty) list * Ty * Expr) list
    | TypeDecl of name:string * TypeDef
    | ModuleDecl of name:string * Decl list
    | DoDecl of Expr

// ============================================================================
// Module (top-level)
// ============================================================================

type Module = {
    Name: string
    Decls: Decl list
}

// ============================================================================
// Helpers
// ============================================================================

let rec seqList = function
    | [] -> Lit LUnit
    | [e] -> e
    | e :: rest -> Seq(e, seqList rest)

let whileLoop cond body =
    Loop(If(cond, Seq(body, Continue 0), Break(0, [])))

// ============================================================================
// Pretty printing
// ============================================================================

let private indent s =
    s |> String.collect (fun c -> if c = '\n' then "\n  " else string c)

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
    | Tuple elems ->
        sprintf "(%s)" (elems |> List.map prettyPrint |> String.concat ", ")
    | TupleGet(e, i) ->
        sprintf "(%s).Item%d" (prettyPrint e) i
    | Union(typeName, caseName, _tag, fields) ->
        if fields.IsEmpty then sprintf "%s.%s" typeName caseName
        else sprintf "%s.%s(%s)" typeName caseName (fields |> List.map prettyPrint |> String.concat ", ")
    | UnionTag e ->
        sprintf "(%s).Tag" (prettyPrint e)
    | UnionField(e, ci, fi) ->
        sprintf "(%s).Case#%d.Field#%d" (prettyPrint e) ci fi
    | UnionTest(e, ci) ->
        sprintf "(%s).IsCase#%d" (prettyPrint e) ci
    | Record(typeName, fields) ->
        let fs = fields |> List.map (fun (n, v) -> sprintf "%s = %s" n (prettyPrint v)) |> String.concat "; "
        sprintf "{ %s with %s }" typeName fs
    | RecordGet(e, f) ->
        sprintf "(%s).%s" (prettyPrint e) f
    | RecordSet(e, f, v) ->
        sprintf "(%s).%s <- %s" (prettyPrint e) f (prettyPrint v)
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
    | LetType(name, td, body) ->
        sprintf "%s\nin\n%s" (prettyPrintDecl (TypeDecl(name, td))) (prettyPrint body)

// ============================================================================
// Pretty printing for declarations and modules
// ============================================================================

and private prettyPrintFieldDef (f: FieldDef) =
    sprintf "%s: %s" f.Name (prettyTy f.Ty)

and prettyPrintDecl (d: Decl) : string =
    match d with
    | LetDecl(name, parms, _returnTy, body) ->
        if parms.IsEmpty then
            sprintf "let %s =\n  %s" name (indent (prettyPrint body))
        else
            sprintf "let %s =\n  %s" name (indent (prettyPrint body))
    | LetRecDecl bindings ->
        let strs = bindings |> List.mapi (fun i (n, _ps, _retTy, b) ->
            let kw = if i = 0 then "let rec" else "and"
            sprintf "%s %s =\n  %s" kw n (indent (prettyPrint b)))
        String.concat "\n" strs
    | TypeDecl(name, td) ->
        match td with
        | UnionDef cases ->
            let caseStrs = cases |> List.map (fun (cn, fields) ->
                if fields.IsEmpty then sprintf "  | %s" cn
                else sprintf "  | %s of %s" cn (fields |> List.map prettyPrintFieldDef |> String.concat " * "))
            sprintf "type %s =\n%s" name (String.concat "\n" caseStrs)
        | RecordDef fields ->
            let fieldStrs = fields |> List.map (fun f ->
                let mutStr = if f.IsMutable then "mutable " else ""
                sprintf "  %s%s: %s" mutStr f.Name (prettyTy f.Ty))
            sprintf "type %s = {\n%s\n}" name (String.concat "\n" fieldStrs)
        | StructDef fields ->
            let fieldStrs = fields |> List.map (fun f ->
                sprintf "  %s: offset=%d width=%d" f.Name f.Offset f.Width)
            sprintf "[<Struct>] type %s = {\n%s\n}" name (String.concat "\n" fieldStrs)
        | ClassDef members ->
            let memberStrs = members |> List.map (fun m ->
                match m with
                | Method(n, isStatic, ps, b) ->
                    let staticStr = if isStatic then "static " else ""
                    let psStr = ps |> List.map (fun (p, t) -> sprintf "%s: %s" p (prettyTy t)) |> String.concat ", "
                    sprintf "  %smember %s(%s) =\n    %s" staticStr n psStr (indent (indent (prettyPrint b)))
                | Property(n, isStatic, _, _) ->
                    let staticStr = if isStatic then "static " else ""
                    sprintf "  %sproperty %s" staticStr n
                | Constructor(ps, b) ->
                    let psStr = ps |> List.map (fun (p, t) -> sprintf "%s: %s" p (prettyTy t)) |> String.concat ", "
                    sprintf "  new(%s) =\n    %s" psStr (indent (indent (prettyPrint b)))
                | AbstractSlot(n, pts, rt) ->
                    sprintf "  abstract %s: %s -> %s" n (pts |> List.map prettyTy |> String.concat " * ") (prettyTy rt))
            sprintf "type %s =\n%s" name (String.concat "\n" memberStrs)
        | AbbrevDef target ->
            sprintf "type %s = %s" name (prettyTy target)
        | EnumDef cases ->
            let caseStrs = cases |> List.map (fun (cn, v) -> sprintf "  | %s = %d" cn v)
            sprintf "type %s =\n%s" name (String.concat "\n" caseStrs)
    | ModuleDecl(name, decls) ->
        let declStrs = decls |> List.map prettyPrintDecl
        sprintf "module %s =\n%s" name (declStrs |> List.map (indent >> sprintf "  %s") |> String.concat "\n\n")
    | DoDecl e ->
        sprintf "do\n  %s" (indent (prettyPrint e))

let prettyPrintModule (m: Module) : string =
    let header = sprintf "=== Module: %s ===" m.Name
    let body = m.Decls |> List.map prettyPrintDecl |> String.concat "\n\n"
    sprintf "%s\n\n%s" header body

// ============================================================================
// Analysis: modified variables
// ============================================================================

let rec modifiedVars (expr: Expr) : Set<string> =
    match expr with
    | Lit _ | Var _ | Null _ | Continue _ | Rethrow | DefaultValue _ -> Set.empty
    | Let(_, _, value, body) -> Set.union (modifiedVars value) (modifiedVars body)
    | Set(name, value) -> Set.add name (modifiedVars value)
    | LetRec(bindings, body) ->
        let bindingMods = bindings |> List.map (fun (_, _, _, b) -> modifiedVars b) |> Set.unionMany
        Set.union bindingMods (modifiedVars body)
    | Lambda(_, _, body) -> modifiedVars body
    | Seq(a, b) -> Set.union (modifiedVars a) (modifiedVars b)
    | If(c, t, e) -> Set.unionMany [modifiedVars c; modifiedVars t; modifiedVars e]
    | Block body | Loop body -> modifiedVars body
    | Break(_, vs) | Return vs -> vs |> List.map modifiedVars |> Set.unionMany
    | Op(_, args) | Builtin(_, args) -> args |> List.map modifiedVars |> Set.unionMany
    | Call(target, _, _, _, args) ->
        let targetMods = target |> Option.map modifiedVars |> Option.defaultValue Set.empty
        Set.union targetMods (args |> List.map modifiedVars |> Set.unionMany)
    | Apply(f, arg) -> Set.union (modifiedVars f) (modifiedVars arg)
    | Tuple elems | NewArray(_, elems) -> elems |> List.map modifiedVars |> Set.unionMany
    | TupleGet(e, _) | UnionTag e | Throw e | AddressOf e -> modifiedVars e
    | Union(_, _, _, fields) -> fields |> List.map modifiedVars |> Set.unionMany
    | UnionField(e, _, _) | UnionTest(e, _) -> modifiedVars e
    | Record(_, fields) -> fields |> List.map (snd >> modifiedVars) |> Set.unionMany
    | RecordGet(e, _) -> modifiedVars e
    | RecordSet(e, _, v) -> Set.union (modifiedVars e) (modifiedVars v)
    | ArrayGet(a, i) -> Set.union (modifiedVars a) (modifiedVars i)
    | ArraySet(a, i, v) -> Set.unionMany [modifiedVars a; modifiedVars i; modifiedVars v]
    | Try(body, catch, finallyBody) ->
        Set.unionMany [
            modifiedVars body
            catch |> Option.map (fun (_, _, b) -> modifiedVars b) |> Option.defaultValue Set.empty
            finallyBody |> Option.map modifiedVars |> Option.defaultValue Set.empty
        ]
    | TypeTest(e, _) | Upcast(e, _) | Downcast(e, _) -> modifiedVars e
    | NewObj(_, args) -> args |> List.map modifiedVars |> Set.unionMany
    | ILFieldGet(e, _, _) -> e |> Option.map modifiedVars |> Option.defaultValue Set.empty
    | ILFieldSet(e, _, _, v) ->
        Set.union (e |> Option.map modifiedVars |> Option.defaultValue Set.empty) (modifiedVars v)
    | AddressSet(e, v) -> Set.union (modifiedVars e) (modifiedVars v)
    | NewDelegate(_, e) -> modifiedVars e
    | ObjectExpr(_, baseCall, overrides) ->
        let ovMods = overrides |> List.map (fun (_, _, b) -> modifiedVars b) |> Set.unionMany
        Set.union (modifiedVars baseCall) ovMods
    | LetType(_, _, body) -> modifiedVars body

// ============================================================================
// Analysis: free variables
// ============================================================================

let rec freeVars (expr: Expr) : Set<string> =
    match expr with
    | Lit _ | Null _ | Continue _ | Rethrow | DefaultValue _ -> Set.empty
    | Var(v, _) -> Set.singleton v
    | Let(name, _, value, body) ->
        Set.union (freeVars value) (Set.difference (freeVars body) (Set.singleton name))
    | Set(name, value) -> Set.add name (freeVars value)
    | LetRec(bindings, body) ->
        let funcNames = bindings |> List.map (fun (n, _, _, _) -> n) |> Set.ofList
        let bindingFree = bindings |> List.map (fun (_, parms, _, b) ->
            Set.difference (freeVars b) (parms |> List.map fst |> Set.ofList)) |> Set.unionMany
        Set.difference (Set.union bindingFree (freeVars body)) funcNames
    | Lambda(param, _, body) ->
        Set.difference (freeVars body) (Set.singleton param)
    | Seq(a, b) -> Set.union (freeVars a) (freeVars b)
    | If(c, t, e) -> Set.unionMany [freeVars c; freeVars t; freeVars e]
    | Block body | Loop body -> freeVars body
    | Break(_, vs) | Return vs -> vs |> List.map freeVars |> Set.unionMany
    | Op(_, args) | Builtin(_, args) -> args |> List.map freeVars |> Set.unionMany
    | Call(target, _, _, _, args) ->
        let targetFree = target |> Option.map freeVars |> Option.defaultValue Set.empty
        Set.union targetFree (args |> List.map freeVars |> Set.unionMany)
    | Apply(f, arg) -> Set.union (freeVars f) (freeVars arg)
    | Tuple elems | NewArray(_, elems) -> elems |> List.map freeVars |> Set.unionMany
    | TupleGet(e, _) | UnionTag e | Throw e | AddressOf e -> freeVars e
    | Union(_, _, _, fields) -> fields |> List.map freeVars |> Set.unionMany
    | UnionField(e, _, _) | UnionTest(e, _) -> freeVars e
    | Record(_, fields) -> fields |> List.map (snd >> freeVars) |> Set.unionMany
    | RecordGet(e, _) -> freeVars e
    | RecordSet(e, _, v) -> Set.union (freeVars e) (freeVars v)
    | ArrayGet(a, i) -> Set.union (freeVars a) (freeVars i)
    | ArraySet(a, i, v) -> Set.unionMany [freeVars a; freeVars i; freeVars v]
    | Try(body, catch, finallyBody) ->
        let bodyFree = freeVars body
        let catchFree =
            match catch with
            | Some(v, _, b) -> Set.difference (freeVars b) (Set.singleton v)
            | None -> Set.empty
        let finallyFree = finallyBody |> Option.map freeVars |> Option.defaultValue Set.empty
        Set.unionMany [bodyFree; catchFree; finallyFree]
    | TypeTest(e, _) | Upcast(e, _) | Downcast(e, _) -> freeVars e
    | NewObj(_, args) -> args |> List.map freeVars |> Set.unionMany
    | ILFieldGet(e, _, _) -> e |> Option.map freeVars |> Option.defaultValue Set.empty
    | ILFieldSet(e, _, _, v) ->
        Set.union (e |> Option.map freeVars |> Option.defaultValue Set.empty) (freeVars v)
    | AddressSet(e, v) -> Set.union (freeVars e) (freeVars v)
    | NewDelegate(_, e) -> freeVars e
    | ObjectExpr(_, baseCall, overrides) ->
        let ovFree = overrides |> List.map (fun (_, parms, b) ->
            Set.difference (freeVars b) (parms |> List.map fst |> Set.ofList)) |> Set.unionMany
        Set.union (freeVars baseCall) ovFree
    | LetType(_, _, body) -> freeVars body
