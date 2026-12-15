// Calls with an odd number of stack arguments must keep RSP 16-byte aligned
// at the call (x64): printfn with 6 args (closure: env + 6 -> 1 on the
// stack) used to segfault inside the host print call, as did direct calls
// with 7 args that reach host code.
let f7 (a: int) (b: int) (c: int) (d: int) (e: int) (f: int) (g: int) =
    printfn "f7 %d" (a + b + c + d + e + f + g)
    a * g
let mutable k = 0
let c6 = fun (a: int) (b: int) (c: int) (d: int) (e: int) (f: int) ->
    k <- k + 1
    printfn "c6 %d" (a + b + c + d + e + f + k)
    a + f
printfn "six %d %d %d %d %d %d" 1 2 3 4 5 6
let r1 = f7 1 2 3 4 5 6 7
let r2 = c6 1 2 3 4 5 6
printfn "seven %d %d %d %d %d %d %d" r1 r2 3 4 5 6 7
r1 + r2
