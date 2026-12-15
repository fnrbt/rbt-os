let READ = 1
let request (d: int) (op: int) (lba: int) (cnt: int) (buf: int) (boff: int) (reply: int) =
    printfn "request d=%d op=%d lba=%d cnt=%d buf=%d boff=%d reply=%d" d op lba cnt buf boff reply
    0
let blockSize (d: int) = 512
let bufAlloc (n: int) = 7000 + n
let readBlockBuf (d: int) (lba: int) (reply: int) =
    let bs = blockSize d
    let b = bufAlloc bs
    if b = 0 then 0
    else
        let st = request d READ lba 1 b 0 reply
        if st = 0 then b
        else 0
let crcOk (d: int) (entLba: int) (nEnt: int) (entSz: int) (want: int) (reply: int) =
    let bs = blockSize d
    let total = nEnt * entSz
    let blocks = (total + bs - 1) / bs
    let mutable crc = 5
    let mutable b = 0
    let mutable fail = 0
    while b < blocks && fail = 0 do
        let buf = readBlockBuf d (entLba + b) reply
        if buf = 0 then fail <- 1
        else
            let left = total - b * bs
            let n = if left < bs then left else bs
            crc <- crc + n
        b <- b + 1
    if fail = 1 then 0
    elif crc = want then 1
    else 0
printfn "r=%d" (crcOk 0 2 8 128 99 77)
