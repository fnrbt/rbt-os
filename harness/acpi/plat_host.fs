// Host platform for the AML interpreter, run by F# Interactive.
let aOutS (s: string) = System.Console.Write s
let aYield () = System.Threading.Thread.Yield() |> ignore
let aOutC (c: int) =
    let c = c &&& 127
    System.Console.Write(if c = 10 || (c >= 32 && c < 127) then char c else '?')

// Generated AML table image: virtual address = 0x1000 + offset.
let tabBase = 0x1000L
let tb (a: int64) : int =
    let o = a - tabBase
    if o < 0L || o >= int64 amlBytes.Length then 0
    else int amlBytes.[int o]
let aTableCount () = amlOffs.Length
let aTableAddr (i: int) : int64 = tabBase + amlOffs.[i]

// Sparse byte store keyed by (space, address), default zero.
let regBytes = System.Collections.Generic.Dictionary<struct (int * int64), int>()
let regByte space addr =
    match regBytes.TryGetValue(struct (space, addr)) with
    | true, v -> v
    | false, _ -> 0

let mutable aRegStatus = 0
let regSpaceOk (space: int) = space = 0 || space = 1 || space = 2 || space = 3 || space = 8
let aRegRead (space: int) (addr: int64) (bits: int) (_pci: int64) : int64 =
    if space = 0x7E then
        let mutable v = 0L
        let mutable i = 0
        while i < (bits + 7) / 8 && i < 8 do
            v <- v ||| (int64 (tb (addr + int64 i)) <<< (8 * i))
            i <- i + 1
        v
    elif not (regSpaceOk space) then
        aRegStatus <- 1
        0L
    else
        let mutable v = 0L
        let mutable i = 0
        while i < (bits + 7) / 8 && i < 8 do
            v <- v ||| (int64 (regByte space (addr + int64 i)) <<< (8 * i))
            i <- i + 1
        v
let aRegWrite (space: int) (addr: int64) (bits: int) (value: int64) (_pci: int64) =
    if space = 0x7E then ()
    elif not (regSpaceOk space) then aRegStatus <- 1
    else
        let mutable i = 0
        while i < (bits + 7) / 8 && i < 8 do
            regBytes.[struct (space, addr + int64 i)] <- int ((value >>> (8 * i)) &&& 0xFFL)
            i <- i + 1
let aStall (us: int64) = ()
let aSleep (ms: int64) = ()
