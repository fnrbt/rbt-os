// Host driver for lib/media/h264enc.fs (appended to the encoder source by
// harness/h264/enc_host.sh).  Renders a scripted screen-like BGRA scene,
// converts it to NV12 (CPU reference CSC), encodes, and prints:
//   S <frame> <w0> <w1> ...   source NV12 (visible), 7 bytes per number
//   B <frame> <w0> ...        bitstream bytes, 7 bytes per number; then "L <frame> <len>"
//   R <frame> <hash>          hash of the encoder's recon (visible area)
//   M <frame> <intra> <inter> <skip>
let W = 176
let H = 144
let NF = 24
let GOP = 12
let QP = 26
let cw = h264CodedW W
let ch = h264CodedH H
let offCtx = 0
let offMbi = offCtx + ENC_CTXBYTES
let offRec0 = offMbi + h264MbInfoBytes W H
let offRec1 = offRec0 + h264FrameBytes W H
let offBgra = offRec1 + h264FrameBytes W H
let offNv = offBgra + W * H * 4
let offOut = offNv + W * H * 3 / 2
let total = offOut + h264OutBytes W H
let baseOf () = 0

// scene: gradient desktop, a "window" that moves, a text-like block that scrolls
let px (b: int) (x: int) (y: int) (v: int) = ptrWrite32 (b + offBgra + (y * W + x) * 4) v
let render (b: int) (f: int) =
    let mutable y = 0
    while y < H do
        let mutable x = 0
        while x < W do
            let r = 30 + (x * 60) / W
            let g = 40 + (y * 80) / H
            let bl = 120
            px b x y ((255 <<< 24) ||| (r <<< 16) ||| (g <<< 8) ||| bl)
            x <- x + 1
        y <- y + 1
    // window: moves 3 px right / 1 px down per frame
    let wx = 10 + f * 3
    let wy = 20 + f
    y <- 0
    while y < 60 do
        let mutable x = 0
        while x < 80 do
            let xx = wx + x
            let yy = wy + y
            if xx < W && yy < H then
                let c = if y < 10 then 0xFF3050C0 elif (x / 4 + y / 6) % 5 = 0 then 0xFF202020 else 0xFFF0F0F0
                px b xx yy c
            x <- x + 1
        y <- y + 1
    // "text": scrolling pseudo-random glyph block (2 px per frame)
    y <- 0
    while y < 32 do
        let mutable x = 0
        while x < 64 do
            let sy = y + f * 2
            let bit = ((x * 7 + sy * 13 + (x / 6) * (sy / 9) * 3) % 11)
            let c = if bit < 3 then 0xFF000000 else 0xFFFFFFFF
            px b (100 + x) (100 + y) c
            x <- x + 1
        y <- y + 1

let dump (tag: string) (f: int) (a: int) (n: int) =
    let mutable i = 0
    while i < n do
        let mutable line = 0
        let mutable k = 0
        let mutable acc = 0L
        printf "%s %d" tag f
        while k < 16 && i < n do
            acc <- 0L
            let mutable j = 0
            while j < 7 do
                let v = if i + j < n then ptrRead8 (a + i + j) else 0
                acc <- acc ||| (int64 v <<< (8 * j))
                j <- j + 1
            printf " %d" acc
            i <- i + 7
            k <- k + 1
        printfn ""

let reconHash (b: int) =
    let e = b + offCtx
    let ry = int (ePtr (kptrOf (int64 e)) ENC_REFY)
    let ruv = int (ePtr (kptrOf (int64 e)) ENC_REFUV)
    let mutable h = 0L
    let mutable y = 0
    while y < H do
        let mutable x = 0
        while x < W do
            h <- ((h * 31L) + int64 (ptrRead8 (ry + y * cw + x))) &&& 0xFFFFFFFFL
            x <- x + 1
        y <- y + 1
    y <- 0
    while y < H / 2 do
        let mutable x = 0
        while x < W do
            h <- ((h * 31L) + int64 (ptrRead8 (ruv + y * cw + x))) &&& 0xFFFFFFFFL
            x <- x + 1
        y <- y + 1
    h

let b0 = baseOf ()
h264Init (kptrOf (int64 (b0 + offCtx))) W H QP GOP 10 1
let mutable fr = 0
let mutable bytes = 0
while fr < NF do
    let b = baseOf ()
    let e = kptrOf (int64 (b + offCtx))
    h264Bind e (kptrOf (int64 (b + offMbi))) (kptrOf (int64 (b + offRec0 + (if fr % 2 = 0 then 0 else h264FrameBytes W H)))) (kptrOf (int64 (b + offRec0 + (if fr % 2 = 0 then h264FrameBytes W H else 0))))
    render b fr
    bgraToNv12 (kptrOf (int64 (b + offBgra))) (W * 4) (kptrOf (int64 (b + offNv))) (kptrOf (int64 (b + offNv + W * H))) W W H
    let iy = kptrOf (int64 (b + offNv))
    let iuv = kptrOf (int64 (b + offNv + W * H))
    let dst = kptrOf (int64 (b + offOut))
    // Discard a truncated P access unit. The decoder sees only the retry and
    // must reconstruct it without ever seeing the aborted reference frame.
    if fr = 6 && h264EncodeFrame e iy iuv W dst 32 <> -1 then failwith "expected output overflow"
    let n = h264EncodeFrame e iy iuv W dst (h264OutBytes W H)
    let rh = reconHash b
    let ni = h264LastIntraMbs e
    let np = h264LastInterMbs e
    let ns = h264LastSkipMbs e
    let b2 = baseOf ()
    dump "S" fr (b2 + offNv) (W * H * 3 / 2)
    dump "B" fr (b2 + offOut) n
    if fr < 2 then
        let b3 = baseOf ()
        let e3 = b3 + offCtx
        dump "Q" fr (int (ePtr (kptrOf (int64 e3)) ENC_REFY)) (cw * ch)
        dump "U" fr (int (ePtr (kptrOf (int64 e3)) ENC_REFUV)) (cw * ch / 2)
    printfn "L %d %d" fr n
    printfn "R %d %d" fr rh
    printfn "M %d %d %d %d" fr ni np ns
    bytes <- bytes + n
    fr <- fr + 1
printfn "DONE frames=%d bytes=%d" NF bytes
