// Gate claim (track K): run from the repo root as compiler/tests/test_partial_app_mutable.fsx.
// Track P: partial application of a mutable argument captures its value at
// application time; an explicit lambda reads the variable when it runs.
let show (k: int) () = k
let add3 (a: int) (b: int) (c: int) = a * 100 + b * 10 + c
let tab : (unit -> int)[] = Array.create 3 (fun () -> 0)
let lam : (unit -> int)[] = Array.create 3 (fun () -> 0)
let mutable i = 0
while i < 3 do
    tab.[i] <- show i
    lam.[i] <- (fun () -> show i ())
    i <- i + 1
let f (n: int) =
    let mutable j = n
    let g = add3 j
    j <- j + 5
    g 2 3
let r1 = tab.[0] () * 100 + tab.[1] () * 10 + tab.[2] ()
let r2 = lam.[0] () * 100 + lam.[1] () * 10 + lam.[2] ()
let r3 = f 4
printfn "%d %d %d" r1 r2 r3
if r1 <> 12 || r2 <> 333 || r3 <> 423 then failwith "partial application"
