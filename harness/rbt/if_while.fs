let main (_: int) =
    // Track P: an if whose then-branch is a while loop must still run the
    // else branch and the code after the if.
    let mutable outLen = 0
    let emit (s: string) = outLen <- outLen + s.Length * 10 + 1
    let show (ok: bool) (n: int) =
        if ok then
            let mutable i = 0
            while i < n do
                emit "x"
                i <- i + 1
        else emit "-"
        emit "|"
    show true 2
    show false 2
    printfn "%d" outLen
    if outLen = 55 then 0 else 1
