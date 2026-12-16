// Gate claim (track K2): run from the repo root as compiler/tests/test_noalloc.fsx (prints 285).
// [<NoAlloc>] functions that really don't allocate compile and run: integer
// arithmetic, loops, mutable locals that are not captured, array reads and
// writes, raw pointer access, struct-free helpers and NoAlloc-clean callees.
let buf = Array.create 16 0
let helper (x: int) = x * 3 + 1
[<NoAlloc>]
let sumTo (n: int) =
    let mutable acc = 0
    let mutable i = 0
    while i < n do
        acc <- acc + helper i
        i <- i + 1
    acc
[<NoAlloc>]
let fill (v: int) =
    let mutable i = 0
    while i < buf.Length do
        buf.[i] <- v + i
        i <- i + 1
    buf.[3]
[<NoAlloc>]
let rec fib (n: int) = if n < 2 then n else fib (n - 1) + fib (n - 2)
[<NoAlloc>]
let peekPoke () =
    let a = objAddr buf
    ptrWrite64 (a + 16) 77
    ptrRead64 (a + 16)
let r = sumTo 10 + fill 5 + fib 10 + peekPoke ()
printfn "%d" r
if r <> 145 + 8 + 55 + 77 then failwith "noalloc positive"
