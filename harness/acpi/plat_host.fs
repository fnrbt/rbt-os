// ---- host platform for the AML interpreter (fsc JIT / .NET) -------------
// tables come from the generated `amlHex` / `amlOffs` definitions above
let charList = " !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~"
let charTab : string[] = Array.create 128 "?"
let initChars () =
    let mutable i = 0
    while i < charList.Length do
        charTab.[32 + i] <- charList.Substring(i, 1)
        i <- i + 1
    charTab.[10] <- "\n"
let aOutS (s: string) = printf "%s" s
let aOutC (c: int) = printf "%s" charTab.[c &&& 127]

// table image: bytes packed 8 per word, virtual address = 0x1000 + offset
let tabBase = 0x1000L
let mutable tabW : int64[] = Array.create 1 0L
let mutable tabLen = 0L
let hexNib (c: int) = if c <= 0x39 then c - 0x30 else c - 0x37
let decodeTables () =
    let n = amlHex.Length / 2
    tabLen <- int64 n
    tabW <- Array.create ((n >>> 3) + 2) 0L
    let mutable i = 0
    while i < n do
        let v = int64 ((hexNib (int amlHex.[2 * i]) <<< 4) ||| hexNib (int amlHex.[2 * i + 1]))
        tabW.[i >>> 3] <- tabW.[i >>> 3] ||| (v <<< ((i &&& 7) * 8))
        i <- i + 1
let tb (a: int64) : int =
    let o = a - tabBase
    if o < 0L || o >= tabLen then 0
    else int ((tabW.[int (o >>> 3)] >>> (int (o &&& 7L) * 8)) &&& 0xFFL)
let aTableCount () = amlOffs.Length
let aTableAddr (i: int) : int64 = tabBase + amlOffs.[i]

// sparse byte store keyed by (space, address), default 0 (open addressing)
let mutable hsCap = 0
let mutable hsKey : int64[] = Array.create 1 0L
let mutable hsVal : int[] = Array.create 1 0
let mutable hsUsed : bool[] = Array.create 1 false
let mutable hsCount = 0
let hsInit (n: int) =
    hsCap <- n
    hsKey <- Array.create n 0L
    hsVal <- Array.create n 0
    hsUsed <- Array.create n false
    hsCount <- 0
let hsSlot (k: int64) : int =
    let h0 = (k * 0x9E3779B97F4A7C15L) >>> 20
    let mutable i = int (h0 &&& int64 (hsCap - 1))
    while hsUsed.[i] && hsKey.[i] <> k do i <- (i + 1) &&& (hsCap - 1)
    i
let rec hsPut (k: int64) (v: int) =
    if hsCount * 2 >= hsCap then
        let ok = hsKey
        let ov = hsVal
        let ou = hsUsed
        let oc = hsCap
        hsInit (oc * 2)
        let mutable j = 0
        while j < oc do
            if ou.[j] then hsPut ok.[j] ov.[j]
            j <- j + 1
    let i = hsSlot k
    if not hsUsed.[i] then
        hsUsed.[i] <- true
        hsKey.[i] <- k
        hsCount <- hsCount + 1
    hsVal.[i] <- v
let hsGet (k: int64) : int =
    let i = hsSlot k
    if hsUsed.[i] then hsVal.[i] else 0
let storeKey (space: int) (addr: int64) = (int64 space <<< 56) ^^^ addr

let mutable aRegStatus = 0
let regSpaceOk (space: int) = space = 0 || space = 1 || space = 2 || space = 3 || space = 8
let aRegRead (space: int) (addr: int64) (bits: int) (pci: int64) : int64 =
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
            v <- v ||| (int64 (hsGet (storeKey space (addr + int64 i))) <<< (8 * i))
            i <- i + 1
        v
let aRegWrite (space: int) (addr: int64) (bits: int) (value: int64) (pci: int64) =
    if space = 0x7E then ()
    elif not (regSpaceOk space) then aRegStatus <- 1
    else
        let mutable i = 0
        while i < (bits + 7) / 8 && i < 8 do
            hsPut (storeKey space (addr + int64 i)) (int ((value >>> (8 * i)) &&& 0xFFL))
            i <- i + 1
let aStall (us: int64) = ()
let aSleep (ms: int64) = ()
