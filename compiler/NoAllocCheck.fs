/// Static no-allocation check for [<NoAlloc>] functions.
///
/// Runs on the closure-converted LIR, where every heap allocation is an
/// explicit node: Alloc (tuple/record/DU case), NewArray, NewObj,
/// MakeClosure, AllocBox (captured mutable), ObjectExpr/NewDelegate and the
/// allocating builtins (array_create, string_concat, int_to_str,
/// string_substr). A [<NoAlloc>] function must not reach any of them,
/// directly or through the functions it calls. A call through a function
/// value is an error unless the value is visibly a closure of a known
/// function (which is then checked too); a call to a function with no body
/// in the program (a .NET/library method) is an error.
///
/// FSC_NOALLOC_REPORT=1 lists every allocation site of every function on
/// stderr ("[noalloc] ..."); FSC_NOALLOC_REPORT=<text> only functions whose
/// name contains <text>. Lines are those of the nearest enclosing binding
/// (local names carry their declaration line).
module Fsc.NoAllocCheck

open System.Collections.Generic
open Fsc.Types
open Fsc.LIR

exception NoAllocError of string

/// Builtins that allocate on the GC heap
let private allocBuiltins =
    set [ "array_create"; "string_concat"; "int_to_str"; "string_substr"; "float_to_str" ]

/// Immediate children of an expression
let private children (e: Expr) : Expr list =
    match e with
    | Lit _ | Var _ | Null _ | Continue _ | EnvGet _ | DefaultValue _ | Rethrow -> []
    | Let(_, _, v, b) -> [v; b]
    | LetRec(bs, b) -> (bs |> List.map (fun (_, _, _, x) -> x)) @ [b]
    | Set(_, v) -> [v]
    | Lambda(_, _, b) -> [b]
    | Seq(a, b) -> [a; b]
    | If(c, t, f) -> [c; t; f]
    | Block b | Loop b -> [b]
    | Break(_, vs) | Return vs -> vs
    | Op(_, xs) -> xs
    | Call(t, _, _, _, xs) -> (Option.toList t) @ xs
    | Apply(f, a) -> [f; a]
    | Builtin(_, xs) -> xs
    | Alloc(_, _, xs) -> xs
    | Field(x, _) | Tag x | TagTest(x, _) -> [x]
    | FieldSet(a, _, b) -> [a; b]
    | NewArray(_, xs) -> xs
    | ArrayGet(a, b) -> [a; b]
    | ArraySet(a, b, c) -> [a; b; c]
    | Throw x -> [x]
    | Try(b, c, f) -> [b] @ (c |> Option.map (fun (_, _, x) -> x) |> Option.toList) @ Option.toList f
    | TypeTest(x, _) | Upcast(x, _) | Downcast(x, _) -> [x]
    | NewObj(_, xs) -> xs
    | ILFieldGet(x, _, _) -> Option.toList x
    | ILFieldSet(x, _, _, v) -> (Option.toList x) @ [v]
    | AddressOf x -> [x]
    | AddressSet(a, b) -> [a; b]
    | NewDelegate(_, x) -> [x]
    | ObjectExpr(_, bc, ovs) -> bc :: (ovs |> List.map (fun (_, _, x) -> x))
    | MakeClosure(_, env) -> env
    | ClosureCall(c, xs) -> c :: xs
    | AllocBox x | LoadBox x -> [x]
    | StoreBox(a, b) -> [a; b]
    | LetType(_, _, b) -> [b]

let private posRx = System.Text.RegularExpressions.Regex(@"@(\d+)_(\d+)_\d+$")

/// Source position encoded in a local's name ("x@<filehash>_<line>_<col>"):
/// (file hash, line)
let private lineOf (name: string) =
    let m = posRx.Match name
    if m.Success then Some (int m.Groups.[1].Value, int m.Groups.[2].Value) else None

/// Strip the position suffix for display
let private shortName (name: string) =
    let m = posRx.Match name
    if m.Success then name.Substring(0, m.Index) else name

type private Site = { Kind: string; Line: (int * int) option }

type private FuncInfo =
    { Sites: ResizeArray<Site>              // allocations and unanalysable calls
      Calls: ResizeArray<string * (int * int) option> }   // direct callees

/// Every function definition (LetRec binding) anywhere in the program
let private collectFuncs (e: Expr) =
    let d = Dictionary<string, (string * Ty) list * Expr>()
    let stack = Stack<Expr>()
    stack.Push e
    while stack.Count > 0 do
        let x = stack.Pop()
        match x with
        | LetRec(bs, _) -> for (n, ps, _, b) in bs do d.[n] <- (ps, b)
        | _ -> ()
        for c in children x do stack.Push c
    d

let private analyse (funcs: Dictionary<string, (string * Ty) list * Expr>) (name: string) =
    let ps, body = funcs.[name]
    let info = { Sites = ResizeArray(); Calls = ResizeArray() }
    let closureOf = Dictionary<string, string>()   // local var -> lifted function it closes over
    let firstLine = ps |> List.tryPick (fun (p, _) -> lineOf p)
    let rec walk (near: (int * int) option) (e: Expr) =
        let site k = info.Sites.Add { Kind = k; Line = near }
        match e with
        | LetRec(_, b) -> walk near b                      // nested defs are functions of their own
        | Let(n, _, v, b) ->
            let near' = match lineOf n with Some l -> Some l | None -> near
            (match v with
             | MakeClosure(f, _) -> closureOf.[n] <- f
             | Var(y, _) when closureOf.ContainsKey y -> closureOf.[n] <- closureOf.[y]
             | _ -> ())
            walk near' v
            walk near' b
        | Alloc(tn, _, _) ->
            site (sprintf "allocation of %s (tuple/record/union case)" tn)
            for c in children e do walk near c
        | NewArray _ -> site "array literal"; for c in children e do walk near c
        | NewObj(ty, _) -> site (sprintf "object construction (new %A)" ty); for c in children e do walk near c
        | ObjectExpr _ -> site "object expression"; for c in children e do walk near c
        | NewDelegate _ -> site "delegate"; for c in children e do walk near c
        | MakeClosure(f, _) ->
            site (if f.StartsWith "$closure" then "closure (lambda or partial application)" else sprintf "closure (%s)" (shortName f))
            info.Calls.Add((f, near))
            for c in children e do walk near c
        | AllocBox _ -> site "box for a captured mutable"; for c in children e do walk near c
        | Builtin(b, _) when allocBuiltins.Contains b ->
            let k =
                match b with
                | "array_create" -> "array creation"
                | "string_concat" -> "string concatenation"
                | "int_to_str" | "float_to_str" -> "number-to-string conversion (string/sprintf)"
                | "string_substr" -> "substring"
                | _ -> b
            site k
            for c in children e do walk near c
        | Call(_, f, _, _, _) ->
            if funcs.ContainsKey f then info.Calls.Add((f, near))
            else site (sprintf "call to %s (no body to check: library/.NET method)" f)
            for c in children e do walk near c
        | ClosureCall(Var(v, _), _) when closureOf.ContainsKey v ->
            info.Calls.Add((closureOf.[v], near))
            for c in children e do walk near c
        | ClosureCall _ ->
            site "call through a function value (target not known to be NoAlloc)"
            for c in children e do walk near c
        | Apply _ ->
            site "function-value application (partial application / unknown target)"
            for c in children e do walk near c
        | _ -> for c in children e do walk near c
    walk firstLine body
    info

/// Single-file (.fsx) builds compile a temp copy with the prelude prepended:
/// report the user's path and lines instead (set by Main)
let mutable private srcMap : (string * string * int) option = None
let setSourceMap (tmpPath: string) (userPath: string) (preludeLines: int) =
    srcMap <- Some (System.IO.Path.GetFullPath tmpPath, userPath, preludeLines)
let private userLine (l: int) =
    match srcMap with
    | Some (_, _, off) when l > off -> l - off
    | _ -> l
let private userFile (f: string) =
    match srcMap with
    | Some (tmp, user, _) when (try System.IO.Path.GetFullPath f = tmp with _ -> false) -> user
    | _ -> f

let private fmtLine (l: (int * int) option) =
    match l with
    | Some (h, l) ->
        match Fsc.Lower.fileOfHash.TryGetValue h with
        | true, f -> sprintf "%s:%d" (System.IO.Path.GetFileName(userFile f)) (userLine l)
        | _ -> sprintf "line %d" (userLine l)
    | None -> "line ?"

/// marked: NoAlloc function name -> (file, line). Raises NoAllocError
/// listing every violation, after printing the report if requested.
let check (marked: IDictionary<string, string * int>) (program: Expr) =
    let report = System.Environment.GetEnvironmentVariable "FSC_NOALLOC_REPORT"
    if marked.Count > 0 || not (System.String.IsNullOrEmpty report) then
        let funcs = collectFuncs program
        let infos = Dictionary<string, FuncInfo>()
        let infoOf n =
            match infos.TryGetValue n with
            | true, i -> i
            | _ -> let i = analyse funcs n in infos.[n] <- i; i
        if not (System.String.IsNullOrEmpty report) then
            // name lifted lambdas after the function that creates them
            let owner = Dictionary<string, string>()
            for n in funcs.Keys do
                for (c, _) in (infoOf n).Calls do
                    if c.StartsWith "$closure" && not (owner.ContainsKey c) then owner.[c] <- n
            let rec display (n: string) (depth: int) =
                match owner.TryGetValue n with
                | true, o when depth < 8 -> sprintf "lambda in %s" (display o (depth + 1))
                | _ -> shortName n
            for n in funcs.Keys |> Seq.sort do
                let d = display n 0
                if report = "1" || d.Contains report then
                    let i = infoOf n
                    for (k, c) in i.Sites |> Seq.map (fun s -> sprintf "%s (%s)" s.Kind (fmtLine s.Line)) |> Seq.countBy id do
                        eprintfn "[noalloc] %s: %s%s" d k (if c > 1 then sprintf " x%d" c else "")
        let errors = ResizeArray<string>()
        for kv in marked do
            let root = kv.Key
            let file, line = kv.Value
            if not (funcs.ContainsKey root) then ()
            else
                // BFS over callees, remembering the path for the message
                let parent = Dictionary<string, string>()
                let seen = HashSet<string>([root])
                let q = Queue<string>([root])
                while q.Count > 0 do
                    let f = q.Dequeue()
                    let i = infoOf f
                    for s in i.Sites do
                        let rec path (x: string) = if x = root then [x] else path parent.[x] @ [x]
                        let via = path f |> List.map shortName |> String.concat " -> "
                        errors.Add(sprintf "%s(%d): error NOALLOC: [<NoAlloc>] %s: %s in %s, %s%s"
                                      (userFile file) (userLine line) (shortName root) s.Kind (shortName f) (fmtLine s.Line)
                                      (if f = root then "" else sprintf " (via %s)" via))
                    for (c, _) in i.Calls do
                        if funcs.ContainsKey c && seen.Add c then
                            parent.[c] <- f
                            q.Enqueue c
        let errors = errors |> Seq.distinct |> Seq.toList
        if not errors.IsEmpty then
            for e in errors do eprintfn "%s" e
            raise (NoAllocError (sprintf "%d NoAlloc violation(s)" errors.Length))
