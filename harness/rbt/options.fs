type Cell = { V: int; Next: Cell option }
let main (_: int) =
    let mutable chain : Cell option = None
    for i in 1 .. 50 do chain <- Some { V = i; Next = chain }
    let mutable p = chain
    let mutable n = 0
    while p.IsSome do
        n <- n + 1
        p <- p.Value.Next
    let l = [1; 2; 3; 4]
    if n = 50 && not chain.IsNone && (None: int option).IsNone && chain.Value.V = 50 &&
       (Some 7).Value * 6 = 42 && l.Length = 4 && ([]: int list).Length = 0 && l.Head + l.Tail.Head = 3 then 0 else 1
