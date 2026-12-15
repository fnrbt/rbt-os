// Reproduce kernel BLK section pattern:
// Deeply nested if-else with a while loop, followed by code after
let mutable result = 0

let x = 42
let y = 10

if x > 0 then
    let a = x + 1
    if a > 10 then
        let mutable i = 0
        while i < 3 do
            result <- result + 1
            i <- i + 1
        // After while loop, there's an if-else:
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

// THIS CODE SHOULD EXECUTE:
result <- result + 50000
printfn "%d" result
// Expected: 0 + 3 (from while) + 200 (from else: v2=33 not > 20) + 50000 = 50203
