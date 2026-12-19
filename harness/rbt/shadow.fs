let main (_: int) =
    // Track P: a local helper named like a top-level function, used inside a
    // while loop ("Variable rd not in scope" in LowerToLowIR.lowerLoopInit).
    let rd (x: int) = x * 3
    let scan (n: int) =
        let rd (i: int) = i + 1000
        let mutable acc = 0
        let mutable i = 0
        while i < n do
            acc <- acc + rd i
            i <- i + 1
        acc
    let r = scan 3 + rd 1
    printfn "%d" r
    if r = 3006 then 0 else 1
