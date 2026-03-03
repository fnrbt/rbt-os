let mutable cleaned = 0

let makeObj () =
    let obj = (1, 2)
    registerCleaner obj (fun () -> cleaned <- cleaned + 1)
    obj

// Create objects that become garbage
let a = makeObj()
let b = makeObj()
printfn "before gc: cleaned=%d" cleaned

// Force GC by allocating lots
let rec eat n = if n = 0 then 0 else let _ = (n, n) in eat (n - 1)
let _ = eat 100000
printfn "after gc: cleaned=%d" cleaned
