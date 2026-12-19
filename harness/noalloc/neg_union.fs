// expect: heap record allocation 'fsharp_union_new:NoAllocProbe\.U:Some1:
module NoAllocProbe

type U = Some1 of int | None1

[<NoAlloc>]
let f (x: int) =
    match (if x > 0 then Some1 x else None1) with
    | Some1 v -> v
    | None1 -> 0

let main (x: int64) = int64 (f (int x))
