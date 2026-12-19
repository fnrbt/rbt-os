// A loop nested in branches must return to both the local and outer continuations.
let nestedIf (x: int) (y: int) =
    let mutable result = 0
    if x > 0 then
        let a = x + 1
        if a > 10 then
            let mutable i = 0
            while i < 3 do
                result <- result + 1
                i <- i + 1
            let v1 = a + y
            let v2 = a - y
            if v1 > 40 && v2 > 20 then
                result <- result + 100
            else
                result <- result + 200
        else
            result <- result + 1000
    else
        result <- result + 10000
    result <- result + 50000
    result

// Separate bits record entry to selected branches and each shared continuation.
let ifElse (x: int) (a: int) (b: int) =
    let mutable result = 0
    if x > 10 then result <- result + 1
    else result <- result + 2
    result <- result + 4

    if a > 0 then
        if b > 0 then result <- result + 8
        else result <- result + 16
    else result <- result + 32
    result <- result + 64

    if a > 0 then
        if b > 0 then
            if x > 10 then result <- result + 128
            else result <- result + 256
        else result <- result + 512
    else result <- result + 1024
    result <- result + 2048
    result

let tinyIf (x: int) =
    let mutable r = 0
    if x > 10 then r <- 1
    else r <- 2
    r <- r + 100
    r

// A unit-valued store may not be dropped just because the other arm ends in a loop.
// An indexed store keeps the effect without relying on the old array header layout.
let effectJoin (arr: int array) (c: bool) (n: int) =
    if c then arr.[0] <- 7
    else
        let mutable i = 0
        while i < n do
            arr.[1] <- arr.[1] + 1
            i <- i + 1
    arr.[3] <- 9
    arr.[0] + arr.[1] + arr.[3]

let main (_: int) =
    let arr = [| 0; 0; 0; 0 |]
    let a = effectJoin arr true 0
    arr.[3] <- 0
    let b = effectJoin arr false 5
    if nestedIf 42 10 <> 50103 || nestedIf 42 30 <> 50203 || nestedIf 11 10 <> 50203 then 1
    elif nestedIf 9 10 <> 51000 || nestedIf 0 10 <> 60000 then 2
    elif ifElse 42 1 2 <> 2253 || ifElse 10 1 2 <> 2382 then 3
    elif ifElse 42 1 0 <> 2645 || ifElse 42 0 2 <> 3173 then 4
    elif tinyIf 42 <> 101 || tinyIf 10 <> 102 then 5
    elif a <> 16 || b <> 21 || arr.[0] <> 7 || arr.[1] <> 5 || arr.[3] <> 9 then 6
    else 0
