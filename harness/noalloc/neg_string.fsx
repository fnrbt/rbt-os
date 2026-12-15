// expect: string concatenation
[<NoAlloc>]
let f (s: string) = (s + "!").Length
printfn "%d" (f "a")
