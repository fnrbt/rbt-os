type ICounter =
    abstract Increment : unit -> int
    abstract Value : unit -> int

let makeCounter (start: int) =
    let mutable n = start
    { new ICounter with
        member _.Increment() = n <- n + 1; n
        member _.Value() = n }

let c = makeCounter 10
printfn "%d" (c.Increment())  // 11
printfn "%d" (c.Increment())  // 12
printfn "%d" (c.Value())      // 12
