// expect: heap record allocation 'fsharp_record_new:NoAllocProbe\.R:
module NoAllocProbe

type R = { A: int; B: int }
let mutable sink = { A = 0; B = 0 }

[<NoAlloc>]
let f (x: int) = sink <- { A = x; B = 2 }

let main (x: int64) =
    f (int x)
    int64 (sink.A + sink.B)
