/// Keep two records alive through repeated full collections while allocating
/// garbage. The expected output is "111 444".
[<AutoOpen>]
module ExpGc

open System

type Pair = { x: int; y: int }

let run () =
    let a = { x = 111; y = 222 }
    let b = { x = 333; y = 444 }
    let mutable checksum = 0
    let slots: Pair array = Array.zeroCreate 64
    for round in 1 .. 40 do
        for i in 1 .. 10000 do
            let garbage = { x = i; y = round }
            slots.[i % slots.Length] <- garbage
            checksum <- checksum ^^^ garbage.x ^^^ garbage.y
        GC.Collect()
        GC.WaitForPendingFinalizers()
    printfn "%d %d" a.x b.y
    GC.KeepAlive(checksum)
    GC.KeepAlive(slots)
    GC.KeepAlive(a)
    GC.KeepAlive(b)
