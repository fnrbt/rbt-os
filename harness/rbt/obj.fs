module CounterObject

#if RBT
// The native compiler supports concrete members, not interface object expressions.
type Counter(start: int) =
    let mutable n = start

    member _.Increment() =
        n <- n + 1
        n

    member _.Value() = n

let makeCounter (start: int) = Counter(start)
#else
type ICounter =
    abstract Increment : unit -> int
    abstract Value : unit -> int

let makeCounter (start: int) =
    let mutable n = start
    { new ICounter with
        member _.Increment() =
            n <- n + 1
            n

        member _.Value() = n }
#endif

let main (offset: int) =
    let counter = makeCounter (10 + offset)
    let other = makeCounter (20 + offset)
    let first = counter.Increment()
    let second = counter.Increment()
    if first = 11 + offset && second = 12 + offset && counter.Value() = 12 + offset
       && other.Value() = 20 + offset then 0 else 1
