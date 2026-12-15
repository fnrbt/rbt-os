// expect: call through a function value
let mutable hook : int -> int = fun x -> x
[<NoAlloc>]
let f (x: int) = hook x
printfn "%d" (f 1)
