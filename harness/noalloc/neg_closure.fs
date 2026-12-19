// expect: heap record allocation 'fsharp_record_new:__FSharpCaptures:
module NoAllocProbe

[<NoAlloc>]
let f (x: int) =
    let g = fun (y: int) -> x + y
    g 1 + g 2

let main (x: int64) = int64 (f (int x))
