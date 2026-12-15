// expect: tuple/record/union case
[<NoAlloc>]
let f (x: int) =
    let p = (x, x + 1)
    fst p + snd p
printfn "%d" (f 1)
