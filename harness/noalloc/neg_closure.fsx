// expect: closure
[<NoAlloc>]
let f (x: int) =
    let g = fun (y: int) -> x + y
    g 1 + g 2
printfn "%d" (f 1)
