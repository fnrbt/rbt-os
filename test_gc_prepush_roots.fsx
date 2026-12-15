// Run with FSC_GC_TORTURE=1 too: alloc_box and Array.create push a value
// before allocating; the GC must still find (and update) pointers held in
// saved registers and in that pushed value.
// GC while a pointer sits in a register across alloc_box / Array.create,
// and with the initial value itself being a heap pointer.
let sk (s: string) (x: int) (t: string) = s.Length * 100 + x * 10 + t.Length
let f2 (a: int) (b: int) (c: int) =
    let t6 = sk "eeeee" a "dddd"
    let mutable s = t6
    let mutable t = a
    let get () = s + t
    let mutable i = 0
    while i < 1 do
        if (a = b) then s <- (s + t6) % 1009 else t <- t - i
        t <- (t + get ()) % 1009
        i <- i + 1
    (s * 3 + t + a) % 100003
let mkArr (n: int) (v: int list) =
    let a = Array.create n v
    let b = Array.create 3 v
    a.Length + List.length a.[n - 1] + List.length b.[2]
let r1 = f2 0 0 0
let r2 = mkArr 5 [1; 2; 3]
let r3 = mkArr (r1 % 7 + 4) [4; 5]
printfn "%d %d %d" r1 r2 r3
if r1 <> 4032 || r2 <> 11 || r3 <> 8 then failwith "gc prepush"
