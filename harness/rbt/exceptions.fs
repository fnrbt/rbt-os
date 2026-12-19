let main (_: int) =
    // try/with as a whole function body (the form the compiler supports):
    // values the handler needs must survive a throw from a callee, handler frames
    // must be popped on every normal exit, and GC inside the try body must keep
    // the handler's pointer values up to date.
    let thrower (x: int) = if x > 2 then failwith "boom" else x + 1
    let rec build n acc = if n = 0 then acc else build (n - 1) (n :: acc)
    let rec sumL (l: int list) a = match l with [] -> a | h :: t -> sumL t (a + h)
    
    // handler uses an int and a heap value that were live across the call
    let g (a: int) (tag: int list) =
        try
            thrower a * 2
        with _ -> a - 100 + sumL tag 0
    
    // loop + allocation (forces collections) inside the try body
    let churn (n: int) (keep: int list) =
        try
            let mutable s = 0
            let mutable i = 0
            while i < n do
                s <- s + sumL (build 2000 []) 0 % 7
                i <- i + 1
            s + thrower n
        with _ -> sumL keep 0 + 1000
    
    // inner returns normally (its handler must be popped), then the outer body
    // throws: the outer handler must catch it
    let inner (x: int) =
        try thrower x
        with _ -> -1
    let outer (x: int) =
        try
            let a = inner 1
            a + thrower x
        with _ -> 500 + x
    
    // nested across frames: inner handler catches, outer continues
    let outer2 (x: int) =
        try
            inner x + inner 1 + thrower 0
        with _ -> -9
    
    let tag = [1; 2; 3]
    printfn "g %d %d" (g 1 tag) (g 5 tag)
    printfn "churn %d %d" (churn 2 tag) (churn 300 [4; 5])
    printfn "outer %d %d" (outer 1) (outer 7)
    printfn "outer2 %d %d" (outer2 1) (outer2 9)
    if g 1 tag = 4 && g 5 tag = -89 && churn 2 tag = 5 && churn 300 [4; 5] = 1009 && outer 1 = 4 && outer 7 = 507 && outer2 1 = 5 && outer2 9 = 2 then 0 else 1
