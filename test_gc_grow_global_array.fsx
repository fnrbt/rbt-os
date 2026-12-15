// Track P: a mutable global int[] replaced by a doubled copy while garbage
// is allocated (segfaulted at 60000 iterations with the default heap).
let mutable cap = 0
let mutable cnt = 0
let mutable names : int[] = Array.create 1 0
let grow () =
    let n = if cap = 0 then 1024 else cap * 2
    let r = Array.create n 0
    let mutable i = 0
    while i < names.Length do
        r.[i] <- names.[i]
        i <- i + 1
    names <- r
    cap <- n
let mutable k = 0
while k < 60000 do
    if cnt >= cap then grow ()
    names.[cnt] <- k * 7
    cnt <- cnt + 1
    let junk = Array.create 50 (int64 k)
    k <- k + 1
let mutable bad = 0
k <- 0
while k < cnt do
    if names.[k] <> k * 7 then bad <- bad + 1
    k <- k + 1
printfn "cnt %d bad %d" cnt bad
if cnt <> 60000 || bad <> 0 then failwith "grow"
