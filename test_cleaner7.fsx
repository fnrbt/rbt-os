let mutable cleaned = 0

let makeAndRegister () =
    let obj = (1, 2)
    registerCleaner obj (fun () -> cleaned <- cleaned + 1)
    ()

makeAndRegister ()
makeAndRegister ()

// Force GC by allocating more than 4MB (one semispace) in total, while
// keeping the live set small. (The old version kept a 300k-element list
// live = 7.2 MB, more than a semispace, so the collector could never make
// room and the allocation slow path retried forever.)
let rec build n acc = if n = 0 then acc else build (n-1) (n :: acc)
let mutable s = 0
let mutable round = 0
while round < 10 do
    let xs = build 30000 []
    s <- s + List.fold (fun a x -> a + x) 0 xs
    round <- round + 1

printfn "sum=%d cleaned=%d" s cleaned
