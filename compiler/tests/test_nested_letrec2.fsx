// Test nested let rec with many captured variables
// Simulates the kernel pattern where many vars from outer scope are captured

let testMany (a: int) (b: int) (c: int) (d: int) (e: int) (g: int) (h: int) =
    let rec outer n acc =
        if n <= 0 then acc
        else
            let v = a + b + c + d + e + g + h + n
            let rec inner m acc2 =
                if m <= 0 then
                    outer (n - 1) acc2
                else
                    let x = acc2 + v + a + b + c
                    inner (m - 1) x
            inner 2 acc
    outer 3 0

let result = testMany 1 2 3 4 5 6 7
printfn "%d" result
