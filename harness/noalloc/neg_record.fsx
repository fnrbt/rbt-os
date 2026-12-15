// expect: tuple/record/union case
type R = { A: int; B: int }
[<NoAlloc>]
let f (x: int) = let r = { A = x; B = 2 } in r.A + r.B
printfn "%d" (f 1)
