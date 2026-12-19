let main (_: int) =
    // Minimal test: closure passed to another function and called from within
    // Simulates: fat32Proc -> dirFold -> rd -> blkRead -> ringTryWriteWake
    
    let ringTryWriteWake (rb: int) (value: int) =
        rb + value
    
    let blkRead (cmdRing: int) (respRing: int) (lba: int) =
        ringTryWriteWake cmdRing lba
    
    let dirFold (rd: int -> int) (init: int) =
        let v = rd 42
        init + v
    
    let fat32Proc (ring: int) (resp: int) =
        let rd = fun lba -> blkRead ring resp lba
        let x = rd 10
        let y = dirFold rd 0
        x + y
    
    let result = fat32Proc 100 200
    printfn "%d" result
    if result = 252 then 0 else 1
