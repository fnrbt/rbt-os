module UiTextRaster

// UiTextData.bin starts with one little-endian byte offset per 64 Unicode
// scalars, followed by an end sentinel. Empty pages have equal offsets.
let private indexBytes = ((0x110000 >>> 6) + 1) * 4

let private u16 (read: int -> int) i = read i ||| (read (i + 1) <<< 8)
let private u32 read i = u16 read i ||| (u16 read (i + 2) <<< 16)

let private signed value = if value < 128 then value else value - 256

// Each page starts with 64 relative u16 record offsets (zero for missing).
// Bound the ink by the next populated slot, or by the end of this page.
let private record read length scalar =
    let mutable start = 0
    let mutable limit = 0
    if length >= indexBytes && scalar >= 0 && scalar <= 0x10ffff then
        let i = (scalar >>> 6) * 4
        let page = u32 read i
        let finish = u32 read (i + 4)
        if page >= indexBytes && finish >= page && finish <= length && finish - page >= 128 then
            let slot = (scalar &&& 63) * 2
            let offset = u16 read (page + slot)
            if offset >= 128 && offset <= finish - page - 5 then
                let mutable next = 0
                let mutable j = slot + 2
                while j < 128 && next = 0 do
                    next <- u16 read (page + j)
                    j <- j + 2
                if next = 0 then next <- finish - page
                if next >= offset + 5 && next <= finish - page then
                    start <- page + offset
                    limit <- page + next
    struct (start, limit)

let draw (read: int -> int) length scalar x y clipLeft clipTop clipRight clipBottom (plot: int -> int -> int -> unit) =
    let struct (first, stop) = record read length scalar
    let struct (start, limit) = if first = 0 then record read length 0xfffd else struct (first, stop)
    if start <> 0 then
        // Record: advance, signed dx and dy from row origin, width, height, A8 ink.
        let left = x + signed (read (start + 1))
        let top = y + signed (read (start + 2))
        let width = read (start + 3)
        let height = read (start + 4)
        if left < clipRight && left + width > clipLeft && top < clipBottom && top + height > clipTop then
            // MSB first: 00 transparent, 01xx quarter step, 1xxxxxxxx literal A8.
            // Zero-extend the final lookahead but never consume missing bits.
            let mutable pos = start + 5
            let mutable count = 0
            let mutable bits = 0
            let mutable py = top
            while py < min clipBottom (top + height) && count >= 0 do
                let mutable px = left
                while px < left + width && count >= 0 do
                    while count < 9 && pos < limit do
                        bits <- (bits <<< 8) ||| read pos
                        pos <- pos + 1
                        count <- count + 8
                    let code = (bits <<< (16 - count) >>> 7) &&& 511
                    if code < 128 then count <- count - 2
                    else
                        let mutable alpha = code &&& 255
                        if code < 256 then
                            alpha <- ((code >>> 5) &&& 3) * 64 + 63
                            count <- count - 4
                        else count <- count - 9
                        if count >= 0 && py >= clipTop && px >= clipLeft && px < clipRight then plot px py alpha
                    px <- px + 1
                py <- py + 1
