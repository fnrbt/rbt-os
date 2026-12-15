let BDEV_READ = 1
let BDEV_WRITE = 2
let BDEV_FLUSH = 3
let f (op: int) =
    let opc = if op = BDEV_READ then 2 elif op = BDEV_WRITE then 1 else 0
    opc
let g (op: int) (x: int) =
    let buf = if op = BDEV_FLUSH then 0 else x + 5
    let opc = if op = BDEV_READ then 2 elif op = BDEV_WRITE then 1 else 0
    printfn "op=%d buf=%d opc=%d" op buf opc
printfn "%d %d %d" (f 1) (f 2) (f 3)
g 1 10
g 2 10
g 3 10
