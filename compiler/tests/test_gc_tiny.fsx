// Tiny GC test: small list, should be easy to debug
let rec build n acc =
    if n = 0 then acc
    else build (n - 1) (n :: acc)
let xs = build 10 []
let s = List.fold (fun a x -> a + x) 0 xs
printfn "%d" s
