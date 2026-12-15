// Debug: what argument does addOne receive?
let mutable r1 = 0
let mutable r1_arg = 0

let addOne (x: int) =
    r1_arg <- x
    x + 1

let test () =
    let obj = (1, 2)
    registerCleaner obj (fun () -> r1 <- addOne 41)
    ()

test ()

let rec build n acc = if n = 0 then acc else build (n-1) (n :: acc)
let mutable total = 0
let mutable round = 0
while round < 50 do
    let xs = build 10000 []
    let s = List.fold (fun a x -> a + x) 0 xs
    total <- total + s
    round <- round + 1

printfn "arg=%d" r1_arg
printfn "result=%d" r1
