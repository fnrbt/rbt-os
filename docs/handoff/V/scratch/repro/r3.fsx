let outer (x: int) =
    let helper (a: int) = a + 1000
    helper x
let helper (a: int) = a * 2
printfn "%d %d" (outer 1) (helper 21)
