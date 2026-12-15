// Regression: printfn/sprintf with 3+ format args printed garbage for args
// past the 2nd (FCS curried eta-adapter vs. n-ary closure arity mismatch).
printfn "a=%d b=%d c=%d" 1 2 3
printfn "a=%d b=%d c=%d d=%d e=%d" 1 2 3 4 5
printfn "%s-%d-%s" "x" 42 "y"
let s = sprintf "%d,%d,%d" 4 5 6
printfn "%s" s
let p2 = printfn "p2 %d %d"
p2 7 8
printfn "no args"
printfn "pct 100%% %d%%" 5
printfn "%x|%d" 255 9
let mutable fails = 0
if s <> "4,5,6" then fails <- fails + 1
let s4 = sprintf "%d%d%d%d" 1 2 3 4
if s4 <> "1234" then fails <- fails + 1
if sprintf "lit" <> "lit" then fails <- fails + 1
if fails = 0 then printfn "PASS printf_args"
fails
