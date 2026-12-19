module BrowserPaint

// Browser.VmWire.writeDrawOps: little-endian list count, then tagged ops.
// Restrict this transport to opaque fills in integer device pixels. A bad
// frame can only dirty an unshared back buffer, never the visible surface.
let width = 320
let height = 200

let word (data: byte[]) i =
    int data.[i] ||| (int data.[i+1] <<< 8) ||| (int data.[i+2] <<< 16) ||| (int data.[i+3] <<< 24)

// Decode exact integral binary64 values without a floating-point runtime.
// The accepted magnitude is below 2^16; all other encodings return 65536.
let private pixel data i =
    let bits = (int64 (word data (i+4)) <<< 32) ||| (int64 (word data i) &&& 0xFFFFFFFFL)
    let exponent = int ((bits >>> 52) &&& 2047L) - 1023
    if bits <<< 1 = 0L then 0
    elif exponent < 0 || exponent > 15 then 65536
    else
        let significand = (bits &&& 0xFFFFFFFFFFFFFL) ||| 0x10000000000000L
        let shift = 52 - exponent
        let n = significand >>> shift
        if n <<< shift <> significand then 65536
        elif bits < 0L then -(int n) else int n

let draw (data: byte[]) size fill =
    let count = if size < 4 || size > data.Length then -1 else word data 0
    let mutable pos = 4
    let mutable rgb = -1
    let mutable valid = count > 0 && count <= 256
    let mutable i = 0
    while valid && i < count do
        if pos >= size then valid <- false
        elif data.[pos] = 7uy && size - pos >= 5 && data.[pos+4] = 255uy then
            rgb <- (int data.[pos+1] <<< 16) ||| (int data.[pos+2] <<< 8) ||| int data.[pos+3]
            pos <- pos + 5
        elif data.[pos] = 17uy && size - pos >= 33 && rgb >= 0 then
            let x = pixel data (pos+1)
            let y = pixel data (pos+9)
            let w = pixel data (pos+17)
            let h = pixel data (pos+25)
            valid <- x < 65536 && y < 65536 && w >= 0 && w < 65536 && h >= 0 && h < 65536
            if valid then
                let struct (x, y, w, h) = Composit.ScenePolicy.clip 0 0 width height x y w h
                if w > 0 then fill x y w h rgb
            pos <- pos + 33
        else valid <- false
        i <- i + 1
    valid && pos = size
