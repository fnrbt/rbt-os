let pairMatches (a: int) (b: int) (xs: int list) =
    match xs with
    | [x; y] -> x = a && y = b
    | _ -> false

let arrayRoots (n: int) =
    let initial = [n; n + 1]
    // Most of the allocation pressure is here, so the fill pointer must
    // survive the allocation slow path, including when the first array is live.
    let a = Array.create 100000 initial
    let b = Array.create 100000 initial
    a.[0] <- [n - 1; n]
    pairMatches (n - 1) n a.[0] && pairMatches n (n + 1) a.[99999]
    && pairMatches n (n + 1) b.[0] && pairMatches n (n + 1) b.[99999]

let makeCell (initial: int list) =
    let mutable value = initial
    let read () = value
    let write (next: int list) = value <- next
    read, write

let boxedRoots () =
    let rec check (n: int) (previous: unit -> int list) =
        if n = 50000 then pairMatches 50000 50001 (previous ())
        else
            let read, write = makeCell [n + 2; n + 3]
            if pairMatches n (n + 1) (previous ()) && pairMatches (n + 2) (n + 3) (read ()) then
                write [n + 1; n + 2]
                check (n + 1) read
            else false
    check 0 (fun () -> [0; 1])

let useTemporary (size: int) (n: int) =
    let junk = Array.create size n
    junk.[0] <- n + 5
    junk.[0] + junk.[size - 1]

let reuseFrame (prime: bool) (n: int) (keep: int list) =
    // In the second invocation these calls collect before this frame's
    // pointer locals below are initialized. A stale large root from the
    // first invocation and a large temporary cannot fit in one semispace.
    let before =
        if prime then 0
        else useTemporary 151000 n + useTemporary 151000 (n + 1)
    let a = Array.create (if prime then 151000 else 6) keep
    let b = [n; n + 1]
    let nested = Some (a, b)
    let size = if prime then 11 else 151000
    let after = useTemporary size (n + 2) + useTemporary size (n + 3)
    match nested with
    | Some (xs, ys) ->
        before = (if prime then 0 else 4 * n + 12) && after = 4 * n + 20
        && xs.Length = (if prime then 151000 else 6)
        && pairMatches 91 92 xs.[xs.Length - 1] && pairMatches n (n + 1) ys
    | None -> false

let main (_: int) =
    let mutable arraysOk = true
    for n in 1 .. 8 do
        arraysOk <- arrayRoots n && arraysOk
    if not arraysOk then 1
    elif not (boxedRoots ()) then 2
    else
        let keep = [91; 92]
        let mutable framesOk = true
        for n in 1 .. 8 do
            let primed = reuseFrame true n keep
            framesOk <- reuseFrame false n keep && primed && framesOk
        if framesOk && pairMatches 91 92 keep then 0 else 3
