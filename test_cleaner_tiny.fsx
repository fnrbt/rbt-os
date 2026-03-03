let mutable cleaned = 0
let obj = (1, 2)
registerCleaner obj (fun () -> cleaned <- cleaned + 1)
printfn "%d" cleaned
