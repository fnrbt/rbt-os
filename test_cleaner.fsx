let mutable cleaned = 0
let makeObj () =
    let obj = (1, 2)
    registerCleaner obj (fun () -> cleaned <- cleaned + 1)
    obj

// Create objects that become garbage
let _ = makeObj()
let _ = makeObj()

// Force GC by allocating enough to trigger collection
let rec build n acc = if n = 0 then acc else build (n-1) (n :: acc)
let xs = build 50000 []
let s = List.fold (fun a x -> a + x) 0 xs
printfn "sum=%d cleaned=%d" s cleaned
