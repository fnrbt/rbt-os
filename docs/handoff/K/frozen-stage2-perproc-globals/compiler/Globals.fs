/// Per-proc globals block (docs/globals-design.md, stage 2), behind
/// FSC_PERPROC_GLOBALS=1 on x86-64.
///
/// Module-level mutables and module-level immutable references move out of
/// main's Let chain (where they were heap boxes / heap values captured by
/// every closure, i.e. shared by every proc and rooted only in the heap that
/// created them) into a block addressed by [ctx+1024]:
///
///   block+0  = number of reference slots R
///   block+8  = number of slots N
///   block+16 = slot 0 .. slot N-1   (slots 0..R-1 hold GC references)
///
/// The collector forwards slots 0..R-1 as roots of the current ctx's heap.
/// Immutable scalars stay Let-bound (captured by value: already per-proc);
/// [<Shared>] values and function-typed values keep the old lowering.
///
/// Spawn hooks for the OS (userPrelude intrinsics):
///   globalsSize ()            bytes to allocate for a child's block
///   globalsSeed child block   write the header, copy the spawner's scalar
///                             slots, null the reference slots, ctx[1024]
///   globalsInitRefs ()        in the child: re-run the pure initializers of
///                             reference globals (others stay null)
module Fsc.Globals

open Fsc.Types
open Fsc.IR

let GlobalsCtxOff = 1024
let HeaderBytes = 16

/// Slot counts of the last rewrite (read by the image writers / Runner to
/// set up PID 0's block). nTotal = 0 when the pass did not run.
let mutable lastNRef = 0
let mutable lastNTotal = 0

type private Slot = { Index: int; IsRef: bool; Ty: Ty; Init: Expr option }

let rec private isPureInit (known: Set<string>) (e: Expr) : bool =
    let all = List.forall (isPureInit known)
    match e with
    | Lit _ | Null _ | DefaultValue _ -> true
    | Var(n, _) -> Set.contains n known
    | NewArray(_, es) | Tuple es -> all es
    | Union(_, _, _, fs) -> all fs
    | Record(_, fs) -> fs |> List.forall (fun (_, x) -> isPureInit known x)
    | Op(_, es) -> all es
    | Upcast(x, _) -> isPureInit known x
    | Call(None, ("ZeroCreate" | "zeroCreate" | "Create" | "create"), _, _, args) -> all args
    | _ -> false

/// Rewrite the flattened program. Returns it unchanged when there is nothing
/// to move.
let rewrite (enabled: bool) (expr: Expr) : Expr =
    let info = Fsc.Lower.moduleValues
    // 1. defining Lets of candidates, address-taken names
    let defs = System.Collections.Generic.List<string * Ty * Expr>()
    let addrTaken = System.Collections.Generic.HashSet<string>()
    let rec scan (e: Expr) =
        match e with
        | Let(n, ty, v, b) ->
            (match info.TryGetValue n with
             // immutable function values stay Let-bound (later passes call
             // them directly); mutable ones (hooks) move like other refs
             | true, (isRef, isMut, isFun) when (isMut || (isRef && not isFun)) -> defs.Add((n, ty, v))
             | _ -> ())
            scan v; scan b
        | AddressOf(Var(n, _)) -> addrTaken.Add n |> ignore
        | AddressSet(Var(n, _), v) -> addrTaken.Add n |> ignore; scan v
        | _ -> children e |> List.iter scan
    and children (e: Expr) : Expr list =
        match e with
        | Lit _ | Var _ | Null _ | Continue _ | Rethrow | DefaultValue _ -> []
        | Let(_, _, v, b) -> [v; b]
        | LetRec(bs, b) -> b :: (bs |> List.map (fun (_, _, _, x) -> x))
        | Set(_, v) -> [v]
        | Lambda(_, _, b) -> [b]
        | Seq(a, b) -> [a; b]
        | If(c, t, f) -> [c; t; f]
        | Block b | Loop b -> [b]
        | Break(_, vs) | Return vs -> vs
        | Op(_, es) | Builtin(_, es) | Tuple es | NewArray(_, es) | NewObj(_, es) -> es
        | Call(t, _, _, _, es) -> (Option.toList t) @ es
        | Apply(f, a) -> [f; a]
        | TupleGet(x, _) | UnionTag x | UnionField(x, _, _) | UnionTest(x, _) | RecordGet(x, _)
        | Throw x | TypeTest(x, _) | Upcast(x, _) | Downcast(x, _) | AddressOf x | NewDelegate(_, x) -> [x]
        | Union(_, _, _, fs) -> fs
        | Record(_, fs) -> fs |> List.map snd
        | RecordSet(a, _, b) | ArrayGet(a, b) | AddressSet(a, b) -> [a; b]
        | ArraySet(a, b, c) -> [a; b; c]
        | Try(b, c, f) -> b :: (Option.toList (c |> Option.map (fun (_, _, x) -> x))) @ Option.toList f
        | ILFieldGet(t, _, _) -> Option.toList t
        | ILFieldSet(t, _, _, v) -> (Option.toList t) @ [v]
        | ObjectExpr(_, bc, ovs) -> bc :: (ovs |> List.map (fun (_, _, x) -> x))
        | LetType(_, _, b) -> [b]
    scan expr
    // Disabled: nothing moves, but the spawn hooks still lower (to an empty
    // block), so OS code can call them unconditionally.
    let moved =
        if not enabled then []
        else defs |> Seq.filter (fun (n, _, _) -> not (addrTaken.Contains n)) |> Seq.toList
    let refs = moved |> List.filter (fun (n, _, _) -> let (r, _, _) = info.[n] in r)
    let scalars = moved |> List.filter (fun (n, _, _) -> let (r, _, _) = info.[n] in not r)
    // names a pure initializer may read: literals' Lets stay, globals move
    let movedNames = moved |> List.map (fun (n, _, _) -> n) |> Set.ofList
    let slots = System.Collections.Generic.Dictionary<string, Slot>()
    let notReRun = System.Collections.Generic.List<string>()
    refs |> List.iteri (fun i (n, ty, v) ->
        let pure = isPureInit movedNames v
        if not pure then notReRun.Add n
        slots.[n] <- { Index = i; IsRef = true; Ty = ty; Init = (if pure then Some v else None) })
    scalars |> List.iteri (fun i (n, ty, _) ->
        slots.[n] <- { Index = refs.Length + i; IsRef = false; Ty = ty; Init = None })
    let nRef = refs.Length
    let nTotal = moved.Length
    if enabled then
        lastNRef <- nRef
        lastNTotal <- nTotal
    if enabled && (System.Environment.GetEnvironmentVariable("FSC_GLOBALSTATS") = "1" || notReRun.Count > 0) then
        eprintfn "[globals] %d per-proc slot(s), %d reference(s)" nTotal nRef
    if notReRun.Count > 0 then
        eprintfn "[globals] %d reference global(s) have impure initializers; globalsInitRefs leaves them null in children: %s"
            notReRun.Count (String.concat ", " notReRun)

    let mutable fresh = 0
    let tmpName () = fresh <- fresh + 1; sprintf "$gl_%d" fresh
    let load (s: Slot) =
        let t = tmpName ()
        Let(t, s.Ty, Builtin(sprintf "global_load:%d:%s" s.Index (if s.IsRef then "p" else "s"), []), Var(t, s.Ty))
    let store (s: Slot) (v: Expr) = Builtin(sprintf "global_store:%d" s.Index, [v])
    let i64 (n: int) = Lit(LInt(int64 n))
    let w64 (a: Expr) (v: Expr) = Builtin("ptr_write64", [a; v])
    let add (a: Expr) (n: int) = Op(IAdd W64, [a; i64 n])

    let rec rw (e: Expr) : Expr =
        match e with
        | Let(n, ty, v, b) when slots.ContainsKey n -> Seq(store slots.[n] (rw v), rw b)
        | Var(n, _) when slots.ContainsKey n -> load slots.[n]
        | Set(n, v) when slots.ContainsKey n -> store slots.[n] (rw v)
        | Call(None, n, _, _, args) when slots.ContainsKey n ->
            // a call through a function-typed global: apply the loaded closure
            args |> List.fold (fun f a -> Apply(f, rw a)) (load slots.[n])
        | Builtin("globals_size", _) -> i64 (HeaderBytes + 8 * nTotal)
        | Builtin("globals_seed", [child; block]) ->
            let c, b = tmpName (), tmpName ()
            let cv, bv = Var(c, TInt W64), Var(b, TInt W64)
            let parent = Builtin("ctx_read64", [i64 GlobalsCtxOff])
            let body =
                [ yield w64 bv (i64 nRef)
                  yield w64 (add bv 8) (i64 nTotal)
                  for i in 0 .. nRef - 1 do yield w64 (add bv (HeaderBytes + 8 * i)) (i64 0)
                  for i in nRef .. nTotal - 1 do
                      yield w64 (add bv (HeaderBytes + 8 * i))
                                (Builtin("ptr_read64", [add parent (HeaderBytes + 8 * i)]))
                  yield w64 (add cv GlobalsCtxOff) bv ]
            Let(c, TInt W64, rw child, Let(b, TInt W64, rw block, seqList body))
        | Builtin("globals_init_refs", _) ->
            let inits =
                refs |> List.choose (fun (n, _, _) ->
                    let s = slots.[n]
                    s.Init |> Option.map (fun v -> store s (rw v)))
            if inits.IsEmpty then Lit LUnit else seqList inits
        | Let(n, ty, v, b) -> Let(n, ty, rw v, rw b)
        | LetRec(bs, b) -> LetRec(bs |> List.map (fun (n, ps, rt, x) -> (n, ps, rt, rw x)), rw b)
        | Set(n, v) -> Set(n, rw v)
        | Lambda(p, t, b) -> Lambda(p, t, rw b)
        | Seq(a, b) -> Seq(rw a, rw b)
        | If(c, t, f) -> If(rw c, rw t, rw f)
        | Block b -> Block(rw b)
        | Loop b -> Loop(rw b)
        | Break(d, vs) -> Break(d, List.map rw vs)
        | Return vs -> Return(List.map rw vs)
        | Op(o, es) -> Op(o, List.map rw es)
        | Call(t, n, ta, rt, es) -> Call(Option.map rw t, n, ta, rt, List.map rw es)
        | Apply(f, a) -> Apply(rw f, rw a)
        | Builtin(n, es) -> Builtin(n, List.map rw es)
        | Tuple es -> Tuple(List.map rw es)
        | TupleGet(x, i) -> TupleGet(rw x, i)
        | Union(tn, cn, tag, fs) -> Union(tn, cn, tag, List.map rw fs)
        | UnionTag x -> UnionTag(rw x)
        | UnionField(x, c, f) -> UnionField(rw x, c, f)
        | UnionTest(x, c) -> UnionTest(rw x, c)
        | Record(tn, fs) -> Record(tn, fs |> List.map (fun (f, x) -> (f, rw x)))
        | RecordGet(x, f) -> RecordGet(rw x, f)
        | RecordSet(a, f, b) -> RecordSet(rw a, f, rw b)
        | NewArray(t, es) -> NewArray(t, List.map rw es)
        | ArrayGet(a, b) -> ArrayGet(rw a, rw b)
        | ArraySet(a, b, c) -> ArraySet(rw a, rw b, rw c)
        | Throw x -> Throw(rw x)
        | Try(b, c, f) -> Try(rw b, c |> Option.map (fun (v, t, x) -> (v, t, rw x)), Option.map rw f)
        | TypeTest(x, t) -> TypeTest(rw x, t)
        | NewObj(t, es) -> NewObj(t, List.map rw es)
        | Upcast(x, t) -> Upcast(rw x, t)
        | Downcast(x, t) -> Downcast(rw x, t)
        | ILFieldGet(t, tn, fn) -> ILFieldGet(Option.map rw t, tn, fn)
        | ILFieldSet(t, tn, fn, v) -> ILFieldSet(Option.map rw t, tn, fn, rw v)
        | AddressOf x -> AddressOf(rw x)
        | AddressSet(a, b) -> AddressSet(rw a, rw b)
        | NewDelegate(t, x) -> NewDelegate(t, rw x)
        | ObjectExpr(bt, bc, ovs) -> ObjectExpr(bt, rw bc, ovs |> List.map (fun (n, ps, x) -> (n, ps, rw x)))
        | LetType(n, td, b) -> LetType(n, td, rw b)
        | Lit _ | Var _ | Null _ | Continue _ | Rethrow | DefaultValue _ -> e
    rw expr
