/// Experiment 7 — framework batch() vs naked writes (the OTHER batching
/// layer; OS paint coalescing is experiment 6). One effect reads two signals.
/// "2 sets" writes both without batch -> the effect runs twice (logged E<n>);
/// "batched" wraps the same two writes in batch() -> the effect runs once.
[<AutoOpen>]
module ExpBatch

let a = createSignal 1
let b = createSignal 2
let mutable runs = 0

let rec putN (n: int) : unit =
    if n >= 10 then putN (n / 10)
    win32Putc (48 + n % 10)

let _ = createUIWindow "Batch Experiment" 420 140 (rgb 240 240 240)

let sumLbl = addLabel "3" 240 24 80 20
let _ = addLabel "a+b =" 190 24 46 20

let _ = createEffect (fun () ->
    let s = get a + get b
    setInt sumLbl s
    runs <- runs + 1
    win32Putc 69                       // 'E'
    putN runs
    win32Putc 10)

let _ = addButton "2 sets" 20 20 76 28 (fun _ ->
    win32Putc 117; win32Putc 10        // 'u' = unbatched marker
    set a (get a + 1)
    set b (get b + 1))

let _ = addButton "batched" 104 20 76 28 (fun _ ->
    win32Putc 98; win32Putc 10         // 'b' = batched marker
    batch (fun () ->
        set a (get a + 1)
        set b (get b + 1)))

runUI ()
