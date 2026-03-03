let mutable cleaned = 0

let makeAndRegister () =
    let obj = (1, 2)
    registerCleaner obj (fun () -> cleaned <- cleaned + 1)
    ()

makeAndRegister ()
makeAndRegister ()

printfn "cap before gc: %d" (cleanerCap())
printfn "count after reg: %d" (cleanerCount())

// Force GC
let rec build n acc = if n = 0 then acc else build (n-1) (n :: acc)
let xs = build 50000 []
let s = List.fold (fun a x -> a + x) 0 xs

printfn "cap after gc: %d" (cleanerCap())
printfn "count after gc: %d" (cleanerCount())
printfn "sum=%d cleaned=%d" s cleaned
