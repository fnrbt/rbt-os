let mutable cleaned = 0

let makeObj () =
    let obj = (1, 2)
    registerCleaner obj (fun () -> cleaned <- cleaned + 1)
    obj

printfn "count before: %d" (cleanerCount())

let _ = makeObj()
let _ = makeObj()

printfn "count after reg: %d" (cleanerCount())

// Force GC
let rec eat n = if n = 0 then 0 else let _ = (n, n) in eat (n - 1)
let _ = eat 100000

printfn "count after gc: %d" (cleanerCount())
printfn "cleaned=%d" cleaned
