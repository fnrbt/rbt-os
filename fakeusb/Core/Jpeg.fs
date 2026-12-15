/// Baseline JPEG encoder for the camera's MJPEG stream (ITU-T T.81).
///
/// What a UVC webcam's JPEG engine emits: SOI, DQT (luma + chroma), SOF0
/// with YCbCr 4:2:2 (Y 2x1, Cb/Cr 1x1, MCU 16x8), DRI with one restart
/// interval per MCU row, SOS, entropy-coded data with RSTn markers, EOI.
/// The Huffman tables are the T.81 Annex K "typical" ones; like most webcams
/// (Logitech, Chicony, Realtek) the stream omits DHT by default, and decoders
/// use those standard tables (the AVI1/MJPEG convention).  `withDht` writes
/// them explicitly.
///
/// Because every MCU row is a separate restart interval, the encoded bytes of
/// a row depend only on that row's pixels; `RowCache` reuses them across
/// frames so only rows that changed (frame counter, moving marker) cost DCTs.
namespace FakeUsb

open System
open System.Collections.Generic

module JpegTables =
    let zigzag =
        [| 0; 1; 8; 16; 9; 2; 3; 10; 17; 24; 32; 25; 18; 11; 4; 5
           12; 19; 26; 33; 40; 48; 41; 34; 27; 20; 13; 6; 7; 14; 21; 28
           35; 42; 49; 56; 57; 50; 43; 36; 29; 22; 15; 23; 30; 37; 44; 51
           58; 59; 52; 45; 38; 31; 39; 46; 53; 60; 61; 54; 47; 55; 62; 63 |]

    let stdLuma =
        [| 16; 11; 10; 16; 24; 40; 51; 61
           12; 12; 14; 19; 26; 58; 60; 55
           14; 13; 16; 24; 40; 57; 69; 56
           14; 17; 22; 29; 51; 87; 80; 62
           18; 22; 37; 56; 68; 109; 103; 77
           24; 35; 55; 64; 81; 104; 113; 92
           49; 64; 78; 87; 103; 121; 120; 101
           72; 92; 95; 98; 112; 100; 103; 99 |]

    let stdChroma =
        [| 17; 18; 24; 47; 99; 99; 99; 99
           18; 21; 26; 66; 99; 99; 99; 99
           24; 26; 56; 99; 99; 99; 99; 99
           47; 66; 99; 99; 99; 99; 99; 99
           99; 99; 99; 99; 99; 99; 99; 99
           99; 99; 99; 99; 99; 99; 99; 99
           99; 99; 99; 99; 99; 99; 99; 99
           99; 99; 99; 99; 99; 99; 99; 99 |]

    /// IJG quality scaling (natural order in, natural order out).
    let scaled (q: int) (t: int[]) =
        let q = max 1 (min 100 q)
        let s = if q < 50 then 5000 / q else 200 - 2 * q
        t |> Array.map (fun v -> max 1 (min 255 ((v * s + 50) / 100)))

    let dcLumaBits = [| 0; 1; 5; 1; 1; 1; 1; 1; 1; 0; 0; 0; 0; 0; 0; 0 |]
    let dcLumaVals = [| 0 .. 11 |]
    let dcChromaBits = [| 0; 3; 1; 1; 1; 1; 1; 1; 1; 1; 1; 0; 0; 0; 0; 0 |]
    let dcChromaVals = [| 0 .. 11 |]
    let acLumaBits = [| 0; 2; 1; 3; 3; 2; 4; 3; 5; 5; 4; 4; 0; 0; 1; 0x7d |]
    let acLumaVals =
        [| 0x01; 0x02; 0x03; 0x00; 0x04; 0x11; 0x05; 0x12; 0x21; 0x31; 0x41; 0x06; 0x13; 0x51; 0x61; 0x07
           0x22; 0x71; 0x14; 0x32; 0x81; 0x91; 0xa1; 0x08; 0x23; 0x42; 0xb1; 0xc1; 0x15; 0x52; 0xd1; 0xf0
           0x24; 0x33; 0x62; 0x72; 0x82; 0x09; 0x0a; 0x16; 0x17; 0x18; 0x19; 0x1a; 0x25; 0x26; 0x27; 0x28
           0x29; 0x2a; 0x34; 0x35; 0x36; 0x37; 0x38; 0x39; 0x3a; 0x43; 0x44; 0x45; 0x46; 0x47; 0x48; 0x49
           0x4a; 0x53; 0x54; 0x55; 0x56; 0x57; 0x58; 0x59; 0x5a; 0x63; 0x64; 0x65; 0x66; 0x67; 0x68; 0x69
           0x6a; 0x73; 0x74; 0x75; 0x76; 0x77; 0x78; 0x79; 0x7a; 0x83; 0x84; 0x85; 0x86; 0x87; 0x88; 0x89
           0x8a; 0x92; 0x93; 0x94; 0x95; 0x96; 0x97; 0x98; 0x99; 0x9a; 0xa2; 0xa3; 0xa4; 0xa5; 0xa6; 0xa7
           0xa8; 0xa9; 0xaa; 0xb2; 0xb3; 0xb4; 0xb5; 0xb6; 0xb7; 0xb8; 0xb9; 0xba; 0xc2; 0xc3; 0xc4; 0xc5
           0xc6; 0xc7; 0xc8; 0xc9; 0xca; 0xd2; 0xd3; 0xd4; 0xd5; 0xd6; 0xd7; 0xd8; 0xd9; 0xda; 0xe1; 0xe2
           0xe3; 0xe4; 0xe5; 0xe6; 0xe7; 0xe8; 0xe9; 0xea; 0xf1; 0xf2; 0xf3; 0xf4; 0xf5; 0xf6; 0xf7; 0xf8
           0xf9; 0xfa |]
    let acChromaBits = [| 0; 2; 1; 2; 4; 4; 3; 4; 7; 5; 4; 4; 0; 1; 2; 0x77 |]
    let acChromaVals =
        [| 0x00; 0x01; 0x02; 0x03; 0x11; 0x04; 0x05; 0x21; 0x31; 0x06; 0x12; 0x41; 0x51; 0x07; 0x61; 0x71
           0x13; 0x22; 0x32; 0x81; 0x08; 0x14; 0x42; 0x91; 0xa1; 0xb1; 0xc1; 0x09; 0x23; 0x33; 0x52; 0xf0
           0x15; 0x62; 0x72; 0xd1; 0x0a; 0x16; 0x24; 0x34; 0xe1; 0x25; 0xf1; 0x17; 0x18; 0x19; 0x1a; 0x26
           0x27; 0x28; 0x29; 0x2a; 0x35; 0x36; 0x37; 0x38; 0x39; 0x3a; 0x43; 0x44; 0x45; 0x46; 0x47; 0x48
           0x49; 0x4a; 0x53; 0x54; 0x55; 0x56; 0x57; 0x58; 0x59; 0x5a; 0x63; 0x64; 0x65; 0x66; 0x67; 0x68
           0x69; 0x6a; 0x73; 0x74; 0x75; 0x76; 0x77; 0x78; 0x79; 0x7a; 0x82; 0x83; 0x84; 0x85; 0x86; 0x87
           0x88; 0x89; 0x8a; 0x92; 0x93; 0x94; 0x95; 0x96; 0x97; 0x98; 0x99; 0x9a; 0xa2; 0xa3; 0xa4; 0xa5
           0xa6; 0xa7; 0xa8; 0xa9; 0xaa; 0xb2; 0xb3; 0xb4; 0xb5; 0xb6; 0xb7; 0xb8; 0xb9; 0xba; 0xc2; 0xc3
           0xc4; 0xc5; 0xc6; 0xc7; 0xc8; 0xc9; 0xca; 0xd2; 0xd3; 0xd4; 0xd5; 0xd6; 0xd7; 0xd8; 0xd9; 0xda
           0xe2; 0xe3; 0xe4; 0xe5; 0xe6; 0xe7; 0xe8; 0xe9; 0xea; 0xf2; 0xf3; 0xf4; 0xf5; 0xf6; 0xf7; 0xf8
           0xf9; 0xfa |]

    /// Canonical Huffman codes (T.81 Annex C): symbol -> (code, length).
    let buildCodes (bits: int[]) (vals: int[]) =
        let code = Array.zeroCreate<int> 256
        let size = Array.zeroCreate<int> 256
        let mutable c = 0
        let mutable k = 0
        for l in 1 .. 16 do
            for _ in 1 .. bits.[l - 1] do
                code.[vals.[k]] <- c
                size.[vals.[k]] <- l
                c <- c + 1
                k <- k + 1
            c <- c <<< 1
        code, size

type private BitWriter() =
    let buf = List<byte>(4096)
    let mutable acc = 0
    let mutable n = 0
    member _.Put(code: int, len: int) =
        acc <- (acc <<< len) ||| (code &&& ((1 <<< len) - 1))
        n <- n + len
        while n >= 8 do
            let b = byte ((acc >>> (n - 8)) &&& 0xff)
            buf.Add b
            if b = 0xFFuy then buf.Add 0uy     // byte stuffing
            n <- n - 8
        acc <- acc &&& ((1 <<< n) - 1)
    /// Pad the last byte with 1 bits (T.81 F.1.2.3).
    member this.Flush() =
        if n > 0 then this.Put((1 <<< (8 - n)) - 1, 8 - n)
    member _.ToArray() = buf.ToArray()

/// One JPEG encoder for a fixed size/quality.
type JpegEncoder(width: int, height: int, quality: int, withDht: bool) =
    do if width % 16 <> 0 || height % 8 <> 0 then
        invalidArg "width" "4:2:2 JPEG here needs width % 16 = 0 and height % 8 = 0"
    let qY = JpegTables.scaled quality JpegTables.stdLuma
    let qC = JpegTables.scaled quality JpegTables.stdChroma
    let dcY = JpegTables.buildCodes JpegTables.dcLumaBits JpegTables.dcLumaVals
    let acY = JpegTables.buildCodes JpegTables.acLumaBits JpegTables.acLumaVals
    let dcC = JpegTables.buildCodes JpegTables.dcChromaBits JpegTables.dcChromaVals
    let acC = JpegTables.buildCodes JpegTables.acChromaBits JpegTables.acChromaVals
    let mcuCols = width / 16
    let mcuRows = height / 8
    // DCT basis: c(u) cos((2x+1)u pi / 16)
    let cosT =
        Array.init 64 (fun i ->
            let x = i / 8
            let u = i % 8
            let cu = if u = 0 then 1.0 / sqrt 2.0 else 1.0
            cu * cos (float (2 * x + 1) * float u * Math.PI / 16.0))
    // reciprocal quantizers folded with the 1/4 DCT scale
    let fq (q: int[]) = q |> Array.map (fun v -> 0.25 / float v)
    let rqY = fq qY
    let rqC = fq qC
    let tmp = Array.zeroCreate<float> 64
    let coef = Array.zeroCreate<int> 64

    let fdctQuant (blk: float[]) (rq: float[]) =
        // rows
        for y in 0 .. 7 do
            for u in 0 .. 7 do
                let mutable s = 0.0
                for x in 0 .. 7 do s <- s + blk.[y * 8 + x] * cosT.[x * 8 + u]
                tmp.[y * 8 + u] <- s
        // columns + quantize (natural order)
        for u in 0 .. 7 do
            for v in 0 .. 7 do
                let mutable s = 0.0
                for y in 0 .. 7 do s <- s + tmp.[y * 8 + u] * cosT.[y * 8 + v]
                let q = s * rq.[v * 8 + u]
                coef.[v * 8 + u] <- int (Math.Round q)

    static let magnitude (v: int) =
        let mutable a = abs v
        let mutable n = 0
        while a > 0 do
            a <- a >>> 1
            n <- n + 1
        n

    let encodeBlock (bw: BitWriter) (blk: float[]) (rq: float[]) (prevDc: int) (dc: int[] * int[]) (ac: int[] * int[]) =
        fdctQuant blk rq
        let (dcCode, dcSize) = dc
        let (acCode, acSize) = ac
        let d = coef.[0]
        let diff = d - prevDc
        let s = magnitude diff
        bw.Put(dcCode.[s], dcSize.[s])
        if s > 0 then bw.Put((if diff < 0 then diff - 1 else diff), s)
        let mutable run = 0
        for k in 1 .. 63 do
            let v = coef.[JpegTables.zigzag.[k]]
            if v = 0 then run <- run + 1
            else
                while run > 15 do
                    bw.Put(acCode.[0xF0], acSize.[0xF0])
                    run <- run - 16
                let m = magnitude v
                let sym = (run <<< 4) ||| m
                bw.Put(acCode.[sym], acSize.[sym])
                bw.Put((if v < 0 then v - 1 else v), m)
                run <- 0
        if run > 0 then bw.Put(acCode.[0], acSize.[0])
        d

    let header =
        let h = List<byte>()
        let w16 (v: int) = h.Add(byte (v >>> 8)); h.Add(byte v)
        h.AddRange [| 0xFFuy; 0xD8uy |]
        // DQT: two 8-bit tables, zigzag order
        h.AddRange [| 0xFFuy; 0xDBuy |]; w16 (2 + 2 * 65)
        h.Add 0uy
        for k in 0 .. 63 do h.Add(byte qY.[JpegTables.zigzag.[k]])
        h.Add 1uy
        for k in 0 .. 63 do h.Add(byte qC.[JpegTables.zigzag.[k]])
        // SOF0
        h.AddRange [| 0xFFuy; 0xC0uy |]; w16 17
        h.Add 8uy; w16 height; w16 width; h.Add 3uy
        h.AddRange [| 1uy; 0x21uy; 0uy; 2uy; 0x11uy; 1uy; 3uy; 0x11uy; 1uy |]
        if withDht then
            let dht (cls: int) (bits: int[]) (vals: int[]) =
                h.AddRange [| 0xFFuy; 0xC4uy |]; w16 (2 + 1 + 16 + vals.Length)
                h.Add(byte cls)
                for b in bits do h.Add(byte b)
                for v in vals do h.Add(byte v)
            dht 0x00 JpegTables.dcLumaBits JpegTables.dcLumaVals
            dht 0x10 JpegTables.acLumaBits JpegTables.acLumaVals
            dht 0x01 JpegTables.dcChromaBits JpegTables.dcChromaVals
            dht 0x11 JpegTables.acChromaBits JpegTables.acChromaVals
        // DRI: one restart interval per MCU row
        h.AddRange [| 0xFFuy; 0xDDuy |]; w16 4; w16 mcuCols
        // SOS
        h.AddRange [| 0xFFuy; 0xDAuy |]; w16 12
        h.AddRange [| 3uy; 1uy; 0x00uy; 2uy; 0x11uy; 3uy; 0x11uy; 0uy; 63uy; 0uy |]
        h.ToArray()

    let yBlk = Array.zeroCreate<float> 64
    let cbBlk = Array.zeroCreate<float> 64
    let crBlk = Array.zeroCreate<float> 64

    member _.Width = width
    member _.Height = height
    member _.McuRows = mcuRows
    member _.Header = header

    /// Entropy-coded bytes of MCU row `r` (8 lines) from a YUYV frame.
    member _.EncodeRow(yuyv: byte[], stride: int, r: int) : byte[] =
        let bw = BitWriter()
        let mutable pY = 0
        let mutable pCb = 0
        let mutable pCr = 0
        let y0 = r * 8
        for mc in 0 .. mcuCols - 1 do
            let x0 = mc * 16
            for half in 0 .. 1 do
                for y in 0 .. 7 do
                    let row = (y0 + y) * stride + (x0 + half * 8) * 2
                    for x in 0 .. 7 do
                        yBlk.[y * 8 + x] <- float yuyv.[row + x * 2] - 128.0
                pY <- encodeBlock bw yBlk rqY pY dcY acY
            for y in 0 .. 7 do
                let row = (y0 + y) * stride + x0 * 2
                for x in 0 .. 7 do
                    cbBlk.[y * 8 + x] <- float yuyv.[row + x * 4 + 1] - 128.0
                    crBlk.[y * 8 + x] <- float yuyv.[row + x * 4 + 3] - 128.0
            pCb <- encodeBlock bw cbBlk rqC pCb dcC acC
            pCr <- encodeBlock bw crBlk rqC pCr dcC acC
        bw.Flush()
        bw.ToArray()

/// Assembles frames from cached per-row segments.
type JpegRowCache(enc: JpegEncoder) =
    let rows = Array.create enc.McuRows (0UL, Array.empty<byte>)
    let hashRow (yuyv: byte[]) (stride: int) (r: int) =
        // FNV-1a over the row's 8 lines
        let mutable h = 14695981039346656037UL
        let a = r * 8 * stride
        for i in a .. a + 8 * stride - 1 do
            h <- (h ^^^ uint64 yuyv.[i]) * 1099511628211UL
        h
    member val Encoded = 0 with get, set
    member this.Frame(yuyv: byte[], stride: int) : byte[] =
        let out = List<byte>(enc.Header.Length + 64 * 1024)
        out.AddRange enc.Header
        for r in 0 .. enc.McuRows - 1 do
            let h = hashRow yuyv stride r
            let (ph, seg) = rows.[r]
            let seg =
                if ph = h && seg.Length > 0 then seg
                else
                    let s = enc.EncodeRow(yuyv, stride, r)
                    rows.[r] <- (h, s)
                    this.Encoded <- this.Encoded + 1
                    s
            out.AddRange seg
            if r < enc.McuRows - 1 then
                out.Add 0xFFuy
                out.Add(byte (0xD0 + (r % 8)))
        out.Add 0xFFuy
        out.Add 0xD9uy
        out.ToArray()
