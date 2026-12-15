let READ = 1
let WRITE = 2
let FLUSH = 3
let fill (sqe: int) (opc: int) (cid: int) (nsid: int) (a: int) (b: int) =
    printfn "fill opc=%d cid=%d nsid=%d" opc cid nsid
let mutable q = 0
let get (c: int) (k: int) = c + k
let submit (c: int) (op: int) (cid: int) =
    let nsid = c + 1
    let lba = c + 2
    let cnt = c + 3
    let buf = if op = FLUSH then 0 else c + 100
    let tail = get c 4
    let sqe = get c 5 + tail * 64
    let opc = if op = READ then 2 elif op = WRITE then 1 else 0
    fill sqe opc cid nsid 0 0
    let mutable ok = 1
    if op <> FLUSH then
        if cnt < 1 || cnt > 65536 then ok <- 0
        elif buf = 7 then ok <- 0
        q <- lba + cnt
    if ok = 0 then printfn "bad"
    else
        let nt = if tail + 1 >= 64 then 0 else tail + 1
        q <- nt
submit 10 1 0
submit 10 2 1
submit 10 3 2
