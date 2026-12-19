// expect: indirect call cannot be statically verified allocation-free
module NoAllocProbe

let mutable hook : int -> int = fun x -> x

[<NoAlloc>]
let f (x: int) = hook x

let main (x: int64) = int64 (f (int x))
