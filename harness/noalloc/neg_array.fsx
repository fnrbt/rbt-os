// expect: array creation
[<NoAlloc>]
let f (n: int) = let a = Array.create n 0 in a.Length
printfn "%d" (f 3)
