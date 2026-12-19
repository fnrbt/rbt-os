// expect: heap record allocation 'fsharp_list_cons:[^']+' \(via NoAllocProbe_f\$[0-9]+ -> NoAllocProbe_g\$[0-9]+ -> NoAllocProbe_h\$[0-9]+\)
module NoAllocProbe

let mutable sink = []
let rec h x =
    if x > 0 then
        sink <- x :: sink
        h (x - 1)
let g x =
    h x
    List.length sink

[<NoAlloc>]
let f x = g x + 1

let main (x: int64) = int64 (f (int x))
