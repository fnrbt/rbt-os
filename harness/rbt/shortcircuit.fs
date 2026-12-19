let main (_: int) =
    // Regressions: (1) `if a || b || c then T else E` used to copy T and E into
    // every exit of the condition (exponential in the number of &&/||; in
    // statement position it copied the rest of the function per alternative).
    // (2) After that fix, a join (MultiLabel) inside a loop re-installed the
    // location of a VReg that was dead after the join without reserving its
    // register, so a new value got the same register and the loop-phi rebinding
    // at the back edge clobbered it (g returned 0 0 0 instead of 2 2 -2).
    let f (b: int) (c: int) =
        let x = if (b < 9) && (c = 5 || c = b || c < b) then 1 else 2
        x
    let g (b: int) (c: int) =
        let mutable acc = 0
        let mutable i = 0
        while i < 2 do
            if (b < 9) && (c = 5 || c = b || c < b) then acc <- acc + 1 else acc <- acc - 1
            i <- i + 1
        acc
    printfn "%d %d %d" (f 1 5) (f 3 1) (f 1 2)
    printfn "%d %d %d" (g 1 5) (g 3 1) (g 1 2)
    let h (x: int) = x + 1
    let many (a: int) (b: int) (c: int) =
        let x = if (a < 1 || b < 2 || a = b) && (c > 0 || a > c || b > c) && (a + b > c || c = 3) then 10 else 20
        let mutable acc = x
        let mutable i = 0
        while i < 3 do
            if (a < i || b = i || c = i) && (h a > b || h b > c) then acc <- acc + h i else acc <- acc - 1
            i <- i + 1
        acc
    printfn "%d %d %d %d" (many 0 0 0) (many 1 2 3) (many -2 5 1) (many 7 -1 4)
    // (3) Join parameter pre-assigned to a register that a call spill freed and
    // a later value reused: both landed in RDI at the goto (f0 1 2 3 gave -1
    // and skipped "side").
    let hh (x: int) = x + 1
    let mutable side = 0
    let f0 (a: int) (b: int) (c: int) =
        let t1 = (b - c)
        let t2 = (hh c)
        let t3 = (match ((5 / 3)) % 3 with | 0 -> (9 + 3) | 1 -> (t1 + t1) | _ -> (b - t1))
        if ((t1 = -1) && ((t3 = 9) || (t3 < t2) || (1 = -3))) then side <- side + 1
        ((t3 - a) + (t1 / 3))
    let v0 = f0 1 2 3
    let v1 = f0 7 -1 4
    if f 1 5 = 1 && f 3 1 = 1 && f 1 2 = 2 && g 1 5 = 2 && g 3 1 = 2 && g 1 2 = -2 && many 0 0 0 = 26 && many 1 2 3 = 17 && many -2 5 1 = 16 && many 7 -1 4 = 7 && v0 = -3 && v1 = -18 && side = 1 then 0 else 1
