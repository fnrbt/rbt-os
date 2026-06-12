/// A fine-grained reactive core modelled on SolidJS (signals, memos, effects).
///
/// Faithful properties:
///  - dependency tracking: reading a signal inside a computation subscribes it
///  - dependency reconciliation: a computation drops its old sources each run
///    (cleanNode), so it only stays subscribed to what it currently reads
///  - lazy memos: a memo recomputes only when read while stale (pull), so a
///    diamond (A -> B, A -> C, B&C -> effect) runs the effect ONCE per change
///  - eager batched effects: a write queues affected effects and flushes them
///    after the propagation; batch() coalesces many writes into one flush
[<AutoOpen>]
module Reactive

// state: 0 = clean, 1 = stale
// `compute` holds a memo's recompute fn; `effect` holds an effect's side-effect
// fn. They are stored UNWRAPPED (the user closure directly) — wrapping a closure
// that captures a module-level mutable in another closure loses the box, so the
// effect must be the user's own closure, not an adapter around it.
type Node = {
    mutable value: int
    mutable compute: unit -> int
    mutable effect: unit -> unit
    mutable observers: NodeList   // computations that depend on this node
    mutable sources: NodeList     // nodes this computation depends on
    mutable state: int
    mutable isMemo: bool
    mutable isEffect: bool
}
and NodeList = NNil | NCons of Node * NodeList

// ---- identity-based node lists (records would compare structurally and loop
//      on the cyclic graph, so compare heap addresses via objAddr) ----
let nodeEq (a: Node) (b: Node) : bool = objAddr a = objAddr b

let rec listHas (n: Node) (lst: NodeList) : bool =
    match lst with
    | NNil -> false
    | NCons (h, t) -> if nodeEq h n then true else listHas n t

let rec listDrop (n: Node) (lst: NodeList) : NodeList =
    match lst with
    | NNil -> NNil
    | NCons (h, t) -> if nodeEq h n then listDrop n t else NCons (h, listDrop n t)

let rec listEach (f: Node -> unit) (lst: NodeList) : unit =
    match lst with
    | NNil -> ()
    | NCons (h, t) -> f h; listEach f t

// ---- globals ----
let mkNode (v: int) : Node =
    { value = v; compute = (fun () -> 0); effect = (fun () -> ()); observers = NNil; sources = NNil
      state = 0; isMemo = false; isEffect = false }

let mutable curListener = mkNode 0   // the running computation (when tracking)
let mutable tracking = false
let mutable inBatch = false
let mutable pending : NodeList = NNil   // effects queued for the next flush

let subscribe (source: Node) (obs: Node) : unit =
    if not (listHas obs source.observers) then source.observers <- NCons (obs, source.observers)
    if not (listHas source obs.sources) then obs.sources <- NCons (source, obs.sources)

// read / update / mark are mutually recursive
let rec read (n: Node) : int =
    if n.isMemo && n.state = 1 then updateNode n
    if tracking then subscribe n curListener
    n.value

and cleanNode (n: Node) : unit =
    // drop this computation from every source's observer list, then forget them
    listEach (fun s -> s.observers <- listDrop n s.observers) n.sources
    n.sources <- NNil

and updateNode (n: Node) : unit =
    cleanNode n
    n.state <- 0
    let prevL = curListener
    let prevT = tracking
    curListener <- n
    tracking <- true
    if n.isEffect then
        n.effect ()
        curListener <- prevL
        tracking <- prevT
    else
        let v = n.compute ()
        curListener <- prevL
        tracking <- prevT
        if v <> n.value then
            n.value <- v
            markStale n   // memo value changed: propagate to its observers

and markStale (n: Node) : unit =
    listEach (fun o ->
        if o.state = 0 then
            o.state <- 1
            if o.isEffect then pending <- NCons (o, pending)
            if o.isMemo then markStale o)   // memos are lazy; just mark them dirty
        n.observers

let flushEffects () : unit =
    // run queued effects, one at a time; running one may queue more (cascades)
    let mutable go = true
    while go do
        match pending with
        | NNil -> go <- false
        | NCons (e, rest) ->
            pending <- rest
            if e.state = 1 then updateNode e

// ---- public API ----
let createSignal (v: int) : Node = mkNode v

let get (n: Node) : int = read n

let set (n: Node) (v: int) : unit =
    if v <> n.value then
        n.value <- v
        markStale n
        if not inBatch then flushEffects ()

let createMemo (f: unit -> int) : Node =
    let n = mkNode 0
    n.compute <- f
    n.isMemo <- true
    n.state <- 1   // lazy: computed on first read
    n

let createEffect (f: unit -> unit) : Node =
    let n = mkNode 0
    n.effect <- f
    n.isEffect <- true
    updateNode n   // run now to capture dependencies
    n

/// Permanently retire a computation: unsubscribe it from every source and make
/// it inert. Safe to call on a node already queued in `pending` — its state
/// returns to 0, so the flush skips it. This is the disposal half of Solid's
/// owner tree; the Win32 binding calls it when the HWND a computation serves
/// is destroyed. Disposing a memo that others still observe is a user error
/// (they would read its last value forever).
let dispose (n: Node) : unit =
    cleanNode n                      // drop n from every source's observer list
    n.state <- 0
    n.isEffect <- false
    n.isMemo <- false
    n.effect <- (fun () -> ())
    n.compute <- (fun () -> 0)

/// Group writes so dependent effects run once after all of them (coalescing).
let batch (f: unit -> unit) : unit =
    let was = inBatch
    inBatch <- true
    f ()
    if not was then
        inBatch <- false
        flushEffects ()
