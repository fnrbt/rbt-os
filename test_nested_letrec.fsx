// Minimal nested let rec test
// Pattern: inner let rec captures vars from outer let rec scope
// and calls the outer let rec function

let testNested (f: int -> int) (init: int) =
    let rec outer n acc =
        if n <= 0 then acc
        else
            let v = f n
            let rec inner m acc2 =
                if m <= 0 then
                    outer (n - 1) acc2
                else
                    inner (m - 1) (acc2 + v)
            inner 3 acc
    outer 5 init

let result = testNested (fun x -> x * 2) 0
printfn "%d" result
