let main (_: int) =
    // Regression: codegen use counts (scaled x1000 per enclosing loop, capped
    // at 1e9) were summed in plain int32. A value used in triple-nested loops in
    // three sibling branches got 3e9 -> negative, so it was freed at its first
    // use: "VReg vN is not in VRegLoc" at compile time, or (if the slot was
    // reused) a silently wrong value at run time.
    let run (k: int) (sel: int) =
        let mutable acc = 0
        if sel = 0 then
            let mutable a = 0
            while a < 2 do
                let mutable b = 0
                while b < 2 do
                    let mutable c = 0
                    while c < 2 do
                        acc <- acc + k * 1
                        c <- c + 1
                    b <- b + 1
                a <- a + 1
        elif sel = 1 then
            let mutable a = 0
            while a < 2 do
                let mutable b = 0
                while b < 2 do
                    let mutable c = 0
                    while c < 2 do
                        acc <- acc + k * 2
                        c <- c + 1
                    b <- b + 1
                a <- a + 1
        else
            let mutable a = 0
            while a < 2 do
                let mutable b = 0
                while b < 2 do
                    let mutable c = 0
                    while c < 2 do
                        acc <- acc + k * 3
                        c <- c + 1
                    b <- b + 1
                a <- a + 1
        printfn "k=%d sel=%d" k sel
        acc + k
    printfn "%d %d %d" (run 5 0) (run 5 1) (run 5 2)
    if run 5 0 = 45 && run 5 1 = 85 && run 5 2 = 125 then 0 else 1
