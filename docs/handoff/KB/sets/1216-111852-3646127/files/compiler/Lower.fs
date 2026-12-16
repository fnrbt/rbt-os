/// Lowering from FSharp.Compiler.Service typed AST to IR
module Fsc.Lower

open FSharp.Compiler.Symbols
open Fsc.Types
open Fsc.IR
open System.Collections.Generic

// Module alias to avoid name conflicts with IR constructors
module P = FSharp.Compiler.Symbols.FSharpExprPatterns

// ============================================================================
// Name generation
// ============================================================================

type NameGen() =
    let mutable counter = 0
    member _.Fresh(prefix: string) =
        counter <- counter + 1
        sprintf "$%s_%d" prefix counter

// ============================================================================
// Type lowering: FSharpType → Ty
// ============================================================================

/// Units of measure are erased: a measure-annotated primitive (int<pid>,
/// int64<kva>, float<m>; FCS entity `Microsoft.FSharp.Core.int64`1`) is the
/// primitive itself for every type test.
let measuredPrimName (n: string) =
    match n with
    | "Microsoft.FSharp.Core.int`1" | "Microsoft.FSharp.Core.int32`1" -> "System.Int32"
    | "Microsoft.FSharp.Core.int64`1" -> "System.Int64"
    | "Microsoft.FSharp.Core.int16`1" -> "System.Int16"
    | "Microsoft.FSharp.Core.sbyte`1" -> "System.SByte"
    | "Microsoft.FSharp.Core.byte`1" -> "System.Byte"
    | "Microsoft.FSharp.Core.uint`1" | "Microsoft.FSharp.Core.uint32`1" -> "System.UInt32"
    | "Microsoft.FSharp.Core.uint64`1" -> "System.UInt64"
    | "Microsoft.FSharp.Core.uint16`1" -> "System.UInt16"
    | "Microsoft.FSharp.Core.nativeint`1" -> "System.IntPtr"
    | "Microsoft.FSharp.Core.unativeint`1" -> "System.UIntPtr"
    | "Microsoft.FSharp.Core.float`1" -> "System.Double"
    | "Microsoft.FSharp.Core.float32`1" -> "System.Single"
    | "Microsoft.FSharp.Core.decimal`1" -> "System.Decimal"
    | n -> n

/// Safe FullName that doesn't throw for built-in types like 'bool'
let rec private safeFullName (e: FSharpEntity) =
    // see through abbreviations (type KPtr = int64<kva>) to the real type
    if e.IsFSharpAbbreviation && e.AbbreviatedType.HasTypeDefinition then
        safeFullName e.AbbreviatedType.TypeDefinition
    else
    match e.TryGetFullName() with
    | Some n -> measuredPrimName n
    | None -> e.DisplayName

// ============================================================================
// fsc --int32 (FSC_INT32=1): standard F# int32/int16/sbyte/uint32/... semantics.
// Values stay in 64-bit registers; a value of a narrow integer type is kept
// normalized: sign-extended (int, int16, sbyte) or zero-extended (uint32,
// uint16, byte, char) from its width. Every producer that can leave that range
// (+ - * neg <<< / %, conversions, 32-bit loads) is wrapped in an
// sx32/sx16/sx8/zx32/zx16/zx8 builtin; & | ^ ~ and compares preserve it.
// Shift counts are masked to 5 bits; MIN / -1 throws like .NET.
// ============================================================================
let int32Mode = System.Environment.GetEnvironmentVariable "FSC_INT32" = "1"

/// The normalizing builtin for an FCS integer type narrower than 64 bits.
let private normOf (t: FSharpType) : string option =
    let t = if t.IsAbbreviation then t.AbbreviatedType else t
    if not t.HasTypeDefinition then None else
    let rec full (e: FSharpEntity) =
        if e.IsFSharpAbbreviation && e.AbbreviatedType.HasTypeDefinition then full e.AbbreviatedType.TypeDefinition
        else match e.TryGetFullName() with Some n -> measuredPrimName n | None -> e.DisplayName
    match full t.TypeDefinition with
    | "System.Int32" -> Some "sx32"
    | "System.Int16" -> Some "sx16"
    | "System.SByte" -> Some "sx8"
    | "System.UInt32" -> Some "zx32"
    | "System.UInt16" | "System.Char" -> Some "zx16"
    | "System.Byte" -> Some "zx8"
    | _ -> None

/// Wrap e so its value is normalized for FCS type t (identity off --int32).
let normInt (t: FSharpType) (e: Expr) : Expr =
    if not int32Mode then e
    else match normOf t with Some b -> Builtin(b, [e]) | None -> e

/// See through type abbreviations: FCS keeps them in expression types (a
/// `for i in a .. b` loop variable is typed with the `int` abbreviation, a
/// user `type Foo = int64` stays Foo), so every FCS type test must strip them
/// first or it misses the real type definition.
let rec stripAbbr (ty: FSharpType) : FSharpType =
    if ty.IsAbbreviation then stripAbbr ty.AbbreviatedType else ty

let rec lowerType (t: FSharpType) : Ty =
    let t = stripAbbr t
    if t.IsFunctionType then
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
// Struct layout state
// ============================================================================

let structLayouts = Dictionary<string, Map<string, StructFieldInfo>>()

let private fieldWidthFromFCS (ty: FSharpType) =
    let ty = stripAbbr ty
    if ty.HasTypeDefinition then
        let fn = safeFullName ty.TypeDefinition
        match fn with
        | "System.Byte" | "System.SByte" | "byte" | "sbyte" -> 1
        | "System.Int16" | "System.UInt16" | "int16" | "uint16" -> 2
        | "System.Int32" | "System.UInt32" | "int" | "uint32" -> 4
        | "System.Int64" | "System.UInt64" | "System.IntPtr" | "int64" | "uint64" -> 8
        | _ -> 8
    else 8

let private tryGetBitsAttr (f: FSharpField) =
    f.PropertyAttributes |> Seq.tryPick (fun attr ->
        if attr.AttributeType.DisplayName = "BitsAttribute" || attr.AttributeType.DisplayName = "Bits" then
            match attr.ConstructorArguments |> Seq.toList with
            | [(_ty, (:? int as n))] -> Some n
            | _ -> None
        else None)

// ============================================================================
// Helpers
// ============================================================================

let private getTypeName (t: FSharpType) =
    let t = stripAbbr t
    if t.HasTypeDefinition then t.TypeDefinition.DisplayName
    else t.Format(FSharpDisplayContext.Empty)

let private getFullTypeName (t: FSharpType) =
    let t = stripAbbr t
    if t.HasTypeDefinition then
        safeFullName t.TypeDefinition
    else t.Format(FSharpDisplayContext.Empty)

/// Names of local values are made unique by their declaration position:
/// later passes key many decisions on names (closure-vs-direct call,
/// captured-mutable boxing, ...), so a local `helper` used to turn calls of a
/// top-level `helper` elsewhere into closure calls ("Variable helper not in
/// scope"). Module-level values and members keep their compiled names.
/// Module-level value names defined in more than one module of the
/// compilation (set by setTopLevelDecls before lowering). Multi-file builds
/// merge every module into one flat scope, so two `f`s used to bind every
/// use to the first one; these get "<name>@<Module.Path>" instead.
let private dupTopNames = System.Collections.Generic.HashSet<string>()

let private isModuleLevel (v: FSharpMemberOrFunctionOrValue) =
    v.IsModuleValueOrMember && not v.IsMember
    && (match v.DeclaringEntity with Some e -> e.IsFSharpModule | None -> false)

/// Types are still keyed by their bare name (record/union layouts, struct
/// layouts, union tags), and multi-file builds share one flat scope, so two
/// modules defining `type Cfg` would silently share one layout. Refuse that
/// at compile time, naming both definitions.
let private checkDuplicateTypeNames (decls: FSharpImplementationFileDeclaration list) =
    let seen = Dictionary<string, string * string>()
    let errors = ResizeArray<string>()
    let site (e: FSharpEntity) =
        try
            let r = e.DeclarationLocation
            sprintf "%s(%d)" r.FileName r.StartLine
        with _ -> "?"
    let rec walk (ds: FSharpImplementationFileDeclaration list) =
        for d in ds do
            match d with
            | FSharpImplementationFileDeclaration.Entity(e, sub) ->
                if not e.IsFSharpModule && not e.IsFSharpAbbreviation && not e.IsInterface then
                    let key = e.DisplayName
                    let full = (match e.TryGetFullName() with Some n -> n | None -> e.DisplayName)
                    match seen.TryGetValue key with
                    | true, (otherFull, otherSite) when otherFull <> full ->
                        errors.Add(sprintf "%s: error DUPTYPE: type '%s' (%s) is also defined at %s (%s); fsc keys types by bare name across all files, so rename one"
                                       (site e) key full otherSite otherFull)
                    | true, _ -> ()
                    | _ -> seen.[key] <- (full, site e)
                walk sub
            | _ -> ()
    walk decls
    if errors.Count > 0 then
        for m in errors do eprintfn "%s" m
        eprintfn "Compilation failed: %d duplicate type name(s)" errors.Count
        exit 1

/// FSC_XHEAP=1: every assignment of a reference value to a module-level
/// `let mutable` is checked at run time. A collecting context (ctx[160]
/// GcActive = 0) that stores a pointer into its own semispaces into a global
/// leaves the global dangling after its next GC (the global is not a root of
/// that heap). The check is inline; on a hit it calls the program's
/// `xheapCheck (addr: int) (name: string)` if one is defined (the OS: print
/// and panic), otherwise it executes UD2.
let private xheapEnabled = System.Environment.GetEnvironmentVariable("FSC_XHEAP") = "1"
let mutable private xheapUserCheck : FSharpMemberOrFunctionOrValue option = None

/// Record which module-level names are defined in more than one module.
let setTopLevelDecls (decls: FSharpImplementationFileDeclaration list) =
    dupTopNames.Clear()
    xheapUserCheck <- None
    let owners = System.Collections.Generic.Dictionary<string, Set<string>>()
    let rec walk (ds: FSharpImplementationFileDeclaration list) =
        for d in ds do
            match d with
            | FSharpImplementationFileDeclaration.Entity(_, sub) -> walk sub
            | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(v, _, _) when isModuleLevel v ->
                if v.CompiledName = "xheapCheck" then xheapUserCheck <- Some v
                let owner = match v.DeclaringEntity with Some e -> e.FullName | None -> ""
                let n = v.CompiledName
                let cur = match owners.TryGetValue n with | true, x -> x | _ -> Set.empty
                owners.[n] <- Set.add owner cur
            | _ -> ()
    walk decls
    checkDuplicateTypeNames decls
    for kv in owners do
        if kv.Value.Count > 1 then
            dupTopNames.Add(kv.Key) |> ignore
            if System.Environment.GetEnvironmentVariable("FSC_NAMESTATS") = "1" then
                eprintfn "[names] %s defined in: %s" kv.Key (String.concat ", " kv.Value)

/// Source file -> its index in the compilation order (set by Main). Local
/// names embed this, never a path or a String.GetHashCode (randomised per
/// process), so output is identical across runs, cwds and TMPDIRs.
let private fileIndex = Dictionary<string, int>()
let setFileOrder (files: string seq) =
    fileIndex.Clear()
    files |> Seq.iteri (fun i f -> if not (fileIndex.ContainsKey f) then fileIndex.[f] <- i)
let private fileTag (file: string) =
    match fileIndex.TryGetValue file with
    | true, i -> i
    | _ ->
        // not a compiled file (should not happen): stable FNV-1a of the base name
        let mutable h = 2166136261u
        for c in System.IO.Path.GetFileName file do
            h <- (h ^^^ uint32 c) * 16777619u
        100000 + int (h % 100000u)

/// File tag used in local names ("x@<tag>_<line>_<col>") -> file
let fileOfHash = Dictionary<int, string>()

let private memberName (v: FSharpMemberOrFunctionOrValue) =
    let n = v.CompiledName
    if v.IsModuleValueOrMember then
        if dupTopNames.Count > 0 && dupTopNames.Contains n && isModuleLevel v then
            match v.DeclaringEntity with
            | Some e -> sprintf "%s@%s" n e.FullName
            | None -> n
        else n
    else
        try
            let r = v.DeclarationLocation
            let h = fileTag r.FileName
            fileOfHash.[h] <- r.FileName
            sprintf "%s@%d_%d_%d" n h r.StartLine r.StartColumn
        with _ -> n

/// Get the tag (index) of a union case by finding it in its declaring type

/// [<NoAlloc>] functions found by setNoAllocDecls: lowered name -> (file, line)
let noAllocFuncs = Dictionary<string, string * int>()

/// Record the module-level functions carrying [<NoAlloc>] (call after
/// setTopLevelDecls, so names match the lowered ones).
let setNoAllocDecls (decls: FSharpImplementationFileDeclaration list) =
    noAllocFuncs.Clear()
    let rec walk (ds: FSharpImplementationFileDeclaration list) =
        for d in ds do
            match d with
            | FSharpImplementationFileDeclaration.Entity(_, sub) -> walk sub
            | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(v, _, _) ->
                let isNoAlloc =
                    v.Attributes |> Seq.exists (fun a ->
                        let n = a.AttributeType.DisplayName
                        n = "NoAllocAttribute" || n = "NoAlloc")
                if isNoAlloc then
                    let r = v.DeclarationLocation
                    noAllocFuncs.[memberName v] <- (r.FileName, r.StartLine)
            | _ -> ()
    walk decls

let private unionCaseTag (uc: FSharpUnionCase) =
    try
        let parentCases = (stripAbbr uc.ReturnType).TypeDefinition.UnionCases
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
    let ty = stripAbbr ty
    ty.HasTypeDefinition &&
    (let fn = safeFullName ty.TypeDefinition
     fn = "System.Double" || fn = "System.Single" || fn = "float" || fn = "float32")

let private isStringType (ty: FSharpType) =
    let ty = stripAbbr ty
    ty.HasTypeDefinition &&
    (let fn = safeFullName ty.TypeDefinition
     fn = "System.String" || fn = "string")

let private isIntType (ty: FSharpType) =
    let ty = stripAbbr ty
    ty.HasTypeDefinition &&
    (let fn = safeFullName ty.TypeDefinition
     fn = "System.Int32" || fn = "System.Int64" || fn = "System.Int16" || fn = "System.Byte" ||
     fn = "System.UInt32" || fn = "System.UInt64" || fn = "System.UInt16" || fn = "System.SByte" ||
     fn = "int" || fn = "int64" || fn = "int16" || fn = "byte" ||
     fn = "uint32" || fn = "uint64" || fn = "uint16" || fn = "sbyte")

let private widthOf (ty: FSharpType) =
    let ty = stripAbbr ty
    if ty.HasTypeDefinition then
        match safeFullName ty.TypeDefinition with
        | "System.Byte" | "System.SByte" | "byte" | "sbyte" -> W8
        | "System.Int16" | "System.UInt16" | "int16" | "uint16" -> W16
        | "System.Int32" | "System.UInt32" | "int" | "uint32" -> W32
        | "System.Int64" | "System.UInt64" | "int64" | "uint64" -> W64
        | _ -> W32
    else W32

let private tryLowerOperator (gen: NameGen) (v: FSharpMemberOrFunctionOrValue) (args: Expr list) : Expr option =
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
    // LanguagePrimitives.Int64WithMeasure etc.: units are erased, identity
    | n, [a] when n.EndsWith "WithMeasure" && v.DeclaringEntity.IsSome
                  && v.DeclaringEntity.Value.DisplayName = "LanguagePrimitives" -> Some a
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
        Some(Call(None, "$rt_listRange", [], TUnknown, [a; b; Union("FSharpList", "Empty", 0, [])]))
    | "CreateSequence", [a] -> Some a  // identity — already a list
    | ("ToList" | "Operators.ToList"), [a] -> Some a  // identity
    | "Delay", [f] -> Some(Apply(f, Lit LUnit))  // call the thunk
    | "Map", [f; xs] when (v.DeclaringEntity |> Option.map (fun e -> e.CompiledName) |> Option.defaultValue "") <> "ArrayModule" ->
        Some(Call(None, "$rt_listMap", [], TUnknown, [f; xs]))
    | _ -> None

// ============================================================================
// Expression lowering
// ============================================================================

/// Is `e` the FCS curried eta-adapter for the closure variable `clo`, i.e.
///   fun a1 -> let c2 = clo a1 in fun a2 -> let c3 = c2 a2 in ... fun an -> cn an
let rec private isEtaAdapterOf (clo: string) (e: Expr) : bool =
    match e with
    | Lambda(p, _, Apply(Var(c, _), Var(a, _))) -> c = clo && a = p
    | Lambda(p, _, Let(next, _, Apply(Var(c, _), Var(a, _)), rest)) when c = clo && a = p ->
        isEtaAdapterOf next rest
    | _ -> false

/// Set while lowering the body of a lambda whose body is another lambda
let mutable private inLambdaChain = false

/// Partial-application adapter `fun p1 .. pn -> f a1 .. ak p1 .. pn`: bind
/// every supplied scalar variable argument (not one of the p's) to a fresh
/// local outside the lambda, so it is read when the adapter is created.
let private hoistPartialArgs (gen: NameGen) (lam: Expr) : Expr =
    let rec peel (e: Expr) (ps: string list) =
        match e with
        | Lambda(p, _, b) -> peel b (p :: ps)
        | _ -> e, ps
    let inner, ps = peel lam []
    let isScalar (t: Ty) =
        match t with
        | TInt _ | TFloat | TBool | TChar | TString -> true
        | _ -> false
    let args =
        match inner with
        | Call(_, _, _, _, args) -> args
        | _ -> []
    let hoist =
        args |> List.choose (fun a ->
            match a with
            | Var(n, t) when isScalar t && not (List.contains n ps) -> Some (n, t)
            | _ -> None)
        |> List.distinct
    if hoist.IsEmpty then lam
    else
        let temps = hoist |> List.map (fun (n, t) -> n, t, gen.Fresh "pa")
        let sub (e: Expr) =
            match e with
            | Var(n, t) ->
                match temps |> List.tryFind (fun (m, _, _) -> m = n) with
                | Some (_, _, tmp) -> Var(tmp, t)
                | None -> e
            | _ -> e
        let rec rebuild (e: Expr) =
            match e with
            | Lambda(p, t, b) -> Lambda(p, t, rebuild b)
            | Call(tg, n, ta, rt, xs) -> Call(tg, n, ta, rt, List.map sub xs)
            | _ -> e
        List.foldBack (fun (n, t, tmp) acc -> Let(tmp, t, Var(n, t), acc)) temps (rebuild lam)

/// Heap-allocated reference types (strings, arrays, records, unions, closures,
/// tuples); not value types, enums, struct records or type parameters.
let private isHeapRefType (t: FSharpType) =
    let t = stripAbbr t
    if t.IsFunctionType then true
    elif t.IsTupleType then not t.IsStructTupleType
    elif t.HasTypeDefinition then
        let td = t.TypeDefinition
        td.IsArrayType || (not td.IsValueType && not td.IsEnum && not td.IsMeasure
                           && safeFullName td <> "Microsoft.FSharp.Core.Unit")
    else false

/// Inline check: onHit runs if ctx[160] = 0 (a collecting context) and av
/// (a variable) is inside the context's from- or to-space.
let private xheapInlineCheck (gen: NameGen) (av: Expr) (onHit: Expr) : Expr =
    let rd off = Builtin("ctx_read64", [Lit(LInt off)])
    let inSpace baseOff =
        // base <= av < base + size  <=>  (av - base) <u size (one compare;
        // no nested if in a condition)
        Op(ICmpU(W64, Lt), [Op(ISub W64, [av; rd (int64 baseOff)]); rd 32L])
    If(Op(ICmp(W64, Eq), [rd 160L; Lit(LInt 0L)]),
       If(inSpace 16, onHit, If(inSpace 24, onHit, Lit LUnit)),
       Lit LUnit)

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
        let value = lowerExpr gen rhs
        let body = lowerExpr gen body
        // FCS eta-expands an applied function *value* of curried type into an
        // adapter that calls it one argument at a time:
        //   let clo1 = <f> in fun a1 -> let clo2 = clo1 a1 in fun a2 -> clo2 a2
        // (e.g. every `printfn "%d %d %d" x y z`). Closure conversion flattens the
        // lambda chain <f> into one n-ary closure but each `cloK aK` call passes a
        // single argument, so args 2..n arrived as stale registers (printfn's 3rd
        // arg printed garbage). When <f> is itself a lambda (pure), the adapter is
        // equivalent to <f>, so drop it and let the call site apply <f> directly.
        // Temporaries hoisted out of a partial-application adapter
        // (hoistPartialArgs) go above the binding, so `let g = <lambda>`
        // keeps the shape closure conversion recognises.
        let rec floatTemps (value: Expr) =
            match value with
            | Let(t, ty, rhs, inner) when t.StartsWith "$pa_" -> Let(t, ty, rhs, floatTemps inner)
            | _ -> Let(memberName v, lowerType v.FullType, value, body)
        match value with
        | Lambda _ when isEtaAdapterOf (memberName v) body -> value
        | _ -> floatTemps value

    | P.LetRec(bindings, body) ->
        let lowered = bindings |> List.map (fun (v, rhs, _dbg) ->
            let name = memberName v
            let parms, innerBody = extractLambdaParams rhs
            let typedParms = parms |> List.map (fun (n, t) -> (n, lowerType t))
            let retTy = lowerType innerBody.Type
            (name, typedParms, retTy, lowerExpr gen innerBody))
        LetRec(lowered, lowerExpr gen body)

    | P.Lambda(v, body) ->
        // Only the outermost lambda of a chain hoists (inner ones see the flag)
        let nested = inLambdaChain
        inLambdaChain <- (match body with P.Lambda _ -> true | _ -> false)
        let loweredBody = try lowerExpr gen body finally inLambdaChain <- nested
        let lam = Lambda(memberName v, lowerType v.FullType, loweredBody)
        // A partial application `f x` of a known function arrives as the
        // compiler-generated adapter `fun arg@ -> f x arg@`. F# evaluates the
        // supplied arguments when the partial application is made, so a
        // variable argument must be read now, not when the adapter runs
        // (`tab.[i] <- show i` in a loop captured the final i).
        // (adapter params: "argN@", or copies of the callee's parameter
        // names marked compiler-generated; a user's `fun () -> ..` has the
        // compiler-generated "unitVarN" and must keep reading at call time)
        if not nested
           && (v.LogicalName.EndsWith "@"
               || (v.IsCompilerGenerated && not (v.LogicalName.StartsWith "unitVar"))) then
            hoistPartialArgs gen lam
        else lam

    | P.ValueSet(v, value) when xheapEnabled && isModuleLevel v && isHeapRefType v.FullType ->
        let ty = lowerType v.FullType
        let tmp = gen.Fresh("xh")
        let addr = Builtin("obj_addr", [Var(tmp, ty)])
        let label = (match v.DeclaringEntity with Some e -> e.DisplayName + "." | None -> "") + v.DisplayName
        let a = gen.Fresh("xa")
        let onHit =
            match xheapUserCheck with
            | Some f -> Call(None, memberName f, [], TUnit, [Var(a, TInt W64); Lit(LString label)])
            | None -> Builtin("cpu_ud2", [])
        let check = Let(a, TInt W64, addr, xheapInlineCheck gen (Var(a, TInt W64)) onHit)
        Let(tmp, ty, lowerExpr gen value, Seq(check, Set(memberName v, Var(tmp, ty))))

    | P.ValueSet(v, value) ->
        Set(memberName v, lowerExpr gen value)

    // FCS wraps some property reads (e.g. option x.IsSome / x.Value) in an
    // application to unit although the callee's type is not a function:
    // applying a non-function is meaningless, so lower just the callee.
    | P.Application((P.Call(_, m, _, _, _) as f), _tyArgs, args)
        when m.IsPropertyGetterMethod
             && not (stripAbbr f.Type).IsFunctionType
             && not (stripAbbr f.Type).IsGenericParameter
             && args |> List.forall (fun a -> lowerType a.Type = TUnit) ->
        lowerExpr gen f

    | P.Application(f, _tyArgs, args) ->
        let fExpr = lowerExpr gen f
        args |> List.fold (fun acc arg -> Apply(acc, lowerExpr gen arg)) fExpr

    | P.Call(objOpt, m, _tyArgs1, tyArgs2, args) when int32Mode && int32Call m args expr.Type ->
        lowerInt32Call gen m args expr.Type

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
        if structLayouts.ContainsKey(typeName) then
            Lit(LInt 0L)  // struct records created via structAt, not constructors
        else
        let fieldNames =
            let ty = stripAbbr ty
            if ty.HasTypeDefinition then
                ty.TypeDefinition.FSharpFields |> Seq.map (fun f -> f.Name) |> Seq.toList
            else
                fields |> List.mapi (fun i _ -> sprintf "Field%d" i)
        Record(typeName, List.zip fieldNames (fields |> List.map (lowerExpr gen)))

    | P.FSharpFieldGet(Some expr, ty, field) ->
        let typeName = getTypeName ty
        match structLayouts.TryGetValue(typeName) with
        | true, fm ->
            let info = fm.[field.Name]
            let addr = Op(IAdd W64, [lowerExpr gen expr; Lit(LInt(int64 info.Offset))])
            if info.BitWidth = 0 then
                let raw = Builtin(sprintf "ptr_read%d" (info.Width * 8), [addr])
                // ptr_read8/16/32 zero-extend; a signed field (int, int16,
                // sbyte, also with units) sign-extends: x - ((x & sign) << 1)
                let signed =
                    let t = field.FieldType
                    let t = if t.IsAbbreviation then t.AbbreviatedType else t
                    t.HasTypeDefinition &&
                    (match safeFullName t.TypeDefinition with
                     | "System.Int32" | "System.Int16" | "System.SByte" -> true
                     | _ -> false)
                if signed && info.Width < 8 then
                    let sign = 1L <<< (info.Width * 8 - 1)
                    let tmp = gen.Fresh "sx"
                    Let(tmp, TInt W64, raw,
                        Op(ISub W64, [Var(tmp, TInt W64);
                                      Op(IShl W64, [Op(IAnd W64, [Var(tmp, TInt W64); Lit(LInt sign)]); Lit(LInt 1L)])]))
                else raw
            else
                let raw = Builtin(sprintf "ptr_read%d" (info.Width * 8), [addr])
                let shifted =
                    if info.BitOffset = 0 then raw
                    else Op(IShr W64, [raw; Lit(LInt(int64 info.BitOffset))])
                let mask = (1L <<< info.BitWidth) - 1L
                let v = Op(IAnd W64, [shifted; Lit(LInt mask)])
                // a full 32-bit bitfield of a signed type holds an int32 (as rbt
                // reads it); narrower bitfields stay unsigned
                let signed32 =
                    info.BitWidth = 32 &&
                    (let t = field.FieldType
                     let t = if t.IsAbbreviation then t.AbbreviatedType else t
                     t.HasTypeDefinition && safeFullName t.TypeDefinition = "System.Int32")
                if signed32 then
                    let tmp = gen.Fresh "sx"
                    Let(tmp, TInt W64, v,
                        Op(ISub W64, [Var(tmp, TInt W64);
                                      Op(IShl W64, [Op(IAnd W64, [Var(tmp, TInt W64); Lit(LInt 0x80000000L)]); Lit(LInt 1L)])]))
                else v
        | _ -> RecordGet(lowerExpr gen expr, field.Name)

    | P.FSharpFieldGet(None, _ty, field) ->
        Var(field.Name, lowerType field.FieldType)

    | P.FSharpFieldSet(Some expr, ty, field, value) ->
        let typeName = getTypeName ty
        match structLayouts.TryGetValue(typeName) with
        | true, fm ->
            let info = fm.[field.Name]
            let addr = Op(IAdd W64, [lowerExpr gen expr; Lit(LInt(int64 info.Offset))])
            if info.BitWidth = 0 then
                Builtin(sprintf "ptr_write%d" (info.Width * 8), [addr; lowerExpr gen value])
            else
                let mask = ((1L <<< info.BitWidth) - 1L) <<< info.BitOffset
                let old = Builtin(sprintf "ptr_read%d" (info.Width * 8), [addr])
                let cleared = Op(IAnd W64, [old; Lit(LInt(~~~mask))])
                let shifted = Op(IShl W64, [lowerExpr gen value; Lit(LInt(int64 info.BitOffset))])
                let masked = Op(IAnd W64, [shifted; Lit(LInt mask)])
                let merged = Op(IOr W64, [cleared; masked])
                Builtin(sprintf "ptr_write%d" (info.Width * 8), [addr; merged])
        | _ -> RecordSet(lowerExpr gen expr, field.Name, lowerExpr gen value)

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

/// --int32: calls whose result must be normalized or that need int32 semantics.
and private int32Call (m: FSharpMemberOrFunctionOrValue) (args: FSharpExpr list) (resTy: FSharpType) =
    match normOf resTy with
    | None -> false
    | Some _ ->
        match m.CompiledName, args with
        | ("op_Addition" | "op_Subtraction" | "op_Multiply" | "op_Division" | "op_Modulus" | "op_LeftShift" | "op_RightShift"), [a; _] -> normOf a.Type = normOf resTy
        | "op_UnaryNegation", [a] -> normOf a.Type = normOf resTy
        | ("ToInt" | "ToInt32" | "ToUInt32" | "ToInt16" | "ToUInt16" | "ToSByte" | "ToByte" | "ToChar" | "ToUInt" | "op_Explicit"), [a] ->
            // integer -> narrower integer (float conversions keep their builtin)
            let at = a.Type
            let at = if at.IsAbbreviation then at.AbbreviatedType else at
            at.HasTypeDefinition &&
            (match safeFullName at.TypeDefinition with
             | "System.Double" | "System.Single" | "System.Decimal" | "System.String" -> false
             | _ -> true)
        | _ -> false

and private lowerInt32Call (gen: NameGen) (m: FSharpMemberOrFunctionOrValue) (args: FSharpExpr list) (resTy: FSharpType) : Expr =
    let la = args |> List.map (lowerExpr gen)
    let norm e = normInt resTy e
    let signed = match normOf resTy with Some n -> n.StartsWith "sx" | None -> false
    match m.CompiledName, la with
    | "op_Addition", [a; b] -> norm (Op(IAdd W64, [a; b]))
    | "op_Subtraction", [a; b] -> norm (Op(ISub W64, [a; b]))
    | "op_Multiply", [a; b] -> norm (Op(IMul W64, [a; b]))
    | "op_UnaryNegation", [a] -> norm (Op(INeg W64, [a]))
    | "op_LeftShift", [a; b] -> norm (Op(IShl W64, [a; Op(IAnd W64, [b; Lit(LInt 31L)])]))
    | "op_RightShift", [a; b] ->
        // normalized operand: sar on a sign-extended value is int >>>, and on a
        // zero-extended (unsigned) value it equals shr
        norm (Op(IShr W64, [a; Op(IAnd W64, [b; Lit(LInt 31L)])]))
    | ("op_Division" | "op_Modulus") as op, [a; b] ->
        let isDiv = op = "op_Division"
        let mk x y = if isDiv then Op(IDiv W64, [x; y]) else Op(IRem W64, [x; y])
        if signed && normOf resTy = Some "sx32" then
            // MIN / -1 and MIN % -1 throw (OverflowException in .NET)
            let ta = gen.Fresh "da"
            let tb = gen.Fresh "db"
            let va = Var(ta, TInt W64)
            let vb = Var(tb, TInt W64)
            Let(ta, TInt W64, a,
                Let(tb, TInt W64, b,
                    If(Op(ICmp(W64, Eq), [vb; Lit(LInt -1L)]),
                       If(Op(ICmp(W64, Eq), [va; Lit(LInt (int64 System.Int32.MinValue))]),
                          Throw(Lit(LInt 0L)),
                          norm (mk va vb)),
                       norm (mk va vb))))
        else norm (mk a b)
    | _, [a] -> norm a                                       // integer conversions
    | _ -> failwithf "lowerInt32Call: %s" m.CompiledName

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
        match tryLowerOperator gen m loweredArgs with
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
        | "Compare", [a; b] ->
            Some(If(Op(ICmp(w, Lt), [a; b]), Lit(LInt -1L),
                    If(Op(ICmp(w, Gt), [a; b]), Lit(LInt 1L), Lit(LInt 0L))))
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
    // Literal text from %% escapes, carried into the next segment's literal
    let mutable pending = ""
    while i < fmt.Length do
        if fmt.[i] = '%' && i + 1 < fmt.Length then
            let litText = pending + (if i > litStart then fmt.[litStart..i-1] else "")
            let spec = fmt.[i + 1]
            if spec = '%' then
                // %% → literal %, accumulated into the next literal
                pending <- litText + "%"
                i <- i + 2
                litStart <- i
            else
                let lit = if litText.Length > 0 then Some litText else None
                pending <- ""
                result <- result @ [(lit, Some spec)]
                i <- i + 2
                litStart <- i
        else
            i <- i + 1
    // Trailing literal
    let trailing = pending + (if litStart < fmt.Length then fmt.[litStart..fmt.Length-1] else "")
    if trailing.Length > 0 then
        result <- result @ [(Some trailing, None)]
    result

and private desugarPrintfn (gen: NameGen) (fmt: string) (withNewline: bool) : Expr =
    let segments = parseFormatSegments fmt
    // Collect specifiers to determine how many args we need
    let specifiers = segments |> List.choose (fun (_, spec) -> spec)
    if specifiers.IsEmpty then
        // No format specifiers: `printfn "text"` has type unit (FCS does not
        // apply it to anything), so print directly. Wrapping this in a lambda
        // made every argument-less printfn a silent no-op.
        let text = segments |> List.choose fst |> String.concat ""
        let printName = if withNewline then "print_str_ln" else "print_str"
        Builtin(printName, [Lit(LString text)])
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
            | Some _ ->
                // Other specifiers (%x, %A, %c, ...): no dedicated printer, print
                // the raw integer, but always consume the argument so the
                // following specifiers stay aligned with their arguments.
                bodyParts <- bodyParts @ [Builtin("print_int", [Var(argNames.[argIdx], argTypes.[argIdx])])]
                argIdx <- argIdx + 1
            | None -> ()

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
        // No format specifiers: `sprintf "text"` has type string, so it is the
        // literal itself (not a function of unit).
        Lit(LString(segments |> List.choose fst |> String.concat ""))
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
    Let(lenV, TInt W32, Call(None, "$rt_listLength", [], TInt W32, [lstR]),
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
    // ── Check for [<CompilerIntrinsic>] attribute ──
    let intrinsicName =
        m.Attributes |> Seq.tryPick (fun attr ->
            let attrName = attr.AttributeType.DisplayName
            if attrName = "CompilerIntrinsicAttribute" || attrName = "CompilerIntrinsic" then
                match attr.ConstructorArguments |> Seq.toList with
                | [(_ty, (:? string as iname))] -> Some iname
                | _ -> None
            else None)
    match intrinsicName with
    | Some "overlay_size_of" ->
        // overlaySizeOf<'T> (): byte span of a [<Struct>] layout record, a
        // compile-time constant: max over fields of offset + container width
        // (no tail padding; bitfield containers count as 4 bytes)
        let tyName =
            match tyArgs with
            | [t] ->
                let rec strip (t: FSharpType) = if t.IsAbbreviation then strip t.AbbreviatedType else t
                let t = strip t
                if t.HasTypeDefinition then t.TypeDefinition.DisplayName else t.Format(FSharpDisplayContext.Empty)
            | _ -> "?"
        match structLayouts.TryGetValue tyName with
        | true, fields ->
            let size = fields |> Seq.fold (fun acc (KeyValue(_, f)) -> max acc (f.Offset + f.Width)) 0
            Lit(LInt (int64 size))
        | _ ->
            failwithf "overlaySizeOf<%s>: not a [<Struct>] layout record (only struct records declared before the call have a layout)" tyName
    | Some "struct_at" ->
        match loweredArgs with [a] -> a | _ -> Builtin("struct_at", loweredArgs)
    | Some "type_id_of" ->
        // typeIdOf<'T> () for a (non-struct) record type: the typeId in the
        // header of every 'T object, resolved by CodeGen
        match tyArgs with
        | [t] ->
            let t = stripAbbr t
            if t.HasTypeDefinition && t.TypeDefinition.IsFSharpRecord && not t.TypeDefinition.IsValueType then
                Builtin(sprintf "type_id_of:%s/0/%d" (getTypeName t) t.TypeDefinition.FSharpFields.Count, [])
            else failwithf "typeIdOf<%s>: only (non-struct) record types have a type id" (t.Format(FSharpDisplayContext.Empty))
        | _ -> failwith "typeIdOf: expects one type argument"
    | Some builtinName when int32Mode && (m.ReturnParameter.Type |> normOf).IsSome
                            && not (builtinName.StartsWith "ptr_read8") && not (builtinName.StartsWith "ptr_read16") ->
        // --int32: an intrinsic returning int (ptrRead32 = the raw 32-bit
        // pattern as an int32, portIn32, cpuid ...) is normalized
        normInt m.ReturnParameter.Type (Builtin(builtinName, loweredArgs))
    | Some builtinName ->
        Builtin(builtinName, loweredArgs)
    | None ->

    // ── Ref cell property accessors ──
    let isRefType =
        m.DeclaringEntity
        |> Option.map (fun e -> let fn = safeFullName e in fn = "Microsoft.FSharp.Core.FSharpRef`1" || fn.Contains("FSharpRef"))
        |> Option.defaultValue false

    // Option / list instance members (x.IsSome, x.Value, l.Length, ...):
    // without these they fell through to a virtual method call through the
    // object's first slot and crashed.
    let declFull = m.DeclaringEntity |> Option.map safeFullName |> Option.defaultValue ""
    let isOptionType = declFull = "Microsoft.FSharp.Core.FSharpOption`1"
    let isListType = declFull = "Microsoft.FSharp.Collections.FSharpList`1"
    match name, objOpt with
    | "get_IsSome", Some obj when isOptionType -> UnionTest(lowerExpr gen obj, 1)
    | "get_IsNone", Some obj when isOptionType -> UnionTest(lowerExpr gen obj, 0)
    | "get_Value", Some obj when isOptionType -> UnionField(lowerExpr gen obj, 1, 0)
    | "get_IsSome", None when isOptionType && loweredArgs.Length = 1 -> UnionTest(loweredArgs.Head, 1)
    | "get_IsNone", None when isOptionType && loweredArgs.Length = 1 -> UnionTest(loweredArgs.Head, 0)
    | "get_Length", Some obj when isListType -> Call(None, "$rt_listLength", [], TUnknown, [lowerExpr gen obj])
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
                let ft = stripAbbr rawF.Type
                if ft.IsFunctionType then lowerType (ft.GenericArguments |> Seq.head)
                else TUnknown
            Lambda(v, vTy, Apply(g, Apply(f, Var(v, vTy))))
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "op_ComposeLeft" ->
        match loweredArgs, rawArgs with
        | [g; f], [_; rawF] ->
            let v = gen.Fresh("v")
            let vTy =
                let ft = stripAbbr rawF.Type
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

    // ── List.append (a @ b) → runtime call ──
    | "op_Append" | "Append" ->
        match loweredArgs with
        | [a; b] -> Call(None, "$rt_listAppend", [], TUnknown, [a; b])
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.map f list → runtime call ──
    | "Map" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] -> Call(None, "$rt_listMap", [], TUnknown, [f; lst])
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.filter f list → runtime call ──
    | "Filter" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] -> Call(None, "$rt_listFilter", [], TUnknown, [f; lst])
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.fold f acc list → runtime call ──
    | "Fold" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; acc; lst] -> Call(None, "$rt_listFold", [], TUnknown, [f; acc; lst])
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.length list → runtime call ──
    | "Length" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] -> Call(None, "$rt_listLength", [], TUnknown, [lst])
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.head → first element (inline, single instruction) ──
    | "Head" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] -> UnionField(lst, 1, 0)
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.tail → rest of list (inline, single instruction) ──
    | "Tail" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] -> UnionField(lst, 1, 1)
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.isEmpty → check if empty (inline, single instruction) ──
    | "IsEmpty" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] -> UnionTest(lst, 0)
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.rev → runtime call ──
    | "Reverse" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] -> Call(None, "$rt_listRev", [], TUnknown, [Union("FSharpList", "Empty", 0, []); lst])
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.sum → fold with + via runtime ──
    | "Sum" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [lst] ->
            let accN = gen.Fresh("a")
            let xN = gen.Fresh("x")
            let addFn = Lambda(accN, TInt W32, Lambda(xN, TInt W32, Op(IAdd W32, [Var(accN, TInt W32); Var(xN, TInt W32)])))
            Call(None, "$rt_listFold", [], TUnknown, [addFn; Lit(LInt 0L); lst])
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.iter f list → runtime call ──
    | "Iterate" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] -> Call(None, "$rt_listIter", [], TUnknown, [f; lst])
        | _ ->
            let target = objOpt |> Option.map (lowerExpr gen)
            Call(target, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.exists → runtime call ──
    | "Exists" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] -> Call(None, "$rt_listExists", [], TUnknown, [f; lst])
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    // ── List.forall → runtime call ──
    | "ForAll" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] -> Call(None, "$rt_listForall", [], TUnknown, [f; lst])
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.collect f list → runtime call ──
    | "Collect" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [f; lst] -> Call(None, "$rt_listCollect", [], TUnknown, [f; lst])
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)

    // ── List.sortBy / List.sort → convert to array and back ──
    | "SortWith" when m.DeclaringEntity.IsSome && safeFullName m.DeclaringEntity.Value = "Microsoft.FSharp.Collections.ListModule" ->
        match loweredArgs with
        | [cmp; lst] ->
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

    // ── Cleaner API (redirected to runtime function) ──
    | "registerCleaner" ->
        match loweredArgs with
        | [obj; callback] -> Call(None, "$rt_registerCleaner", [], TUnit, [obj; callback])
        | _ -> Call(None, name, tyArgs |> List.map lowerType, returnTy, loweredArgs)
    | "cleanerCount" ->
        Call(None, "$rt_cleanerCount", [], TInt W64, [])
    | "cleanerCap" ->
        Call(None, "$rt_cleanerCap", [], TInt W64, [])
    | "cleanerTableGrow" ->
        Call(None, "$rt_cleanerTableGrow", [], TInt W64, loweredArgs)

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
        // Crypto intrinsic stubs (userPrelude) are never called as functions;
        // dropping them keeps images that don't use crypto byte-identical.
        elif isCryptoIntrinsicStub v then []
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

and private isCryptoIntrinsicStub (v: FSharpMemberOrFunctionOrValue) =
    v.Attributes |> Seq.exists (fun attr ->
        let n = attr.AttributeType.DisplayName
        (n = "CompilerIntrinsicAttribute" || n = "CompilerIntrinsic")
        && (match attr.ConstructorArguments |> Seq.toList with
            | [(_, (:? string as iname))] -> iname.StartsWith("crypto_")
            | _ -> false))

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

    elif entity.IsFSharpRecord && entity.IsValueType then
        // Struct record: compute sequential layout with natural alignment + bitfield packing
        let structFields =
            entity.FSharpFields |> Seq.toList |> List.fold (fun (acc, off, bitAccum) f ->
                match tryGetBitsAttr f with
                | Some n ->
                    // Bitfield: pack into 32-bit container
                    let (containerOff, newBitAccum) =
                        if bitAccum + n > 32 then
                            // Doesn't fit — start a new 32-bit word (advance past current container)
                            let pastCurrent = if bitAccum > 0 then off + 4 else off
                            let aligned = (pastCurrent + 3) / 4 * 4
                            (aligned, 0)
                        else
                            // First bitfield in a new container? Align to 4
                            let aligned = if bitAccum = 0 then (off + 3) / 4 * 4 else off
                            (aligned, bitAccum)
                    let info = { Name = f.Name; Offset = containerOff; Width = 4; BitOffset = newBitAccum; BitWidth = n }
                    // Don't advance byte offset until the word is closed by a non-bitfield
                    (acc @ [info], containerOff, newBitAccum + n)
                | None ->
                    // Non-bitfield: close any open bitfield word
                    let baseOff =
                        if bitAccum > 0 then off + 4  // advance past the open 32-bit word
                        else off
                    let w = fieldWidthFromFCS f.FieldType
                    let aligned = (baseOff + w - 1) / w * w
                    let info = { Name = f.Name; Offset = aligned; Width = w; BitOffset = 0; BitWidth = 0 }
                    (acc @ [info], aligned + w, 0)
            ) ([], 0, 0) |> fun (fields, _, _) -> fields
        structLayouts.[entity.DisplayName] <- structFields |> List.map (fun f -> f.Name, f) |> Map.ofList
        let extraDecls = userDecls |> List.collect (lowerDeclaration gen)
        TypeDecl(entity.DisplayName, StructDef structFields) :: extraDecls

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
