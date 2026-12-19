let make (n: int) (factor: int) =
    let a = Array.zeroCreate<int> n
    for i in 0 .. n - 1 do
        a.[i] <- i * factor
    a

let matches (n: int) (factor: int) (a: int[]) =
    let mutable i = 0
    while i < a.Length && a.[i] = i * factor do
        i <- i + 1
    a.Length = n && i = n

let churn (rounds: int) =
    let mutable total = 0
    for i in 1 .. rounds do
        let junk = Array.create (30000 + i) i
        junk.[junk.Length - 1] <- i * 3
        total <- total + junk.Length + junk.[0] + junk.[junk.Length - 1]
    total

let main (_: int) =
    let small = make 20000 3     // Over 64 KiB with four-byte scalar slots.
    let wide = make 70000 5      // More than 65,535 elements.
    let pointers = Array.create 18000 [11; 17] // Over 64 KiB of traced slots.
    pointers.[0] <- [3]
    pointers.[17999] <- [23; 29; 31]
    let before = churn 22
    let later = make 85000 7
    let after = churn 22
    let mutable entriesOk = true
    for i in 1 .. 17998 do
        match pointers.[i] with
        | [11; 17] -> ()
        | _ -> entriesOk <- false
    if before <> 661265 || after <> 661265 then 1
    elif not (matches 20000 3 small && matches 70000 5 wide && matches 85000 7 later) then 2
    elif pointers.Length <> 18000 || not entriesOk then 3
    else
        match pointers.[0], pointers.[17999] with
        | [3], [23; 29; 31] -> 0
        | _ -> 3
