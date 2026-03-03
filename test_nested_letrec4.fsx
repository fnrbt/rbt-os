// Test nested let rec with LOTS of captured variables
// Inner function captures 10+ vars → stack args overflow (>6 register params)
// And inner calls outer (like dirFold pattern)

let testBig (a: int) (b: int) (c: int) (d: int) (e: int) (g: int) (h: int) (i: int) (j: int) (k: int) (f: int -> int -> int) =
    let rec outer n acc =
        if n <= 0 then acc
        else
            let v = a + b + c + d + e + g + h + i + j + k + n
            let rec inner m acc2 =
                if m <= 0 then
                    outer (n - 1) acc2
                else
                    let x = f acc2 (v + a + b + c + d + e + g + h + i + j + k)
                    inner (m - 1) x
            inner 2 acc
    outer 3 0

let result = testBig 1 2 3 4 5 6 7 8 9 10 (fun a b -> a + b)
printfn "%d" result
