// Simplest GC stress: just build a big list and sum it
let rec buildList n acc =
    if n = 0 then acc
    else buildList (n - 1) (n :: acc)

let xs = buildList 100000 []
let s = List.fold (fun a x -> a + x) 0 xs
printfn "%d" s
