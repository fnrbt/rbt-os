let mutable cleaned = 0

// Don't return the object — it goes out of scope when the function returns
let makeAndRegister () =
    let obj = (1, 2)
    registerCleaner obj (fun () -> cleaned <- cleaned + 1)
    ()

makeAndRegister ()
makeAndRegister ()

printfn "count after reg: %d" (cleanerCount())

// Force GC by building a big list
let rec build n acc = if n = 0 then acc else build (n-1) (n :: acc)
let xs = build 50000 []
let s = List.fold (fun a x -> a + x) 0 xs

printfn "count after gc: %d" (cleanerCount())
printfn "sum=%d cleaned=%d" s cleaned
