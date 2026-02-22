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

/// Flatten a list of Decls into a single Expr
let rec flatten (decls: Decl list) : Expr =
    match decls with
    | [] -> Lit LUnit
    | [decl] -> flattenOne decl (Lit LUnit)
    | decl :: rest -> flattenOne decl (flatten rest)

and private flattenOne (decl: Decl) (rest: Expr) : Expr =
    match decl with
    | LetDecl(name, parms, returnTy, body) ->
        let value = if parms.IsEmpty then body else wrapLambdas parms body
        let ty = if parms.IsEmpty then returnTy else funType parms returnTy
        Let(name, ty, value, rest)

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
