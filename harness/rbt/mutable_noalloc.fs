type NoAllocAttribute() =
    inherit System.Attribute()

[<NoAlloc>]
let sumTo (n: int) =
    let mutable s = 0
    let mutable i = 0
    while i < n do
        s <- s + i
        i <- i + 1
    s

[<NoAlloc>]
let nested (n: int) =
    let mutable s = 0
    let mutable i = 0
    while i < n do
        let mutable j = 0
        while j < 3 do
            s <- s + j
            j <- j + 1
        i <- i + 1
    s

// Check both results separately from the allocation probe: the native normal
// path allocates when the mutable local is shared with the handler.
let withTry (n: int) =
    let mutable s = 0
    try
        let mutable i = 0
        while i < n do
            s <- s + 2
            i <- i + 1
        if n > 1000 then failwith "big"
        s
    with _ -> -s

// Reusing the same name must not make the uncaptured locals above get boxed.
let capturedRec (n: int) =
    let mutable s = 0
    let rec loop (i: int) =
        if i < n then
            s <- s + i
            loop (i + 1)
    loop 0
    s

let capturedLambda (n: int) =
    let mutable s = 0
    let add (k: int) = s <- s + k
    let mutable i = 0
    while i < n do
        add i
        i <- i + 1
    s

let counter () =
    let mutable c = 0
    fun () ->
        c <- c + 1
        c

let loopClosure (n: int) =
    let mutable total = 0
    let mutable i = 0
    let fs = Array.create n (fun () -> 0)
    while i < n do
        let mutable j = i
        fs.[i] <- fun () ->
            j <- j + 1
            j
        i <- i + 1
    for f in fs do
        total <- total + f () + f ()
    total

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("AllocPtr")>]
let allocationPointer () : int64 = failwith "compiler intrinsic"

let main (offset: int) =
    let before = allocationPointer ()
    let r1 = sumTo (1000 + offset)
    let r2 = nested 500
    let after = allocationPointer ()
    let c = counter ()
    let c1 = c ()
    let c2 = c ()
    let c3 = c ()

    if after <> before then 1
    elif r1 <> (1000 + offset) * (999 + offset) / 2 || r2 <> 1500 then 2
    elif withTry 300 <> 600 || withTry 1001 <> -2002 then 3
    elif capturedRec 10 <> 45 || capturedLambda 10 <> 45 then 4
    elif c1 <> 1 || c2 <> 2 || c3 <> 3 then 5
    elif loopClosure 4 <> 24 then 6
    else 0
