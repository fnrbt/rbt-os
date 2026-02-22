/// Flatten Module/Decl structure into a single Expr
/// TypeDecl becomes LetType, ModuleDecl is inlined, LetDecl/DoDecl become Let/Seq
module Fsc.Flatten

open Fsc.Types
open Fsc.IR

/// Wrap params around a body as nested Lambdas
let private wrapLambdas (parms: (string * Ty) list) (body: Expr) : Expr =
    List.foldBack (fun (p, ty) acc -> Lambda(p, ty, acc)) parms body

/// Build the function type from params and return type
let private funType (parms: (string * Ty) list) (returnTy: Ty) : Ty =
    List.foldBack (fun (_, paramTy) acc -> TFun(paramTy, acc)) parms returnTy

/// Check if an IR expression contains a Call to the given function name
/// Used to detect self-recursive functions
let rec private containsCallTo (name: string) (expr: Expr) : bool =
    match expr with
    | Call(_, n, _, _, _) when n = name -> true
    | _ ->
        let children =
            match expr with
            | Lit _ | Var _ | Null _ | Continue _ | Rethrow | DefaultValue _ -> []
            | Let(_, _, v, b) -> [v; b]
            | LetRec(bindings, body) ->
                body :: (bindings |> List.map (fun (_, _, _, b) -> b))
            | Set(_, v) -> [v]
            | Lambda(_, _, b) -> [b]
            | Seq(a, b) -> [a; b]
            | If(c, t, e) -> [c; t; e]
            | Block b | Loop b -> [b]
            | Break(_, vs) | Return vs -> vs
            | Op(_, args) | Builtin(_, args) -> args
            | Call(target, _, _, _, args) ->
                (target |> Option.toList) @ args
            | Apply(f, arg) -> [f; arg]
            | Tuple es | NewArray(_, es) | Union(_, _, _, es) | NewObj(_, es) -> es
            | TupleGet(e, _) | UnionTag e | UnionField(e, _, _) | UnionTest(e, _)
            | RecordGet(e, _) | Throw e | AddressOf e | TypeTest(e, _)
            | Upcast(e, _) | Downcast(e, _) | NewDelegate(_, e) -> [e]
            | Record(_, fs) -> fs |> List.map snd
            | RecordSet(e, _, v) | ArrayGet(e, v) | AddressSet(e, v) -> [e; v]
            | ArraySet(a, i, v) -> [a; i; v]
            | Try(body, catch, fb) ->
                body :: (catch |> Option.map (fun (_, _, b) -> b) |> Option.toList)
                     @ (fb |> Option.toList)
            | ILFieldGet(e, _, _) -> e |> Option.toList
            | ILFieldSet(e, _, _, v) -> (e |> Option.toList) @ [v]
            | ObjectExpr(_, bc, ovs) -> bc :: (ovs |> List.map (fun (_, _, b) -> b))
            | LetType(_, _, b) -> [b]
        children |> List.exists (containsCallTo name)

/// Flatten a list of Decls into a single Expr
let rec flatten (decls: Decl list) : Expr =
    match decls with
    | [] -> Lit LUnit
    | [decl] -> flattenOne decl (Lit LUnit)
    | decl :: rest -> flattenOne decl (flatten rest)

and private flattenOne (decl: Decl) (rest: Expr) : Expr =
    match decl with
    | LetDecl(name, parms, returnTy, body) ->
        if not parms.IsEmpty then
            // Top-level function: use LetRec so it stays as a direct function
            // in the function table (not converted to closure).
            // Top-level functions never capture outer variables.
            LetRec([(name, parms, returnTy, body)], rest)
        else
            Let(name, returnTy, body, rest)

    | LetRecDecl bindings ->
        LetRec(bindings, rest)

    | DoDecl expr ->
        match rest with
        | Lit LUnit -> expr
        | _ -> Seq(expr, rest)

    | TypeDecl(name, td) ->
        LetType(name, td, rest)

    | ModuleDecl(_name, innerDecls) ->
        let inner = flatten innerDecls
        match rest with
        | Lit LUnit -> inner
        | _ -> Seq(inner, rest)

/// Flatten a Module into a single Expr
let flattenModule (m: Module) : Expr =
    flatten m.Decls
