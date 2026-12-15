// Option and list instance members (x.IsSome, x.IsNone, x.Value, l.Length)
// used to lower to a virtual call through the object's first slot and crash.
type Cell = { mutable V: int; Next: Cell option }
let mutable failures = 0
let check (label: string) (got: int) (want: int) =
    if got <> want then
        printfn "FAIL %s: got %d want %d" label got want
        failures <- failures + 1
let len (c: Cell option) =
    let mutable n = 0
    let mutable p = c
    while p.IsSome do
        n <- n + 1
        p <- p.Value.Next
    n
let mutable chain : Cell option = None
for i in 1 .. 50 do chain <- Some { V = i; Next = chain }
check "len" (len chain) 50
check "isNone" (if chain.IsNone then 1 else 0) 0
check "isNone2" (if (None : int option).IsNone then 1 else 0) 1
check "value" chain.Value.V 50
let o = Some 7
check "intValue" (o.Value * 6) 42
let l = [1; 2; 3; 4]
check "listLength" l.Length 4
check "emptyLength" ([] : int list).Length 0
check "listHead" (l.Head + l.Tail.Head) 3
printfn "failures %d" failures
failures
