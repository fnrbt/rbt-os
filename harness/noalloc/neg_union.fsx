// expect: tuple/record/union case
type U = Some1 of int | None1
[<NoAlloc>]
let f (x: int) = match (if x > 0 then Some1 x else None1) with Some1 v -> v | None1 -> 0
printfn "%d" (f 1)
