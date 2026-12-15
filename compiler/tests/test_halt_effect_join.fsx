// A side-effecting unit expression in one arm of an if whose other arm ends
// in a loop must still run when code follows the if (LIRToSTX used to drop it).
let arr = Array.create 4 0
let f (c: bool) (n: int) =
    if c then ptrWrite64 (objAddr arr + 16) 7
    else
        let mutable i = 0
        while i < n do
            arr.[1] <- arr.[1] + 1
            i <- i + 1
    arr.[3] <- 9
    arr.[0] + arr.[1] + arr.[3]
let a = f true 0
let b = f false 5
printfn "%d %d" a b
if a <> 16 || b <> 21 then failwith "dropped side effect"
