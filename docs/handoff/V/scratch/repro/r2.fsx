let blen (s: string) =
    let a = objAddr s
    printfn "len=%d" ((ptrRead64 a >>> 16) &&& 0xFFFF)
let pick (c: bool) = blen (if c then " rw" else " ro")
blen " rw"
pick true
pick false
