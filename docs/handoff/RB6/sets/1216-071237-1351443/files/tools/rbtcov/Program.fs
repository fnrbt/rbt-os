// tools/rbtcov: the W7 coverage harness. Every os/*.fs through rbt-compiler's F# front end,
// lowering and AOT (Js.Native.AotFrontDoor, all packs it installs), nothing run.
//
// usage: Cov <fscRoot> <outDir> [--list FILE | --files f1 f2 ...] [--only REGEX] [--no-lower]
//            [--prelude FILE] [--define SYM]... [--no-stub-missing]
//
// 1. The prelude is fscRoot/compiler/Main.fs's userPrelude (regenerated), or --prelude FILE.
// 2. FCS checks prelude + files (cumulative, compile order) once: type errors per file
//    (fcs-errors.tsv). With errors, the files before the first erroring one are still lowered.
// 3. A generated cover.fs has one entry per file, `cover_<k> (x: int) = ignore f1; ...; x`, naming
//    every public non-generic top-level binding of the file. Each goes through
//    AotFrontDoor.lowerSources (front end, gaps collected; lowering; literal pool) and AOT codegen.
//    Intrinsics no installed pack provides are listed, and de-attributed in a stubbed prelude so the
//    rest is still measured; builtins codegen cannot place are stubbed and retried so every one is
//    listed; undefined symbols that the runtime modules rbtc links (F# runtime builtins, crypto
//    routines, kernel runtime) define are marked "+", the rest are real gaps.
// Writes <outDir>/coverage.tsv (one row per file) and <outDir>/fcs-errors.tsv.
open System
open System.IO
open System.Text.RegularExpressions
open System.Collections.Generic
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols
open FSharp.Compiler.Text
open Js.IR
open Js.IR.Types
open Js.Asm
open Js.IR.CompileTarget
module HL = Js.IR.HighLang
module TL = Rbt.Compiler.FSharpFrontend.TypedLower
module TF = Rbt.Compiler.FSharpFrontend.TypedFrontend
module FD = Js.Native.AotFrontDoor

let peakMb () = Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / 1048576L
let clean (s: string) = s.Replace('\t', ' ').Replace('\r', ' ').Replace("\n", " / ")
let cut n (s: string) = if s.Length > n then s.Substring(0, n) + "..." else s

let genPrelude (fscRoot: string) (outPath: string) =
    let lines = File.ReadAllLines(Path.Combine(fscRoot, "compiler", "Main.fs"))
    let start = lines |> Array.findIndex (fun l -> l.StartsWith "let private userPrelude = \"\"\"")
    let stop = [ start + 1 .. lines.Length - 1 ] |> List.find (fun i -> lines[i].StartsWith "\"\"\"")
    let body = lines[start + 1 .. stop - 1]
    File.WriteAllLines(outPath, Array.append [| "[<AutoOpen>]"; "module Prelude" |] body)

let checkProject (defines: string list) (paths: string list) =
    let checker = FSharpChecker.Create(keepAssemblyContents = true)
    let first = List.head paths
    let opts, _ =
        checker.GetProjectOptionsFromScript(first, SourceText.ofString (File.ReadAllText first), assumeDotNetFramework = false, useSdkRefs = true)
        |> Async.RunSynchronously
    let opts = { opts with ProjectFileName = Path.Combine(Path.GetDirectoryName first, "Cov.fsproj"); SourceFiles = Array.ofList paths; UseScriptResolutionRules = false; OtherOptions = Array.append opts.OtherOptions (defines |> List.map (fun d -> "--define:" + d) |> Array.ofList) }
    checker.ParseAndCheckProject opts |> Async.RunSynchronously

let rec leafDecls (f: FSharpImplementationFileDeclaration -> unit) (ds: FSharpImplementationFileDeclaration list) =
    for d in ds do
        match d with
        | FSharpImplementationFileDeclaration.Entity(_, sub) -> leafDecls f sub
        | _ -> f d

let toLow (main: HL.Expr) =
    let m : HL.Module = { Main = main }
    let m = Js.IR.HighLangOptimize.optimizeModule m
    let cps = Pipeline.compile m
    let linear = Linearity.linearizeProgram cps
    LowerToLowIR.lowerProgram linear false false

let lowBuiltins (p: LowIR.Program) =
    let names = HashSet<string>()
    let rec walk (e: LowIR.Expr) =
        match e with
        | LowIR.LetPrim(_, LowIR.Primop.LowBuiltin n, _, _) -> names.Add n |> ignore
        | _ -> ()
        LowIR.iterExprSteps walk e
    for f in p.Functions do walk f.Body
    walk p.Main
    names

/// First error line of an exception, plus the typed-gaps lines captured from stderr.
let classify (msg: string) =
    let m = Regex.Match(msg, "LowBuiltin \"([^\"]+)\"")
    if m.Success then
        let n = m.Groups[1].Value
        if n.StartsWith "fsharp_" || n.StartsWith "str" then "builtin:" + n
        else "intrinsic-or-builtin:" + n
    elif msg.Contains "typed-lower: unsupported" || msg.Contains "unsupported construct" then "frontend-unsupported"
    elif msg.Contains "typed-lower" then "frontend"
    elif msg.Contains "ClosureConvert" || msg.Contains "raw int" then "closure-raw-capture"
    else "other"

// ---------------------------------------------------------------------------
// --audit FILE: module-level F#-heap values vs the heap-entry roots that reach them (RC.md 9.3).
// Roots: the closure argument of spawn / spawnWith / procSpawnInto, objAddr of a function value
// (AP entry, ISR/SYSCALL dispatch closures), gcPin0 (pinned closures). Reachability: the
// top-level bindings the root's expression references, closed over function bodies.
// ---------------------------------------------------------------------------
let runAudit (res: FSharpCheckProjectResults) (fscRoot: string) (filePaths: string list) (outFile: string) =
    let inFiles = HashSet<string>(filePaths)
    let key (m: FSharpMemberOrFunctionOrValue) =
        try let r = m.DeclarationLocation in sprintf "%s:%d:%d:%s" r.FileName r.StartLine r.StartColumn m.CompiledName with _ -> "?" + m.FullName
    let tops = Dictionary<string, FSharpMemberOrFunctionOrValue * bool * FSharpExpr>()   // key -> mfv, isFunction, body
    let initOf = Dictionary<string, string>()                                              // value key -> file
    for file in res.AssemblyContents.ImplementationFiles do
        let p = Path.GetFullPath file.FileName
        file.Declarations |> leafDecls (fun d ->
            match d with
            | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(mfv, ps, body) when not mfv.IsCompilerGenerated ->
                let isFn = not (ps |> List.concat |> List.isEmpty) || mfv.IsMember
                tops[key mfv] <- (mfv, isFn, body)
                if inFiles.Contains p then initOf[key mfv] <- Path.GetRelativePath(fscRoot, p)
            | _ -> ())
    let rec walk (f: FSharpExpr -> unit) (e: FSharpExpr) =
        let st = Stack<FSharpExpr>()
        st.Push e
        while st.Count > 0 do
            let x = st.Pop()
            f x
            for c in (try x.ImmediateSubExpressions with _ -> []) do st.Push c
    let refsOf (e: FSharpExpr) =
        let found = HashSet<string>()
        walk (fun x ->
            match x with
            | FSharpExprPatterns.Value v -> (let k = key v in if tops.ContainsKey k then found.Add k |> ignore)
            | FSharpExprPatterns.ValueSet(v, _) -> (let k = key v in if tops.ContainsKey k then found.Add k |> ignore)
            | FSharpExprPatterns.Call(_, m, _, _, _) -> (let k = key m in if tops.ContainsKey k then found.Add k |> ignore)
            | _ -> ()) e
        found
    let deps = Dictionary<string, HashSet<string>>()
    for KeyValue(k, (_, _, body)) in tops do deps[k] <- (try refsOf body with _ -> HashSet())
    let closureWith (deps: Dictionary<string, HashSet<string>>) (start: seq<string>) =
        let seen = HashSet<string>()
        let st = Stack<string>(start)
        while st.Count > 0 do
            let k = st.Pop()
            if seen.Add k then
                match tops.TryGetValue k with
                | true, (_, true, _) -> for d in deps[k] do st.Push d
                // a closure-typed value (`let umDispatchClosure = fun () -> ...`): its body runs too
                | true, (m, false, _) when (try m.FullType.StripAbbreviations().IsFunctionType with _ -> false) -> for d in deps[k] do st.Push d
                | _ -> ()
        seen
    let closure = closureWith deps
    let isFnType (t: FSharpType) = try t.StripAbbreviations().IsFunctionType with _ -> false
    // roots
    let roots = ResizeArray<string * HashSet<string>>()
    // module `do` code (kernel.fs's boot sequence) spawns too
    let bodies =
        [ for KeyValue(_, (mfv, _, body)) in tops -> mfv.DisplayName, body
          for file in res.AssemblyContents.ImplementationFiles do
              let acc = ResizeArray()
              file.Declarations |> leafDecls (fun d ->
                  match d with
                  | FSharpImplementationFileDeclaration.InitAction e -> acc.Add(sprintf "init(%s)" (Path.GetFileName file.FileName), e)
                  | _ -> ())
              yield! acc ]
    for (ownerName, body) in bodies do
        let where (x: FSharpExpr) = let r = x.Range in sprintf "%s:%d" (Path.GetFileName r.FileName) r.StartLine
        let addRoot (kind: string) (arg: FSharpExpr) =
            let reach = closure (refsOf arg)
            let lam = match arg with FSharpExprPatterns.Lambda _ -> "" | _ -> " (arg not a lambda)"
            roots.Add(sprintf "%s@%s in %s%s" kind (where arg) ownerName lam, reach)
        try
            walk (fun x ->
                match x with
                | FSharpExprPatterns.Call(_, m, _, _, args) ->
                    let n = m.DisplayName
                    let fnArgs = args |> List.filter (fun a -> isFnType a.Type)
                    if (n = "spawn" || n = "spawnWith" || n = "procSpawnInto") && not fnArgs.IsEmpty then
                        let a = List.last fnArgs
                        match a with
                        | FSharpExprPatterns.Value v when not (tops.ContainsKey (key v)) -> ()   // a parameter passed through
                        | _ -> addRoot n a
                    elif (n = "objAddr" || n = "gcPin0") && not fnArgs.IsEmpty then
                        match fnArgs.Head with
                        | FSharpExprPatterns.Value v when not (tops.ContainsKey (key v)) -> ()
                        | a -> addRoot n a
                | _ -> ()) body
        with _ -> ()
    // refs of init code, not descending into heap-entry root arguments (those run in the child)
    let refsOutsideRoots (e: FSharpExpr) =
        let found = HashSet<string>()
        let st = Stack<FSharpExpr>()
        st.Push e
        while st.Count > 0 do
            let x = st.Pop()
            match x with
            | FSharpExprPatterns.Value v -> (let k = key v in if tops.ContainsKey k then found.Add k |> ignore)
            | FSharpExprPatterns.ValueSet(v, _) -> (let k = key v in if tops.ContainsKey k then found.Add k |> ignore)
            | _ -> ()
            match x with
            | FSharpExprPatterns.Call(_, m, _, _, args) when (let n = m.DisplayName in n = "spawn" || n = "spawnWith" || n = "procSpawnInto" || n = "objAddr" || n = "gcPin0") ->
                for a in args do
                    if not (isFnType a.Type) then st.Push a
            | FSharpExprPatterns.Call(_, m, _, _, _) ->
                (let k = key m in if tops.ContainsKey k then found.Add k |> ignore)
                for c in (try x.ImmediateSubExpressions with _ -> []) do st.Push c
            | _ -> for c in (try x.ImmediateSubExpressions with _ -> []) do st.Push c
        found
    // kernel root: every module initialiser (values + do) in files.txt
    let kernelStart = HashSet<string>()
    for KeyValue(k, (_, isFn, body)) in tops do
        if not isFn && initOf.ContainsKey k then
            for d in (try refsOutsideRoots body with _ -> HashSet()) do kernelStart.Add d |> ignore
    for file in res.AssemblyContents.ImplementationFiles do
        file.Declarations |> leafDecls (fun d ->
            match d with
            | FSharpImplementationFileDeclaration.InitAction e -> for r in (try refsOutsideRoots e with _ -> HashSet()) do kernelStart.Add r |> ignore
            | _ -> ())
    let depsK = Dictionary<string, HashSet<string>>()
    for KeyValue(k, (_, _, body)) in tops do depsK[k] <- (try refsOutsideRoots body with _ -> HashSet())
    let kernelReach = closureWith depsK kernelStart
    // heap values, writes, escapes
    let kindOf (t: FSharpType) =
        let t = t.StripAbbreviations()
        if t.IsFunctionType then "closure"
        elif t.IsTupleType then "tuple"
        elif not t.HasTypeDefinition then "other"
        else
            let e = t.TypeDefinition
            let n = try e.FullName with _ -> e.DisplayName
            if e.IsArrayType then "array"
            elif n = "System.String" then "string"
            elif n.StartsWith "Microsoft.FSharp.Collections.FSharpList" then "list"
            elif n.StartsWith "Microsoft.FSharp.Collections.FSharpMap" || n.StartsWith "Microsoft.FSharp.Collections.FSharpSet" then "map/set"
            elif n.StartsWith "System.Collections.Generic" then "collection"
            elif e.IsFSharpRecord then (if (e.FSharpFields |> Seq.exists (fun f -> f.IsMutable)) then "record(mutable fields)" else "record")
            elif e.IsFSharpUnion then "union"
            elif e.IsValueType || e.IsEnum then "scalar"
            else "class:" + n
    let heapVals =
        tops |> Seq.filter (fun (KeyValue(k, (mfv, isFn, _))) -> not isFn && initOf.ContainsKey k && (let kd = kindOf mfv.FullType in kd <> "scalar"))
             |> Seq.map (fun kv -> kv.Key) |> List.ofSeq
    let heapSet = HashSet<string>(heapVals)
    // a module value is read as `Value v` in its own file and as a no-argument `Call(None, v)` elsewhere
    let (|TopRef|_|) (e: FSharpExpr) =
        match e with
        | FSharpExprPatterns.Value v when heapSet.Contains (key v) -> Some (key v)
        | FSharpExprPatterns.Call(None, v, _, _, []) when heapSet.Contains (key v) -> Some (key v)
        | FSharpExprPatterns.Coerce(_, FSharpExprPatterns.Value v) when heapSet.Contains (key v) -> Some (key v)
        | _ -> None
    let writers = Dictionary<string, HashSet<string>>()
    let writerFns = Dictionary<string, HashSet<string>>()
    let escapes = Dictionary<string, HashSet<string>>()
    let add (d: Dictionary<string, HashSet<string>>) k v = (if not (d.ContainsKey k) then d[k] <- HashSet()); d[k].Add v |> ignore
    for KeyValue(k, (mfv, isFn, body)) in tops do
        let me = mfv.DisplayName
        let fnKey = k
        try
            walk (fun x ->
                match x with
                | FSharpExprPatterns.ValueSet(v, _) when heapSet.Contains (key v) -> (add writers (key v) me; add writerFns (key v) fnKey)
                | FSharpExprPatterns.FSharpFieldSet(Some(TopRef k), _, _, _) -> (add writers k me; add writerFns k fnKey)
                | FSharpExprPatterns.Call(_, m, _, _, args) ->
                    let n = m.CompiledName
                    args |> List.iteri (fun i a ->
                        match a with
                        | TopRef vk ->
                            let v = tops[vk] |> fun (m, _, _) -> m
                            let isWrite =
                                (i = 0 && (n = "SetArray" || n = "Set" || n = "Fill" || n = "SortInPlace" || n = "Add" || n = "Clear" || n = "Remove" || n = "set_Item" || n = "Reverse"))
                                || (i = 2 && n = "CopyTo") || (i = 2 && n = "Blit")
                            if isWrite then (add writers (key v) me; add writerFns (key v) fnKey)
                            elif tops.ContainsKey (key m) && not (n = "GetArray" || n = "Get") then add escapes (key v) (m.DisplayName)
                            elif n = "objAddr" then add escapes (key v) "objAddr"
                        | _ -> ())
                | _ -> ()) body
        with _ -> ()
    use w = new StreamWriter(outFile)
    w.WriteLine "file\tline\tbinding\tkind\tmutable\twriters\tescapes_to\troots_reaching\tkernel_reaches\tclass\tevidence"
    let rows =
        heapVals |> List.map (fun k ->
            let (mfv, _, body) = tops[k]
            let kd = kindOf mfv.FullType
            let mutableB = mfv.IsMutable || kd = "array" || kd = "collection" || kd = "record(mutable fields)" || kd.StartsWith "class:"
            let ws = match writers.TryGetValue k with | true, s -> List.ofSeq s | _ -> []
            let es = match escapes.TryGetValue k with | true, s -> List.ofSeq s | _ -> []
            let rs = roots |> Seq.filter (fun (_, reach) -> reach.Contains k) |> Seq.map fst |> List.ofSeq
            let kr = kernelReach.Contains k
            let cls, ev =
                if rs.IsEmpty then "kernel-only", "no spawn/objAddr/gcPin0 root reaches it"
                elif not mutableB then "immutable", "immutable binding of an immutable type"
                elif ws.IsEmpty && es.IsEmpty then "immutable", "no write after its initialiser found (candidate [<Immutable>])"
                else
                    // which roots run a writer (kernel = module init code runs one)
                    let wf = match writerFns.TryGetValue k with | true, s -> List.ofSeq s | _ -> []
                    let wRoots = roots |> Seq.filter (fun (_, reach) -> wf |> List.exists reach.Contains) |> Seq.map fst |> List.ofSeq
                    let wKernel = wf |> List.exists kernelReach.Contains
                    let rawEsc = es |> List.contains "objAddr"
                    if rawEsc then "shared-table", "its address escapes (objAddr): raw shared memory (lock/ring cell), must stay one copy"
                    elif wRoots.IsEmpty && wKernel then "shared-table", sprintf "written only by kernel init/boot code, read by %d root(s): set-before-spawn table (candidate [<Immutable>] after init)" rs.Length
                    elif wRoots.IsEmpty then "immutable", "its writers are reached by no root and no init code"
                    elif wRoots.Length = 1 && rs.Length = 1 && not wKernel then "per-proc", sprintf "written and read only under %s" wRoots.Head
                    elif not wKernel && List.forall (fun r -> List.contains r wRoots) rs then "per-proc", sprintf "every root that reads it also writes it (%d roots), kernel init does not: per-proc state if the roots do not share" rs.Length
                    else "shared-table", sprintf "written under %d root(s)%s, read under %d: cross-proc state" wRoots.Length (if wKernel then " + kernel init" else "") rs.Length
            let r = mfv.DeclarationLocation
            let j (l: string list) = (l |> List.truncate 12 |> String.concat ",") + (if l.Length > 12 then sprintf ",...(+%d)" (l.Length - 12) else "")
            (initOf[k], r.StartLine), sprintf "%s\t%d\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s" initOf[k] r.StartLine mfv.DisplayName kd (if mutableB then "yes" else "no") (j ws) (j es) (j rs) (if kr then "yes" else "no") cls ev)
    let order = filePaths |> List.mapi (fun i p -> Path.GetRelativePath(fscRoot, p), i) |> dict
    for (_, line) in rows |> List.sortBy (fun ((f, l), _) -> order[f], l) do w.WriteLine line
    printfn "[audit] %d heap values, %d roots -> %s" rows.Length roots.Count outFile
    for (r, reach) in roots do printfn "[audit-root] %s reaches %d bindings" r reach.Count

[<EntryPoint>]
let main argv =
    let fscRoot, outDir = Path.GetFullPath argv[0], Path.GetFullPath argv[1]
    let rest = List.ofArray argv[2..]
    Directory.CreateDirectory(Path.Combine(outDir, "src")) |> ignore
    let flag n = rest |> List.contains n
    let rec argOf n = function a :: b :: _ when a = n -> Some b | _ :: t -> argOf n t | [] -> None
    let files =
        match argOf "--list" rest, rest |> List.skipWhile ((<>) "--files") with
        | _, "--files" :: fs -> fs |> List.takeWhile (fun s -> not (s.StartsWith "--"))
        | Some l, _ -> File.ReadAllLines l |> Array.map (fun s -> s.Trim()) |> Array.filter (fun s -> s <> "" && not (s.StartsWith "#")) |> List.ofArray
        | None, _ -> File.ReadAllLines(Path.Combine(fscRoot, "os", "files.txt")) |> Array.map (fun s -> s.Trim()) |> Array.filter (fun s -> s <> "" && not (s.StartsWith "#")) |> List.ofArray
    let only = argOf "--only" rest |> Option.map Regex
    let filePaths = files |> List.map (fun f -> Path.Combine(fscRoot, f))
    let prelude = Path.Combine(outDir, "src", "prelude.fs")
    // --prelude FILE: use a given prelude (e.g. os/rbt_prelude.fs) instead of fsc's userPrelude
    let prelude =
        match argOf "--prelude" rest with
        | Some f -> Path.GetFullPath f
        | None -> genPrelude fscRoot prelude; prelude
    FD.installPacks ()
    let defines = rest |> List.pairwise |> List.choose (fun (a, b) -> if a = "--define" then Some b else None)
    TF.defines <- defines

    // ---- FCS check of the cumulative project ----
    let sw = Diagnostics.Stopwatch.StartNew()
    let res = checkProject defines (prelude :: filePaths)
    printfn "[fcs] %d files checked in %d ms, peak %d MB" (filePaths.Length + 1) sw.ElapsedMilliseconds (peakMb ())
    let errs = res.Diagnostics |> Array.filter (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)
    use ew = new StreamWriter(Path.Combine(outDir, "fcs-errors.tsv"))
    ew.WriteLine "file\tline\tcol\tcode\tmessage"
    for d in errs do ew.WriteLine(sprintf "%s\t%d\t%d\tFS%04d\t%s" (Path.GetRelativePath(fscRoot, d.FileName)) d.StartLine d.StartColumn d.ErrorNumber (clean d.Message))
    ew.Flush()
    let errsOf (p: string) = errs |> Array.filter (fun d -> Path.GetFullPath d.FileName = p)
    // With type errors, the files BEFORE the first erroring one are still lowered (re-checked alone);
    // the erroring file and every later one get an FCS row.
    let lowPaths =
        if errs.Length = 0 then filePaths
        else filePaths |> List.takeWhile (fun p -> (errsOf p).Length = 0)
    let res, resOk =
        if errs.Length = 0 then res, true
        elif lowPaths.IsEmpty then res, false
        else
            let r = checkProject defines (prelude :: lowPaths)
            r, (r.Diagnostics |> Array.forall (fun d -> d.Severity <> FSharpDiagnosticSeverity.Error))

    match argOf "--audit" rest with
    | Some f when errs.Length = 0 -> runAudit res fscRoot filePaths (Path.GetFullPath f)
    | Some _ -> printfn "[audit] skipped: FCS errors"
    | None -> ()

    // ---- what each file defines ----
    let defs = Dictionary<string, ResizeArray<string>>()
    let skipped = Dictionary<string, int>()
    for p in filePaths do defs[p] <- ResizeArray(); skipped[p] <- 0
    let tops = HashSet<string>()
    if resOk then
        for file in res.AssemblyContents.ImplementationFiles do
            let p = Path.GetFullPath file.FileName
            if defs.ContainsKey p then
                file.Declarations |> leafDecls (fun d ->
                    match d with
                    | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(mfv, _, _) when not mfv.IsCompilerGenerated ->
                        let usable =
                            not mfv.IsMember && mfv.GenericParameters.Count = 0 && not (mfv.Accessibility.IsPrivate)
                            && not mfv.IsActivePattern && not (mfv.DisplayName.StartsWith "(") && mfv.DeclaringEntity.IsSome
                        if usable then
                            let q = mfv.DeclaringEntity.Value.FullName + "." + mfv.DisplayName
                            if tops.Add q then defs[p].Add q
                        else skipped[p] <- skipped[p] + 1
                    | _ -> ())
    // ---- census: what each file uses that rbt must supply outside plain F# ----
    let census = Dictionary<string, string>()
    let missingIntr = Dictionary<string, string>()
    let allMissing = HashSet<string>()
    let provided (n: string) = BuiltinMetadata.semanticDomain n <> SemanticDomains.UnknownSemantics
    let attrNamed (n: string) (attrs: seq<FSharpAttribute>) =
        attrs |> Seq.tryFind (fun a -> try a.AttributeType.DisplayName = n || a.AttributeType.DisplayName = n + "Attribute" with _ -> false)
    if resOk then
        for file in res.AssemblyContents.ImplementationFiles do
            let p = Path.GetFullPath file.FileName
            if defs.ContainsKey p then
                let intr = Dictionary<string, int>()
                let bump (d: Dictionary<string, int>) k = d[k] <- (match d.TryGetValue k with | true, v -> v + 1 | _ -> 1)
                let mutable structs, bits, noalloc, records = 0, 0, 0, 0
                let rec walk (e: FSharpExpr) =
                    match e with
                    | FSharpExprPatterns.Call(_, mfv, _, _, _) ->
                        match attrNamed "CompilerIntrinsic" mfv.Attributes with
                        | Some a -> bump intr (string (snd a.ConstructorArguments[0]))
                        | None -> ()
                    | _ -> ()
                    for c in e.ImmediateSubExpressions do walk c
                let rec ents (ds: FSharpImplementationFileDeclaration list) =
                    for d in ds do
                        match d with
                        | FSharpImplementationFileDeclaration.Entity(ent, sub) ->
                            if ent.IsFSharpRecord && (attrNamed "Struct" ent.Attributes).IsSome then
                                structs <- structs + 1
                                for f in ent.FSharpFields do
                                    if (attrNamed "Bits" f.PropertyAttributes).IsSome || (attrNamed "Bits" f.FieldAttributes).IsSome then bits <- bits + 1
                            elif ent.IsFSharpRecord || ent.IsFSharpUnion then records <- records + 1
                            ents sub
                        | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(mfv, _, body) ->
                            if (attrNamed "NoAlloc" mfv.Attributes).IsSome then noalloc <- noalloc + 1
                            (try walk body with _ -> ())
                        | FSharpImplementationFileDeclaration.InitAction e -> (try walk e with _ -> ())
                ents file.Declarations
                let intrText = intr |> Seq.sortByDescending (fun kv -> kv.Value) |> Seq.map (fun kv -> sprintf "%s:%d" kv.Key kv.Value) |> String.concat ","
                let miss = intr.Keys |> Seq.filter (fun n -> not (provided n)) |> Seq.sort |> List.ofSeq
                for n in miss do allMissing.Add n |> ignore
                missingIntr[p] <- miss |> List.map (fun n -> sprintf "%s:%d" n intr[n]) |> String.concat ","
                census[p] <- sprintf "%d\t%d\t%d\t%d\t%d\t%s" records structs bits noalloc intr.Count intrText

    // ---- cover.fs ----
    let cover = Path.Combine(outDir, "src", "cover.fs")
    let coverName i = sprintf "cover_%02d" i
    let sb = Text.StringBuilder()
    sb.AppendLine "module W7Cover" |> ignore
    lowPaths |> List.iteri (fun i p ->
        sb.AppendLine(sprintf "let %s (x: int) : int =" (coverName i)) |> ignore
        for q in defs[p] do sb.AppendLine(sprintf "    ignore %s" q) |> ignore
        sb.AppendLine "    x" |> ignore)
    File.WriteAllText(cover, sb.ToString())

    use tw = new StreamWriter(Path.Combine(outDir, "coverage.tsv"))
    tw.WriteLine "k\tfile\tfcs_errors\tdefs\tskipped\tfrontend\tlower\taot\tstatus\tcategory\tfirst_error\tgaps\tbuiltins_used\texternals\tms\tpeak_mb\tdu_records\tstruct_records\tbits_fields\tnoalloc_fns\tintrinsics_distinct\tintrinsics\tliteral_bytes\tfunctable_slots\tmissing_intrinsics"
    let lowerAll = resOk && not (flag "--no-lower")
    if lowerAll then
        // A missing intrinsic stops the front end at its first call. With --stub-missing (default on),
        // lowering uses a prelude whose missing intrinsics lose their attribute (they compile as the
        // stub bodies), so the rest of the pipeline is still measured; the row still lists them.
        let lowerPrelude =
            if flag "--no-stub-missing" || allMissing.Count = 0 then prelude
            else
                let stubbed = Path.Combine(outDir, "src", "prelude_stubbed.fs")
                let lines =
                    File.ReadAllLines prelude
                    |> Array.map (fun l ->
                        let m = Regex.Match(l, "^\\s*\\[<CompilerIntrinsic\\(\"([^\"]+)\"\\)>\\]\\s*$")
                        if m.Success && allMissing.Contains m.Groups[1].Value then "// W7 stubbed (no pack provides it): " + l.Trim() else l)
                File.WriteAllLines(stubbed, lines)
                stubbed
        printfn "[intrinsics] missing from installed packs: %s" (allMissing |> Seq.sort |> String.concat ",")
        let sources = lowerPrelude :: lowPaths @ [ cover ]
        TF.withCachedProjects (fun () ->
          lowPaths |> List.iteri (fun i p ->
            let rel = Path.GetRelativePath(fscRoot, p)
            if only.IsNone || only.Value.IsMatch rel then
                let sw = Diagnostics.Stopwatch.StartNew()
                let mutable fe, lo, ao, first, gaps, used, ext = "-", "-", "-", "", "", "", ""
                let mutable silent = "\t"
                // the typed-gaps lines go to stderr; capture them
                let errBuf = new StringWriter()
                let oldErr = Console.Error
                Console.SetError errBuf
                let fdOpts = { FD.defaultOptions sources (coverName i) with EntryArgs = [ 1L ]; Defines = defines }
                let low =
                    try
                        let lw = FD.lowerSources fdOpts
                        fe <- "ok"
                        lo <- sprintf "ok(%d fns)" lw.Program.Functions.Length
                        silent <- sprintf "%d\t%d" lw.Literals.Length lw.Table.Length
                        used <- lowBuiltins lw.Program |> Seq.sort |> String.concat ","
                        Some lw
                    with ex ->
                        let msg = ex.Message.Split('\n')[0]
                        // lowerSources = front end + lowering; tell the stages apart by who threw
                        if msg.Contains "typed-lower" || msg.Contains "typed-frontend" || ex.StackTrace.Contains "TypedLower" then fe <- "FAIL" else (fe <- "ok"; lo <- "FAIL")
                        first <- msg
                        None
                Console.SetError oldErr
                gaps <- errBuf.ToString().Split('\n') |> Array.filter (fun l -> l.Contains "typed-lower: unsupported") |> Array.map (fun l -> l.Replace("[typed-gaps]", "").Trim().Replace(fscRoot + "/", "")) |> String.concat " ;; "
                let mutable stubbed : string list = []
                match low with
                | Some lw ->
                    let l, tbl = lw.Program, lw.Table
                    // AOT, as FD.compileLowered (exports + function table), but with a stub registry. A builtin the codegen cannot place (a pack builtin with no inline form and no
                    // registry entry) fails the module; stub it at a fake address and retry, so the row
                    // lists EVERY missing builtin, not just the first one.
                    let mutable go = true
                    let mutable tries = 0
                    while go do
                        tries <- tries + 1
                        try
                            let opts : LowCodeGen.AotCompileOptions =
                                { Target = { Arch = Target.current; Gc = GcPolicy.semispaceCheney; Link = AotSymbolic }
                                  ExportedSymbols = (Set.ofArray tbl |> Set.remove "" |> Set.add FD.EntrySymbol); ExternalBuiltinSymbols = Map.empty
                                  GcTrampolineSymbol = Some "rt_gc"; HeapExhaustedSymbol = Some "rt_oom"; OldAllocSymbol = None
                                  DropUnreachableFunctions = true }
                            let reg = BuiltinRegistry.fromMap (stubbed |> List.mapi (fun i n -> n, 0x10000L + int64 i * 16L) |> Map.ofList)
                            let m = LowCodeGen.compileProgramToAotModule reg l false opts |> fun m -> FD.appendStatics (FD.appendHeapLiterals (FD.appendFunctionTable m tbl) lw.Literals) lw.Statics
                            ao <- sprintf "ok(text=%d)" m.Text.Length
                            // what rbtc links next to the program: F# runtime builtins, crypto routines,
                            // the kernel runtime stubs; only what none of them defines is a real gap
                            let defined (mo: Js.Asm.AotObject.AotModule option) = match mo with Some mo -> mo.Symbols |> Array.map (fun s -> s.Name) |> Set.ofArray | None -> Set.empty
                            let provided =
                                Set.unionMany [ defined (try FD.runtimeBuiltinsFor fdOpts m with _ -> None)
                                                defined (try FD.cryptoRoutinesFor m with _ -> None)
                                                defined (try Some (FD.kernelRuntime ()) with _ -> None) ]
                            ext <- FD.undefinedSymbols m |> List.map (fun u -> if provided.Contains u then "+" + u else u) |> String.concat ","
                            go <- false
                        with ex ->
                            let msg = ex.Message.Split('\n')[0]
                            let mm = Regex.Match(msg, "(?:Invalid primop: LowBuiltin|Unknown builtin:) \"?([A-Za-z0-9_$.:=]+)\"?")
                            if mm.Success && tries < 200 && not (List.contains mm.Groups[1].Value stubbed) then
                                stubbed <- stubbed @ [ mm.Groups[1].Value ]
                            else
                                ao <- "FAIL"; first <- msg; go <- false
                    if ao.StartsWith "ok" && not stubbed.IsEmpty then
                        ao <- ao.Replace("ok(", "ok-stubbed(")
                    if not stubbed.IsEmpty then
                        ext <- (stubbed |> List.map (fun n -> "!" + n) |> String.concat ",") + (if ext = "" then "" else "," + ext)
                | None -> ()
                let realExt = ext.Split(',') |> Array.filter (fun e -> e <> "" && not (e.StartsWith "!") && not (e.StartsWith "+"))
                let status =
                    let mi = match missingIntr.TryGetValue p with | true, m -> m | _ -> ""
                    if ao.StartsWith "ok" && mi <> "" then "MISSING-INTRINSICS"
                    elif ao.StartsWith "ok(" && realExt.Length = 0 then "OK"
                    elif ao.StartsWith "ok" then "MISSING-BUILTINS"
                    else "FAIL"
                let cat =
                    if status = "OK" then ""
                    elif status = "MISSING-BUILTINS" then "builtins:" + (Array.append (Array.ofList stubbed) realExt |> String.concat ",")
                    elif gaps <> "" then "frontend-unsupported"
                    else classify first
                tw.WriteLine(sprintf "%d\t%s\t%d\t%d\t%d\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%d\t%d"
                                i rel 0 defs[p].Count skipped[p] fe lo ao status cat (cut 400 (clean first)) (cut 2000 (clean gaps)) used ext sw.ElapsedMilliseconds (peakMb ()) + "\t" + (match census.TryGetValue p with | true, c -> c | _ -> "\t\t\t\t\t") + "\t" + silent + "\t" + (match missingIntr.TryGetValue p with | true, m -> m | _ -> ""))
                tw.Flush()
                printfn "[%02d] %-32s %-4s fe=%s lower=%s aot=%s %s %s" i rel status fe lo ao cat (cut 160 (clean first))
                Console.Out.Flush()))
    if errs.Length > 0 then
        filePaths |> List.iteri (fun i p ->
          if i >= (if lowerAll then lowPaths.Length else 0) then
            let rel = Path.GetRelativePath(fscRoot, p)
            let es = errsOf p
            let first = if es.Length > 0 then sprintf "FS%04d (%d,%d): %s" es[0].ErrorNumber es[0].StartLine es[0].StartColumn es[0].Message else ""
            let status = if es.Length > 0 then "FCS-ERR" else "FCS-OK(blocked)"
            tw.WriteLine(sprintf "%d\t%s\t%d\t-\t-\t-\t-\t-\t%s\t%s\t%s\t\t\t\t0\t%d" i rel es.Length status (if es.Length > 0 then "fcs-type-error" else "") (cut 400 (clean first)) (peakMb ()))
            printfn "[%02d] %-32s %s errors=%d %s" i rel status es.Length (cut 160 (clean first)))
    printfn "[done] peak %d MB" (peakMb ())
    0
