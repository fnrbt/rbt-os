// FSC_XHEAP=1 without a program-defined xheapCheck: a store of an own-heap
// object into a module-level mutable executes UD2 (SIGILL on the host).
type Node = { V: int }
let mutable g : Node option = None
printfn "before"
g <- Some { V = 1 }
printfn "after"
0
