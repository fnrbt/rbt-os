type Point = { X: int; Y: int }
let main (_: int) =
    // Test 5: Arrays, records, and string operations
    
    // Array operations
    let arr = [| 10; 20; 30; 40; 50 |]
    printfn "arr length = %d" (Array.length arr)
    printfn "arr.[0] = %d" arr.[0]
    printfn "arr.[4] = %d" arr.[4]
    
    let doubled = Array.map (fun x -> x * 2) arr
    printfn "doubled.[2] = %d" doubled.[2]
    
    let total = Array.fold (fun a x -> a + x) 0 arr
    printfn "array sum = %d" total
    
    // Array.init
    let squares = Array.init 10 (fun i -> (i + 1) * (i + 1))
    printfn "squares.[0] = %d" squares.[0]
    printfn "squares.[9] = %d" squares.[9]
    let sqSum = Array.fold (fun a x -> a + x) 0 squares
    printfn "sum of squares 1..10 = %d" sqSum
    
    // Integer square root
    let isqrt n =
        if n <= 1 then n
        else
            let mutable x = n / 2
            let mutable prev = 0
            while x <> prev do
                prev <- x
                x <- (x + n / x) / 2
            x
    
    // Records
    
    let p1 = { X = 3; Y = 4 }
    let p2 = { X = 6; Y = 8 }
    
    let dist p =
        let dx = p.X
        let dy = p.Y
        isqrt (dx * dx + dy * dy)
    
    printfn "dist p1 = %d" (dist p1)
    printfn "dist p2 = %d" (dist p2)
    
    // Tuples and destructuring
    let swap (a, b) = (b, a)
    let (x, y) = swap (1, 2)
    printfn "swap (1,2) = (%d, %d)" x y
    
    let fst3 (a, _, _) = a
    let snd3 (_, b, _) = b
    let thd3 (_, _, c) = c
    let t = (10, 20, 30)
    printfn "fst=%d snd=%d thd=%d" (fst3 t) (snd3 t) (thd3 t)
    if arr.Length = 5 && arr.[0] = 10 && arr.[4] = 50 && doubled.[2] = 60 && total = 150 && squares.[0] = 1 && squares.[9] = 100 && sqSum = 385 && dist p1 = 5 && dist p2 = 10 && x = 2 && y = 1 && fst3 t = 10 && snd3 t = 20 && thd3 t = 30 then 0 else 1
