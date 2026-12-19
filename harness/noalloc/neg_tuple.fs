// expect: heap record allocation 'fsharp_tuple_new:
module NoAllocProbe

let mutable sink = (0, 0)

[<NoAlloc>]
let f (x: int) = sink <- (x, x + 1)

let main (x: int64) =
    f (int x)
    int64 (fst sink + snd sink)
