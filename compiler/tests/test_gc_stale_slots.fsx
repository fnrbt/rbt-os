// Caller frames must not have stale stack bytes scanned as roots. `poison`
// leaves interior heap addresses (as ints) all over its frame; `victim`
// then runs in the same stack area and collects (inside `churn`) before its
// own pointer slots are written. Whole-function slot scanning used to chase
// those stale words and write forwarding marks into live objects.
let rec build n acc = if n = 0 then acc else build (n - 1) (n :: acc)
let h (x: int) = x + 1
let churn (n: int) =
    let mutable s = 0
    let mutable r = 0
    while r < n do
        s <- s + List.length (build 30000 [])
        r <- r + 1
    s
let keep = build 2000 []          // a long-lived object graph to corrupt
// Fill this function's own (4 KiB minimum) frame with interior pointers
// into `keep`; `victim` is called from the same place, so its frame reuses
// exactly these bytes.
let poison () =
    let sp = cpuReadRsp ()
    let v = objAddr keep + 8
    let mutable a = sp + 64
    while a < sp + 4096 - 48 do
        ptrWrite64 a v
        a <- a + 8
    v
let victim (n: int) =
    let c = churn n                 // collections happen in here
    let l1 = build 5 []
    let l2 = build 6 []
    let l3 = [l1; l2]
    let l4 = (l1, l2)
    let l5 = Some l3
    let d = churn 1
    let a = List.length l1 + List.length l2 + List.length l3 + List.length (fst l4)
    let e = match l5 with Some x -> List.length x | None -> 0
    c + d + a + e
let mutable total = 0
let mutable i = 0
while i < 30 do
    let p = poison ()
    total <- total + victim 3 + (p - p)
    i <- i + 1
let sumKeep = List.fold (fun a x -> a + x) 0 keep
printfn "total=%d keep=%d len=%d" total sumKeep (List.length keep)
if total <> 30 * (90000 + 30000 + 18 + 2) || sumKeep <> 2001000 then failwith "heap corrupted by stale stack slots"
