// Large live set across many collections. The JIT runner's semispace is a
// fixed 4 MB (RtHeap.DefaultYoungSize) and a cons cell is 24 bytes, so a live
// list of >~174k elements cannot fit; the old version kept 300k live and the
// GC slow path retried forever (now it traps with UD2 on heap exhaustion).
// Keep ~2.4 MB live and churn garbage so it is copied many times.
let rec build n acc = if n = 0 then acc else build (n-1) (n :: acc)
let xs = build 100000 []
let mutable churn = 0
let mutable round = 0
while round < 40 do
    let tmp = build 20000 []
    churn <- churn + List.fold (fun a x -> a + x) 0 tmp
    round <- round + 1
let s = List.fold (fun a x -> a + x) 0 xs
printfn "%d %d" s churn
