let main (_: int) =
    // Regression: a value live across an if-join, where one branch makes a call
    // (spills it) and the join body is a tail if, was clobbered: the join reused
    // its register (CodeGen MultiLabel left the register on the free list).
    // Also covers track J's let-if-in-loop and elif/undented-else shapes.
    let mutable tick = 100
    let rdtsc () =
        tick <- tick + 7
        tick
    let mutable fails = 0
    let check (name: string) (got: int) (expected: int) =
        if got <> expected then
            fails <- fails + 1
            printfn "FAIL %s: got %d expected %d" name got expected
    // 2a: let-if with a call in the condition, inside a while loop, with other live values
    let waitLoop (grace: int) (limit: int) =
        let t0 = rdtsc ()
        let mutable st = 0
        let mutable n = 0
        let mutable acc = 0
        while st = 0 && n < limit do
            let regs = if rdtsc () - t0 >= grace then 1 else 0
            acc <- acc + regs + grace
            if regs = 1 then st <- n + 1000
            n <- n + 1
        st + acc * 0 + (if n > 0 then limit - limit else 0)
    check "2a grace" (waitLoop 20 10) 1002
    let waitLoop2 (b0: int) (grace: int) =
        let t0 = rdtsc ()
        let mutable found = -1
        let mutable i = 0
        while i < 8 do
            let regs = if rdtsc () - t0 >= grace then b0 + i else 0
            if found < 0 && regs <> 0 then found <- regs
            i <- i + 1
        found
    check "2a b0" (waitLoop2 500 15) 502
    // 2b: elif followed by an undented else block
    let classify (x: int) (y: int) =
        let mutable r = 0
        if x = 0 then
            r <- 10
            r
        elif x = 1 then
            r <- 20 + y
            r
        else
        r <- 30 + y
        r
    check "2b x0" (classify 0 5) 10
    check "2b x1" (classify 1 5) 25
    check "2b x2" (classify 2 5) 35
    let classify2 (x: int) (y: int) =
        if x = 0 then 10
        elif x = 1 then rdtsc () * 0 + 20 + y
        else
        let z = y * 2
        z + 30
    check "2b2 x0" (classify2 0 5) 10
    check "2b2 x1" (classify2 1 5) 25
    check "2b2 x2" (classify2 2 5) 40
    let classify3 (x: int) (y: int) =
        let mutable r = 0
        if x = 0 then
            r <- 1
            r + y
        elif x = y then
            r <- rdtsc () * 0 + 2
            r + y
        else
        let q = x + y
        r <- q
        r + y
    check "2b3 eq" (classify3 3 3) 5
    check "2b3 ne" (classify3 4 3) 10
    check "2b3 0" (classify3 0 3) 4
    let alloc () = 4096
    let h (cap: int) =
        let page = if cap = 0 then 0 else alloc ()
        if page <> 0 then cap else -1
    check "join tail-if after call" (h 128) 128
    check "join tail-if no call" (h 0) -1
    let h5 (cap: int) (other: int) =
        let page = if cap = 0 then other else alloc () + other
        if page > 5000 then cap + other else cap - other
    check "join two live" (h5 128 1000) 1128
    check "join two live else" (h5 0 7) -7
    if fails = 0 then printfn "PASS join_regs"
    fails
