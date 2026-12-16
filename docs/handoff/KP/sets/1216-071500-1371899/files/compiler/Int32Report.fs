/// --int32-report: porting worklist for standard F# int32 semantics.
///
/// Walks the FCS typed tree of the checked project and lists every site whose
/// behaviour changes when `int` becomes a 32-bit value (today fsc keeps every
/// `int` in a 64-bit register). Output only; compilation is unchanged.
///
/// TSV, one site per row, header line first, sorted by file/line/col,
/// deduplicated per (file, line, col, category):
///   file line col endLine endCol function category confidence
///   binding declType callee origin snippet detail
/// Categories:
///   ARITH    int + - * neg <<< whose result can leave the int32 range
///   SHIFT32  int shift by a constant >= 32, or by a non-constant count
///   PTR      an int used as an address: an address parameter of an
///            intrinsic, or any argument whose value comes from an address
///            producer (origin column)
///   RING32   ptrWrite32/ptrWrite32Idx/ptrWrite32Off storing an address
///   CONV     int <-> int64/uint64/nativeint/uint32 conversion whose
///            behaviour changes (sign extension / truncation)
///   HEX      int literal written in hex with the top bit set (negative int32)
///   DIV      int division/remainder (MIN / -1, truncation of wide operands)
///   GLOBAL   module-level heap value (array, record, union, string, closure):
///            reached from a spawned proc it is cross-proc sharing; module
///            scalars are fine (RC.md 9.3) and are not listed
/// confidence: certain | likely | possible.
/// A last column `key` (file|function|category|FNV-1a of the snippet|n) stays
/// stable across line shifts, for diffs between runs.
/// Origins cross one call level: an argument whose value comes from a producer
/// gives the callee's parameter that origin (detail names the call site).
/// FSC_INT32_REPORT_FILES / --int32-report-files a.fs,b.fs: only rows of files
/// whose path ends with one of those.
module Fsc.Int32Report

open System
open System.IO
open System.Collections.Generic
open FSharp.Compiler.Symbols
open FSharp.Compiler.Text

module P = FSharp.Compiler.Symbols.FSharpExprPatterns

type private Row =
    { File: string; Line: int; Col: int; EndLine: int; EndCol: int
      Func: string; Cat: string; Conf: string; Binding: string; DeclType: string
      Callee: string; Origin: string; Snippet: string; Detail: string }

/// Calls whose result is an address (or a full 64-bit word).
let private producers =
    set [ "ptrRead64"; "objAddr"; "bufAddr"; "ctxRead64"; "ctxSelfAddr"; "cpuRdtsc"
          "cpuReadMsr"; "cpuReadCr0"; "cpuReadCr3"; "cpuReadCr4"; "cpuReadRsp"
          "msgPayload"; "cleanerTableGrow"; "cpuXchg64"; "cpuVmread" ]
let private isProducer (n: string) = producers.Contains n || n.StartsWith "pageAlloc"

/// Intrinsic parameter names that carry an address.
let private addrParam (n: string) =
    let l = n.ToLowerInvariant()
    l = "addr" || l = "dst" || l = "src" || l = "base" || l = "ptr" || l = "p" || l = "a"
    || l = "closureptr" || l = "newbase" || l = "desc" || l = "region"
    || l.Contains "addr" || l.EndsWith "ptr" || l.EndsWith "base"

/// Strip abbreviations and units of measure (KPtr = int64<kptr> -> int64).
let rec private strip (t: FSharpType) =
    if t.IsAbbreviation then strip t.AbbreviatedType
    elif t.HasTypeDefinition && (try t.TypeDefinition.IsFSharpAbbreviation with _ -> false) then
        strip t.TypeDefinition.AbbreviatedType
    else t

let private fullName (t: FSharpType) =
    try
        let t = strip t
        let n = if t.HasTypeDefinition then defaultArg t.TypeDefinition.TryFullName "" else ""
        let n =
            if t.HasTypeDefinition && t.GenericArguments.Count = 1 && t.GenericArguments.[0].IsMeasureType
               || n = "" && t.HasTypeDefinition then
                match t.TypeDefinition.DisplayName with
                | "int" | "int32" -> "System.Int32"
                | "int64" -> "System.Int64"
                | "uint64" -> "System.UInt64"
                | "nativeint" -> "System.IntPtr"
                | "unativeint" -> "System.UIntPtr"
                | "float" | "float32" | "decimal" | "int16" | "sbyte" | "uint32" | "uint16" | "byte" -> "System.Measured"
                | _ -> n
            else n
        match n with   // measure-annotated primitives (int<pid>, int64<kptr>)
        | "Microsoft.FSharp.Core.int`1" | "Microsoft.FSharp.Core.int32`1" -> "System.Int32"
        | "Microsoft.FSharp.Core.int64`1" -> "System.Int64"
        | "Microsoft.FSharp.Core.uint64`1" -> "System.UInt64"
        | "Microsoft.FSharp.Core.nativeint`1" -> "System.IntPtr"
        | "Microsoft.FSharp.Core.unativeint`1" -> "System.UIntPtr"
        | n when n.StartsWith "Microsoft.FSharp.Core." && n.EndsWith "`1" && not (n.Contains "List" || n.Contains "Option" || n.Contains "Ref") -> "System.Measured"
        | n -> n
    with _ -> ""

let private isInt (t: FSharpType) = fullName t = "System.Int32"
let private isWide (t: FSharpType) =
    match fullName t with
    | "System.Int64" | "System.UInt64" | "System.IntPtr" | "System.UIntPtr" -> true
    | _ -> false

let private isHeap (t: FSharpType) =
    try
        let t = strip t
        if t.IsFunctionType then true
        elif (match fullName t with
              | "System.Int32" | "System.Int64" | "System.UInt64" | "System.IntPtr" | "System.UIntPtr"
              | "System.Measured" -> true
              | n -> n.StartsWith "System." && (strip t).TypeDefinition.IsValueType) then false
        elif t.HasTypeDefinition then
            let td = t.TypeDefinition
            td.IsArrayType || (not td.IsValueType && not td.IsEnum && not td.IsMeasure
                               && defaultArg td.TryFullName "" <> "Microsoft.FSharp.Core.Unit")
        else false
    with _ -> false

let private fmtType (t: FSharpType) =
    try t.Format(FSharpDisplayContext.Empty) with _ -> "?"

let private isIntrinsic (m: FSharpMemberOrFunctionOrValue) =
    try
        m.Attributes |> Seq.exists (fun a ->
            let n = a.AttributeType.DisplayName
            n = "CompilerIntrinsicAttribute" || n = "CompilerIntrinsic")
    with _ -> false

let rec private stripDbg (e: FSharpExpr) =
    match e with
    | P.DebugPoint(_, inner) -> stripDbg inner
    | _ -> e

/// `rawWord x` / `kRaw k` (os/addr.fs): int here, int64 under ADDR64, so an
/// address argument built with them is already ported.
let private rawWordFns = set [ "rawWord"; "kRaw" ]
let private isRawWord (e: FSharpExpr) =
    match stripDbg e with
    | P.Call(_, m, _, _, _) -> rawWordFns.Contains m.DisplayName
    | P.Application(f, _, _) ->
        (match stripDbg f with
         | P.Value v -> rawWordFns.Contains v.DisplayName
         | P.Call(_, m, _, _, []) -> rawWordFns.Contains m.DisplayName
         | _ -> false)
    | _ -> false

let private constInt (e: FSharpExpr) =
    match stripDbg e with
    | P.Const((:? int as v), _) -> Some (int64 v)
    | _ -> None

type private Ctx(files: Dictionary<string, string[]>) =
    let rows = List<Row>()
    let origins = Dictionary<FSharpMemberOrFunctionOrValue, string>(HashIdentity.Structural)
    let via = Dictionary<FSharpMemberOrFunctionOrValue, string>(HashIdentity.Structural)
    let paramOrigins = Dictionary<string, string * string>()
    member val Collect = false with get, set
    member _.Rows = rows
    member _.Origins = origins
    member _.Via = via
    member _.ParamOrigins = paramOrigins
    member _.Snippet(r: range) =
        let lines =
            match files.TryGetValue r.FileName with
            | true, ls -> ls
            | _ ->
                let ls = try File.ReadAllLines r.FileName with _ -> [||]
                files.[r.FileName] <- ls
                ls
        if r.StartLine >= 1 && r.StartLine <= lines.Length then
            let l = lines.[r.StartLine - 1]
            let s = min r.StartColumn l.Length
            let e = if r.EndLine = r.StartLine then min r.EndColumn l.Length else l.Length
            let t = l.Substring(s, max 0 (e - s))
            let t = if t.Length > 80 then t.Substring(0, 80) else t
            t.Replace("\t", "\\t").Replace("\r", "")
        else ""

let private wideConv = set [ "ToInt64"; "ToUInt64"; "ToIntPtr"; "ToUIntPtr" ]
let private narrowConv = set [ "ToInt"; "ToInt32"; "ToUInt32" ]

/// Root binding of an expression: the variable its value mostly comes from.
let rec private binding (e: FSharpExpr) : FSharpMemberOrFunctionOrValue option =
    match stripDbg e with
    | P.Value v -> Some v
    | P.Call(None, m, _, _, []) when (try m.IsModuleValueOrMember with _ -> false) -> Some m
    | P.Call(_, m, _, _, args) when m.CompiledName.StartsWith "op_" || m.CompiledName.StartsWith "To" ->
        args |> List.tryPick binding
    | P.Coerce(_, x) -> binding x
    | _ -> None

/// Producer an expression's value flows from ("" if none known).
let rec private origin (c: Ctx) (e: FSharpExpr) : string =
    match stripDbg e with
    | P.Value v ->
        match c.Origins.TryGetValue v with
        | true, o -> o
        | _ -> ""
    | P.Call(_, m, _, _, args) ->
        let n = m.DisplayName
        if isProducer n || isProducer m.CompiledName then n
        elif args.IsEmpty && c.Origins.ContainsKey m then c.Origins.[m]   // module value read
        elif narrowConv.Contains m.CompiledName then ""   // explicit int (...) ends the origin
        elif m.CompiledName.StartsWith "op_" || m.CompiledName.StartsWith "To" then
            args |> List.map (origin c) |> List.tryFind (fun o -> o <> "") |> Option.defaultValue ""
        else ""
    | P.Application(f, _, args) ->
        match stripDbg f with
        | P.Value v when isProducer v.DisplayName -> v.DisplayName
        | _ -> ""
    | P.Coerce(_, x) -> origin c x
    | _ -> ""

let private add (c: Ctx) (r: range) (func: string) (cat: string) (conf: string)
                (b: FSharpMemberOrFunctionOrValue option) (callee: string) (orig: string) (detail: string) =
    let bn, bt =
        match b with
        | Some v -> v.DisplayName, (try fmtType v.FullType with _ -> "?")
        | None -> "", ""
    let detail =
        match b with
        | Some v when orig <> "" ->
            match c.Via.TryGetValue v with
            | true, site -> detail + sprintf " [param %s gets %s at %s]" v.DisplayName orig site
            | _ -> detail
        | _ -> detail
    if not c.Collect then
     c.Rows.Add
        { File = r.FileName; Line = r.StartLine; Col = r.StartColumn + 1
          EndLine = r.EndLine; EndCol = r.EndColumn + 1
          Func = func; Cat = cat; Conf = conf; Binding = bn; DeclType = bt
          Callee = callee; Origin = orig; Snippet = c.Snippet r; Detail = detail }

let private arithOps = set [ "op_Addition"; "op_Subtraction"; "op_Multiply"; "op_UnaryNegation"; "op_LeftShift" ]
let private shiftOps = set [ "op_LeftShift"; "op_RightShift" ]
let private divOps = set [ "op_Division"; "op_Modulus" ]
let private ring32 = set [ "ptrWrite32"; "ptrWrite32Idx"; "ptrWrite32Off" ]

let rec private walk (c: Ctx) (func: string) (e: FSharpExpr) : unit =
    let r = e.Range
    match e with
    | P.Let((v, rhs, _), _) ->
        let o = origin c rhs
        if o <> "" then c.Origins.[v] <- o
    | P.ValueSet(v, rhs) ->
        let o = origin c rhs
        if o <> "" then c.Origins.[v] <- o
    | P.Const((:? int as v), _) when v < 0 ->
        let s = c.Snippet r
        if s.StartsWith "0x" || s.StartsWith "0X" then
            add c r func "HEX" "possible" None "" ""
                (sprintf "literal %s is int32 %d (64-bit today: %d; as an address use %sL)" s v (int64 v) s)
    | P.Call(_, m, _, _, args) ->
        let cn = m.CompiledName
        let dn = m.DisplayName
        if arithOps.Contains cn && isInt e.Type then
            let o = args |> List.map (origin c) |> List.tryFind ((<>) "") |> Option.defaultValue ""
            let consts = args |> List.map constInt
            let allConst = consts |> List.forall Option.isSome
            if allConst then
                let vs = consts |> List.map Option.get
                let res =
                    match cn, vs with
                    | "op_Addition", [a; b] -> a + b
                    | "op_Subtraction", [a; b] -> a - b
                    | "op_Multiply", [a; b] -> a * b
                    | "op_UnaryNegation", [a] -> -a
                    | "op_LeftShift", [a; b] -> a <<< int b
                    | _, _ -> 0L
                if res > int64 UInt32.MaxValue || res < int64 Int32.MinValue then
                    add c r func "ARITH" "certain" None dn "" (sprintf "constant result %d leaves 32 bits" res)
                elif res > int64 Int32.MaxValue then
                    // e.g. 1 <<< 31: same 32-bit pattern under int32 (correct as a
                    // mask against ptrRead32); differs only if used as a 64-bit value
                    add c r func "ARITH" "possible" None dn ""
                        (sprintf "constant %d (0x%X) becomes int32 %d: same 32-bit pattern; check only if used as a 64-bit value" res res (int32 res))
            else
                let conf = if o <> "" then "likely" else "possible"
                add c r func "ARITH" conf (args |> List.tryPick binding) dn o
                    (if o <> "" then sprintf "operand flows from %s (an address or 64-bit value)" o else "")
        if shiftOps.Contains cn && isInt e.Type then
            match args with
            | [_; cnt] ->
                match constInt cnt with
                | Some k when k >= 32L ->
                    add c r func "SHIFT32" "certain" (binding args.Head) dn (origin c args.Head)
                        (sprintf "count %d is masked to %d under int32" k (k &&& 31L))
                | Some _ -> ()
                | None ->
                    add c r func "SHIFT32" "possible" (binding args.Head) dn (origin c args.Head)
                        "non-constant count (masked to 5 bits under int32)"
            | _ -> ()
        if divOps.Contains cn && isInt e.Type then
            add c r func "DIV" "possible" (args |> List.tryPick binding) dn
                (args |> List.map (origin c) |> List.tryFind ((<>) "") |> Option.defaultValue "") ""
        if wideConv.Contains cn then
            match args with
            | [a] when isInt a.Type && origin c a = "" ->
                // widening a producer's value (int64 (ptrRead64 p)) is the ported
                // form: those producers return int64 under --int32
                add c r func "CONV" "possible" (binding a) dn ""
                    "int -> 64-bit: sign-extends a 32-bit value under int32 (no-op today)"
            | _ -> ()
        if narrowConv.Contains cn then
            match args with
            | [a] when isWide a.Type ->
                let o = origin c a
                // explicit narrowing is the porter's statement; review only
                add c r func "CONV" "possible" (binding a) dn o
                    "64-bit -> int: truncates to 32 bits under int32 (keeps 64 bits today)"
            | _ -> ()
        // one-level cross-function origin: remember producer-valued arguments
        if c.Collect && not (cn.StartsWith "op_") && not (cn.StartsWith "To") then
            let key = (try m.FullName with _ -> dn) + "@" + (try m.DeclarationLocation.ToString() with _ -> "")
            let site = sprintf "%s:%d" (Path.GetFileName r.FileName) r.StartLine
            for i in 0 .. args.Length - 1 do
                let o = origin c args.[i]
                let k = key + "#" + string i
                if o <> "" && not (c.ParamOrigins.ContainsKey k) then
                    c.ParamOrigins.[k] <- (o, site)
        // address arguments
        let intrinsic = isIntrinsic m
        let pnames =
            try m.CurriedParameterGroups |> Seq.collect id |> Seq.map (fun p -> defaultArg p.Name "") |> List.ofSeq
            with _ -> []
        args |> List.iteri (fun i a ->
            if isInt a.Type && not (isRawWord a) then
                let o = origin c a
                let pn = if i < pnames.Length then pnames.[i] else ""
                if intrinsic && addrParam pn then
                    add c a.Range func "PTR" "certain" (binding a) dn o
                        (sprintf "address parameter '%s' of intrinsic %s (int64 under int32)" pn dn)
                elif o <> "" && not (cn.StartsWith "op_") && not (cn.StartsWith "To") then
                    add c a.Range func "PTR" "likely" (binding a) dn o
                        (sprintf "argument %d ('%s') carries a value from %s" (i + 1) pn o))
        if ring32.Contains dn then
            match List.tryLast args with
            | Some v ->
                let o = origin c v
                if o <> "" then
                    add c r func "RING32" "likely" (binding v) dn o
                        (sprintf "32-bit store of a value from %s (truncated above 4 GiB)" o)
            | None -> ()
    | _ -> ()
    let subs = try e.ImmediateSubExpressions with _ -> []
    for s in subs do walk c func s

let rec private walkDecl (c: Ctx) (d: FSharpImplementationFileDeclaration) =
    match d with
    | FSharpImplementationFileDeclaration.Entity(_, subs) -> for s in subs do walkDecl c s
    | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(v, args, body) ->
        let isGlobal =
            args.IsEmpty && (try v.IsModuleValueOrMember with _ -> false)
            && not (try v.FullType.IsFunctionType with _ -> true)
        if isGlobal then
            let o = origin c body
            if o <> "" then c.Origins.[v] <- o
            if isHeap v.FullType && not v.IsCompilerGenerated then
                add c v.DeclarationLocation v.DisplayName "GLOBAL"
                    (if v.IsMutable then "likely" else "possible") (Some v) "" o
                    (sprintf "module-level %s heap value (%s): cross-proc if a spawned proc reaches it"
                        (if v.IsMutable then "mutable" else "immutable") (fmtType v.FullType))
        let key = (try v.FullName with _ -> v.DisplayName) + "@" + (try v.DeclarationLocation.ToString() with _ -> "")
        args |> List.concat |> List.iteri (fun i p ->
            match c.ParamOrigins.TryGetValue(key + "#" + string i) with
            | true, (o, site) -> c.Origins.[p] <- o; c.Via.[p] <- site
            | _ -> ())
        walk c v.DisplayName body
    | FSharpImplementationFileDeclaration.InitAction(e) -> walk c "(init)" e

/// Write the report for the checked implementation files (skips the
/// generated prelude). Returns the number of rows.
let run (files: FSharpImplementationFileContents list) (outPath: string) : int =
    let user = files |> List.filter (fun f -> not (Path.GetFileName(f.FileName).StartsWith "_prelude"))
    let pass (c: Ctx) =
        for f in user do
            for d in f.Declarations do
                try walkDecl c d with ex -> eprintfn "[int32-report] %s: %s" f.FileName ex.Message
    // pass 1: collect producer-valued call arguments; pass 2: report
    let c1 = Ctx(Dictionary())
    c1.Collect <- true
    pass c1
    let c = Ctx(Dictionary())
    for kv in c1.ParamOrigins do c.ParamOrigins.[kv.Key] <- kv.Value
    pass c
    let cwd = Directory.GetCurrentDirectory()
    let rel (p: string) = try Path.GetRelativePath(cwd, p) with _ -> p
    let only =
        match Environment.GetEnvironmentVariable "FSC_INT32_REPORT_FILES" with
        | null | "" -> [||]
        | s -> s.Split([| ','; ' ' |], StringSplitOptions.RemoveEmptyEntries)
    let keep (r: Row) =
        only.Length = 0 || (let p = (rel r.File).Replace('\\', '/') in only |> Array.exists (fun o -> p.EndsWith o))
    let seen = HashSet<string>()
    let rows =
        c.Rows
        |> Seq.filter keep
        |> Seq.filter (fun r -> seen.Add(sprintf "%s|%d|%d|%s" r.File r.Line r.Col r.Cat))
        |> Seq.sortBy (fun r -> r.File, r.Line, r.Col, r.Cat)
        |> List.ofSeq
    let fnv (s: string) =
        let mutable h = 2166136261u
        for ch in Text.Encoding.UTF8.GetBytes s do h <- (h ^^^ uint32 ch) * 16777619u
        h
    let keyCount = Dictionary<string, int>()
    use w = new StreamWriter(outPath)
    w.WriteLine "file\tline\tcol\tendLine\tendCol\tfunction\tcategory\tconfidence\tbinding\tdeclType\tcallee\torigin\tsnippet\tdetail\tkey"
    for r in rows do
        let k0 = sprintf "%s|%s|%s|%08x" (rel r.File) r.Func r.Cat (fnv r.Snippet)
        let n = match keyCount.TryGetValue k0 with | true, n -> n + 1 | _ -> 0
        keyCount.[k0] <- n
        w.WriteLine(String.Join("\t",
            [| rel r.File; string r.Line; string r.Col; string r.EndLine; string r.EndCol; r.Func
               r.Cat; r.Conf; r.Binding; r.DeclType; r.Callee; r.Origin; r.Snippet; r.Detail.Replace("\t", " ")
               sprintf "%s|%d" k0 n |]))
    let counts = rows |> List.countBy (fun r -> r.Cat) |> List.map (fun (k, n) -> sprintf "%s=%d" k n) |> String.concat " "
    eprintfn "[int32-report] %d site(s) -> %s (%s)" rows.Length outPath counts
    rows.Length
