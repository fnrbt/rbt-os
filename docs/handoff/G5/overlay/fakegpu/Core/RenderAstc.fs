/// ASTC LDR block decode (2D), as the Gen12 sampler does for the
/// ASTC_LDR_2D_<W>X<H>_FLT16 / _U8SRGB surface formats (ADL samples ASTC LDR
/// natively; isl_format.c drops it only from Gen12.5).
///
/// Follows the Khronos Data Format Specification, ASTC chapter: block mode,
/// partitions (partition hash), colour endpoint modes 0/1/4/5/6/8/9/10/12/13,
/// integer sequence encoding (trits / quints), weight unquantization and
/// infill, dual-plane weights, void-extent blocks.  HDR endpoint modes and
/// reserved encodings give the LDR error colour (magenta).  Output: the
/// 16-bit interpolated value per channel; `texel` returns it as the format
/// presents it (FLT16: C / 65536 as fp16, 0xFFFF = 1.0; U8SRGB: the top 8
/// bits, sRGB-encoded, the sampler linearizes).
module FakeGpu.RenderAstc

open System

// ------------------------------------------------------------- bit reads --

let inline private bit (b: byte[]) (i: int) = (int b.[i >>> 3] >>> (i &&& 7)) &&& 1

/// `n` bits (LSB first) starting at bit `pos` of the 128-bit block.
let private bitsAt (b: byte[]) (pos: int) (n: int) =
    let mutable v = 0
    for k in 0 .. n - 1 do
        let p = pos + k
        if p >= 0 && p < 128 then v <- v ||| (bit b p <<< k)
    v

// ------------------------------------------------------ quantization levels

/// (levels, bits, trits, quints) in ISE order: 2 3 4 5 6 8 10 12 16 20 24 32 40 48 64 80 96 128 160 192 256
let private quant =
    [| 2, 1, 0, 0;   3, 0, 1, 0;   4, 2, 0, 0;   5, 0, 0, 1;   6, 1, 1, 0;   8, 3, 0, 0
       10, 1, 0, 1;  12, 2, 1, 0;  16, 4, 0, 0;  20, 2, 0, 1;  24, 3, 1, 0;  32, 5, 0, 0
       40, 3, 0, 1;  48, 4, 1, 0;  64, 6, 0, 0;  80, 4, 0, 1;  96, 5, 1, 0;  128, 7, 0, 0
       160, 5, 0, 1; 192, 6, 1, 0; 256, 8, 0, 0 |]

let private iseBits (count: int) (q: int) =
    let _, b, t, qn = quant.[q]
    count * b + (if t = 1 then (count * 8 + 4) / 5 elif qn = 1 then (count * 7 + 2) / 3 else 0)

/// Decode `count` ISE values at quantization `q` from a bit reader.
let private iseDecode (read: int -> int -> int) (start: int) (count: int) (q: int) : int[] =
    let _, nb, t, qn = quant.[q]
    let out = Array.zeroCreate<int> count
    let mutable pos = start
    let take n = let v = read pos n in pos <- pos + n; v
    if t = 1 then
        let mutable i = 0
        while i < count do
            // five values: m0 T1:0 m1 T3:2 m2 T4 m3 T6:5 m4 T7
            let m = Array.zeroCreate<int> 5
            let mutable tt = 0
            m.[0] <- take nb; tt <- tt ||| take 2
            m.[1] <- take nb; tt <- tt ||| (take 2 <<< 2)
            m.[2] <- take nb; tt <- tt ||| (take 1 <<< 4)
            m.[3] <- take nb; tt <- tt ||| (take 2 <<< 5)
            m.[4] <- take nb; tt <- tt ||| (take 1 <<< 7)
            let tb k = (tt >>> k) &&& 1
            let c, t4, t3 =
                if (tt >>> 2) &&& 7 = 7 then (((tt >>> 5) &&& 7) <<< 2) ||| (tt &&& 3), 2, 2
                else
                    let c = tt &&& 0x1F
                    if (tt >>> 5) &&& 3 = 3 then c, 2, tb 7 else c, tb 7, (tt >>> 5) &&& 3
            let cb k = (c >>> k) &&& 1
            let t2, t1, t0 =
                if c &&& 3 = 3 then 2, cb 4, (cb 3 <<< 1) ||| (cb 2 &&& (1 - cb 3))
                elif (c >>> 2) &&& 3 = 3 then 2, 2, c &&& 3
                else cb 4, (c >>> 2) &&& 3, (cb 1 <<< 1) ||| (cb 0 &&& (1 - cb 1))
            let ts = [| t0; t1; t2; t3; t4 |]
            for k in 0 .. 4 do
                if i + k < count then out.[i + k] <- (ts.[k] <<< nb) ||| m.[k]
            i <- i + 5
    elif qn = 1 then
        let mutable i = 0
        while i < count do
            // three values: m0 Q2:0 m1 Q4:3 m2 Q6:5
            let m = Array.zeroCreate<int> 3
            let mutable qq = 0
            m.[0] <- take nb; qq <- qq ||| take 3
            m.[1] <- take nb; qq <- qq ||| (take 2 <<< 3)
            m.[2] <- take nb; qq <- qq ||| (take 2 <<< 5)
            let qb k = (qq >>> k) &&& 1
            let q2, q1, q0 =
                if (qq >>> 1) &&& 3 = 3 && (qq >>> 5) &&& 3 = 0 then
                    (qb 0 <<< 2) ||| ((qb 4 &&& (1 - qb 0)) <<< 1) ||| (qb 3 &&& (1 - qb 0)), 4, 4
                else
                    let q2, c =
                        if (qq >>> 1) &&& 3 = 3 then 4, (((qq >>> 3) &&& 3) <<< 3) ||| ((~~~(qq >>> 5) &&& 3) <<< 1) ||| qb 0
                        else (qq >>> 5) &&& 3, qq &&& 0x1F
                    if c &&& 7 = 5 then q2, 4, (c >>> 3) &&& 3 else q2, (c >>> 3) &&& 3, c &&& 7
            let qs = [| q0; q1; q2 |]
            for k in 0 .. 2 do
                if i + k < count then out.[i + k] <- (qs.[k] <<< nb) ||| m.[k]
            i <- i + 3
    else
        for i in 0 .. count - 1 do out.[i] <- take nb
    out

// ------------------------------------------------------ unquantization --

let private replicate (v: int) (from: int) (toBits: int) =
    if from = 0 then 0
    else
        let mutable r = 0
        let mutable have = 0
        while have < toBits do
            let sh = toBits - have - from
            r <- (if sh >= 0 then r ||| (v <<< sh) else r ||| (v >>> -sh))
            have <- have + from
        r

let private unquantColor (q: int) (v: int) =
    let _, nb, t, _ = quant.[q]
    if t = 0 && (let _, _, _, qn = quant.[q] in qn = 0) then replicate v nb 8
    else
        let a = if v &&& 1 <> 0 then 0x1FF else 0
        let b k = (v >>> k) &&& 1
        let d = v >>> nb
        let bb, c =
            match quant.[q] with
            | 6, _, _, _ -> 0, 204
            | 10, _, _, _ -> 0, 113
            | 12, _, _, _ -> let x = b 1 in (x <<< 8) ||| (x <<< 4) ||| (x <<< 2) ||| (x <<< 1), 93
            | 20, _, _, _ -> let x = b 1 in (x <<< 8) ||| (x <<< 3) ||| (x <<< 2), 54
            | 24, _, _, _ -> let cc, x = b 2, b 1 in (cc <<< 8) ||| (x <<< 7) ||| (cc <<< 3) ||| (x <<< 2) ||| (cc <<< 1) ||| x, 44
            | 40, _, _, _ -> let cc, x = b 2, b 1 in (cc <<< 8) ||| (x <<< 7) ||| (cc <<< 2) ||| (x <<< 1) ||| cc, 26
            | 48, _, _, _ -> let dd, cc, x = b 3, b 2, b 1 in (dd <<< 8) ||| (cc <<< 7) ||| (x <<< 6) ||| (dd <<< 2) ||| (cc <<< 1) ||| x, 22
            | 80, _, _, _ -> let dd, cc, x = b 3, b 2, b 1 in (dd <<< 8) ||| (cc <<< 7) ||| (x <<< 6) ||| (dd <<< 1) ||| cc, 13
            | 96, _, _, _ ->
                let e, dd, cc, x = b 4, b 3, b 2, b 1
                (e <<< 8) ||| (dd <<< 7) ||| (cc <<< 6) ||| (x <<< 5) ||| (e <<< 1) ||| dd, 11
            | 160, _, _, _ ->
                let e, dd, cc, x = b 4, b 3, b 2, b 1
                (e <<< 8) ||| (dd <<< 7) ||| (cc <<< 6) ||| (x <<< 5) ||| e, 6
            | 192, _, _, _ ->
                let f, e, dd, cc, x = b 5, b 4, b 3, b 2, b 1
                (f <<< 8) ||| (e <<< 7) ||| (dd <<< 6) ||| (cc <<< 5) ||| (x <<< 4) ||| f, 5
            | _ -> 0, 0
        let t = (d * c + bb) ^^^ a
        (a &&& 0x80) ||| (t >>> 2)

let private unquantWeight (q: int) (v: int) =
    let lv, nb, t, qn = quant.[q]
    let r =
        if t = 0 && qn = 0 then replicate v nb 6
        elif lv = 3 then [| 0; 32; 63 |].[min 2 v]
        elif lv = 5 then [| 0; 16; 32; 47; 63 |].[min 4 v]
        else
            let a = if v &&& 1 <> 0 then 0x7F else 0
            let b k = (v >>> k) &&& 1
            let d = v >>> nb
            let bb, c =
                match lv with
                | 6 -> 0, 50
                | 10 -> 0, 28
                | 12 -> let x = b 1 in (x <<< 6) ||| (x <<< 2) ||| x, 23
                | 20 -> let x = b 1 in (x <<< 6) ||| (x <<< 1), 13
                | 24 -> let cc, x = b 2, b 1 in (cc <<< 6) ||| (x <<< 5) ||| (cc <<< 1) ||| x, 11
                | _ -> 0, 0
            let t = (d * c + bb) ^^^ a
            (a &&& 0x20) ||| (t >>> 2)
    if r > 32 then r + 1 else r

// ------------------------------------------------------------ partitions --

let private hash52 (inp: uint32) =
    let mutable p = inp
    p <- p ^^^ (p >>> 15)
    p <- p * 0xEEDE0891u
    p <- p ^^^ (p >>> 5)
    p <- p + (p <<< 16)
    p <- p ^^^ (p >>> 7)
    p <- p ^^^ (p >>> 3)
    p <- p ^^^ (p <<< 6)
    p <- p ^^^ (p >>> 17)
    p

let private selectPartition (seed: int) (x: int) (y: int) (count: int) (small: bool) =
    let x, y = (if small then x <<< 1, y <<< 1 else x, y)
    let z = 0
    let seed = seed + (count - 1) * 1024
    let rnum = hash52 (uint32 seed)
    let s k = let v = int ((rnum >>> k) &&& 0xFu) in v * v
    let s12 = let v = int (((rnum >>> 30) ||| (rnum <<< 2)) &&& 0xFu) in v * v
    let sh1, sh2 =
        if seed &&& 1 <> 0 then (if seed &&& 2 <> 0 then 4 else 5), (if count = 3 then 6 else 5)
        else (if count = 3 then 6 else 5), (if seed &&& 2 <> 0 then 4 else 5)
    let sh3 = if seed &&& 0x10 <> 0 then sh1 else sh2
    let s1, s2, s3, s4 = s 0 >>> sh1, s 4 >>> sh2, s 8 >>> sh1, s 12 >>> sh2
    let s5, s6, s7, s8 = s 16 >>> sh1, s 20 >>> sh2, s 24 >>> sh1, s 28 >>> sh2
    let s9, s10, s11, s12 = s 18 >>> sh3, s 22 >>> sh3, s 26 >>> sh3, s12 >>> sh3
    let r = int rnum
    let a = (s1 * x + s2 * y + s11 * z + int (rnum >>> 14)) &&& 0x3F
    let b = (s3 * x + s4 * y + s12 * z + int (rnum >>> 10)) &&& 0x3F
    let c = if count < 3 then 0 else (s5 * x + s6 * y + s9 * z + int (rnum >>> 6)) &&& 0x3F
    let d = if count < 4 then 0 else (s7 * x + s8 * y + s10 * z + int (rnum >>> 2)) &&& 0x3F
    ignore r
    if a >= b && a >= c && a >= d then 0
    elif b >= c && b >= d then 1
    elif c >= d then 2
    else 3

// ------------------------------------------------------ colour endpoints --

let inline private clamp255 (v: int) = max 0 (min 255 v)

let private bitTransferSigned (a: int) (b: int) =
    let b = (b >>> 1) ||| (a &&& 0x80)
    let a = (a >>> 1) &&& 0x3F
    let a = if a &&& 0x20 <> 0 then a - 0x40 else a
    a, b

let private blueContract (r: int) (g: int) (b: int) (a: int) = [| (r + b) >>> 1; (g + b) >>> 1; b; a |]

/// Endpoints (e0, e1) as RGBA 0..255, or None for HDR / invalid modes.
let private endpoints (cem: int) (v: int[]) : (int[] * int[]) option =
    match cem with
    | 0 -> Some ([| v.[0]; v.[0]; v.[0]; 255 |], [| v.[1]; v.[1]; v.[1]; 255 |])
    | 1 ->
        let l0 = (v.[0] >>> 2) ||| (v.[1] &&& 0xC0)
        let l1 = min 255 (l0 + (v.[1] &&& 0x3F))
        Some ([| l0; l0; l0; 255 |], [| l1; l1; l1; 255 |])
    | 4 -> Some ([| v.[0]; v.[0]; v.[0]; v.[2] |], [| v.[1]; v.[1]; v.[1]; v.[3] |])
    | 5 ->
        let a1, a0 = bitTransferSigned v.[1] v.[0]
        let c1, c0 = bitTransferSigned v.[3] v.[2]
        let l = clamp255 (a0 + a1)
        Some ([| a0; a0; a0; c0 |], [| l; l; l; clamp255 (c0 + c1) |])
    | 6 ->
        Some ([| (v.[0] * v.[3]) >>> 8; (v.[1] * v.[3]) >>> 8; (v.[2] * v.[3]) >>> 8; 255 |], [| v.[0]; v.[1]; v.[2]; 255 |])
    | 8 | 12 ->
        let a0, a1 = (if cem = 12 then v.[6], v.[7] else 255, 255)
        if v.[1] + v.[3] + v.[5] >= v.[0] + v.[2] + v.[4] then
            Some ([| v.[0]; v.[2]; v.[4]; a0 |], [| v.[1]; v.[3]; v.[5]; a1 |])
        else Some (blueContract v.[1] v.[3] v.[5] a1, blueContract v.[0] v.[2] v.[4] a0)
    | 9 | 13 ->
        let r1, r0 = bitTransferSigned v.[1] v.[0]
        let g1, g0 = bitTransferSigned v.[3] v.[2]
        let b1, b0 = bitTransferSigned v.[5] v.[4]
        let a1, a0 = (if cem = 13 then bitTransferSigned v.[7] v.[6] else 0, 255)
        let e0, e1 =
            if r1 + g1 + b1 >= 0 then [| r0; g0; b0; a0 |], [| r0 + r1; g0 + g1; b0 + b1; a0 + a1 |]
            else blueContract (r0 + r1) (g0 + g1) (b0 + b1) (a0 + a1), blueContract r0 g0 b0 a0
        Some (Array.map clamp255 e0, Array.map clamp255 e1)
    | 10 ->
        Some ([| (v.[0] * v.[3]) >>> 8; (v.[1] * v.[3]) >>> 8; (v.[2] * v.[3]) >>> 8; v.[4] |], [| v.[0]; v.[1]; v.[2]; v.[5] |])
    | _ -> None

// --------------------------------------------------------------- decode --

let private decodeBlock (b: byte[]) (bw: int) (bh: int) (x: int) (y: int) (srgb: bool) (read: int -> int -> int) (bm: int) : int[] option =
    // block mode
    let mutable baseQ = (bm >>> 4) &&& 1
    let mutable hBit = (bm >>> 9) &&& 1
    let mutable dual = (bm >>> 10) &&& 1
    let a = (bm >>> 5) &&& 3
    let mutable gw, gh, ok = 0, 0, true
    if bm &&& 3 <> 0 then
        baseQ <- baseQ ||| ((bm &&& 3) <<< 1)
        let bb = (bm >>> 7) &&& 3
        match (bm >>> 2) &&& 3 with
        | 0 -> gw <- bb + 4; gh <- a + 2
        | 1 -> gw <- bb + 8; gh <- a + 2
        | 2 -> gw <- a + 2; gh <- bb + 8
        | _ ->
            let bb = bb &&& 1
            let w, h = if bm &&& 0x100 <> 0 then bb + 2, a + 2 else a + 2, bb + 6
            gw <- w; gh <- h
    else
        baseQ <- baseQ ||| (((bm >>> 2) &&& 3) <<< 1)
        if (bm >>> 2) &&& 3 = 0 then ok <- false
        let bb = (bm >>> 9) &&& 3
        match (bm >>> 7) &&& 3 with
        | 0 -> gw <- 12; gh <- a + 2
        | 1 -> gw <- a + 2; gh <- 12
        | 2 -> gw <- a + 6; gh <- bb + 6; dual <- 0; hBit <- 0
        | _ ->
            match a with
            | 0 -> gw <- 6; gh <- 10
            | 1 -> gw <- 10; gh <- 6
            | _ -> ok <- false
    let wq = baseQ - 2 + 6 * hBit
    let partitions = ((bm >>> 11) &&& 3) + 1
    if not ok || wq < 0 || wq > 11 || gw > bw || gh > bh || (partitions = 4 && dual = 1) then None else
    let wCount = gw * gh * (dual + 1)
    let wBits = iseBits wCount wq
    if wCount > 64 || wBits < 24 || wBits > 96 then None else
    // colour endpoint modes
    let mutable belowWeights = 128 - wBits
    let cems = Array.zeroCreate<int> partitions
    let mutable configStart = 17
    let mutable extraBits = 0
    if partitions = 1 then cems.[0] <- read 13 4
    else
        configStart <- 29
        let hiSize = 3 * partitions - 4
        let enc = read 23 6 ||| (read (belowWeights - hiSize) hiSize <<< 6)
        let baseClass = enc &&& 3
        if baseClass = 0 then
            for i in 0 .. partitions - 1 do cems.[i] <- (enc >>> 2) &&& 0xF
        else
            extraBits <- hiSize
            belowWeights <- belowWeights - hiSize
            let bc = baseClass - 1
            let mutable bp = 2
            for i in 0 .. partitions - 1 do
                cems.[i] <- (((enc >>> bp) &&& 1) + bc) <<< 2
                bp <- bp + 1
            for i in 0 .. partitions - 1 do
                cems.[i] <- cems.[i] ||| ((enc >>> bp) &&& 3)
                bp <- bp + 2
    let nInts = cems |> Array.sumBy (fun c -> ((c >>> 2) + 1) * 2)
    let plane2Comp = if dual = 1 then read (belowWeights - 2) 2 else -1
    let colorBits = belowWeights - (if dual = 1 then 2 else 0) - configStart
    if nInts > 18 || colorBits < 0 then None else
    // highest colour quantization that fits
    let mutable cq = 20
    while cq >= 0 && iseBits nInts cq > colorBits do cq <- cq - 1
    // below 6 levels: invalid
    if cq < 4 then None else
    let colors = iseDecode read configStart nInts cq |> Array.map (unquantColor cq)
    // weights: stored bit-reversed from the top of the block
    let readRev pos n =
        let mutable v = 0
        for k in 0 .. n - 1 do
            let p = 127 - (pos + k)
            if p >= 0 && p < 128 then v <- v ||| (bit b p <<< k)
        v
    let wq0 = iseDecode readRev 0 wCount wq |> Array.map (unquantWeight wq)
    let wv = Array.append wq0 (Array.zeroCreate<int> (gw + 2))
    // partition of this texel
    let part =
        if partitions = 1 then 0
        else selectPartition (read 13 10) x y partitions (bw * bh < 31)
    // endpoints of the partition
    let mutable off = 0
    for i in 0 .. part - 1 do off <- off + ((cems.[i] >>> 2) + 1) * 2
    let n = ((cems.[part] >>> 2) + 1) * 2
    let ep = endpoints cems.[part] (Array.sub colors off n)
    if ep.IsNone then None else
    let e0, e1 = ep.Value
    // weight infill
    let ds = (1024 + bw / 2) / (bw - 1)
    let dt = (1024 + bh / 2) / (bh - 1)
    let gs = (ds * x * (gw - 1) + 32) >>> 6
    let gt = (dt * y * (gh - 1) + 32) >>> 6
    let js, fs, jt, ft = gs >>> 4, gs &&& 0xF, gt >>> 4, gt &&& 0xF
    let w11 = (fs * ft + 8) >>> 4
    let w10 = ft - w11
    let w01 = fs - w11
    let w00 = 16 - fs - ft + w11
    let weight (plane: int) =
        let at (i: int) =
            let k = (i * (dual + 1)) + plane
            if k < wv.Length then wv.[k] else 0
        let v0 = js + jt * gw
        (at v0 * w00 + at (v0 + 1) * w01 + at (v0 + gw) * w10 + at (v0 + gw + 1) * w11 + 8) >>> 4
    let w0 = weight 0
    let w1 = if dual = 1 then weight 1 else w0
    Some (Array.init 4 (fun c ->
        let ex (e: int) = if srgb then (e <<< 8) ||| 0x80 else (e <<< 8) ||| e
        let c0, c1 = ex e0.[c], ex e1.[c]
        let w = if c = plane2Comp then w1 else w0
        (c0 * (64 - w) + c1 * w + 32) >>> 6))

/// Interpolated 16-bit RGBA of texel (x, y) of a bw x bh block, or None for
/// the error colour.  `srgb`: endpoints expand as (e << 8) | 0x80.
let decode16 (b: byte[]) (bw: int) (bh: int) (x: int) (y: int) (srgb: bool) : int[] option =
    let read pos n = bitsAt b pos n
    let bm = read 0 11
    if bm &&& 0x1FF = 0x1FC then
        // void extent: HDR flag bit 9 (LDR profile: error), colour at 64..127
        if bm &&& 0x200 <> 0 then None
        else Some (Array.init 4 (fun c -> read (64 + 16 * c) 16))
    else decodeBlock b bw bh x y srgb read bm

/// Block dimensions from an ASTC_LDR_2D_<W>X<H>_* format name.
let blockDims (name: string) =
    let p = name.Split('_')
    if p.Length >= 4 && p.[0] = "ASTC" && p.[1] = "LDR" && p.[2] = "2D" then
        let d = p.[3].Split('X')
        if d.Length = 2 then Some (int d.[0], int d.[1]) else None
    else None

/// Texel (x, y) of an ASTC LDR block as float bits per channel.
let texel (name: string) (b: byte[]) (x: int) (y: int) (out: uint32[]) : bool =
    match blockDims name with
    | None -> false
    | Some (bw, bh) ->
        let srgb = name.EndsWith "U8SRGB"
        let f2u (v: float32) = BitConverter.SingleToUInt32Bits v
        match decode16 b bw bh x y srgb with
        | None ->
            // LDR error colour: magenta
            out.[0] <- f2u 1.0f; out.[1] <- 0u; out.[2] <- f2u 1.0f; out.[3] <- f2u 1.0f
        | Some c ->
            for k in 0 .. 3 do
                out.[k] <-
                    if srgb then f2u (float32 (c.[k] >>> 8) / 255.0f)
                    elif c.[k] = 0xFFFF then f2u 1.0f
                    else f2u (float32 (Half.op_Explicit (float32 c.[k] / 65536.0f) : Half))
        true
