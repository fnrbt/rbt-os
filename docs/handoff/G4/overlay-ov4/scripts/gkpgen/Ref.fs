/// CPU references for the compositor kernels: the exact integer formulas of
/// the ABI (os/gkp_comp.fs header), written independently of the kernels.
module GkpGen.Ref

type Surf = { Data: byte[]; Pitch: int; Fmt: int; W: int; H: int }

let tiling (s: Surf) = (s.Fmt >>> 8) &&& 15
let fmt (s: Surf) = s.Fmt &&& 255

let addr (s: Surf) (xb: int) (y: int) =
    if tiling s = 1 then ((y / 8) * (s.Pitch / 512) + xb / 512) * 4096 + (y % 8) * 512 + (xb % 512)
    else y * s.Pitch + xb

let rd32raw (s: Surf) (a: int) = System.BitConverter.ToUInt32(s.Data, a)
let rd32 (s: Surf) (x: int) (y: int) =
    let v = rd32raw s (addr s (4 * x) y)
    if fmt s = 1 then v ||| 0xFF000000u else v
let wr32 (s: Surf) (x: int) (y: int) (v: uint32) =
    let v = if fmt s = 1 then v ||| 0xFF000000u else v
    System.BitConverter.TryWriteBytes(System.Span<byte>(s.Data, addr s (4 * x) y, 4), v) |> ignore
let rd8 (s: Surf) (xb: int) (y: int) = uint32 s.Data.[addr s xb y]

let div255 (x: uint32) = let t = x + 128u in (t + (t >>> 8)) >>> 8
let chan (v: uint32) (c: int) = (v >>> (8 * c)) &&& 255u
let pack (f: int -> uint32) = f 0 ||| (f 1 <<< 8) ||| (f 2 <<< 16) ||| (f 3 <<< 24)
let scaleBy (v: uint32) (a: uint32) = pack (fun c -> div255 (chan v c * a))
let over (s: uint32) (d: uint32) =
    let inv = 255u - chan s 3
    pack (fun c -> min 255u (chan s c + div255 (chan d c * inv)))

/// Params as the GT proc writes them (32 dwords).
type P = int[]

let wr8 (s: Surf) (xb: int) (y: int) (v: uint32) = s.Data.[addr s xb y] <- byte v

/// 8 bgra_nv12 (track E's formulas; >> arithmetic on signed ints)
let nv12 (s: Surf[]) (p: P) =
    let X, Y, RW, RH = p.[0], p.[1], p.[2], p.[3]
    let src = s.[2]
    let rgb x y = let v = rd32 src x y in int (chan v 2), int (chan v 1), int (chan v 0)
    for j in 0 .. RH - 1 do
        for i in 0 .. RW - 1 do
            let r, g, b = rgb (p.[16] + i) (p.[17] + j)
            wr8 s.[0] (X + i) (Y + j) (uint32 (((47 * r + 157 * g + 16 * b + 128) >>> 8) + 16))
    for j in 0 .. RH / 2 - 1 do
        for i in 0 .. RW / 2 - 1 do
            let px = [ for dy in 0 .. 1 do for dx in 0 .. 1 -> rgb (p.[16] + 2 * i + dx) (p.[17] + 2 * j + dy) ]
            let avg f = (List.sumBy f px + 2) >>> 2
            let r = avg (fun (r, _, _) -> r)
            let g = avg (fun (_, g, _) -> g)
            let b = avg (fun (_, _, b) -> b)
            wr8 s.[1] (X + 2 * i) (Y / 2 + j) (uint32 (((-26 * r - 87 * g + 112 * b + 128) >>> 8) + 128))
            wr8 s.[1] (X + 2 * i + 1) (Y / 2 + j) (uint32 (((112 * r - 102 * g - 10 * b + 128) >>> 8) + 128))

/// 9 nv12_half: 2:1 box NV12 -> NV12 (S0/S1 dest, S2/S3 source)
let nv12Half (s: Surf[]) (p: P) =
    let X, Y, RW, RH = p.[0], p.[1], p.[2], p.[3]
    let avg (sf: Surf) (xb: int) (y: int) (dx: int) =
        (rd8 sf xb y + rd8 sf (xb + dx) y + rd8 sf xb (y + 1) + rd8 sf (xb + dx) (y + 1) + 2u) >>> 2
    for j in 0 .. RH - 1 do
        for i in 0 .. RW - 1 do
            wr8 s.[0] (X + i) (Y + j) (avg s.[2] (p.[16] + 2 * i) (p.[17] + 2 * j) 1)
    for j in 0 .. RH / 2 - 1 do
        for i in 0 .. RW / 2 - 1 do
            for c in 0 .. 1 do
                wr8 s.[1] (X + 2 * i + c) (Y / 2 + j) (avg s.[3] (p.[16] + 4 * i + c) (p.[17] / 2 + 2 * j) 2)

let isqrt (t: int) = if t < 0 then 0 else int (sqrt (float t)) |> fun r -> (if r * r > t then r - 1 elif (r + 1) * (r + 1) <= t then r + 1 else r)

/// 10 rrect_mask: brute-force 16x16 sample count (independent of the
/// kernel's per-row isqrt formulation)
let rrect (s: Surf[]) (p: P) =
    let X, Y, RW, RH = p.[0], p.[1], p.[2], p.[3]
    let ox, oy, w, h = p.[16], p.[17], p.[18], p.[19]
    let r = max 0 (min (min p.[20] 32) (min (w / 2) (h / 2)))
    let r32, w32, h32 = 32 * r, 32 * w, 32 * h
    for j in 0 .. RH - 1 do
        for i in 0 .. RW - 1 do
            let mutable n = 0
            for sy in 0 .. 15 do
                for sx in 0 .. 15 do
                    let u = 32 * (X + i - ox) + 2 * sx + 1
                    let v = 32 * (Y + j - oy) + 2 * sy + 1
                    if u >= 0 && u < w32 && v >= 0 && v < h32 then
                        let ax = max 0 (max (r32 - u) (u - (w32 - r32)))
                        let ay = max 0 (max (r32 - v) (v - (h32 - r32)))
                        if ax * ax + ay * ay <= r32 * r32 then n <- n + 1
            wr8 s.[0] (X + i) (Y + j) (uint32 ((n * 255 + 128) >>> 8))

/// Squared-tent blur table for radius r (0..24): 52 dwords, M, S, round.
let blurTable (r: int) =
    let w = Array.zeroCreate<int> 52
    for k in -r .. r do w.[k + 24] <- (r + 1 - abs k) * (r + 1 - abs k)
    let sum = Array.sum w
    let S = 23
    let M = ((1 <<< S) + sum / 2) / sum
    w, M, S, 1 <<< (S - 1)

let blur (vertical: bool) (s: Surf[]) (p: P) =
    let X, Y, RW, RH = p.[0], p.[1], p.[2], p.[3]
    let src = s.[1]
    let wt = Array.init 52 (fun i -> int (System.BitConverter.ToUInt32(s.[2].Data, 4 * i)))
    for j in 0 .. RH - 1 do
        for i in 0 .. RW - 1 do
            let mutable acc = 0L
            for t in -24 .. 24 do
                let x = if vertical then p.[16] + i else min (src.W - 1) (max 0 (p.[16] + i + t))
                let y = if vertical then min (src.H - 1) (max 0 (p.[17] + j + t)) else p.[17] + j
                acc <- acc + int64 wt.[t + 24] * int64 (rd8 src x y)
            let v = min 255L (((acc * int64 p.[18] + int64 p.[20]) &&& 0xFFFFFFFFL) >>> p.[19])
            wr8 s.[0] (X + i) (Y + j) (uint32 v)

/// Run kernel `id` on the CPU over the rect; surfaces s.[0] = dst.
let run (id: int) (s: Surf[]) (p: P) =
  if id = 8 then nv12 s p
  elif id = 9 then nv12Half s p
  elif id = 10 then rrect s p
  elif id = 11 then blur false s p
  elif id = 12 then blur true s p
  else
    let X, Y, RW, RH = p.[0], p.[1], p.[2], p.[3]
    let P i = p.[16 + i]
    let d = s.[0]
    for j in 0 .. RH - 1 do
        for i in 0 .. RW - 1 do
            let x, y = X + i, Y + j
            let sx, sy = P 0 + i, P 1 + j
            match id with
            | 1 -> wr32 d x y (uint32 (P 0))
            | 2 -> wr32 d x y (rd32 s.[1] sx sy)
            | 3 -> wr32 d x y (over (scaleBy (rd32 s.[1] sx sy) (uint32 (P 2))) (rd32 d x y))
            | 4 ->
                let fx = P 0 + i * P 2
                let fy = P 1 + j * P 3
                let cx v = min (max v (P 4)) (P 6)
                let cy v = min (max v (P 5)) (P 7)
                let x0, x1 = cx (fx >>> 16), cx ((fx >>> 16) + 1)
                let y0, y1 = cy (fy >>> 16), cy ((fy >>> 16) + 1)
                let wx = uint32 ((fx >>> 8) &&& 255)
                let wy = uint32 ((fy >>> 8) &&& 255)
                let a, b, c, e = rd32 s.[1] x0 y0, rd32 s.[1] x1 y0, rd32 s.[1] x0 y1, rd32 s.[1] x1 y1
                let ch k =
                    let top = chan a k * (256u - wx) + chan b k * wx
                    let bot = chan c k * (256u - wx) + chan e k * wx
                    (top * (256u - wy) + bot * wy + 32768u) >>> 16
                wr32 d x y (pack ch)
            | 5 ->
                let src = s.[1]
                let v =
                    match fmt src with
                    | 3 ->
                        let a = addr src (2 * sx) sy
                        let w = uint32 src.Data.[a] ||| (uint32 src.Data.[a + 1] <<< 8)
                        let r5, g6, b5 = (w >>> 11) &&& 31u, (w >>> 5) &&& 63u, w &&& 31u
                        pack (fun c ->
                            match c with
                            | 0 -> (b5 <<< 3) ||| (b5 >>> 2)
                            | 1 -> (g6 <<< 2) ||| (g6 >>> 4)
                            | 2 -> (r5 <<< 3) ||| (r5 >>> 2)
                            | _ -> 255u)
                    | 4 -> scaleBy (uint32 (P 2)) (rd8 src sx sy)
                    | _ -> rd32 src sx sy
                wr32 d x y v
            | 6 -> wr32 d x y (over (scaleBy (uint32 (P 2)) (rd8 s.[1] sx sy)) (rd32 d x y))
            | 7 -> wr32 d x y (over (scaleBy (uint32 (P 0)) (uint32 (P 1))) (rd32 d x y))
            | _ -> failwithf "unknown kernel %d" id
