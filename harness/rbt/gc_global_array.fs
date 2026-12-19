let mutable names = Array.create 1 0
let mutable count = 0

let grow () =
    let capacity = if names.Length = 1 then 1024 else names.Length * 2
    let next = Array.zeroCreate<int> capacity
    for i in 0 .. count - 1 do
        next.[i] <- names.[i]
    names <- next

let main (_: int) =
    let mutable churn = 0
    for i in 0 .. 59999 do
        if count = 0 || count = names.Length then grow ()
        names.[count] <- i * 7
        count <- count + 1
        // These temporaries fill several semispaces while names keeps growing.
        let junk = Array.create 50 i
        junk.[i % 50] <- i + 1
        churn <- churn + junk.[i % 50]
    let mutable i = 0
    while i < count && names.[i] = i * 7 do
        i <- i + 1
    if count <> 60000 || names.Length <> 65536 || i <> count then 1
    elif churn <> 1800030000 then 2
    else 0
