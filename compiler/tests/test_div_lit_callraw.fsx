// Regression: literal-divisor div/rem (no zero check emitted), constant
// propagation of module-level literals, and callRaw0 returning RAX.
let tileW = 512
let mutable acc = 0
let mutable xb = 0
while xb < 4096 do
    let t = (xb / tileW) * 4096 + (xb % tileW)
    if xb % 3 = 0 then acc <- acc + t else acc <- acc - (t / 7)
    xb <- xb + 4
printfn "acc=%d neg=%d %d" acc (-17 / 4) (-17 % 4)
let mutable k = 40
let f = fun () -> k + 2
printfn "raw=%d closure0=%d" (callRaw0 (objAddr f)) (callClosure0 (objAddr f))
let g = fun (x: int) -> x * 3 + k
printfn "raw1=%d closure1=%d" (callRaw1 (objAddr g) 4) (callClosure1 (objAddr g) 5)
0
