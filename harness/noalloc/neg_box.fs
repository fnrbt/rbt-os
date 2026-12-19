// expect: heap record allocation 'fsharp_record_new:__FSharpRef:
module NoAllocProbe

[<NoAlloc>]
let f (x: int) =
    let mutable s = x
    let bump () = s <- s + 1
    bump ()
    s

let main (x: int64) = int64 (f (int x))
