
let f0 (x: int) =
    let zz = 0
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (0) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=0 x=%d opc=%d w=%d op=%d" x opc w op

let f1 (x: int) =
    let z0 = x * 3 + 0
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=1 x=%d opc=%d w=%d op=%d" x opc w op

let f2 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=2 x=%d opc=%d w=%d op=%d" x opc w op

let f3 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=3 x=%d opc=%d w=%d op=%d" x opc w op

let f4 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=4 x=%d opc=%d w=%d op=%d" x opc w op

let f5 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=5 x=%d opc=%d w=%d op=%d" x opc w op

let f6 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=6 x=%d opc=%d w=%d op=%d" x opc w op

let f7 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=7 x=%d opc=%d w=%d op=%d" x opc w op

let f8 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=8 x=%d opc=%d w=%d op=%d" x opc w op

let f9 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=9 x=%d opc=%d w=%d op=%d" x opc w op

let f10 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=10 x=%d opc=%d w=%d op=%d" x opc w op

let f11 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=11 x=%d opc=%d w=%d op=%d" x opc w op

let f12 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=12 x=%d opc=%d w=%d op=%d" x opc w op

let f13 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=13 x=%d opc=%d w=%d op=%d" x opc w op

let f14 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=14 x=%d opc=%d w=%d op=%d" x opc w op

let f15 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=15 x=%d opc=%d w=%d op=%d" x opc w op

let f16 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=16 x=%d opc=%d w=%d op=%d" x opc w op

let f17 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=17 x=%d opc=%d w=%d op=%d" x opc w op

let f18 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=18 x=%d opc=%d w=%d op=%d" x opc w op

let f19 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let z18 = x * 21 + 18
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17 + z18) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=19 x=%d opc=%d w=%d op=%d" x opc w op

let f20 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let z18 = x * 21 + 18
    let z19 = x * 22 + 19
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17 + z18 + z19) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=20 x=%d opc=%d w=%d op=%d" x opc w op

let f21 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let z18 = x * 21 + 18
    let z19 = x * 22 + 19
    let z20 = x * 23 + 20
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17 + z18 + z19 + z20) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=21 x=%d opc=%d w=%d op=%d" x opc w op

let f22 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let z18 = x * 21 + 18
    let z19 = x * 22 + 19
    let z20 = x * 23 + 20
    let z21 = x * 24 + 21
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17 + z18 + z19 + z20 + z21) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=22 x=%d opc=%d w=%d op=%d" x opc w op

let f23 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let z18 = x * 21 + 18
    let z19 = x * 22 + 19
    let z20 = x * 23 + 20
    let z21 = x * 24 + 21
    let z22 = x * 25 + 22
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17 + z18 + z19 + z20 + z21 + z22) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=23 x=%d opc=%d w=%d op=%d" x opc w op

let f24 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let z18 = x * 21 + 18
    let z19 = x * 22 + 19
    let z20 = x * 23 + 20
    let z21 = x * 24 + 21
    let z22 = x * 25 + 22
    let z23 = x * 26 + 23
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17 + z18 + z19 + z20 + z21 + z22 + z23) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=24 x=%d opc=%d w=%d op=%d" x opc w op

let f25 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let z18 = x * 21 + 18
    let z19 = x * 22 + 19
    let z20 = x * 23 + 20
    let z21 = x * 24 + 21
    let z22 = x * 25 + 22
    let z23 = x * 26 + 23
    let z24 = x * 27 + 24
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17 + z18 + z19 + z20 + z21 + z22 + z23 + z24) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=25 x=%d opc=%d w=%d op=%d" x opc w op

let f26 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let z18 = x * 21 + 18
    let z19 = x * 22 + 19
    let z20 = x * 23 + 20
    let z21 = x * 24 + 21
    let z22 = x * 25 + 22
    let z23 = x * 26 + 23
    let z24 = x * 27 + 24
    let z25 = x * 28 + 25
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17 + z18 + z19 + z20 + z21 + z22 + z23 + z24 + z25) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=26 x=%d opc=%d w=%d op=%d" x opc w op

let f27 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let z18 = x * 21 + 18
    let z19 = x * 22 + 19
    let z20 = x * 23 + 20
    let z21 = x * 24 + 21
    let z22 = x * 25 + 22
    let z23 = x * 26 + 23
    let z24 = x * 27 + 24
    let z25 = x * 28 + 25
    let z26 = x * 29 + 26
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17 + z18 + z19 + z20 + z21 + z22 + z23 + z24 + z25 + z26) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=27 x=%d opc=%d w=%d op=%d" x opc w op

let f28 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let z18 = x * 21 + 18
    let z19 = x * 22 + 19
    let z20 = x * 23 + 20
    let z21 = x * 24 + 21
    let z22 = x * 25 + 22
    let z23 = x * 26 + 23
    let z24 = x * 27 + 24
    let z25 = x * 28 + 25
    let z26 = x * 29 + 26
    let z27 = x * 30 + 27
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17 + z18 + z19 + z20 + z21 + z22 + z23 + z24 + z25 + z26 + z27) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=28 x=%d opc=%d w=%d op=%d" x opc w op

let f29 (x: int) =
    let z0 = x * 3 + 0
    let z1 = x * 4 + 1
    let z2 = x * 5 + 2
    let z3 = x * 6 + 3
    let z4 = x * 7 + 4
    let z5 = x * 8 + 5
    let z6 = x * 9 + 6
    let z7 = x * 10 + 7
    let z8 = x * 11 + 8
    let z9 = x * 12 + 9
    let z10 = x * 13 + 10
    let z11 = x * 14 + 11
    let z12 = x * 15 + 12
    let z13 = x * 16 + 13
    let z14 = x * 17 + 14
    let z15 = x * 18 + 15
    let z16 = x * 19 + 16
    let z17 = x * 20 + 17
    let z18 = x * 21 + 18
    let z19 = x * 22 + 19
    let z20 = x * 23 + 20
    let z21 = x * 24 + 21
    let z22 = x * 25 + 22
    let z23 = x * 26 + 23
    let z24 = x * 27 + 24
    let z25 = x * 28 + 25
    let z26 = x * 29 + 26
    let z27 = x * 30 + 27
    let z28 = x * 31 + 28
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    let w = if op <> 3 then 10 else 20
    if opc * 100 + w + op * 1000 + (z0 + z1 + z2 + z3 + z4 + z5 + z6 + z7 + z8 + z9 + z10 + z11 + z12 + z13 + z14 + z15 + z16 + z17 + z18 + z19 + z20 + z21 + z22 + z23 + z24 + z25 + z26 + z27 + z28) * 0 <> (if op = 1 then 210 elif op = 2 then 110 else 20) + op * 1000 then printfn "BAD n=29 x=%d opc=%d w=%d op=%d" x opc w op

f0 0
f0 1
f0 2
f1 0
f1 1
f1 2
f2 0
f2 1
f2 2
f3 0
f3 1
f3 2
f4 0
f4 1
f4 2
f5 0
f5 1
f5 2
f6 0
f6 1
f6 2
f7 0
f7 1
f7 2
f8 0
f8 1
f8 2
f9 0
f9 1
f9 2
f10 0
f10 1
f10 2
f11 0
f11 1
f11 2
f12 0
f12 1
f12 2
f13 0
f13 1
f13 2
f14 0
f14 1
f14 2
f15 0
f15 1
f15 2
f16 0
f16 1
f16 2
f17 0
f17 1
f17 2
f18 0
f18 1
f18 2
f19 0
f19 1
f19 2
f20 0
f20 1
f20 2
f21 0
f21 1
f21 2
f22 0
f22 1
f22 2
f23 0
f23 1
f23 2
f24 0
f24 1
f24 2
f25 0
f25 1
f25 2
f26 0
f26 1
f26 2
f27 0
f27 1
f27 2
f28 0
f28 1
f28 2
f29 0
f29 1
f29 2
printfn "done"
