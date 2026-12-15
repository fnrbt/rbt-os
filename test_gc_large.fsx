// Objects bigger than 64 KiB must survive collections (the collector used to
// leave them in from-space -> dangling after the next flip), and arrays of
// >= 65535 elements must not corrupt their header's slot count.
let rec build n acc = if n = 0 then acc else build (n-1) (n :: acc)
let churn rounds =
    let mutable s = 0
    let mutable r = 0
    while r < rounds do
        let tmp = build 20000 []
        s <- s + List.length tmp
        r <- r + 1
    s
let check (a: int[]) k =
    let mutable bad = 0
    let mutable i = 0
    while i < a.Length do
        if a.[i] <> i * k then bad <- bad + 1
        i <- i + 1
    bad
let mk n k =
    let a = Array.create n 0
    let mutable i = 0
    while i < n do
        a.[i] <- i * k
        i <- i + 1
    a
let a1 = mk 10000 3        // 80 KB: over the old 64 KiB copy limit
let a2 = mk 70000 5        // 560 KB: slot count does not fit 16 bits
let p = Array.create 9000 [1; 2]   // 72 KB array of pointers
let c1 = churn 60          // many collections (4 MB semispace)
let a3 = mk 200000 7       // 1.6 MB
let c2 = churn 60
let mutable plen = 0
for l in p do plen <- plen + List.length l
printfn "a1 %d %d bad=%d" a1.Length a1.[9999] (check a1 3)
printfn "a2 %d %d bad=%d" a2.Length a2.[69999] (check a2 5)
printfn "a3 %d %d bad=%d" a3.Length a3.[199999] (check a3 7)
printfn "p %d plen=%d churn=%d" p.Length plen (c1 + c2)
let ok =
    check a1 3 = 0 && check a2 5 = 0 && check a3 7 = 0
    && a1.Length = 10000 && a2.Length = 70000 && a3.Length = 200000
    && plen = 18000 && c1 + c2 = 2400000
if not ok then failwith "large objects corrupted by collection"
