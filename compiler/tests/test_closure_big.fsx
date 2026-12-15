// Test: nested closures with if/else gating like jfsProc
let bigProc (a: int) (b: int) =
    let mutable s1 = 0
    let mutable s2 = 0
    let mutable s3 = 0

    let f1 (x: int) = s1 <- x; s1 + a
    let f2 (x: int) = s2 <- f1 x; s2 + b
    let f3 (x: int) = s3 <- f2 x; s3

    let f4 () = f3 10
    let f5 () = f4 () + f1 5
    let f6 () = f5 () + f2 3
    let f7 () = f6 () + f3 1
    let f8 () = f7 () + s1 + s2 + s3

    let f9 (x: int) =
        s1 <- x
        f8 () + f7 () + f6 ()

    let f10 () = f9 42

    let f11 () = f10 () + f9 7
    let f12 () = f11 () + f10 ()
    let f13 () = f12 () + f11 ()
    let f14 () = f13 () + f12 ()
    let f15 () = f14 () + f13 ()
    let f16 () = f15 () + f14 ()
    let f17 () = f16 () + f15 ()
    let f18 () = f17 () + f16 ()
    let f19 () = f18 () + f17 ()
    let f20 () = f19 () + f18 ()

    f20 ()

let result = bigProc 5 3
