/// Lower data representation: named fields → indexed fields, unified Alloc/Field/Tag
/// IR.Expr → LIR.Expr
module Fsc.LowerData

open Fsc.Types
module H = Fsc.IR
module L = Fsc.LIR

// ============================================================================
// Type environment: maps type names to their layout + field name→index mappings
// ============================================================================

type FieldMap = {
    /// For records: field name → index
    RecordFields: Map<string, int>
    /// For unions: (caseIndex, fieldName) → fieldIndex
    UnionFields: Map<(int * string), int>
}

type TypeEnv = {
    Layouts: Map<string, L.Layout>
    Fields: Map<string, FieldMap>
}

let emptyEnv : TypeEnv = { Layouts = Map.empty; Fields = Map.empty }

// ============================================================================
// TypeDef → Layout conversion
// ============================================================================

let private resolveValType (ty: Ty) : L.ValType =
    match ty with
    | TInt w -> L.TInt w
    | TFloat -> L.TFloat
    | TBool -> L.TBool
    | TString -> L.TString
    | TUnit -> L.TUnit
    | TChar -> L.TInt W16
    | TNamed n -> L.TRef n
    | TObject -> L.TRef "obj"
    | TArray _ -> L.TRef "array"
    | TFun _ -> L.TRef "func"
    | TTuple _ -> L.TRef "tuple"
    | TGeneric n -> L.TRef n
    | TByRef _ -> L.TRef "byref"
    | TUnknown -> L.TRef "?"

let private lowerTypeDef (name: string) (td: H.TypeDef) : L.Layout * FieldMap =
    match td with
    | H.RecordDef fields ->
        let valTypes = fields |> List.map (fun f -> resolveValType f.Ty)
        let fieldMap = fields |> List.mapi (fun i f -> f.Name, i) |> Map.ofList
        L.Product valTypes, { RecordFields = fieldMap; UnionFields = Map.empty }

    | H.UnionDef cases ->
        let caseLists = cases |> List.map (fun (_caseName, fields) ->
            fields |> List.map (fun f -> resolveValType f.Ty))
        let unionFields =
            cases |> List.mapi (fun ci (_caseName, fields) ->
                fields |> List.mapi (fun fi f -> (ci, f.Name), fi))
            |> List.collect id |> Map.ofList
        L.Tagged caseLists, { RecordFields = Map.empty; UnionFields = unionFields }

    | H.EnumDef _ ->
        L.Enum(L.TInt W32), { RecordFields = Map.empty; UnionFields = Map.empty }

    | H.AbbrevDef target ->
        L.Product [resolveValType target], { RecordFields = Map.empty; UnionFields = Map.empty }

    | H.StructDef _ ->
        // Struct records are not heap-allocated; field access is via ptr_read/ptr_write builtins
        L.Product [], { RecordFields = Map.empty; UnionFields = Map.empty }

    | H.ClassDef _ ->
        // Classes stay as opaque references for now
        L.Product [], { RecordFields = Map.empty; UnionFields = Map.empty }

// ============================================================================
// Literal conversion
// ============================================================================

let private lowerLit (lit: H.Literal) : L.Literal =
    match lit with
    | H.LInt n -> L.LInt n
    | H.LFloat f -> L.LFloat f
    | H.LBool b -> L.LBool b
    | H.LString s -> L.LString s
    | H.LUnit -> L.LUnit
    | H.LChar c -> L.LChar c

// ============================================================================
// Expression lowering
// ============================================================================

let rec lower (env: TypeEnv) (expr: H.Expr) : L.Expr =
    match expr with
    | H.Lit lit -> L.Lit(lowerLit lit)
    | H.Var(v, ty) -> L.Var(v, ty)
    | H.Null ty -> L.Null ty

    // Binding/sequence spine: walked iteratively (see lowerSpine).
    | H.Let _ | H.LetRec _ | H.Seq _ | H.LetType _ -> lowerSpine env expr

    | H.Set(name, value) -> L.Set(name, lower env value)
    | H.Lambda(param, paramTy, body) -> L.Lambda(param, paramTy, lower env body)
    | H.If(c, t, e) -> L.If(lower env c, lower env t, lower env e)
    | H.Block body -> L.Block(lower env body)
    | H.Loop body -> L.Loop(lower env body)
    | H.Break(d, vs) -> L.Break(d, vs |> List.map (lower env))
    | H.Continue d -> L.Continue d
    | H.Return vs -> L.Return(vs |> List.map (lower env))
    | H.Op(op, args) -> L.Op(op, args |> List.map (lower env))

    | H.Call(target, name, typeArgs, returnTy, args) ->
        // FCS represents array indexing as Call to GetArray/SetArray
        match name, target, args with
        | "GetArray", None, [a; i] -> L.ArrayGet(lower env a, lower env i)
        | "SetArray", None, [a; i; v] -> L.ArraySet(lower env a, lower env i, lower env v)
        | "GetLength", None, [a] -> L.Field(lower env a, 0)  // array length is slot 0
        // Array.create / Array.zeroCreate / Array.init
        | "Create", None, [size; initVal] -> L.Builtin("array_create", [lower env size; lower env initVal])
        | "ZeroCreate", None, [size] -> L.Builtin("array_create", [lower env size; L.Lit(L.LInt 0)])
        | _ ->
            L.Call(target |> Option.map (lower env), name, typeArgs, returnTy, args |> List.map (lower env))
    | H.Apply(f, arg) -> L.Apply(lower env f, lower env arg)
    | H.Builtin(name, args) -> L.Builtin(name, args |> List.map (lower env))

    // ── Data: Tuple → Alloc product ──
    | H.Tuple elems ->
        L.Alloc("tuple", 0, elems |> List.map (lower env))
    | H.TupleGet(e, idx) ->
        L.Field(lower env e, idx)

    // ── Data: Record → Alloc product ──
    | H.Record(typeName, fields) ->
        L.Alloc(typeName, 0, fields |> List.map (fun (_, v) -> lower env v))
    | H.RecordGet(e, fieldName) ->
        let idx = resolveRecordField env e fieldName
        L.Field(lower env e, idx)
    | H.RecordSet(e, fieldName, v) ->
        let idx = resolveRecordField env e fieldName
        L.FieldSet(lower env e, idx, lower env v)

    // ── Data: Union → Alloc tagged ──
    | H.Union(typeName, _caseName, tag, fields) ->
        L.Alloc(typeName, tag, fields |> List.map (lower env))
    | H.UnionTag e ->
        L.Tag(lower env e)
    | H.UnionField(e, _caseIndex, fieldIndex) ->
        L.Field(lower env e, fieldIndex)
    | H.UnionTest(e, caseIndex) ->
        L.TagTest(lower env e, caseIndex)

    // ── Arrays ──
    | H.NewArray(elemTy, elems) -> L.NewArray(elemTy, elems |> List.map (lower env))
    | H.ArrayGet(a, i) -> L.ArrayGet(lower env a, lower env i)
    | H.ArraySet(a, i, v) -> L.ArraySet(lower env a, lower env i, lower env v)

    // ── Exceptions ──
    | H.Throw e -> L.Throw(lower env e)
    | H.Try(body, catch, fb) ->
        let catch' = catch |> Option.map (fun (v, ty, b) -> (v, ty, lower env b))
        L.Try(lower env body, catch', fb |> Option.map (lower env))
    | H.Rethrow -> L.Rethrow

    // ── Type ops ──
    | H.TypeTest(e, t) -> L.TypeTest(lower env e, t)
    | H.NewObj(t, args) -> L.NewObj(t, args |> List.map (lower env))
    | H.Upcast(e, ty) -> L.Upcast(lower env e, ty)
    | H.Downcast(e, ty) -> L.Downcast(lower env e, ty)

    // ── .NET interop ──
    | H.ILFieldGet(e, tn, fn) -> L.ILFieldGet(e |> Option.map (lower env), tn, fn)
    | H.ILFieldSet(e, tn, fn, v) -> L.ILFieldSet(e |> Option.map (lower env), tn, fn, lower env v)
    | H.DefaultValue ty -> L.DefaultValue ty
    | H.AddressOf e -> L.AddressOf(lower env e)
    | H.AddressSet(e, v) -> L.AddressSet(lower env e, lower env v)
    | H.NewDelegate(ty, e) -> L.NewDelegate(ty, lower env e)
    | H.ObjectExpr(baseTy, baseCall, overrides) ->
        let ovs = overrides |> List.map (fun (n, ps, b) -> (n, ps, lower env b))
        L.ObjectExpr(baseTy, lower env baseCall, ovs)

/// Lower a chain of Let/LetRec/Seq/LetType along the body position without
/// recursing per link: a whole program is one such chain (one link per
/// top-level declaration), deep enough to overflow the stack on the OS build.
and private lowerSpine (env: TypeEnv) (expr: H.Expr) : L.Expr =
    let frames = System.Collections.Generic.Stack<L.Expr -> L.Expr>()
    let mutable env = env
    let mutable cur = expr
    let mutable result = None
    while result.IsNone do
        match cur with
        | H.Let(name, ty, value, body) ->
            let value' = lower env value
            frames.Push(fun b -> L.Let(name, ty, value', b))
            cur <- body
        | H.LetRec(bindings, body) ->
            let lowered = bindings |> List.map (fun (n, ps, retTy, b) -> (n, ps, retTy, lower env b))
            frames.Push(fun b -> L.LetRec(lowered, b))
            cur <- body
        | H.Seq(a, b) ->
            let a' = lower env a
            frames.Push(fun b' -> L.Seq(a', b'))
            cur <- b
        // ── Type binding: register in env, emit LetType with Layout ──
        | H.LetType(name, td, body) ->
            let layout, fieldMap = lowerTypeDef name td
            env <- {
                Layouts = Map.add name layout env.Layouts
                Fields = Map.add name fieldMap env.Fields
            }
            frames.Push(fun b -> L.LetType(name, layout, b))
            cur <- body
        | _ -> result <- Some(lower env cur)
    let mutable r = result.Value
    while frames.Count > 0 do
        r <- frames.Pop() r
    r

// ============================================================================
// Field resolution helpers
// ============================================================================

/// Try to find the type name for a record expression by looking at the IR
and private inferTypeName (expr: H.Expr) : string option =
    match expr with
    | H.Var _ -> None
    | H.Record(typeName, _) -> Some typeName
    | H.Let(_, _, _, body) -> inferTypeName body
    | _ -> None

and private resolveRecordField (env: TypeEnv) (expr: H.Expr) (fieldName: string) : int =
    // Try all known types to find one with this field name
    env.Fields |> Map.tryPick (fun _typeName fm ->
        Map.tryFind fieldName fm.RecordFields)
    |> Option.defaultValue 0

// ============================================================================
// Entry point
// ============================================================================

let lowerExpr (expr: H.Expr) : L.Expr =
    lower emptyEnv expr
