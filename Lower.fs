/// Lowering from FSharp.Compiler.Service typed AST to IR
module Fsc.Lower

open FSharp.Compiler.Symbols
open Fsc.Types
open Fsc.IR

// Module alias to avoid name conflicts with IR constructors
module P = FSharp.Compiler.Symbols.FSharpExprPatterns

// ============================================================================
// Name generation
// ============================================================================

type NameGen() =
    let mutable counter = 0
    member _.Fresh(prefix: string) =
        counter <- counter + 1
        sprintf "%s_%d" prefix counter

// ============================================================================
// Type lowering: FSharpType → Ty
// ============================================================================

/// Safe FullName that doesn't throw for built-in types like 'bool'
let private safeFullName (e: FSharpEntity) =
    match e.TryGetFullName() with
    | Some n -> n
    | None -> e.DisplayName

let rec lowerType (t: FSharpType) : Ty =
    if t.IsAbbreviation then
        lowerType t.AbbreviatedType
    elif t.IsFunctionType then
        let args = t.GenericArguments |> Seq.toList
        match args with
        | [a; r] -> TFun(lowerType a, lowerType r)
        | _ -> TUnknown
    elif t.IsTupleType then
        TTuple(t.GenericArguments |> Seq.map lowerType |> Seq.toList)
    elif t.HasTypeDefinition then
        let td = t.TypeDefinition
        if td.IsArrayType then
            match t.GenericArguments |> Seq.toList with
            | [elemTy] -> TArray(lowerType elemTy)
            | _ -> TArray TUnknown
        else
        match safeFullName td with
        | "System.Int32" -> TInt W32
        | "System.Int64" -> TInt W64
        | "System.Int16" -> TInt W16
        | "System.Byte" | "System.SByte" -> TInt W8
        | "System.UInt32" -> TInt W32
        | "System.UInt64" -> TInt W64
        | "System.UInt16" -> TInt W16
        | "System.Double" | "System.Single" -> TFloat
        | "System.Boolean" -> TBool
        | "System.String" -> TString
        | "Microsoft.FSharp.Core.Unit" -> TUnit
        | "System.Char" -> TChar
        | "System.Object" -> TObject
        | _ -> TNamed(td.DisplayName)
    elif t.IsGenericParameter then
        TGeneric(t.GenericParameter.Name)
    else
        TUnknown

// ============================================================================
// Helpers
// ============================================================================

let private getTypeName (t: FSharpType) =
    if t.HasTypeDefinition then t.TypeDefinition.DisplayName
    else t.Format(FSharpDisplayContext.Empty)

let private getFullTypeName (t: FSharpType) =
    if t.HasTypeDefinition then
        match t.TypeDefinition.TryGetFullName() with
        | Some n -> n
        | None -> t.TypeDefinition.DisplayName
    else t.Format(FSharpDisplayContext.Empty)

let private memberName (v: FSharpMemberOrFunctionOrValue) =
    v.CompiledName

/// Get the tag (index) of a union case by finding it in its declaring type
let private unionCaseTag (uc: FSharpUnionCase) =
    try
        let parentCases = uc.ReturnType.TypeDefinition.UnionCases
        parentCases |> Seq.findIndex (fun c -> c.Name = uc.Name)
    with :? System.Collections.Generic.KeyNotFoundException ->
        // FSharp.Core types (Option, Result, List, etc.) — use well-known tags
        match uc.Name with
        | "None" -> 0 | "Some" -> 1          // Option<T>
        | "Ok" -> 0 | "Error" -> 1           // Result<T,E>
        | "Empty" | "op_Nil" -> 0 | "op_ColonColon" | "Cons" -> 1 // List<T>: [] = 0, (::) = 1
        | _ -> failwithf "Unknown built-in union case: %s" uc.Name

// ============================================================================
// Operator recognition
// ============================================================================

let private isFloatType (ty: FSharpType) =
    ty.HasTypeDefinition &&
    (let fn = safeFullName ty.TypeDefinition
     fn = "System.Double" || fn = "System.Single" || fn = "float" || fn = "float32")

let private isStringType (ty: FSharpType) =
    ty.HasTypeDefinition &&
    (let fn = safeFullName ty.TypeDefinition
     fn = "System.String" || fn = "string")

let private isIntType (ty: FSharpType) =
    ty.HasTypeDefinition &&
    (let fn = safeFullName ty.TypeDefinition
     fn = "System.Int32" || fn = "System.Int64" || fn = "System.Int16" || fn = "System.Byte" ||
     fn = "System.UInt32" || fn = "System.UInt64" || fn = "System.UInt16" || fn = "System.SByte" ||
     fn = "int" || fn = "int64" || fn = "int16" || fn = "byte" ||
     fn = "uint32" || fn = "uint64" || fn = "uint16" || fn = "sbyte")

let private widthOf (ty: FSharpType) =
    if ty.HasTypeDefinition then
        match safeFullName ty.TypeDefinition with
        | "System.Byte" | "System.SByte" | "byte" | "sbyte" -> W8
        | "System.Int16" | "System.UInt16" | "int16" | "uint16" -> W16
        | "System.Int32" | "System.UInt32" | "int" | "uint32" -> W32
        | "System.Int64" | "System.UInt64" | "int64" | "uint64" -> W64
        | _ -> W32
    else W32

let private tryLowerOperator (v: FSharpMemberOrFunctionOrValue) (args: Expr list) : Expr option =
    let name = v.CompiledName
    let retType = v.ReturnParameter.Type

    // For arithmetic, check return type first, fall back to first arg type
    let firstArgType () =
        if v.CurriedParameterGroups.Count > 0 && v.CurriedParameterGroups.[0].Count > 0 then
            Some (v.CurriedParameterGroups.[0].[0].Type)
        else None

    let isFloat =
        isFloatType retType ||
        (match firstArgType() with Some t -> isFloatType t | None -> false)
    let isInt =
        isIntType retType ||
        (match firstArgType() with Some t -> isIntType t | None -> false)
    let width () =
        if isIntType retType then widthOf retType
        else match firstArgType() with Some t when isIntType t -> widthOf t | _ -> W32

    let argIsFloat () =
        match firstArgType() with Some t -> isFloatType t | None -> false

    let argWidth () =
        match firstArgType() with Some t when isIntType t -> widthOf t | _ -> W32

    match name, args with
    | "op_Addition", [a; b] ->
        if isFloat then Some(Op(FAdd, [a; b]))
        elif isInt then Some(Op(IAdd(width()), [a; b]))
        else None
    | "op_Subtraction", [a; b] ->
        if isFloat then Some(Op(FSub, [a; b]))
        elif isInt then Some(Op(ISub(width()), [a; b]))
        else None
    | "op_Multiply", [a; b] ->
        if isFloat then Some(Op(FMul, [a; b]))
        elif isInt then Some(Op(IMul(width()), [a; b]))
        else None
    | "op_Division", [a; b] ->
        if isFloat then Some(Op(FDiv, [a; b]))
        elif isInt then Some(Op(IDiv(width()), [a; b]))
        else None
    | "op_Modulus", [a; b] ->
        if isFloat then Some(Op(FRem, [a; b]))
        elif isInt then Some(Op(IRem(width()), [a; b]))
        else None
    | "op_UnaryNegation", [a] ->
        if isFloat then Some(Op(FNeg, [a]))
        elif isInt then Some(Op(INeg(width()), [a]))
        else None
    | "op_BitwiseAnd", [a; b] -> Some(Op(IAnd(width()), [a; b]))
    | "op_BitwiseOr", [a; b] -> Some(Op(IOr(width()), [a; b]))
    | "op_ExclusiveOr", [a; b] -> Some(Op(IXor(width()), [a; b]))
    | "op_LeftShift", [a; b] -> Some(Op(IShl(width()), [a; b]))
    | "op_RightShift", [a; b] -> Some(Op(IShr(width()), [a; b]))
    | "op_LogicalNot", [a] -> Some(Op(INot(width()), [a]))
    | "op_Equality", [a; b] ->
        if argIsFloat() then Some(Op(FCmp Eq, [a; b]))
        else Some(Op(ICmp(argWidth(), Eq), [a; b]))
    | "op_Inequality", [a; b] ->
        if argIsFloat() then Some(Op(FCmp Ne, [a; b]))
        else Some(Op(ICmp(argWidth(), Ne), [a; b]))
    | "op_LessThan", [a; b] ->
        if argIsFloat() then Some(Op(FCmp Lt, [a; b]))
        else Some(Op(ICmp(argWidth(), Lt), [a; b]))
    | "op_LessThanOrEqual", [a; b] ->
        if argIsFloat() then Some(Op(FCmp Le, [a; b]))
        else Some(Op(ICmp(argWidth(), Le), [a; b]))
    | "op_GreaterThan", [a; b] ->
        if argIsFloat() then Some(Op(FCmp Gt, [a; b]))
        else Some(Op(ICmp(argWidth(), Gt), [a; b]))
    | "op_GreaterThanOrEqual", [a; b] ->
        if argIsFloat() then Some(Op(FCmp Ge, [a; b]))
        else Some(Op(ICmp(argWidth(), Ge), [a; b]))
    | "op_BooleanAnd", [a; b] -> Some(If(a, b, Lit(LBool false)))
    | "op_BooleanOr", [a; b] -> Some(If(a, Lit(LBool true), b))
    | "not", [a] | "Not", [a] -> Some(If(a, Lit(LBool false), Lit(LBool true)))
    | "ignore", [_] | "Ignore", [_] -> Some(Lit(LUnit))
    | ("Abs" | "abs"), [a] ->
        if isInt then Some(If(Op(ICmp(width(), Lt), [a; Lit(LInt 0L)]), Op(INeg(width()), [a]), a))
        else None
    | ("Min" | "min"), [a; b] ->
        if isFloat then Some(If(Op(FCmp Lt, [a; b]), a, b))
        elif isInt then Some(If(Op(ICmp(width(), Lt), [a; b]), a, b))
        else None
    | ("Max" | "max"), [a; b] ->
        if isFloat then Some(If(Op(FCmp Gt, [a; b]), a, b))
        elif isInt then Some(If(Op(ICmp(width(), Gt), [a; b]), a, b))
        else None
    // Type conversion functions
    | ("ToInt" | "ToInt32"), [a] ->
        if argIsFloat() then Some(Builtin("float_to_int", [a]))
        else Some a  // int-to-int is identity (or truncation, but close enough)
    | ("ToInt16" | "ToUInt16" | "ToInt64" | "ToUInt32" | "ToUInt64" | "ToByte" | "ToSByte"), [a] ->
        if argIsFloat() then Some(Builtin("float_to_int", [a]))
        else Some a
    | ("ToDouble" | "ToFloat"), [a] ->
        if isInt then Some(Builtin("int_to_float", [a]))
        elif argIsFloat() then Some a  // float-to-float identity
        else Some(Builtin("int_to_float", [a]))  // assume int
    | ("ToSingle" | "ToFloat32"), [a] ->
        if isInt then Some(Builtin("int_to_float", [a]))
        elif argIsFloat() then Some a
        else Some(Builtin("int_to_float", [a]))
    | "ToChar", [a] -> Some a  // int-to-char is identity at runtime
    | ("Fst" | "fst"), [a] -> Some(TupleGet(a, 0))
    | ("Snd" | "snd"), [a] -> Some(TupleGet(a, 1))
    | ("FailWith" | "failwith"), [msg] -> Some(Throw(msg))
    | ("InvalidOp" | "invalidOp"), [msg] -> Some(Throw(msg))
    | ("InvalidArg" | "invalidArg"), [_paramName; msg] -> Some(Throw(msg))
    | ("DefaultOf" | "Unchecked.DefaultOf"), _ -> Some(Lit(LInt 0L))
    | "Reraise", _ -> Some(Throw(Lit(LInt 0L)))
    // List constructors (FCS sometimes represents list literals as op calls)
    | "op_ColonColon", [h; t] -> Some(Union("FSharpList", "Cons", 1, [h; t]))
    | ("op_Nil" | "Empty"), [] -> Some(Union("FSharpList", "Empty", 0, []))
    // Ref cells
    | "Ref", [a] -> Some(Record("FSharpRef", [("contents", a)]))
    | ("op_Dereference" | "Dereference"), [a] -> Some(RecordGet(a, "contents"))
    | ("op_ColonEquals" | "ColonEquals"), [a; b] -> Some(RecordSet(a, "contents", b))
    | ("ToString" | "string"), [a] ->
        let argIsStr = match firstArgType() with Some t -> isStringType t | None -> false
        if argIsStr then Some a
        else Some(Builtin("int_to_str", [a]))
    // Seq/list operations for list comprehensions
    | "op_Range", [a; b] ->
        // [a..b] → build list from a to b by iterating backwards from b to a, consing
        let r = "__rng_r"
        let i = "__rng_i"
        Some(
            Let(r, TUnknown, Union("list", "Empty", 0, []),
                Let(i, TInt W32, b,
                    Seq(
                        whileLoop
                            (Op(ICmp(W32, Ge), [Var(i, TInt W32); a]))
                            (Seq(
                                Set(r, Union("list", "Cons", 1, [Var(i, TInt W32); Var(r, TUnknown)])),
                                Set(i, Op(ISub W32, [Var(i, TInt W32); Lit(LInt 1L)])))),
                        Var(r, TUnknown)))))
    | "CreateSequence", [a] -> Some a  // identity — already a list
    | ("ToList" | "Operators.ToList"), [a] -> Some a  // identity
    | "Delay", [f] -> Some(Apply(f, Lit LUnit))  // call the thunk
    | "Map", [f; xs] when (v.DeclaringEntity |> Option.map (fun e -> e.CompiledName) |> Option.defaultValue "") <> "ArrayModule" ->
        // Tail-recursive list map: accumulate reversed, then reverse
        let goN = "__map_fn"
        let fN = goN + "_f"
        let accN = goN + "_acc"
        let lN = goN + "_xs"
        let hdN = "__map_h"
        let tlN = "__map_t"
        let nhN = "__map_nh"
        let revN = "__map_rev"
        let rlN = "__map_rl"
        let racc = "__map_racc"
        let rhdN = "__map_rhd"
        let rtlN = "__map_rtl"
        let emptyList = Union("FSharpList", "Empty", 0, [])
        let consExpr hd tl = Union("FSharpList", "Cons", 1, [hd; tl])
        // Inline reverse function
        let revBody =
            If(UnionTest(Var(rlN, TUnknown), 0),
                Var(racc, TUnknown),
                Let(rhdN, TUnknown, UnionField(Var(rlN, TUnknown), 1, 0),
                Let(rtlN, TUnknown, UnionField(Var(rlN, TUnknown), 1, 1),
                    Call(None, revN, [], TUnknown,
                        [Var(rtlN, TUnknown); consExpr (Var(rhdN, TUnknown)) (Var(racc, TUnknown))]))))
        let revCall lst = LetRec([(revN, [(rlN, TUnknown); (racc, TUnknown)], TUnknown, revBody)],
                                 Call(None, revN, [], TUnknown, [lst; emptyList]))
        let goBody =
            If(UnionTest(Var(lN, TUnknown), 0),
                revCall (Var(accN, TUnknown)),
                Let(hdN, TUnknown, UnionField(Var(lN, TUnknown), 1, 0),
                Let(tlN, TUnknown, UnionField(Var(lN, TUnknown), 1, 1),
                Let(nhN, TUnknown, Apply(Var(fN, TUnknown), Var(hdN, TUnknown)),
                    Call(None, goN, [], TUnknown,
                        [Var(fN, TUnknown); consExpr (Var(nhN, TUnknown)) (Var(accN, TUnknown)); Var(tlN, TUnknown)])))))
        Some(LetRec([(goN, [(fN, TUnknown); (accN, TUnknown); (lN, TUnknown)], TUnknown, goBody)],
                    Call(None, goN, [], TUnknown, [f; emptyList; xs])))
    | _ -> None

// ============================================================================
// Expression lowering
// ============================================================================

let rec lowerExpr (gen: NameGen) (expr: FSharpExpr) : Expr =
    match expr with
    | P.DebugPoint(_, inner) ->
        lowerExpr gen inner

    | P.Const(value, ty) ->
        lowerConst value ty

    | P.Value v ->
        Var(memberName v, lowerType v.FullType)

    | P.ThisValue ty ->
        Var("this", lowerType ty)

    | P.BaseValue ty ->
        Var("base", lowerType ty)

    | P.Let((v, rhs, _dbg), body) ->
        // Detect for-in-list pattern: let enumerator = xs.GetEnumerator() in try { while enumerator.MoveNext() do let v = enumerator.get_Current() in body } finally { ... }
        match tryMatchForInList gen v rhs body with
        | Some result -> result
        | None ->
        Let(memberName v, lowerType v.FullType, lowerExpr gen rhs, lowerExpr gen body)

    | P.LetRec(bindings, body) ->
        let lowered = bindings |> List.map (fun (v, rhs, _dbg) ->
            let name = memberName v
            let parms, innerBody = extractLambdaParams rhs
            let typedParms = parms |> List.map (fun (n, t) -> (n, lowerType t))
            let retTy = lowerType innerBody.Type
            (name, typedParms, retTy, lowerExpr gen innerBody))
        LetRec(lowered, lowerExpr gen body)

    | P.Lambda(v, body) ->
        Lambda(memberName v, lowerType v.FullType, lowerExpr gen body)

    | P.ValueSet(v, value) ->
        Set(memberName v, lowerExpr gen value)

    | P.Application(f, _tyArgs, args) ->
        let fExpr = lowerExpr gen f
        args |> List.fold (fun acc arg -> Apply(acc, lowerExpr gen arg)) fExpr

    | P.Call(objOpt, m, _tyArgs1, tyArgs2, args) ->
        let returnTy = lowerType expr.Type
        lowerCall gen objOpt m tyArgs2 args returnTy

    | P.IfThenElse(cond, thn, els) ->
        If(lowerExpr gen cond, lowerExpr gen thn, lowerExpr gen els)

    | P.Sequential(a, b) ->
        Seq(lowerExpr gen a, lowerExpr gen b)

    | P.WhileLoop(cond, body, _dbg) ->
        whileLoop (lowerExpr gen cond) (lowerExpr gen body)

    | P.FastIntegerForLoop(lo, hi, body, isUp, _dbg, _dbg2) ->
        lowerForLoop gen lo hi body isUp

    | P.DecisionTree(decisionExpr, targets) ->
        lowerDecisionTree gen decisionExpr targets

    | P.DecisionTreeSuccess(idx, boundValues) ->
        Builtin("DecisionTreeSuccess", Lit(LInt(int64 idx)) :: (boundValues |> List.map (lowerExpr gen)))

    | P.NewUnionCase(ty, case, fields) ->
        let typeName = getTypeName ty
        let tag = unionCaseTag case
        Union(typeName, case.Name, tag, fields |> List.map (lowerExpr gen))

    | P.UnionCaseTest(expr, _ty, case) ->
        UnionTest(lowerExpr gen expr, unionCaseTag case)

    | P.UnionCaseGet(expr, _ty, case, field) ->
        let fieldIdx = case.Fields |> Seq.findIndex (fun f -> f.Name = field.Name)
        UnionField(lowerExpr gen expr, unionCaseTag case, fieldIdx)

    | P.UnionCaseTag(expr, _ty) ->
        UnionTag(lowerExpr gen expr)

    | P.NewRecord(ty, fields) ->
        let typeName = getTypeName ty
        let fieldNames =
            if ty.HasTypeDefinition then
                ty.TypeDefinition.FSharpFields |> Seq.map (fun f -> f.Name) |> Seq.toList
            else
                fields |> List.mapi (fun i _ -> sprintf "Field%d" i)
        Record(typeName, List.zip fieldNames (fields |> List.map (lowerExpr gen)))

    | P.FSharpFieldGet(Some expr, _ty, field) ->
        RecordGet(lowerExpr gen expr, field.Name)

    | P.FSharpFieldGet(None, _ty, field) ->
        Var(field.Name, lowerType field.FieldType)

    | P.FSharpFieldSet(Some expr, _ty, field, value) ->
        RecordSet(lowerExpr gen expr, field.Name, lowerExpr gen value)

    | P.FSharpFieldSet(None, _ty, field, value) ->
        Set(field.Name, lowerExpr gen value)

    | P.NewTuple(_ty, elems) ->
        Tuple(elems |> List.map (lowerExpr gen))

    | P.TupleGet(_ty, idx, expr) ->
        TupleGet(lowerExpr gen expr, idx)

    | P.TryWith(body, _v1, _filterExpr, v2, catchBody, _dbg1, _dbg2) ->
        Try(lowerExpr gen body, Some(memberName v2, lowerType v2.FullType, lowerExpr gen catchBody), None)

    | P.TryFinally(body, finallyBody, _dbg1, _dbg2) ->
        match body with
        | P.TryWith(innerBody, _, _, v2, catchBody, _, _) ->
            Try(lowerExpr gen innerBody, Some(memberName v2, lowerType v2.FullType, lowerExpr gen catchBody), Some(lowerExpr gen finallyBody))
        | _ ->
            Try(lowerExpr gen body, None, Some(lowerExpr gen finallyBody))

    | P.TypeTest(ty, expr) ->
        TypeTest(lowerExpr gen expr, lowerType ty)

    | P.Coerce(targetTy, expr) ->
        Upcast(lowerExpr gen expr, lowerType targetTy)

    | P.TypeLambda(_tyParams, body) ->
        lowerExpr gen body

    | P.NewObject(ctor, _tyArgs, args) ->
        let ty =
            match ctor.DeclaringEntity with
            | Some e -> TNamed(safeFullName e)
            | None -> TUnknown
        NewObj(ty, args |> List.map (lowerExpr gen))

    | P.NewArray(elemTy, elems) ->
        NewArray(lowerType elemTy, elems |> List.map (lowerExpr gen))

    | P.NewDelegate(ty, delegateBody) ->
        NewDelegate(lowerType ty, lowerExpr gen delegateBody)

    | P.ObjectExpr(ty, baseCall, overrides, ifaces) ->
        let baseTy = lowerType ty
        let baseCallExpr = lowerExpr gen baseCall
        let lowerOverride (ov: FSharpObjectExprOverride) =
            let name = ov.Signature.Name
            let parms = ov.CurriedParameterGroups |> List.collect (fun group ->
                group |> List.map (fun p -> memberName p, lowerType p.FullType))
            let body = lowerExpr gen ov.Body
            (name, parms, body)
        let allOverrides =
            (overrides |> List.map lowerOverride) @
            (ifaces |> List.collect (fun (_, ovs) -> ovs |> List.map lowerOverride))
        ObjectExpr(baseTy, baseCallExpr, allOverrides)

    | P.Quote _e ->
        Builtin("Unsupported:Quote", [])

    | P.ILAsm(_code, _tyArgs, args) ->
        Builtin("ILAsm", args |> List.map (lowerExpr gen))

    | P.ILFieldGet(objOpt, declTy, fieldName) ->
        ILFieldGet(objOpt |> Option.map (lowerExpr gen), getTypeName declTy, fieldName)

    | P.ILFieldSet(objOpt, declTy, fieldName, value) ->
        ILFieldSet(objOpt |> Option.map (lowerExpr gen), getTypeName declTy, fieldName, lowerExpr gen value)

    | P.DefaultValue ty ->
        DefaultValue(lowerType ty)

    | P.AddressOf expr ->
        AddressOf(lowerExpr gen expr)

    | P.AddressSet(expr, value) ->
        AddressSet(lowerExpr gen expr, lowerExpr gen value)

    | P.UnionCaseSet(expr, _ty, _case, _field, value) ->
        Builtin("UnionCaseSet", [lowerExpr gen expr; lowerExpr gen value])

    | P.TraitCall(_tys, _name, _memberFlags, _argTys, _retTy, args) ->
        Builtin("TraitCall", args |> List.map (lowerExpr gen))

    | _ ->
        Builtin("Unsupported:Unknown", [])

// ============================================================================
// Const lowering
// ============================================================================

and private lowerConst (value: obj) (ty: FSharpType) : Expr =
    match value with
    | :? int as i -> Lit(LInt(int64 i))
    | :? int64 as i -> Lit(LInt i)
    | :? int16 as i -> Lit(LInt(int64 i))
    | :? sbyte as i -> Lit(LInt(int64 i))
    | :? uint32 as i -> Lit(LInt(int64 i))
    | :? uint64 as i -> Lit(LInt(int64 i))
    | :? uint16 as i -> Lit(LInt(int64 i))
    | :? byte as i -> Lit(LInt(int64 i))
    | :? float as f -> Lit(LFloat f)
    | :? float32 as f -> Lit(LFloat(float f))
    | :? bool as b -> Lit(LBool b)
    | :? string as s -> Lit(LString s)
    | :? char as c -> Lit(LChar c)
    | null ->
        let loweredTy = lowerType ty
        if loweredTy = TUnit then Lit LUnit
        else Null(loweredTy)
    | _ -> Lit LUnit

// ============================================================================
// Call lowering
// ============================================================================

and private lowerCall (gen: NameGen) (objOpt: FSharpExpr option) (m: FSharpMemberOrFunctionOrValue) (tyArgs: FSharpType list) (args: FSharpExpr list) (returnTy: Ty) : Expr =
    // Special zero-arg operators
    match m.CompiledName with
    | "DefaultOf" -> Lit(LInt 0L)
    | "Reraise" -> Throw(Lit(LInt 0L))
    | "get_Empty" | "op_Nil" ->
        // Empty list constructor
        Union("FSharpList", "Empty", 0, [])
    | "get_None" ->
        // Option.None
        Union("Option", "None", 0, [])
    | _ ->

    // Module-level value access: zero-arg call to a module value → Var
    match objOpt, args with
    | None, [] when m.IsModuleValueOrMember ->
        Var(memberName m, returnTy)
    | _ ->

    let loweredArgs = args |> List.map (lowerExpr gen)
    let name = memberName m

    match objOpt with
    | None ->
        // Try operator recognition with actual arg types (for generic operators)
        match tryLowerOperatorWithArgTypes m args loweredArgs with
        | Some e -> e
        | None ->
        match tryLowerOperator m loweredArgs with
        | Some e -> e
        | None -> lowerCallNormal gen objOpt m name loweredArgs args tyArgs returnTy
    | Some _ ->
        lowerCallNormal gen objOpt m name loweredArgs args tyArgs returnTy

/// For generic operators (op_Addition etc.), check actual argument expression types
and private tryLowerOperatorWithArgTypes (v: FSharpMemberOrFunctionOrValue) (rawArgs: FSharpExpr list) (loweredArgs: Expr list) : Expr option =
    let name = v.CompiledName
    // Only for known arithmetic/comparison operators
    let argType =
        match rawArgs with
        | arg :: _ -> Some arg.Type
        | _ -> None

    match argType with
    | Some ty when isFloatType ty ->
        match name, loweredArgs with
        | "op_Addition", [a; b] -> Some(Op(FAdd, [a; b]))
        | "op_Subtraction", [a; b] -> Some(Op(FSub, [a; b]))
        | "op_Multiply", [a; b] -> Some(Op(FMul, [a; b]))
        | "op_Division", [a; b] -> Some(Op(FDiv, [a; b]))
        | "op_Modulus", [a; b] -> Some(Op(FRem, [a; b]))
        | "op_UnaryNegation", [a] -> Some(Op(FNeg, [a]))
        | "op_Equality", [a; b] -> Some(Op(FCmp Eq, [a; b]))
        | "op_Inequality", [a; b] -> Some(Op(FCmp Ne, [a; b]))
        | "op_LessThan", [a; b] -> Some(Op(FCmp Lt, [a; b]))
        | "op_LessThanOrEqual", [a; b] -> Some(Op(FCmp Le, [a; b]))
        | "op_GreaterThan", [a; b] -> Some(Op(FCmp Gt, [a; b]))
        | "op_GreaterThanOrEqual", [a; b] -> Some(Op(FCmp Ge, [a; b]))
        | "Abs", [a] -> Some(If(Op(FCmp Lt, [a; Lit(LFloat 0.0)]), Op(FNeg, [a]), a))
        | "Min", [a; b] -> Some(If(Op(FCmp Lt, [a; b]), a, b))
        | "Max", [a; b] -> Some(If(Op(FCmp Gt, [a; b]), a, b))
        // Float-to-int conversions
        | ("ToInt" | "ToInt32" | "ToInt16" | "ToInt64" | "ToByte" | "ToSByte"
          | "ToUInt16" | "ToUInt32" | "ToUInt64"), [a] ->
            Some(Builtin("float_to_int", [a]))
        | _ -> None
    | Some ty when isStringType ty ->
        match name, loweredArgs with
        | "op_Equality", [a; b] -> Some(Builtin("string_eq", [a; b]))
        | "op_Inequality", [a; b] -> Some(If(Builtin("string_eq", [a; b]), Lit(LBool false), Lit(LBool true)))
        | "op_LessThan", [a; b] -> Some(Op(ICmp(W32, Lt), [Builtin("string_cmp", [a; b]); Lit(LInt 0L)]))
        | "op_LessThanOrEqual", [a; b] -> Some(Op(ICmp(W32, Le), [Builtin("string_cmp", [a; b]); Lit(LInt 0L)]))
        | "op_GreaterThan", [a; b] -> Some(Op(ICmp(W32, Gt), [Builtin("string_cmp", [a; b]); Lit(LInt 0L)]))
        | "op_GreaterThanOrEqual", [a; b] -> Some(Op(ICmp(W32, Ge), [Builtin("string_cmp", [a; b]); Lit(LInt 0L)]))
        | "op_Addition", [a; b] -> Some(Builtin("string_concat", [a; b]))
        | _ -> None
    | Some ty when isIntType ty ->
        let w = widthOf ty
        match name, loweredArgs with
        | "op_Addition", [a; b] -> Some(Op(IAdd w, [a; b]))
        | "op_Subtraction", [a; b] -> Some(Op(ISub w, [a; b]))
        | "op_Multiply", [a; b] -> Some(Op(IMul w, [a; b]))
        | "op_Division", [a; b] -> Some(Op(IDiv w, [a; b]))
        | "op_Modulus", [a; b] -> Some(Op(IRem w, [a; b]))
        | "op_UnaryNegation", [a] -> Some(Op(INeg w, [a]))
        | "op_BitwiseAnd", [a; b] -> Some(Op(IAnd w, [a; b]))
        | "op_BitwiseOr", [a; b] -> Some(Op(IOr w, [a; b]))
        | "op_ExclusiveOr", [a; b] -> Some(Op(IXor w, [a; b]))
        | "op_LeftShift", [a; b] -> Some(Op(IShl w, [a; b]))
        | "op_RightShift", [a; b] -> Some(Op(IShr w, [a; b]))
        | "op_LogicalNot", [a] -> Some(Op(INot w, [a]))
        | "op_Equality", [a; b] -> Some(Op(ICmp(w, Eq), [a; b]))
        | "op_Inequality", [a; b] -> Some(Op(ICmp(w, Ne), [a; b]))
        | "op_LessThan", [a; b] -> Some(Op(ICmp(w, Lt), [a; b]))
        | "op_LessThanOrEqual", [a; b] -> Some(Op(ICmp(w, Le), [a; b]))
        | "op_GreaterThan", [a; b] -> Some(Op(ICmp(w, Gt), [a; b]))
        | "op_GreaterThanOrEqual", [a; b] -> Some(Op(ICmp(w, Ge), [a; b]))
        | "Abs", [a] -> Some(If(Op(ICmp(w, Lt), [a; Lit(LInt 0L)]), Op(INeg w, [a]), a))
        | "Min", [a; b] -> Some(If(Op(ICmp(w, Lt), [a; b]), a, b))
        | "Max", [a; b] -> Some(If(Op(ICmp(w, Gt), [a; b]), a, b))
        // Int-to-float conversions
        | ("ToDouble" | "ToFloat" | "ToSingle" | "ToFloat32"), [a] ->
            Some(Builtin("int_to_float", [a]))
        | _ -> None
    | _ -> None

// ── Array comprehension desugaring ──
// Recursively unwraps ToArray(CreateSequence(Delay(fun() -> Map(f, op_Range(lo,hi))))) :> IEnumerable
and private tryDesugarArrayComp (gen: NameGen) (args: Expr list) : Expr option =
    let rec unwrap expr =
        match expr with
        | Upcast(inner, _) -> unwrap inner
        | Call(None, "CreateSequence", _, _, [inner]) -> unwrap inner
        | Call(None, "Delay", _, _, [Lambda(_, _, body)]) -> unwrap body
        | Call(None, "Map", _, _, [Lambda(iVar, iTy, body); Call(None, "op_Range", _, _, [lo; hi])]) ->
            Some(iVar, iTy, body, lo, hi)
        | _ -> None
    match args with
    | [arg] ->
        match unwrap arg with
        | Some(iVar, iTy, body, lo, hi) ->
            Some(desugarArrayComprehension gen iVar iTy body lo hi)
        | None -> None
    | _ -> None

and private desugarArrayComprehension (gen: NameGen) (iVar: string) (iTy: Ty) (body: Expr) (loExpr: Expr) (hiExpr: Expr) : Expr =
    let loV = gen.Fresh("lo")
    let hiV = gen.Fresh("hi")
    let sizeV = gen.Fresh("arrSz")
    let arrV = gen.Fresh("arr")
    let idxV = gen.Fresh("idx")
    let lo = Var(loV, TInt W32)
    let hi = Var(hiV, TInt W32)
    let idx = Var(idxV, TInt W32)
    let arr = Var(arrV, TArray(TInt W32))
    Let(loV, TInt W32, loExpr,
    Let(hiV, TInt W32, hiExpr,
    Let(sizeV, TInt W32, Op(IAdd W32, [Op(ISub W32, [hi; lo]); Lit(LInt 1L)]),
    Let(arrV, TArray(TInt W32), Builtin("array_create", [Var(sizeV, TInt W32); Lit(LInt 0L)]),
    Seq(
        Let(idxV, TInt W32, lo,
            Loop(If(Op(ICmp(W32, Le), [idx; hi]),
                seqList [
                    ArraySet(arr, Op(ISub W32, [idx; lo]), Let(iVar, iTy, idx, body))
                    Set(idxV, Op(IAdd W32, [idx; Lit(LInt 1L)]))
                    Continue 0
                ],
                Break(0, [])))),
        arr)))))

// ── Array.init desugaring ──
and private desugarArrayInit (gen: NameGen) (nExpr: Expr) (f: Expr) : Expr =
    let nV = gen.Fresh("n")
    let arrV = gen.Fresh("arr")
    let iV = gen.Fresh("i")
    let n = Var(nV, TInt W32)
    let arr = Var(arrV, TArray(TInt W32))
    let idx = Var(iV, TInt W32)
    Let(nV, TInt W32, nExpr,
    Let(arrV, TArray(TInt W32), Builtin("array_create", [n; Lit(LInt 0L)]),
    Seq(
        Let(iV, TInt W32, Lit(LInt 0L),
            Loop(If(Op(ICmp(W32, Lt), [idx; n]),
                seqList [
                    ArraySet(arr, idx, Apply(f, idx))
                    Set(iV, Op(IAdd W32, [idx; Lit(LInt 1L)]))
                    Continue 0
                ],
                Break(0, [])))),
        arr)))

// ── printfn desugaring ──
and private tryExtractFormatString (args: Expr list) : string option =
    match args with
    | [Upcast(NewObj(_, [Lit(LString fmt)]), _)] -> Some fmt
    | [NewObj(_, [Lit(LString fmt)])] -> Some fmt
    | _ -> None

and private parseFormatSegments (fmt: string) : (string option * char option) list =
    // Parse format string into segments: (literal-before, specifier-char) pairs
    // e.g. "hello %d world %s!" -> [("hello ", Some 'd'); (" world ", Some 's'); ("!", None)]
    let mutable result = []
    let mutable i = 0
    let mutable litStart = 0
    while i < fmt.Length do
        if fmt.[i] = '%' && i + 1 < fmt.Length then
            let lit = if i > litStart then Some(fmt.[litStart..i-1]) else None
            let spec = fmt.[i + 1]
            if spec = '%' then
                // %% → literal %
                let litBefore = if i > litStart then fmt.[litStart..i-1] + "%" else "%"
                litStart <- i + 2
                i <- i + 2
                // Don't add segment yet, accumulate into next literal
                result <- result  // nop, will be picked up by next segment
            else
                result <- result @ [(lit, Some spec)]
                i <- i + 2
                litStart <- i
        else
            i <- i + 1
    // Trailing literal
    if litStart < fmt.Length then
        result <- result @ [(Some(fmt.[litStart..fmt.Length-1]), None)]
    result

and private desugarPrintfn (gen: NameGen) (fmt: string) (withNewline: bool) : Expr =
    let segments = parseFormatSegments fmt
    // Collect specifiers to determine how many args we need
    let specifiers = segments |> List.choose (fun (_, spec) -> spec)
    if specifiers.IsEmpty then
        // No format specifiers — just print the literal
        let arg = gen.Fresh("_u")
        let printName = if withNewline then "print_str_ln" else "print_str"
        let printCall = Builtin(printName, [Lit(LString fmt)])
        Lambda(arg, TUnit, printCall)
    else
        // Build nested lambdas: one per specifier
        // The innermost lambda prints the last segment and returns unit
        // Work from inside out
        let argNames = specifiers |> List.map (fun _ -> gen.Fresh("printArg"))
        let argTypes = specifiers |> List.map (fun spec ->
            match spec with
            | 'd' | 'i' -> TInt W32
            | 's' -> TString
            | 'f' | 'g' | 'e' -> TFloat
            | _ -> TInt W32)

        // Build the body: sequence of print calls
        let mutable bodyParts : Expr list = []
        let mutable argIdx = 0
        for (lit, spec) in segments do
            match lit with
            | Some s when s.Length > 0 ->
                bodyParts <- bodyParts @ [Builtin("print_str", [Lit(LString s)])]
            | _ -> ()
            match spec with
            | Some 'd' | Some 'i' ->
                bodyParts <- bodyParts @ [Builtin("print_int", [Var(argNames.[argIdx], argTypes.[argIdx])])]
                argIdx <- argIdx + 1
            | Some 's' ->
                bodyParts <- bodyParts @ [Builtin("print_str", [Var(argNames.[argIdx], argTypes.[argIdx])])]
                argIdx <- argIdx + 1
            | Some 'f' | Some 'g' | Some 'e' ->
                bodyParts <- bodyParts @ [Builtin("print_float", [Var(argNames.[argIdx], argTypes.[argIdx])])]
                argIdx <- argIdx + 1
            | _ -> ()

        // Add newline at end if withNewline
        if withNewline then
            bodyParts <- bodyParts @ [Builtin("print_str", [Lit(LString "\n")])]

        // Sequence all body parts with Let _ = part in ...
        let body =
            let rec seqExprs parts =
                match parts with
                | [] -> Lit LUnit
                | [last] -> last
                | first :: rest ->
                    Let(gen.Fresh("_p"), TUnit, first, seqExprs rest)
            seqExprs bodyParts

        // Wrap in lambdas from outermost to innermost
        let rec wrapLambdas argNs argTs expr =
            match argNs, argTs with
            | [], [] -> expr
            | [n], [t] -> Lambda(n, t, expr)
            | n :: ns, t :: ts -> Lambda(n, t, wrapLambdas ns ts expr)
            | _ -> expr
        wrapLambdas argNames argTypes body

// ── sprintf desugaring ──
// sprintf "%d items: %s" → fun (arg1: int) (arg2: string) -> string_concat(string_concat(int_to_str(arg1), " items: "), arg2)
and private desugarSprintf (gen: NameGen) (fmt: string) : Expr =
    let segments = parseFormatSegments fmt
    let specifiers = segments |> List.choose (fun (_, spec) -> spec)
    if specifiers.IsEmpty then
        // No format specifiers: just return the literal string
        let arg = gen.Fresh("_u")
        Lambda(arg, TUnit, Lit(LString fmt))
    else
        let argNames = specifiers |> List.map (fun _ -> gen.Fresh("sArg"))
        let argTypes = specifiers |> List.map (fun spec ->
            match spec with
            | 'd' | 'i' -> TInt W32
            | 's' -> TString
            | 'f' | 'g' | 'e' -> TFloat
            | 'A' -> TUnknown
            | _ -> TInt W32)
        // Build the concatenation expression
        let mutable parts : Expr list = []
        let mutable argIdx = 0
        for (lit, spec) in segments do
            match lit with
            | Some s when s.Length > 0 ->
                parts <- parts @ [Lit(LString s)]
            | _ -> ()
            match spec with
            | Some 'd' | Some 'i' ->
                parts <- parts @ [Builtin("int_to_str", [Var(argNames.[argIdx], argTypes.[argIdx])])]
                argIdx <- argIdx + 1
            | Some 's' ->
                parts <- parts @ [Var(argNames.[argIdx], argTypes.[argIdx])]
                argIdx <- argIdx + 1
            | Some 'A' ->
                // For %A, just use int_to_str as fallback
                parts <- parts @ [Builtin("int_to_str", [Var(argNames.[argIdx], argTypes.[argIdx])])]
                argIdx <- argIdx + 1
            | Some _ ->
                parts <- parts @ [Builtin("int_to_str", [Var(argNames.[argIdx], argTypes.[argIdx])])]
                argIdx <- argIdx + 1
            | None -> ()
        // Build concat chain
        let body =
            match parts with
            | [] -> Lit(LString "")
            | [single] -> single
            | first :: rest ->
                rest |> List.fold (fun acc part -> Builtin("string_concat", [acc; part])) first
        // Wrap in lambdas
        let rec wrapLambdas argNs argTs expr =
            match argNs, argTs with
            | [], [] -> expr
            | [n], [t] -> Lambda(n, t, expr)
            | n :: ns, t :: ts -> Lambda(n, t, wrapLambdas ns ts expr)
            | _ -> expr
        wrapLambdas argNames argTypes body

// ── For-in-list desugaring ──
// FCS desugars `for v in xs do body` into:
//   let enumerator = (xs :> IEnumerable).GetEnumerator()
//   try { while enumerator.MoveNext() do let v = enumerator.get_Current() in body }
//   finally { if enumerator :? IDisposable then (enumerator :?> IDisposable).Dispose() }
// We detect this pattern and desugar to a simple list traversal loop.

/// Recursively strip DebugPoint wrappers from an FCS expression
and private stripDebugPoints (e: FSharpExpr) : FSharpExpr =
    match e with
    | P.DebugPoint(_, inner) -> stripDebugPoints inner
    | _ -> e

/// Try to match the for-in-list pattern and desugar it
and private tryMatchForInList (gen: NameGen) (enumVar: FSharpMemberOrFunctionOrValue) (rhs: FSharpExpr) (body: FSharpExpr) : Expr option =
    // Check if RHS is a GetEnumerator call
    let rhs' = stripDebugPoints rhs
    match rhs' with
    | P.Call(Some objExpr, m, _, _, _) when m.CompiledName = "GetEnumerator" ->
        // Extract the collection expression (unwrap Coerce/upcast if present)
        let rec unwrapCoerce e =
            match stripDebugPoints e with
            | P.Coerce(_, inner) -> unwrapCoerce inner
            | other -> other
        let collExpr = unwrapCoerce objExpr
        // Now match the body: TryFinally(WhileLoop(...), ...)
        match tryExtractForInLoop gen enumVar collExpr (stripDebugPoints body) with
        | Some result -> Some result
        | None -> None
    | _ -> None

/// Extract the loop body from the TryFinally/WhileLoop pattern
and private tryExtractForInLoop (gen: NameGen) (enumVar: FSharpMemberOrFunctionOrValue) (collExpr: FSharpExpr) (body: FSharpExpr) : Expr option =
    match body with
    | P.TryFinally(tryBody, _, _, _) ->
        tryExtractForInLoop gen enumVar collExpr (stripDebugPoints tryBody)
    | P.WhileLoop(cond, loopBody, _) ->
        // cond should be enumerator.MoveNext()
        let cond' = stripDebugPoints cond
        match cond' with
        | P.Call(Some _, m, _, _, _) when m.CompiledName = "MoveNext" ->
            // loopBody should be: let v = enumerator.get_Current() in realBody
            match extractForInBody gen enumVar collExpr (stripDebugPoints loopBody) with
            | Some result -> Some result
            | None -> None
        | _ -> None
    | _ -> None

/// Extract the loop variable and body from get_Current pattern
and private extractForInBody (gen: NameGen) (_enumVar: FSharpMemberOrFunctionOrValue) (collExpr: FSharpExpr) (body: FSharpExpr) : Expr option =
    match body with
    | P.DebugPoint(_, inner) -> extractForInBody gen _enumVar collExpr inner
    | P.Sequential(first, _rest) ->
        // Try the first part (the actual body before the unit value)
        extractForInBody gen _enumVar collExpr (stripDebugPoints first)
    | P.Let((loopVar, rhs, _), innerBody) ->
        let rhs' = stripDebugPoints rhs
        match rhs' with
        | P.Call(Some _, m, _, _, _) when m.CompiledName = "get_Current" ->
            // Found the pattern! Desugar to list traversal loop
            Some(desugarForInList gen (memberName loopVar) (lowerType loopVar.FullType) collExpr innerBody)
        | _ -> None
    | _ -> None

/// Desugar for-in-list to a while loop over the list structure
and private desugarForInList (gen: NameGen) (loopVarName: string) (loopVarTy: Ty) (collExpr: FSharpExpr) (body: FSharpExpr) : Expr =
    let curN = gen.Fresh("cur")
    let cur = Var(curN, TUnknown)
    let loweredColl = lowerExpr gen collExpr
    let loweredBody = lowerExpr gen body
    // let mutable cur = collExpr
    // while cur is Cons do
    //     let loopVar = cur.head
    //     body
    //     cur <- cur.tail
    Let(curN, TUnknown, loweredColl,
        Loop(
            If(UnionTest(cur, 0),  // if cur is Empty (tag 0)
                Break(0, []),
                Let(loopVarName, loopVarTy, UnionField(cur, 1, 0),  // head
                    Seq(loweredBody,
                        Seq(Set(curN, UnionField(cur, 1, 1)),  // cur = tail
                            Continue 0))))))

// ── List operation desugaring ──
// F# lists are DU: Empty(tag=0) | Cons(tag=1, head, tail)
// We use the "FSharpList" type name for the union.

and private desugarListAppend (gen: NameGen) (a: Expr) (b: Expr) : Expr =
    let appN = gen.Fresh("listApp")
    let aN = gen.Fresh("al")
    let bN = gen.Fresh("bl")
    let hdN = gen.Fresh("hd")
    let tlN = gen.Fresh("tl")
    LetRec(
        [(appN, [(aN, TUnknown); (bN, TUnknown)], TUnknown,
            If(UnionTest(Var(aN, TUnknown), 0),
                Var(bN, TUnknown),
                Let(hdN, TUnknown, UnionField(Var(aN, TUnknown), 1, 0),
                Let(tlN, TUnknown, UnionField(Var(aN, TUnknown), 1, 1),
                    Union("FSharpList", "Cons", 1,
                        [Var(hdN, TUnknown);
                         Call(None, appN, [], TUnknown, [Var(tlN, TUnknown); Var(bN, TUnknown)])])))))
        ],
        Call(None, appN, [], TUnknown, [a; b])
    )

and private desugarListMap (gen: NameGen) (f: Expr) (lst: Expr) : Expr =
    // Tail-recursive: accumulate reversed, then reverse at end
    // let map f lst = let rec go f acc xs = match xs with [] -> rev acc | h::t -> go f (f(h)::acc) t in go f [] lst
    let goN = gen.Fresh("__map_fn")
    let fN = gen.Fresh("__map_fn_f")
    let accN = gen.Fresh("__map_fn_acc")
    let lN = gen.Fresh("__map_fn_xs")
    let hdN = gen.Fresh("__map_h")
    let tlN = gen.Fresh("__map_t")
    let newHdN = gen.Fresh("__map_nh")
    let emptyList = Union("FSharpList", "Empty", 0, [])
    let consNewAcc = Union("FSharpList", "Cons", 1, [Var(newHdN, TUnknown); Var(accN, TUnknown)])
    let goBody =
        If(UnionTest(Var(lN, TUnknown), 0),
            desugarListRev gen (Var(accN, TUnknown)),
            Let(hdN, TUnknown, UnionField(Var(lN, TUnknown), 1, 0),
            Let(tlN, TUnknown, UnionField(Var(lN, TUnknown), 1, 1),
            Let(newHdN, TUnknown, Apply(Var(fN, TUnknown), Var(hdN, TUnknown)),
                Call(None, goN, [], TUnknown, [Var(fN, TUnknown); consNewAcc; Var(tlN, TUnknown)])))))
    LetRec(
        [(goN, [(fN, TUnknown); (accN, TUnknown); (lN, TUnknown)], TUnknown, goBody)],
        Call(None, goN, [], TUnknown, [f; emptyList; lst])
    )

and private desugarListFilter (gen: NameGen) (f: Expr) (lst: Expr) : Expr =
    // Tail-recursive: accumulate reversed, then reverse at end
    // let filter f lst = let rec go f acc xs = match xs with [] -> rev acc | h::t -> if f h then go f (h::acc) t else go f acc t in go f [] lst
    let goN = gen.Fresh("listFilter")
    let fN = gen.Fresh("ff")
    let accN = gen.Fresh("facc")
    let lN = gen.Fresh("fl")
    let hdN = gen.Fresh("hd")
    let tlN = gen.Fresh("tl")
    let emptyList = Union("FSharpList", "Empty", 0, [])
    let consHdAcc = Union("FSharpList", "Cons", 1, [Var(hdN, TUnknown); Var(accN, TUnknown)])
    let goBody =
        If(UnionTest(Var(lN, TUnknown), 0),
            desugarListRev gen (Var(accN, TUnknown)),
            Let(hdN, TUnknown, UnionField(Var(lN, TUnknown), 1, 0),
            Let(tlN, TUnknown, UnionField(Var(lN, TUnknown), 1, 1),
                If(Apply(Var(fN, TUnknown), Var(hdN, TUnknown)),
                    Call(None, goN, [], TUnknown, [Var(fN, TUnknown); consHdAcc; Var(tlN, TUnknown)]),
                    Call(None, goN, [], TUnknown, [Var(fN, TUnknown); Var(accN, TUnknown); Var(tlN, TUnknown)])))))
    LetRec(
        [(goN, [(fN, TUnknown); (accN, TUnknown); (lN, TUnknown)], TUnknown, goBody)],
        Call(None, goN, [], TUnknown, [f; emptyList; lst])
    )

and private desugarListFold (gen: NameGen) (f: Expr) (acc: Expr) (lst: Expr) : Expr =
    let foldN = gen.Fresh("listFold")
    let fN = gen.Fresh("fld_f")
    let aN = gen.Fresh("fld_a")
    let lN = gen.Fresh("fld_l")
    let hdN = gen.Fresh("hd")
    let tlN = gen.Fresh("tl")
    let newAccN = gen.Fresh("nacc")
    LetRec(
        [(foldN, [(fN, TUnknown); (aN, TUnknown); (lN, TUnknown)], TUnknown,
            If(UnionTest(Var(lN, TUnknown), 0),
                Var(aN, TUnknown),
                Let(hdN, TUnknown, UnionField(Var(lN, TUnknown), 1, 0),
                Let(tlN, TUnknown, UnionField(Var(lN, TUnknown), 1, 1),
                Let(newAccN, TUnknown, Apply(Apply(Var(fN, TUnknown), Var(aN, TUnknown)), Var(hdN, TUnknown)),
                    Call(None, foldN, [], TUnknown, [Var(fN, TUnknown); Var(newAccN, TUnknown); Var(tlN, TUnknown)])))))
        )],
        Call(None, foldN, [], TUnknown, [f; acc; lst])
    )

and private desugarListLength (gen: NameGen) (lst: Expr) : Expr =
    // Iterative: while cur is not empty, count++, cur = tail
    let countV = gen.Fresh("lc")
    let curV = gen.Fresh("lcur")
    let countR = Var(countV, TInt W32)
    let curR = Var(curV, TUnknown)
    Let(countV, TInt W32, Lit(LInt 0L),
    Let(curV, TUnknown, lst,
    Seq(
        whileLoop
            (If(UnionTest(curR, 0), Lit(LBool false), Lit(LBool true)))
            (Seq(
                Set(countV, Op(IAdd W32, [countR; Lit(LInt 1L)])),
                Set(curV, UnionField(curR, 1, 1)))),
        countR)))

and private desugarListRev (gen: NameGen) (lst: Expr) : Expr =
    let revN = gen.Fresh("listRev")
    let lN = gen.Fresh("rl")
    let accN = gen.Fresh("racc")
    let hdN = gen.Fresh("hd")
    let tlN = gen.Fresh("tl")
    LetRec(
        [(revN, [(lN, TUnknown); (accN, TUnknown)], TUnknown,
            If(UnionTest(Var(lN, TUnknown), 0),
                Var(accN, TUnknown),
                Let(hdN, TUnknown, UnionField(Var(lN, TUnknown), 1, 0),
                Let(tlN, TUnknown, UnionField(Var(lN, TUnknown), 1, 1),
                    Call(None, revN, [], TUnknown,
                        [Var(tlN, TUnknown);
                         Union("FSharpList", "Cons", 1, [Var(hdN, TUnknown); Var(accN, TUnknown)])])))))
        ],
        Call(None, revN, [], TUnknown, [lst; Union("FSharpList", "Empty", 0, [])])
    )

and private desugarListIter (gen: NameGen) (f: Expr) (lst: Expr) : Expr =
    let iterN = gen.Fresh("listIter")
    let fN = gen.Fresh("if")
    let lN = gen.Fresh("il")
    let hdN = gen.Fresh("hd")
    let tlN = gen.Fresh("tl")
    LetRec(
        [(iterN, [(fN, TUnknown); (lN, TUnknown)], TUnknown,
            If(UnionTest(Var(lN, TUnknown), 0),
                Lit(LUnit),
                Let(hdN, TUnknown, UnionField(Var(lN, TUnknown), 1, 0),
                Let(tlN, TUnknown, UnionField(Var(lN, TUnknown), 1, 1),
                    Seq(Apply(Var(fN, TUnknown), Var(hdN, TUnknown)),
                        Call(None, iterN, [], TUnknown, [Var(fN, TUnknown); Var(tlN, TUnknown)]))))))
        ],
        Call(None, iterN, [], TUnknown, [f; lst])
    )

// ── List → Array conversion ──

and private desugarListToArray (gen: NameGen) (lst: Expr) : Expr =
    // 1. Count list length
    // 2. Create array
    // 3. Fill from list
    let lstV = gen.Fresh("la_lst")
    let lenV = gen.Fresh("la_len")
    let arrV = gen.Fresh("la_arr")
    let iV = gen.Fresh("la_i")
    let curV = gen.Fresh("la_cur")
    let lstR = Var(lstV, TUnknown)
    let lenR = Var(lenV, TInt W32)
    let arrR = Var(arrV, TArray TUnknown)
    let idxR = Var(iV, TInt W32)
    let curR = Var(curV, TUnknown)
    Let(lstV, TUnknown, lst,
    Let(lenV, TInt W32, desugarListLength gen lstR,
    Let(arrV, TArray TUnknown, Builtin("array_create", [lenR; Lit(LInt 0L)]),
    Let(iV, TInt W32, Lit(LInt 0L),
    Let(curV, TUnknown, lstR,
    Seq(
        whileLoop
            (Op(ICmp(W32, Lt), [idxR; lenR]))
            (seqList [
                ArraySet(arrR, idxR, UnionField(curR, 1, 0))
                Set(curV, UnionField(curR, 1, 1))
                Set(iV, Op(IAdd W32, [idxR; Lit(LInt 1L)]))
            ]),
        arrR))))))

// ── Array → List conversion ──

and private desugarArrayToList (gen: NameGen) (arr: Expr) : Expr =
    // Build list by iterating backward from (len-1) to 0
    let arrV = gen.Fresh("al_arr")
    let lenV = gen.Fresh("al_len")
    let resV = gen.Fresh("al_res")
    let iV = gen.Fresh("al_i")
    let arrR = Var(arrV, TArray TUnknown)
    let lenR = Var(lenV, TInt W32)
    let resR = Var(resV, TUnknown)
    let idxR = Var(iV, TInt W32)
    Let(arrV, TArray TUnknown, arr,
    Let(lenV, TInt W32, Builtin("array_length", [arrR]),
    Let(resV, TUnknown, Union("FSharpList", "Empty", 0, []),
    Let(iV, TInt W32, Op(ISub W32, [lenR; Lit(LInt 1L)]),
    Seq(
        whileLoop
            (Op(ICmp(W32, Ge), [idxR; Lit(LInt 0L)]))
            (Seq(
                Set(resV, Union("FSharpList", "Cons", 1, [ArrayGet(arrR, idxR); resR])),
                Set(iV, Op(ISub W32, [idxR; Lit(LInt 1L)])))),
        resR)))))

// ── Array operation desugaring ──

and private desugarArrayMap (gen: NameGen) (f: Expr) (arr: Expr) : Expr =
    let arrV = gen.Fresh("src")
    let lenV = gen.Fresh("len")
    let resV = gen.Fresh("res")
    let iV = gen.Fresh("i")
    let src = Var(arrV, TArray TUnknown)
    let len = Var(lenV, TInt W32)
    let res = Var(resV, TArray TUnknown)
    let idx = Var(iV, TInt W32)
    Let(arrV, TArray TUnknown, arr,
    Let(lenV, TInt W32, Builtin("array_length", [src]),
    Let(resV, TArray TUnknown, Builtin("array_create", [len; Lit(LInt 0L)]),
    Seq(
        Let(iV, TInt W32, Lit(LInt 0L),
            Loop(If(Op(ICmp(W32, Lt), [idx; len]),
                seqList [
                    ArraySet(res, idx, Apply(f, ArrayGet(src, idx)))
                    Set(iV, Op(IAdd W32, [idx; Lit(LInt 1L)]))
                    Continue 0
                ],
                Break(0, [])))),
        res))))

and private desugarArrayFold (gen: NameGen) (f: Expr) (init: Expr) (arr: Expr) : Expr =
    let arrV = gen.Fresh("src")
    let lenV = gen.Fresh("len")
    let accV = gen.Fresh("acc")
    let iV = gen.Fresh("i")
    let src = Var(arrV, TArray TUnknown)
    let len = Var(lenV, TInt W32)
    let acc = Var(accV, TUnknown)
    let idx = Var(iV, TInt W32)
    Let(arrV, TArray TUnknown, arr,
    Let(lenV, TInt W32, Builtin("array_length", [src]),
    Let(accV, TUnknown, init,
    Seq(
        Let(iV, TInt W32, Lit(LInt 0L),
            Loop(If(Op(ICmp(W32, Lt), [idx; len]),
                seqList [
                    Set(accV, Apply(Apply(f, acc), ArrayGet(src, idx)))
                    Set(iV, Op(IAdd W32, [idx; Lit(LInt 1L)]))
                    Continue 0
                ],
                Break(0, [])))),
        acc))))

and private desugarArrayIter (gen: NameGen) (f: Expr) (arr: Expr) : Expr =
    let arrV = gen.Fresh("src")
    let lenV = gen.Fresh("len")
    let iV = gen.Fresh("i")
    let src = Var(arrV, TArray TUnknown)
    let len = Var(lenV, TInt W32)
    let idx = Var(iV, TInt W32)
    Let(arrV, TArray TUnknown, arr,
    Let(lenV, TInt W32, Builtin("array_length", [src]),
    Let(iV, TInt W32, Lit(LInt 0L),
        Loop(If(Op(ICmp(W32, Lt), [idx; len]),
            seqList [
                Apply(f, ArrayGet(src, idx))
                Set(iV, Op(IAdd W32, [idx; Lit(LInt 1L)]))
                Continue 0
            ],
            Break(0, []))))))

and private desugarArrayFilter (gen: NameGen) (f: Expr) (arr: Expr) : Expr =
    let arrV = gen.Fresh("src")
    let lenV = gen.Fresh("len")
    let resV = gen.Fresh("res")
    let iV = gen.Fresh("i")
    let jV = gen.Fresh("j")
    let src = Var(arrV, TArray TUnknown)
    let len = Var(lenV, TInt W32)
    let res = Var(resV, TArray TUnknown)
    let idx = Var(iV, TInt W32)
    let jdx = Var(jV, TInt W32)
    // Allocate same size, track output index, then set length to j
    Let(arrV, TArray TUnknown, arr,
    Let(lenV, TInt W32, Builtin("array_length", [src]),
    Let(resV, TArray TUnknown, Builtin("array_create", [len; Lit(LInt 0L)]),
    Let(jV, TInt W32, Lit(LInt 0L),
    Seq(
        Let(iV, TInt W32, Lit(LInt 0L),
            Loop(If(Op(ICmp(W32, Lt), [idx; len]),
                seqList [
                    If(Apply(f, ArrayGet(src, idx)),
                        Seq(ArraySet(res, jdx, ArrayGet(src, idx)),
                            Set(jV, Op(IAdd W32, [jdx; Lit(LInt 1L)]))),
                        Lit(LUnit))
                    Set(iV, Op(IAdd W32, [idx; Lit(LInt 1L)]))
                    Continue 0
                ],
                Break(0, [])))),
    Seq(Builtin("array_set_length", [res; jdx]),
        res))))))

and private desugarArraySort (gen: NameGen) (arr: Expr) : Expr =
    // In-place insertion sort on a copy
    let arrV = gen.Fresh("src")
    let lenV = gen.Fresh("len")
    let resV = gen.Fresh("res")
    let iV = gen.Fresh("i")
    let jV = gen.Fresh("j")
    let keyV = gen.Fresh("key")
    let src = Var(arrV, TArray TUnknown)
    let len = Var(lenV, TInt W32)
    let res = Var(resV, TArray TUnknown)
    let idx = Var(iV, TInt W32)
    let jdx = Var(jV, TInt W32)
    let key = Var(keyV, TInt W32)
    // Copy the array, then sort in-place
    Let(arrV, TArray TUnknown, arr,
    Let(lenV, TInt W32, Builtin("array_length", [src]),
    Let(resV, TArray TUnknown, Builtin("array_create", [len; Lit(LInt 0L)]),
    Seq(
        // Copy
        Let(iV, TInt W32, Lit(LInt 0L),
            Loop(If(Op(ICmp(W32, Lt), [idx; len]),
                seqList [
                    ArraySet(res, idx, ArrayGet(src, idx))
                    Set(iV, Op(IAdd W32, [idx; Lit(LInt 1L)]))
                    Continue 0
                ],
                Break(0, [])))),
    Seq(
        // Insertion sort
        Let(iV, TInt W32, Lit(LInt 1L),
            Loop(If(Op(ICmp(W32, Lt), [idx; len]),
                seqList [
                    Let(keyV, TInt W32, ArrayGet(res, idx),
                    Let(jV, TInt W32, Op(ISub W32, [idx; Lit(LInt 1L)]),
                    Seq(
                        Loop(If(
                            Op(ICmp(W32, Ge), [jdx; Lit(LInt 0L)]),
                            If(Op(ICmp(W32, Gt), [ArrayGet(res, jdx); key]),
                                seqList [
                                    ArraySet(res, Op(IAdd W32, [jdx; Lit(LInt 1L)]), ArrayGet(res, jdx))
                                    Set(jV, Op(ISub W32, [jdx; Lit(LInt 1L)]))
                                    Continue 0
                                ],
                                Break(0, [])),
                            Break(0, []))),
                        ArraySet(res, Op(IAdd W32, [jdx; Lit(LInt 1L)]), key))))
                    Set(iV, Op(IAdd W32, [idx; Lit(LInt 1L)]))
                    Continue 0
                ],
                Break(0, [])))),
        res)))))

and private lowerCallNormal (gen: NameGen) (objOpt: FSharpExpr option) (m: FSharpMemberOrFunctionOrValue) (name: string) (loweredArgs: Expr list) (rawArgs: FSharpExpr list) (tyArgs: FSharpType list) (returnTy: Ty) : Expr =
    // ── Ref cell property accessors ──
    let isRefType =
        m.DeclaringEntity
        |> Option.map (fun e -> let fn = safeFullName e in fn = "Microsoft.FSharp.Core.FSharpRef`1" || fn.Contains("FSharpRef"))
        |> Option.defaultValue false

    match name, objOpt with
    | ("get_Value" | "get_contents"), Some obj when isRefType ->
        RecordGet(lowerExpr gen obj, "contents")
    | ("set_Value" | "set_contents"), Some obj when isRefType ->
        match loweredArgs with
        | [v] -> RecordSet(lowerExpr gen obj, "contents", v)
        | _ -> Lit LUnit
    | _ ->

    match name with
    | "op_PipeRight" ->
        match loweredArgs with
        | [x; f] -> Apply(f, x)
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "op_PipeRight2" ->
        match loweredArgs with
        | [x; y; f] -> Apply(Apply(f, x), y)
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "op_PipeLeft" ->
        match loweredArgs with
        | [f; x] -> Apply(f, x)
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "op_ComposeRight" ->
        match loweredArgs, rawArgs with
        | [f; g], [rawF; _] ->
            let v = gen.Fresh("v")
            let vTy =
                let ft = rawF.Type
                if ft.IsFunctionType then lowerType (ft.GenericArguments |> Seq.head)
                else TUnknown
            Lambda(v, vTy, Apply(g, Apply(f, Var(v, vTy))))
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "op_ComposeLeft" ->
        match loweredArgs, rawArgs with
        | [g; f], [_; rawF] ->
            let v = gen.Fresh("v")
            let vTy =
                let ft = rawF.Type
                if ft.IsFunctionType then lowerType (ft.GenericArguments |> Seq.head)
                else TUnknown
            Lambda(v, vTy, Apply(g, Apply(f, Var(v, vTy))))
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "Raise" ->
        match loweredArgs with
        | [e] -> Throw(e)
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "Reraise" ->
        Rethrow
    | "UnboxGeneric" | "Unbox" ->
        match loweredArgs, tyArgs with
        | [e], [targetTy] -> Downcast(e, lowerType targetTy)
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.append (a @ b) → recursive append ──
    | "op_Append" | "Append" ->
        match loweredArgs with
        | [a; b] -> desugarListAppend gen a b
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.map f list → recursive map building new list ──
    | "Map" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] -> desugarListMap gen f lst
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.filter f list → recursive filter ──
    | "Filter" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] -> desugarListFilter gen f lst
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.fold f acc list → recursive fold ──
    | "Fold" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; acc; lst] -> desugarListFold gen f acc lst
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.length list → recursive length count ──
    | "Length" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] -> desugarListLength gen lst
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.head → first element ──
    | "Head" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] -> UnionField(lst, 1, 0)
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.tail → rest of list ──
    | "Tail" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] -> UnionField(lst, 1, 1)
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.isEmpty → check if empty ──
    | "IsEmpty" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] -> UnionTest(lst, 0)
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.rev → reverse a list ──
    | "Reverse" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] -> desugarListRev gen lst
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.sum → fold with + ──
    | "Sum" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] ->
            let accN = gen.Fresh("a")
            let xN = gen.Fresh("x")
            let addFn = Lambda(accN, TInt W32, Lambda(xN, TInt W32, Op(IAdd W32, [Var(accN, TInt W32); Var(xN, TInt W32)])))
            desugarListFold gen addFn (Lit(LInt 0L)) lst
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.iter f list → apply f to each element ──
    | "Iterate" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] -> desugarListIter gen f lst
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.exists / List.forall → recursive predicate check ──
    | "Exists" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] ->
            let fn = gen.Fresh("listEx")
            let pN = gen.Fresh("ep")
            let lN = gen.Fresh("el")
            let hdN = gen.Fresh("hd")
            let tlN = gen.Fresh("tl")
            LetRec(
                [(fn, [(pN, TUnknown); (lN, TUnknown)], TUnknown,
                    If(UnionTest(Var(lN, TUnknown), 0),
                        Lit(LBool false),
                        Let(hdN, TUnknown, UnionField(Var(lN, TUnknown), 1, 0),
                        Let(tlN, TUnknown, UnionField(Var(lN, TUnknown), 1, 1),
                            If(Apply(Var(pN, TUnknown), Var(hdN, TUnknown)),
                                Lit(LBool true),
                                Call(None, fn, [], TUnknown, [Var(pN, TUnknown); Var(tlN, TUnknown)]))))))],
                Call(None, fn, [], TUnknown, [f; lst]))
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "ForAll" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] ->
            let fn = gen.Fresh("listAll")
            let pN = gen.Fresh("ap")
            let lN = gen.Fresh("al")
            let hdN = gen.Fresh("hd")
            let tlN = gen.Fresh("tl")
            LetRec(
                [(fn, [(pN, TUnknown); (lN, TUnknown)], TUnknown,
                    If(UnionTest(Var(lN, TUnknown), 0),
                        Lit(LBool true),
                        Let(hdN, TUnknown, UnionField(Var(lN, TUnknown), 1, 0),
                        Let(tlN, TUnknown, UnionField(Var(lN, TUnknown), 1, 1),
                            If(Apply(Var(pN, TUnknown), Var(hdN, TUnknown)),
                                Call(None, fn, [], TUnknown, [Var(pN, TUnknown); Var(tlN, TUnknown)]),
                                Lit(LBool false))))))],
                Call(None, fn, [], TUnknown, [f; lst]))
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.collect f list → flatMap ──
    | "Collect" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] ->
            // collect f xs = fold (fun acc x -> acc @ f x) [] xs
            let accN = gen.Fresh("ca")
            let xN = gen.Fresh("cx")
            let appendFn = Lambda(accN, TUnknown, Lambda(xN, TUnknown,
                desugarListAppend gen (Var(accN, TUnknown)) (Apply(f, Var(xN, TUnknown)))))
            desugarListFold gen appendFn (Union("FSharpList", "Empty", 0, [])) lst
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.sortBy / List.sort → insertion sort ──
    | "SortWith" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [cmp; lst] ->
            // Convert to array, sort, convert back to list
            let arrV = gen.Fresh("sa")
            let arr = Var(arrV, TArray TUnknown)
            Let(arrV, TArray TUnknown, desugarListToArray gen lst,
                desugarArrayToList gen arr)
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── list.Head / list.Tail / list.IsEmpty (instance property access) ──
    | "get_Head" ->
        match objOpt with
        | Some obj -> UnionField(lowerExpr gen obj, 1, 0)
        | None ->
            match loweredArgs with
            | [lst] -> UnionField(lst, 1, 0)
            | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "get_Tail" ->
        match objOpt with
        | Some obj -> UnionField(lowerExpr gen obj, 1, 1)
        | None ->
            match loweredArgs with
            | [lst] -> UnionField(lst, 1, 1)
            | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "get_IsEmpty" ->
        match objOpt with
        | Some obj -> UnionTest(lowerExpr gen obj, 0)
        | None ->
            match loweredArgs with
            | [lst] -> UnionTest(lst, 0)
            | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── Array.init n f → create array, fill with f(i) ──
    | "Initialize" ->
        match loweredArgs with
        | [nExpr; f] ->
            desugarArrayInit gen nExpr f
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── arr.Length / Array.length → read length slot ──
    | "get_Length" | "Length" ->
        match objOpt with
        | Some obj -> Builtin("array_length", [lowerExpr gen obj])
        | None ->
            match loweredArgs with
            | [arr] -> Builtin("array_length", [arr])
            | _ ->
                let target = objOpt |> Option.map (lowerExpr gen)
                Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── Array comprehension: [| for i in lo..hi -> body |] ──
    // FCS desugars to: ToArray(CreateSequence(Delay(fun() -> Map(fun(i) -> body, op_Range(lo, hi))))) :> IEnumerable
    | "ToArray" ->
        match tryDesugarArrayComp gen loweredArgs with
        | Some result -> result
        | None ->
            // Fallback: convert list to array
            match loweredArgs with
            | [lst] -> desugarListToArray gen lst
            | _ ->
                let target = objOpt |> Option.map (lowerExpr gen)
                Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── printfn / printf ──
    // FCS desugars printfn "%d" to: PrintFormatLine(new PrintfFormat("%d") :> PrintfFormat)
    // which returns a function (int -> unit). We replace with a Lambda calling a print builtin.
    | "PrintFormatLine" ->
        match tryExtractFormatString loweredArgs with
        | Some fmt -> desugarPrintfn gen fmt true
        | None ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "PrintFormat" ->
        match tryExtractFormatString loweredArgs with
        | Some fmt -> desugarPrintfn gen fmt false
        | None ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "PrintFormatToString" ->
        match tryExtractFormatString loweredArgs with
        | Some fmt -> desugarSprintf gen fmt
        | None ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── Array.map f arr → new array with f applied to each element ──
    | "Map" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ArrayModule" ->
        match loweredArgs with
        | [f; arr] -> desugarArrayMap gen f arr
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── Array.fold f acc arr → fold over array ──
    | "Fold" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ArrayModule" ->
        match loweredArgs with
        | [f; acc; arr] -> desugarArrayFold gen f acc arr
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── Array.iter f arr → apply f to each element ──
    | "Iterate" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ArrayModule" ->
        match loweredArgs with
        | [f; arr] -> desugarArrayIter gen f arr
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── Array.sum arr → fold with + ──
    | "Sum" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ArrayModule" ->
        match loweredArgs with
        | [arr] ->
            let accN = gen.Fresh("a")
            let xN = gen.Fresh("x")
            let addFn = Lambda(accN, TInt W32, Lambda(xN, TInt W32, Op(IAdd W32, [Var(accN, TInt W32); Var(xN, TInt W32)])))
            desugarArrayFold gen addFn (Lit(LInt 0L)) arr
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── Array.filter f arr → filter elements ──
    | "Filter" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ArrayModule" ->
        match loweredArgs with
        | [f; arr] -> desugarArrayFilter gen f arr
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── Array.sort arr → simple insertion sort ──
    | "SortArray" | "Sort" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ArrayModule" ->
        match loweredArgs with
        | [arr] -> desugarArraySort gen arr
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── String indexing: s.[i] → Builtin("string_get", [s; i]) ──
    | "GetString" | "get_Chars" ->
        match objOpt, loweredArgs with
        | Some obj, [idx] ->
            let s = lowerExpr gen obj
            Builtin("string_get", [s; idx])
        | None, [s; idx] ->
            Builtin("string_get", [s; idx])
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── String.Contains: s.Contains(sub) → Builtin("string_contains", [s; sub]) ──
    | "Contains" when objOpt.IsSome && isStringType (objOpt.Value.Type) ->
        let s = lowerExpr gen objOpt.Value
        match loweredArgs with
        | [sub] -> Builtin("string_contains", [s; sub])
        | _ ->
            let target = Some (lowerExpr gen objOpt.Value)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── String slicing: s.[start..end] → GetStringSlice ──
    | "GetStringSlice" ->
        match loweredArgs with
        | [s; startOpt; endOpt] ->
            // FCS passes Option<int> values; extract the int from Some(x)
            let extractOpt opt def =
                If(UnionTest(opt, 1), UnionField(opt, 1, 0), def)
            let startVal = extractOpt startOpt (Lit(LInt 0L))
            let endVal = extractOpt endOpt (Op(ISub W32, [Builtin("array_length", [s]); Lit(LInt 1L)]))
            Builtin("string_substr", [s; startVal; endVal])
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── String.Substring ──
    | "Substring" when objOpt.IsSome && isStringType (objOpt.Value.Type) ->
        let s = lowerExpr gen objOpt.Value
        match loweredArgs with
        | [start; len] -> Builtin("string_substr", [s; start; Op(IAdd W32, [start; Op(ISub W32, [len; Lit(LInt 1L)])])])
        | [start] -> Builtin("string_substr", [s; start; Op(ISub W32, [Builtin("string_length", [s]); Lit(LInt 1L)])])
        | _ ->
            let target = Some (lowerExpr gen objOpt.Value)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    | _ ->
        let target = objOpt |> Option.map (lowerExpr gen)
        let typeArgsTy = tyArgs |> List.map lowerType
        Call(target, name, typeArgsTy, returnTy, loweredArgs)

// ============================================================================
// Lambda parameter extraction
// ============================================================================

and private extractLambdaParams (expr: FSharpExpr) : (string * FSharpType) list * FSharpExpr =
    match expr with
    | P.Lambda(v, body) ->
        let (rest, inner) = extractLambdaParams body
        ((memberName v, v.FullType) :: rest, inner)
    | _ -> ([], expr)

// ============================================================================
// For loop lowering
// ============================================================================

and private lowerForLoop (gen: NameGen) (lo: FSharpExpr) (hi: FSharpExpr) (body: FSharpExpr) (isUp: bool) : Expr =
    let loopVar, innerBody =
        match body with
        | P.Lambda(v, inner) -> memberName v, inner
        | _ -> gen.Fresh("i"), body
    let loopVarTy = TInt W32
    let loLowered = lowerExpr gen lo
    let hiLowered = lowerExpr gen hi
    let bodyLowered = lowerExpr gen innerBody
    let step =
        if isUp then Op(IAdd W32, [Var(loopVar, loopVarTy); Lit(LInt 1L)])
        else Op(ISub W32, [Var(loopVar, loopVarTy); Lit(LInt 1L)])
    let cond =
        if isUp then Op(ICmp(W32, Le), [Var(loopVar, loopVarTy); hiLowered])
        else Op(ICmp(W32, Ge), [Var(loopVar, loopVarTy); hiLowered])
    Let(loopVar, loopVarTy, loLowered,
        Loop(If(cond,
            seqList [bodyLowered; Set(loopVar, step); Continue 0],
            Break(0, []))))

// ============================================================================
// Decision tree lowering
// ============================================================================

and private lowerDecisionTree (gen: NameGen) (decisionExpr: FSharpExpr) (targets: (FSharpMemberOrFunctionOrValue list * FSharpExpr) list) : Expr =
    let targetRefCounts = Array.create targets.Length 0
    countTargetRefs decisionExpr targetRefCounts
    let targetBodies = targets |> List.toArray
    lowerDecisionExpr gen targetBodies targetRefCounts decisionExpr

and private countTargetRefs (expr: FSharpExpr) (counts: int array) : unit =
    match expr with
    | P.DecisionTreeSuccess(idx, _) ->
        if idx >= 0 && idx < counts.Length then
            counts.[idx] <- counts.[idx] + 1
    | P.IfThenElse(_, thn, els) ->
        countTargetRefs thn counts
        countTargetRefs els counts
    | P.Let((_, _, _), body) ->
        countTargetRefs body counts
    | P.Sequential(a, b) ->
        countTargetRefs a counts
        countTargetRefs b counts
    | P.DebugPoint(_, inner) ->
        countTargetRefs inner counts
    | _ -> ()

and private lowerDecisionExpr (gen: NameGen) (targets: (FSharpMemberOrFunctionOrValue list * FSharpExpr) array) (refCounts: int array) (expr: FSharpExpr) : Expr =
    match expr with
    | P.DebugPoint(_, inner) ->
        lowerDecisionExpr gen targets refCounts inner

    | P.DecisionTreeSuccess(idx, boundValues) ->
        if idx >= 0 && idx < targets.Length then
            let (vars, body) = targets.[idx]
            let loweredValues = boundValues |> List.map (lowerExpr gen)
            let loweredBody = lowerExpr gen body
            let typedVars = vars |> List.map (fun v -> memberName v, lowerType v.FullType)
            List.zip typedVars loweredValues
            |> List.foldBack (fun ((name, ty), value) acc -> Let(name, ty, value, acc)) <| loweredBody
        else
            Builtin("InvalidDecisionTarget", [Lit(LInt(int64 idx))])

    | P.IfThenElse(cond, thn, els) ->
        If(lowerExpr gen cond, lowerDecisionExpr gen targets refCounts thn, lowerDecisionExpr gen targets refCounts els)

    | P.Let((v, rhs, _), body) ->
        Let(memberName v, lowerType v.FullType, lowerExpr gen rhs, lowerDecisionExpr gen targets refCounts body)

    | P.Sequential(a, b) ->
        Seq(lowerExpr gen a, lowerDecisionExpr gen targets refCounts b)

    | _ ->
        lowerExpr gen expr

// ============================================================================
// Declaration lowering
// ============================================================================

let rec lowerDeclaration (gen: NameGen) (decl: FSharpImplementationFileDeclaration) : Decl list =
    match decl with
    | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(v, curriedArgs, body) ->
        if isAutoGeneratedMember v then []
        else
        let name = memberName v
        let allParams =
            curriedArgs
            |> List.collect (fun group -> group |> List.map (fun p -> memberName p, lowerType p.FullType))
        let returnTy = lowerType body.Type
        let loweredBody = lowerExpr gen body
        [LetDecl(name, allParams, returnTy, loweredBody)]

    | FSharpImplementationFileDeclaration.Entity(entity, subDecls) ->
        lowerEntity gen entity subDecls

    | FSharpImplementationFileDeclaration.InitAction(expr) ->
        [DoDecl(lowerExpr gen expr)]

/// Check if a declaration is compiler-generated (auto-generated structural equality, comparison, etc.)
and private isCompilerGenerated (decl: FSharpImplementationFileDeclaration) =
    match decl with
    | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(v, _, _) ->
        v.IsCompilerGenerated || isAutoGeneratedMember v
    | _ -> false

and private isAutoGeneratedMember (v: FSharpMemberOrFunctionOrValue) =
    // Filter auto-generated structural members for union/record types
    match v.DeclaringEntity with
    | Some e when e.IsFSharpUnion || e.IsFSharpRecord ->
        let n = v.CompiledName
        n = "CompareTo" || n = "Equals" || n = "GetHashCode" ||
        n.StartsWith("get_Is") || n = "get_Tag" ||
        n.StartsWith("get_Item") ||
        n = "ToString"
    | _ -> false

and private lowerEntity (gen: NameGen) (entity: FSharpEntity) (subDecls: FSharpImplementationFileDeclaration list) : Decl list =
    // Filter compiler-generated members for union/record types
    let userDecls =
        if entity.IsFSharpUnion || entity.IsFSharpRecord then
            subDecls |> List.filter (not << isCompilerGenerated)
        else subDecls

    if entity.IsFSharpModule then
        let decls = subDecls |> List.collect (lowerDeclaration gen)
        [ModuleDecl(entity.DisplayName, decls)]

    elif entity.IsFSharpUnion then
        let cases =
            entity.UnionCases |> Seq.map (fun uc ->
                let fields =
                    uc.Fields |> Seq.map (fun f ->
                        { Name = f.Name
                          Ty = lowerType f.FieldType
                          IsMutable = false }) |> Seq.toList
                (uc.Name, fields)) |> Seq.toList
        let extraDecls = userDecls |> List.collect (lowerDeclaration gen)
        TypeDecl(entity.DisplayName, UnionDef cases) :: extraDecls

    elif entity.IsFSharpRecord then
        let fields =
            entity.FSharpFields |> Seq.map (fun f ->
                { Name = f.Name
                  Ty = lowerType f.FieldType
                  IsMutable = f.IsMutable }) |> Seq.toList
        let extraDecls = userDecls |> List.collect (lowerDeclaration gen)
        TypeDecl(entity.DisplayName, RecordDef fields) :: extraDecls

    elif entity.IsEnum then
        let cases =
            entity.FSharpFields
            |> Seq.filter (fun f -> f.Name <> "value__")
            |> Seq.map (fun f ->
                let value =
                    match f.LiteralValue with
                    | Some (:? int as i) -> int64 i
                    | Some (:? int64 as i) -> i
                    | Some (:? uint32 as i) -> int64 i
                    | Some (:? byte as i) -> int64 i
                    | _ -> 0L
                (f.Name, value))
            |> Seq.toList
        [TypeDecl(entity.DisplayName, EnumDef cases)]

    elif entity.IsFSharpAbbreviation then
        let target = lowerType entity.AbbreviatedType
        [TypeDecl(entity.DisplayName, AbbrevDef target)]

    elif entity.IsClass || entity.IsValueType then
        let members = subDecls |> List.collect (lowerMemberDecl gen)
        [TypeDecl(entity.DisplayName, ClassDef members)]

    else
        let decls = subDecls |> List.collect (lowerDeclaration gen)
        if decls.IsEmpty then []
        else [ModuleDecl(entity.DisplayName, decls)]

and private lowerMemberDecl (gen: NameGen) (decl: FSharpImplementationFileDeclaration) : MemberDecl list =
    match decl with
    | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(v, curriedArgs, body) ->
        let name = memberName v
        let allParams =
            curriedArgs
            |> List.collect (fun group -> group |> List.map (fun p -> memberName p, lowerType p.FullType))
        let loweredBody = lowerExpr gen body

        if v.IsConstructor then
            [Constructor(allParams, loweredBody)]
        elif v.IsPropertyGetterMethod then
            [Property(name.Replace("get_", ""), not v.IsInstanceMember, Some loweredBody, None)]
        elif v.IsPropertySetterMethod then
            [Property(name.Replace("set_", ""), not v.IsInstanceMember, None, Some loweredBody)]
        else
            [Method(name, not v.IsInstanceMember, allParams, loweredBody)]

    | _ -> []

// ============================================================================
// Top-level
// ============================================================================

let lowerFile (gen: NameGen) (file: FSharpImplementationFileContents) : Module =
    { Name = System.IO.Path.GetFileNameWithoutExtension file.FileName
      Decls = file.Declarations |> List.collect (lowerDeclaration gen) }
