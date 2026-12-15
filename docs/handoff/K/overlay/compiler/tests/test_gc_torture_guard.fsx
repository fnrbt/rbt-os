// FSC_GC_TORTURE=1 builds collect before every allocation, but only while
// ctx[160] (GcActive) is 0: a context that must never collect (OS PID 0,
// whose ctx[72] points at a UD2 stub) sets it permanently. Here ctx[72] is
// zeroed while GcActive=1, so a torture call that ignored the flag would
// jump to 0 and crash; objects must not move either.
type Cell = { mutable V: int; Next: Cell option }
let ctxGcActive = 160
let ctxGcTrampoline = 72
let mutable failures = 0
let keep = { V = 41; Next = None }
let a0 = objAddr keep
let tramp = ctxRead64 ctxGcTrampoline
ctxWrite64 ctxGcActive 1
ctxWrite64 ctxGcTrampoline 0
let mutable chain : Cell option = None
for i in 1 .. 50 do chain <- Some { V = i; Next = chain }
let a1 = objAddr keep
ctxWrite64 ctxGcTrampoline tramp
ctxWrite64 ctxGcActive 0
if a1 <> a0 then
    printfn "FAIL: object moved while GcActive=1"
    failures <- failures + 1
// collector still works afterwards
let mutable sum = 0
for r in 1 .. 200 do
    let mutable c : Cell option = None
    for i in 1 .. 100 do c <- Some { V = i; Next = c }
    match c with Some x -> sum <- sum + x.V | None -> ()
keep.V <- keep.V + 1
if keep.V <> 42 || sum <> 20000 then
    printfn "FAIL: keep %d sum %d" keep.V sum
    failures <- failures + 1
let len (c: Cell option) =
    let mutable n = 0
    let mutable p = c
    while (match p with Some _ -> true | None -> false) do
        n <- n + 1
        p <- (match p with Some x -> x.Next | None -> None)
    n
if len chain <> 50 then
    printfn "FAIL: chain %d" (len chain)
    failures <- failures + 1
printfn "failures %d" failures
failures
