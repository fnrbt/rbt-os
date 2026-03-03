let rec build n acc = if n = 0 then acc else build (n-1) (n :: acc)
let xs = build 300000 []
let s = List.fold (fun a x -> a + x) 0 xs
printfn "%d" s
