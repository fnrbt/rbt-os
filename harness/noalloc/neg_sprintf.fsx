// expect: number-to-string
[<NoAlloc>]
let f (x: int) = (sprintf "%d" x).Length
printfn "%d" (f 12)
