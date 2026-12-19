let rec build (n: int) (xs: int list) =
    if n = 0 then xs else build (n - 1) (n :: xs)

let sum (xs: int list) =
    List.fold (fun (total: int) (x: int) -> total + x) 0 xs

let rec inOrder (expected: int) (last: int) (xs: int list) =
    match xs with
    | [] -> expected = last + 1
    | x :: rest -> x = expected && inOrder (expected + 1) last rest

let main (_: int) =
    let tiny = build 10 []
    // Leave garbage in the nursery before building the long-lived list, so
    // collection also runs with a partially built list in the accumulator.
    let warmup = sum (build 50000 [])
    let big = build 32000 []
    if warmup <> 1250025000 || sum tiny <> 55 || sum big <> 512016000 then 1
    else
        // Keep both lists live while allocating several semispaces' worth of cons cells.
        let mutable churn = 0
        for round in 1 .. 24 do
            churn <- churn + sum (build (10000 + round) [])
        if churn <> 1203122600 then 2
        elif not (inOrder 1 10 tiny) || not (inOrder 1 32000 big) then 3
        else 0
