// expect: box for a captured mutable
let run (g: unit -> unit) = g ()
[<NoAlloc>]
let f (x: int) =
    let mutable s = x
    let bump () = s <- s + 1
    bump ()
    s
printfn "%d" (f 1)
