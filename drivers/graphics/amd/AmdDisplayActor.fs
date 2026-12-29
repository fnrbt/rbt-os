module Actor

open AmdDisplayWire

// Linux discovery.h v4 / amdgpu_discovery.c. Offsets are absolute and
// need not be dword aligned. Check each enclosing span before decoding.
let private u8 (words: int[]) off = (words.[off >>> 2] >>> ((off &&& 3) * 8)) &&& 255
let private u16 words off = u8 words off ||| (u8 words (off + 1) <<< 8)
let private rd32 words off = u16 words off ||| (u16 words (off + 2) <<< 16)
let private checksum words start stop =
    let mutable sum = 0
    for i = start to stop - 1 do sum <- sum + u8 words i
    sum &&& 65535

// Optional entries: 0 absent, -1 malformed, otherwise exclusive end.
let private optionalEnd words size entry start signature fixedSize =
    let minimum = if fixedSize > 0 then fixedSize else 12
    if start = 0 then 0
    elif start < 60 || start > size - minimum || rd32 words start <> signature then -1
    else
        let len = if fixedSize > 0 then fixedSize else rd32 words (start + 8)
        if len < minimum || len > size - start || checksum words start (start + len) <> u16 words (entry + 2) then -1
        else start + len

let private overlaps a b c d = a < d && c < b

let private optionalTables words size table limit =
    let gc = u16 words 20
    let hv = u16 words 28
    let vcn = u16 words 36
    let g = optionalEnd words size 20 gc 0x4347 0
    let h = optionalEnd words size 28 hv 0x56524148 136
    let v = optionalEnd words size 36 vcn 0x004E4356 0
    g >= 0 && h >= 0 && v >= 0 &&
    not (overlaps table limit gc g || overlaps table limit hv h || overlaps table limit vcn v ||
         overlaps gc g hv h || overlaps gc g vcn v || overlaps hv h vcn v)

let private dieIps words die limit wide rom =
    let stride = if wide then 8 else 4
    let count = u16 words (die + 2)
    let mutable pos = die + 4
    let mutable i = 0
    let mutable seen = 0
    let mutable ok = true
    while ok && i < count do
        if pos + 8 > limit then ok <- false
        else
            let bases = u8 words (pos + 3)
            let next = pos + 8 + stride * bases
            if next > limit then ok <- false
            elif u8 words (pos + 2) = 0 then
                let hw = u16 words pos
                let bit = if hw = 11 then 1 elif hw = 255 then 2 elif rom && hw = 4 then 4 else 0
                if bit <> 0 then
                    if seen &&& bit <> 0 || bases = 0 then ok <- false
                    else
                        let version = rd32 words (pos + 4) &&& 0xffffff
                        let address = rd32 words (pos + 8) &&& (if wide then 0x3fffffff else -1)
                        ok <-
                            if bit = 1 then version = 0x02030a && (not rom || address = 0x1260)
                            elif bit = 2 then version = 0x0b000b && address = 0x16000
                            else version = 11 && address = 0x16800
                        seen <- seen ||| bit
            pos <- next
        i <- i + 1
    if ok && seen = (if rom then 7 else 3) then count else 0

let private validate words size rom =
    let table = u16 words 12
    if rd32 words 0 <> 0x28211407 || u16 words 10 <> size || checksum words 10 size <> u16 words 8 ||
       table < 60 || table + 80 > size || rd32 words table <> 0x53445049 then 0
    else
        let version = u16 words (table + 4)
        let length = u16 words (table + 6)
        let limit = table + length
        let die = u16 words (table + 16)
        if version < 1 || version > 4 || length < 84 || limit > size || u16 words (table + 12) <> 1 ||
           checksum words table limit <> u16 words 14 || not (optionalTables words size table limit) ||
           die < table + 80 || die + 4 > limit || u16 words die <> 0 then 0
        else dieIps words die limit (version = 4 && u8 words (table + 78) &&& 1 <> 0) rom

let private validBar op value =
    let flags = int (value >>> 52)
    let size = value &&& 0xfffffffffffffL
    if op = bar0 then flags = 15 && size >= 0x10000000L && size <= 0x1000000000L
    elif op = bar2 then flags = 15 && size >= 0x200000L && size <= 0x10000000L
    else flags = 3 && size >= 0x80000L && size <= 0x1000000L

let create () =
    let words = Array.zeroCreate<int> (maxSize / 4)
    let mutable expected = 0
    let mutable mib = 0L
    let mutable first = 0L
    let mutable size = 0
    let mutable offset = 0
    let mutable rom = false
    fun word ->
        let op = operation word
        let value = body word
        let mutable result = 0L
        if op = identify && value = 0x73df1002L then
            expected <- bar0
            result <- 1L
        elif (op = capture || op = bootCapture) && value >= 60L && value <= int64 maxSize then
            size <- int value
            offset <- 0
            rom <- op = bootCapture
            expected <- data
            result <- 1L
        elif op = expected then
            expected <- op + 1
            if op >= bar0 && op <= bar5 && validBar op value then result <- 1L
            elif op = memory && value > 0x100000000L && value <= 0x100010000L then
                mib <- value &&& 0xffffffffL
                result <- 1L
            elif op = fbBase && value <= 0xffffffffL then
                first <- value
                result <- 1L
            elif op = fbTop && value >= first && value <= 0xffffffffL && (value - first + 1L) * 16L <= mib then
                result <- 1L
                expected <- 0
            elif op = data && int (value >>> 32) = offset then
                words.[offset >>> 2] <- int value
                offset <- offset + 4
                if offset < size then expected <- data
                result <- 1L
            elif op = finish && value = 0L then
                expected <- 0
                result <- int64 (validate words size rom)
        if result = 0L then expected <- 0
        message op result
