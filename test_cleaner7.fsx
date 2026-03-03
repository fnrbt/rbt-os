let mutable cleaned = 0

let makeAndRegister () =
    let obj = (1, 2)
    registerCleaner obj (fun () -> cleaned <- cleaned + 1)
    ()

makeAndRegister ()
makeAndRegister ()

// Force GC by allocating more than 4MB (default young space)
// Each list cons = ~24 bytes. Need ~170000 to fill 4MB
let rec build n acc = if n = 0 then acc else build (n-1) (n :: acc)
let xs = build 300000 []
let s = List.fold (fun a x -> a + x) 0 xs

printfn "sum=%d cleaned=%d" s cleaned
