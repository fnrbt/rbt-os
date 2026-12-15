// fsc bug repro: a user variable named `op` is clobbered by CpsEmit temps.
// CpsEmit.freshName "op" names EOp results "$op_<n>"; the SSA name of the
// user's `op` is also "$op_<n>", so a comparison result can overwrite it.
// Expected: "opc=1 op=2" and "opc=1 q=2".
let f (x: int) =
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    printfn "opc=%d op=%d" opc op
let g (x: int) =
    let q = x + 1
    let opc = if q = 1 then 2 elif q = 2 then 1 else 0
    printfn "opc=%d q=%d" opc q
f 1
g 1
