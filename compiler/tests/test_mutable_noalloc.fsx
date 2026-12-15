// Mutable locals that no closure captures must not be heap-boxed: a loop with
// mutable counters allocates nothing. (Boxing used to be decided by name, so
// one captured `s` anywhere boxed every `let mutable s` in the program.)
let probe (n: int) = objAddr (Some n)   // a fresh 16-byte object

let sumTo (n: int) =
    let mutable s = 0
    let mutable i = 0
    while i < n do
        s <- s + i
        i <- i + 1
    s

let nested (n: int) =
    let mutable s = 0
    let mutable i = 0
    while i < n do
        let mutable j = 0
        while j < 3 do
            s <- s + j
            j <- j + 1
        i <- i + 1
    s

let withTry (n: int) =
    let mutable s = 0
    try
        let mutable i = 0
        while i < n do
            s <- s + 2
            i <- i + 1
        if n > 1000 then failwith "big"
        s
    with _ -> -s

// Captured mutables (same names) still work and are still shared
let capturedRec (n: int) =
    let mutable s = 0
    let rec loop i = if i < n then (s <- s + i; loop (i + 1))
    loop 0
    s

let capturedLambda (n: int) =
    let mutable s = 0
    let add k = s <- s + k
    let mutable i = 0
    while i < n do
        add i
        i <- i + 1
    s

let counter () =
    let mutable c = 0
    (fun () -> c <- c + 1; c)

let loopClosure (n: int) =
    let mutable total = 0
    let mutable i = 0
    let fs = Array.create n (fun () -> 0)
    while i < n do
        let mutable j = i
        fs.[i] <- (fun () -> j <- j + 1; j)
        i <- i + 1
    for f in fs do total <- total + f () + f ()
    total

let a0 = probe 1
let a1 = probe 2
let r1 = sumTo 1000
let r2 = nested 500
let r3 = withTry 300
let a2 = probe 3
// a1 -> a2 must be exactly one 16-byte probe apart: the loops allocated 0
printfn "loop alloc bytes: %d (probe %d)" (a2 - a1 - (a1 - a0)) (a1 - a0)
printfn "%d %d %d" r1 r2 r3
printfn "%d %d" (capturedRec 10) (capturedLambda 10)
let c = counter ()
c () |> ignore
c () |> ignore
printfn "counter %d" (c ())
printfn "loopClosure %d" (loopClosure 4)
let ok =
    a2 - a1 = a1 - a0 && r1 = 499500 && r2 = 1500 && r3 = 600
    && capturedRec 10 = 45 && capturedLambda 10 = 45 && loopClosure 4 = 24
if not ok then failwith "mutable boxing regression"
