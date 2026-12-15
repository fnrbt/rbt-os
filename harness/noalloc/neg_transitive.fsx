// expect: via f -> g -> h
let h (x: int) = [x; x]
let g (x: int) = List.length (h x)
[<NoAlloc>]
let f (x: int) = g x + 1
printfn "%d" (f 1)
