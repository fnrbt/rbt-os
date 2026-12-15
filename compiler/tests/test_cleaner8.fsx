let mutable cleaned = 0

let makeAndRegister () =
    let obj = (1, 2)
    registerCleaner obj (fun () -> cleaned <- cleaned + 1)
    ()

makeAndRegister ()
makeAndRegister ()

// Force GC by doing many small list builds
// Each round allocates ~240KB (10000 * 24 bytes)
// After ~18 rounds we exceed 4MB, triggering GC
// Small rounds avoid the TCO stack-map bug with large builds
let rec build n acc = if n = 0 then acc else build (n-1) (n :: acc)

let mutable total = 0
let mutable round = 0
while round < 50 do
    let xs = build 10000 []
    let s = List.fold (fun a x -> a + x) 0 xs
    total <- total + s
    round <- round + 1

printfn "total=%d cleaned=%d" total cleaned
