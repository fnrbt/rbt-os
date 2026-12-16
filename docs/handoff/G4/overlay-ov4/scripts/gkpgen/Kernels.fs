/// Compositor kernels (track G4) written against ../gpu's IR.
/// ABI (agreed with J3/J, see os/gkp_comp.fs header):
///   BTI 0..3 = surfaces S0..S3 (RAW buffers, S0 = destination)
///   BTI 4    = params, 32 dwords:
///     dw0..3 X Y RW RH | dw4..7 pitch S0..S3 | dw8..11 fmt S0..S3
///     (fmt | tiling<<8) | dw12..15 W|H<<16 S0..S3 | dw16..23 P0..P7
///   2D walker over LOCAL_X x LOCAL_Y groups; lane (gx,gy) -> pixel (X+gx, Y+gy),
///   lanes outside RW x RH do nothing.
module GkpGen.Kernels

open System.Collections.Generic
open Gpu.Ir

let LX = 16
let LY = 4
let PARAMS = 4

// ---- a tiny SSA emitter over Gpu.Ir --------------------------------------

type V = ValueId

type E() =
    let mutable next = 0
    let stack = Stack<List<Instr>>()
    do stack.Push(List<Instr>())
    let i32 = Scalar I32
    member _.Fresh() = let v = next in next <- next + 1; v
    member _.Emit(i: Instr) = stack.Peek().Add i
    member e.C (n: int) = let v = e.Fresh() in e.Emit(Instr.Const(v, i32, CI32 n)); v
    member e.Bin op (a: V) (b: V) = let v = e.Fresh() in e.Emit(Instr.Bin(v, i32, op, a, b)); v
    member e.Cmp op (a: V) (b: V) = let v = e.Fresh() in e.Emit(Instr.Bin(v, Scalar Bool, op, a, b)); v
    member e.Add a b = e.Bin BinOp.Add a b
    member e.Sub a b = e.Bin BinOp.Sub a b
    member e.Mul a b = e.Bin BinOp.Mul a b
    member e.And a b = e.Bin BinOp.And a b
    member e.Or a b = e.Bin BinOp.Or a b
    member e.Shl a b = e.Bin BinOp.Shl a b
    member e.Shr a b = e.Bin BinOp.LShr a b
    member e.Sar a b = e.Bin BinOp.AShr a b
    member e.Min a b = e.Bin BinOp.Min a b
    member e.Max a b = e.Bin BinOp.Max a b
    member e.Sel (c: V) (a: V) (b: V) = let v = e.Fresh() in e.Emit(Instr.Select(v, i32, c, a, b)); v
    member e.Builtin b = let v = e.Fresh() in e.Emit(Instr.LoadBuiltin(v, i32, b)); v
    member e.Load (bti: int) (off: V) = let v = e.Fresh() in e.Emit(Instr.LoadBuffer(v, i32, bti, off)); v
    member e.Load4 (bti: int) (off: V) = let v = e.Fresh() in e.Emit(Instr.LoadBuffer(v, Vec(I32, 4), bti, off)); v
    member e.Ext (vec: V) (i: int) = let v = e.Fresh() in e.Emit(Instr.Extract(v, i32, vec, i)); v
    member e.Store (bti: int) (off: V) (x: V) = e.Emit(Instr.StoreBuffer(bti, off, x))
    member e.If (c: V) (body: unit -> unit) =
        stack.Push(List<Instr>())
        body ()
        let t = stack.Pop()
        e.Emit(Instr.If(c, { Instrs = List.ofSeq t }, { Instrs = [] }))
    member _.Body() = { Instrs = List.ofSeq (stack.Peek()) }
    member _.NextId = next

/// Kernel context: params loaded once per thread (uniform loads).
type Ctx(e: E) =
    let p = Array.zeroCreate<V> 24
    do
        for q in 0 .. 5 do
            let vec = e.Load4 PARAMS (e.C (16 * q))
            for j in 0 .. 3 do p.[4 * q + j] <- e.Ext vec j
    let gx = e.Builtin Builtin.GlobalInvocationIdX
    let gy = e.Builtin Builtin.GlobalInvocationIdY
    member _.E = e
    member _.X = p.[0]
    member _.Y = p.[1]
    member _.RW = p.[2]
    member _.RH = p.[3]
    member _.Pitch (s: int) = p.[4 + s]
    member _.Fmt (s: int) = p.[8 + s]
    member _.P (i: int) = p.[16 + i]
    member _.WH (s: int) = p.[12 + s]
    member _.Gx = gx
    member _.Gy = gy
    /// Byte address in surface s of (xBytes, y), linear or X-tiled.
    member c.Addr (s: int) (xb: V) (y: V) =
        let pitch = c.Pitch s
        let lin = e.Add (e.Mul y pitch) xb
        let tileRow = e.Mul (e.Shr y (e.C 3)) (e.Shr pitch (e.C 9))
        let tile = e.Add tileRow (e.Shr xb (e.C 9))
        let xt = e.Add (e.Add (e.Shl tile (e.C 12)) (e.Shl (e.And y (e.C 7)) (e.C 9))) (e.And xb (e.C 511))
        let til = e.And (e.Shr (c.Fmt s) (e.C 8)) (e.C 15)
        e.Sel (e.Cmp BinOp.Eq til (e.C 1)) xt lin
    member c.Addr32 (s: int) (x: V) (y: V) = c.Addr s (e.Shl x (e.C 2)) y
    /// 1 if surface s is XRGB (fmt 1): reads as A=255, writes A=0xFF.
    member c.IsX (s: int) = e.Cmp BinOp.Eq (e.And (c.Fmt s) (e.C 255)) (e.C 1)
    /// Read a 32bpp pixel, forcing A=255 on XRGB surfaces.
    member c.Read32 (s: int) (x: V) (y: V) =
        let v = e.Load s (c.Addr32 s x y)
        e.Sel (c.IsX s) (e.Or v (e.C 0xFF000000)) v
    /// Write a 32bpp pixel (A=0xFF on XRGB surfaces).
    member c.Write32 (s: int) (x: V) (y: V) (v: V) =
        let v2 = e.Sel (c.IsX s) (e.Or v (e.C 0xFF000000)) v
        e.Store s (c.Addr32 s x y) v2
    /// Byte at a byte address (aligned dword load + shift).
    member c.ReadByteAt (s: int) (a: V) =
        let w = e.Load s (e.And a (e.C -4))
        e.And (e.Shr w (e.Shl (e.And a (e.C 3)) (e.C 3))) (e.C 255)
    member c.Chan (v: V) (ch: int) = e.And (e.Shr v (e.C (8 * ch))) (e.C 255)
    /// div255(x) = (t + (t >> 8)) >> 8, t = x + 128
    member c.Div255 (x: V) =
        let t = e.Add x (e.C 128)
        e.Shr (e.Add t (e.Shr t (e.C 8))) (e.C 8)
    member c.Pack (ch: V[]) =
        e.Or (e.Or ch.[0] (e.Shl ch.[1] (e.C 8))) (e.Or (e.Shl ch.[2] (e.C 16)) (e.Shl ch.[3] (e.C 24)))
    /// Scale all four channels of v by a (0..255) with div255.
    member c.ScaleBy (v: V) (a: V) = c.Pack (Array.init 4 (fun ch -> c.Div255 (e.Mul (c.Chan v ch) a)))
    /// Porter-Duff over, premultiplied: out_c = min(255, s_c + div255(d_c*(255-s_A)))
    member c.Over (s: V) (d: V) =
        let inv = e.Sub (e.C 255) (c.Chan s 3)
        c.Pack (Array.init 4 (fun ch -> e.Min (e.C 255) (e.Add (c.Chan s ch) (c.Div255 (e.Mul (c.Chan d ch) inv)))))

let private kernel (name: string) (nbufs: int list) (body: Ctx -> unit) : Kernel =
    let e = E()
    let c = Ctx(e)
    let inside = e.Cmp BinOp.Lt c.Gx c.RW
    let insideY = e.Cmp BinOp.Lt c.Gy c.RH
    e.If inside (fun () -> e.If insideY (fun () -> body c))
    { Name = name; Stage = Compute (LX, LY, 1); Inputs = []; Outputs = []; Uniforms = []
      Buffers = [ for b in nbufs @ [ PARAMS ] -> { Binding = b; ElementTy = Scalar I32; Name = sprintf "b%d" b } ]
      Textures = []; Body = e.Body(); NextId = e.NextId; SharedBytes = 0 }

let dx (c: Ctx) = c.E.Add c.X c.Gx
let dy (c: Ctx) = c.E.Add c.Y c.Gy
let sx (c: Ctx) = c.E.Add (c.P 0) c.Gx
let sy (c: Ctx) = c.E.Add (c.P 1) c.Gy

/// 1 fill: S0 <- P0 (raw 32-bit value; A forced on XRGB)
let fill () = kernel "gkp_c_fill" [ 0 ] (fun c -> c.Write32 0 (dx c) (dy c) (c.P 0))

/// 2 copy: S0 <- S1 at (P0+gx, P1+gy)
let copy () = kernel "gkp_c_copy" [ 0; 1 ] (fun c -> c.Write32 0 (dx c) (dy c) (c.Read32 1 (sx c) (sy c)))

/// 3 over: S0 <- (S1 at P0,P1 scaled by global alpha P2) over S0
let over () =
    kernel "gkp_c_over" [ 0; 1 ] (fun c ->
        let s = c.ScaleBy (c.Read32 1 (sx c) (sy c)) (c.P 2)
        let x = dx c
        let y = dy c
        c.Write32 0 x y (c.Over s (c.Read32 0 x y)))

/// 4 scale: bilinear, 8-bit weights, clamp to the rect P4..P7 (inclusive).
///   sample (P0 + gx*P2, P1 + gy*P3) in 16.16
let scale () =
    kernel "gkp_c_scale" [ 0; 1 ] (fun c ->
        let e = c.E
        let fx16 = e.Add (c.P 0) (e.Mul c.Gx (c.P 2))
        let fy16 = e.Add (c.P 1) (e.Mul c.Gy (c.P 3))
        let clampX v = e.Min (e.Max v (c.P 4)) (c.P 6)
        let clampY v = e.Min (e.Max v (c.P 5)) (c.P 7)
        let ix = e.Sar fx16 (e.C 16)
        let iy = e.Sar fy16 (e.C 16)
        let x0 = clampX ix
        let x1 = clampX (e.Add ix (e.C 1))
        let y0 = clampY iy
        let y1 = clampY (e.Add iy (e.C 1))
        let wx = e.And (e.Shr fx16 (e.C 8)) (e.C 255)
        let wy = e.And (e.Shr fy16 (e.C 8)) (e.C 255)
        let p00 = c.Read32 1 x0 y0
        let p01 = c.Read32 1 x1 y0
        let p10 = c.Read32 1 x0 y1
        let p11 = c.Read32 1 x1 y1
        let ix = e.Sub (e.C 256) wx
        let iy = e.Sub (e.C 256) wy
        let ch k =
            let top = e.Add (e.Mul (c.Chan p00 k) ix) (e.Mul (c.Chan p01 k) wx)
            let bot = e.Add (e.Mul (c.Chan p10 k) ix) (e.Mul (c.Chan p11 k) wx)
            e.Shr (e.Add (e.Add (e.Mul top iy) (e.Mul bot wy)) (e.C 32768)) (e.C 16)
        c.Write32 0 (dx c) (dy c) (c.Pack (Array.init 4 ch)))

/// 5 convert: S1 (fmt 1 XRGB, 2 ARGB, 3 RGB565, 4 R8 * colour P2) -> S0 (1/2)
let convert () =
    kernel "gkp_c_convert" [ 0; 1 ] (fun c ->
        let e = c.E
        let f = e.And (c.Fmt 1) (e.C 255)
        let x = sx c
        let y = sy c
        let is565 = e.Cmp BinOp.Eq f (e.C 3)
        let isR8 = e.Cmp BinOp.Eq f (e.C 4)
        // byte x position per format
        let xb = e.Sel is565 (e.Shl x (e.C 1)) (e.Sel isR8 x (e.Shl x (e.C 2)))
        let a = c.Addr 1 xb y
        let w = e.Load 1 (e.And a (e.C -4))
        let sh = e.Shl (e.And a (e.C 3)) (e.C 3)
        let sub = e.Shr w sh
        // 32bpp
        let p32 = e.Sel (e.Cmp BinOp.Eq f (e.C 1)) (e.Or w (e.C 0xFF000000)) w
        // RGB565
        let r5 = e.And (e.Shr sub (e.C 11)) (e.C 31)
        let g6 = e.And (e.Shr sub (e.C 5)) (e.C 63)
        let b5 = e.And sub (e.C 31)
        let r8 = e.Or (e.Shl r5 (e.C 3)) (e.Shr r5 (e.C 2))
        let g8 = e.Or (e.Shl g6 (e.C 2)) (e.Shr g6 (e.C 4))
        let b8 = e.Or (e.Shl b5 (e.C 3)) (e.Shr b5 (e.C 2))
        let p565 = c.Pack [| b8; g8; r8; e.C 255 |]
        // R8 mask * colour
        let pm = c.ScaleBy (c.P 2) (e.And sub (e.C 255))
        let v = e.Sel is565 p565 (e.Sel isR8 pm p32)
        c.Write32 0 (dx c) (dy c) v)

/// 6 over_mask: (P2 colour * S1 R8 mask at P0,P1) over S0
let overMask () =
    kernel "gkp_c_over_mask" [ 0; 1 ] (fun c ->
        let m = c.ReadByteAt 1 (c.Addr 1 (sx c) (sy c))
        let s = c.ScaleBy (c.P 2) m
        let x = dx c
        let y = dy c
        c.Write32 0 x y (c.Over s (c.Read32 0 x y)))

/// 7 over_solid: (P0 colour scaled by global alpha P1) over S0
let overSolid () =
    kernel "gkp_c_over_solid" [ 0 ] (fun c ->
        let s = c.ScaleBy (c.P 0) (c.P 1)
        let x = dx c
        let y = dy c
        c.Write32 0 x y (c.Over s (c.Read32 0 x y)))

/// 8 bgra_nv12 (track E): BT.709 limited range, S2 = BGRA source at (P0+i, P1+j),
/// S0 = Y plane (R8), S1 = interleaved UV plane (NV12).  Each lane does a 4x2
/// Y block (two aligned dword stores) and the two UV pairs below it (one
/// dword store); X, RW multiples of 4, Y, RH even.
///   Y = ((47R + 157G + 16B + 128) >> 8) + 16
///   U = ((-26R - 87G + 112B + 128) >> 8) + 128, V = ((112R - 102G - 10B + 128) >> 8) + 128
///   chroma from the 2x2 average (sum + 2) >> 2 per channel; >> arithmetic
let bgraNv12 () =
    let e = E()
    let c = Ctx(e)
    let lanesX = e.Shr c.RW (e.C 2)
    let lanesY = e.Shr c.RH (e.C 1)
    e.If (e.Cmp BinOp.Lt c.Gx lanesX) (fun () ->
      e.If (e.Cmp BinOp.Lt c.Gy lanesY) (fun () ->
        let bx = e.Shl c.Gx (e.C 2)
        let by = e.Shl c.Gy (e.C 1)
        let px = Array.init 2 (fun r ->
            Array.init 4 (fun k ->
                c.Read32 2 (e.Add (c.P 0) (e.Add bx (e.C k))) (e.Add (c.P 1) (e.Add by (e.C r)))))
        let ch (v: V) (k: int) = c.Chan v k        // 0 B, 1 G, 2 R
        let lum (r: V) (g: V) (b: V) =
            let t = e.Add (e.Add (e.Mul r (e.C 47)) (e.Mul g (e.C 157))) (e.Add (e.Mul b (e.C 16)) (e.C 128))
            e.Add (e.Sar t (e.C 8)) (e.C 16)
        for r in 0 .. 1 do
            let ys = Array.init 4 (fun k -> let v = px.[r].[k] in lum (ch v 2) (ch v 1) (ch v 0))
            let a = c.Addr 0 (e.Add c.X bx) (e.Add c.Y (e.Add by (e.C r)))
            e.Store 0 a (c.Pack ys)
        let uv = Array.zeroCreate<V> 4
        for q in 0 .. 1 do
            let avg k =
                let s0 = e.Add (ch px.[0].[2 * q] k) (ch px.[0].[2 * q + 1] k)
                let s1 = e.Add (ch px.[1].[2 * q] k) (ch px.[1].[2 * q + 1] k)
                e.Shr (e.Add (e.Add s0 s1) (e.C 2)) (e.C 2)
            let rr = avg 2
            let gg = avg 1
            let bb = avg 0
            let u = e.Add (e.Sar (e.Add (e.Add (e.Mul rr (e.C -26)) (e.Mul gg (e.C -87))) (e.Add (e.Mul bb (e.C 112)) (e.C 128))) (e.C 8)) (e.C 128)
            let v = e.Add (e.Sar (e.Add (e.Add (e.Mul rr (e.C 112)) (e.Mul gg (e.C -102))) (e.Add (e.Mul bb (e.C -10)) (e.C 128))) (e.C 8)) (e.C 128)
            uv.[2 * q] <- e.And u (e.C 255)
            uv.[2 * q + 1] <- e.And v (e.C 255)
        let a = c.Addr 1 (e.Add c.X bx) (e.Add (e.Shr c.Y (e.C 1)) c.Gy)
        e.Store 1 a (c.Pack uv)))
    { Name = "gkp_c_bgra_nv12"; Stage = Compute (LX, LY, 1); Inputs = []; Outputs = []; Uniforms = []
      Buffers = [ for b in [ 0; 1; 2; PARAMS ] -> { Binding = b; ElementTy = Scalar I32; Name = sprintf "b%d" b } ]
      Textures = []; Body = e.Body(); NextId = e.NextId; SharedBytes = 0 }

/// 9 nv12_half (track E): 2:1 box downscale NV12 -> NV12.  S0/S1 = dest Y/UV,
/// S2/S3 = source Y/UV; source Y origin (P0, P1) (P0 % 4 = 0, P1 even).
/// Each lane: dest 4x2 Y block from the source 8x4 block, plus 2 UV pairs.
///   Y = (a + b + c + d + 2) >> 2 over the 2x2 source pixels; U, V likewise
///   over the 2x2 source chroma samples.
let nv12Half () =
    let e = E()
    let c = Ctx(e)
    let lanesX = e.Shr c.RW (e.C 2)
    let lanesY = e.Shr c.RH (e.C 1)
    e.If (e.Cmp BinOp.Lt c.Gx lanesX) (fun () ->
      e.If (e.Cmp BinOp.Lt c.Gy lanesY) (fun () ->
        let bx = e.Shl c.Gx (e.C 2)
        let by = e.Shl c.Gy (e.C 1)
        let sxb = e.Add (c.P 0) (e.Shl bx (e.C 1))          // source byte x
        // two dwords (8 bytes) of source row `row` in surface s at byte x sxb
        let row8 (s: int) (y: V) =
            let a = c.Addr s sxb y
            let w0 = e.Load s a
            let w1 = e.Load s (c.Addr s (e.Add sxb (e.C 4)) y)
            fun (i: int) -> c.Chan (if i < 4 then w0 else w1) (i % 4)
        let avg4 (a: V) (b: V) (cc: V) (d: V) = e.Shr (e.Add (e.Add (e.Add a b) (e.Add cc d)) (e.C 2)) (e.C 2)
        for r in 0 .. 1 do
            let sy = e.Add (c.P 1) (e.Shl (e.Add by (e.C r)) (e.C 1))
            let top = row8 2 sy
            let bot = row8 2 (e.Add sy (e.C 1))
            let ys = Array.init 4 (fun k -> avg4 (top (2 * k)) (top (2 * k + 1)) (bot (2 * k)) (bot (2 * k + 1)))
            e.Store 0 (c.Addr 0 (e.Add c.X bx) (e.Add c.Y (e.Add by (e.C r)))) (c.Pack ys)
        let suy = e.Add (e.Shr (c.P 1) (e.C 1)) (e.Shl c.Gy (e.C 1))
        let t = row8 3 suy
        let b = row8 3 (e.Add suy (e.C 1))
        // dest bytes U0 V0 U1 V1 from source bytes (0,2) (1,3) (4,6) (5,7)
        let src = [| 0; 1; 4; 5 |]
        let uv = Array.init 4 (fun k -> let i = src.[k] in avg4 (t i) (t (i + 2)) (b i) (b (i + 2)))
        e.Store 1 (c.Addr 1 (e.Add c.X bx) (e.Add (e.Shr c.Y (e.C 1)) c.Gy)) (c.Pack uv)))
    { Name = "gkp_c_nv12_half"; Stage = Compute (LX, LY, 1); Inputs = []; Outputs = []; Uniforms = []
      Buffers = [ for b in [ 0; 1; 2; 3; PARAMS ] -> { Binding = b; ElementTy = Scalar I32; Name = sprintf "b%d" b } ]
      Textures = []; Body = e.Body(); NextId = e.NextId; SharedBytes = 0 }

let private bufs (bs: int list) =
    [ for b in bs @ [ PARAMS ] -> { Binding = b; ElementTy = Scalar I32; Name = sprintf "b%d" b } ]

/// isqrt (floor) of t in [0, 2^22) by the bit-by-bit method (11 steps);
/// t < 0 gives 0.
let isqrt (e: E) (t: V) =
    let mutable v = t
    let mutable res = e.C 0
    for k in 0 .. 10 do
        let b = e.C (1 <<< (20 - 2 * k))
        let c = e.Add res b
        let ge = e.Cmp BinOp.Ge v c
        v <- e.Sel ge (e.Sub v c) v
        let half = e.Shr res (e.C 1)
        res <- e.Sel ge (e.Add half b) half
    res

/// 10 rrect_mask (J): R8 coverage of a rounded rect.  S0 = mask; each lane
/// writes 4 pixels of one row (X, RW multiples of 4).  P0,P1 = rrect origin,
/// P2,P3 = its w,h (px), P4 = corner radius (clamped to [0, min(w,h)/2]).
/// 16x16 samples per pixel at (2s+1)/32; per sample row the inside run is
/// exact: |dx| <= isqrt(R^2 - ay^2) in 1/32 units; out = (n*255 + 128) >> 8.
let rrectMask () =
    let e = E()
    let c = Ctx(e)
    e.If (e.Cmp BinOp.Lt c.Gx (e.Shr c.RW (e.C 2))) (fun () ->
      e.If (e.Cmp BinOp.Lt c.Gy c.RH) (fun () ->
        let x0 = e.Add c.X (e.Shl c.Gx (e.C 2))
        let y = e.Add c.Y c.Gy
        let w32 = e.Shl (c.P 2) (e.C 5)
        let h32 = e.Shl (c.P 3) (e.C 5)
        let rad = e.Max (e.C 0) (e.Min (e.Min (c.P 4) (e.C 32)) (e.Min (e.Shr (c.P 2) (e.C 1)) (e.Shr (c.P 3) (e.C 1))))
        let r32 = e.Shl rad (e.C 5)
        let rr = e.Mul r32 r32
        let big = e.C (1 <<< 22)
        let neg = e.C (-(1 <<< 22))
        let cnt = Array.init 4 (fun _ -> e.C 0)
        // b_k = 32*(x0+k) + 1 - 32*P0 : first sample's u of pixel k
        let bk = Array.init 4 (fun k -> e.Add (e.Shl (e.Sub (e.Add x0 (e.C k)) (c.P 0)) (e.C 5)) (e.C 1))
        let cnts = Array.copy cnt
        for sr in 0 .. 15 do
            let v = e.Add (e.Shl (e.Sub y (c.P 1)) (e.C 5)) (e.C (2 * sr + 1))
            let ay = e.Max (e.C 0) (e.Max (e.Sub r32 v) (e.Sub v (e.Sub h32 r32)))
            let t = e.Sub rr (e.Mul ay ay)
            let l0 = isqrt e t
            let l1 = e.Sel (e.Cmp BinOp.Lt t (e.C 0)) neg l0
            let l2 = e.Sel (e.Cmp BinOp.Lt v (e.C 0)) neg l1
            let l = e.Sel (e.Cmp BinOp.Ge v h32) neg l2
            let lo = e.Max (e.C 0) (e.Sub r32 l)
            let hi = e.Min (e.Sub w32 (e.C 1)) (e.Add (e.Sub w32 r32) l)
            for k in 0 .. 3 do
                let kmin = e.Max (e.C 0) (e.Sar (e.Add (e.Sub lo bk.[k]) (e.C 1)) (e.C 1))
                let kmax = e.Min (e.C 15) (e.Sar (e.Sub hi bk.[k]) (e.C 1))
                let n = e.Max (e.C 0) (e.Add (e.Sub kmax kmin) (e.C 1))
                cnts.[k] <- e.Add cnts.[k] n
        ignore big
        let px = Array.init 4 (fun k -> e.Shr (e.Add (e.Mul cnts.[k] (e.C 255)) (e.C 128)) (e.C 8))
        e.Store 0 (c.Addr 0 x0 y) (c.Pack px)))
    { Name = "gkp_c_rrect_mask"; Stage = Compute (LX, LY, 1); Inputs = []; Outputs = []; Uniforms = []
      Buffers = bufs [ 0 ]; Textures = []; Body = e.Body(); NextId = e.NextId; SharedBytes = 0 }

/// Blur weights: S2 holds 52 dwords (taps -24..24 at index t+24, rest 0).
/// out = min(255, (sum w*src * P2 + P4) >> P3), source (P0+i+t, P1+j)
/// (horizontal) or (P0+i, P1+j+t) (vertical), clamped to S1's extent.
let private blurOut (c: Ctx) (acc: V) =
    let e = c.E
    e.Min (e.C 255) (e.Shr (e.Add (e.Mul acc (c.P 2)) (c.P 4)) (c.P 3))

/// Lazily loaded weight table (S2, 13 vec4s): a vec is loaded at its first
/// use so only the few in flight stay live.
let private weights (c: Ctx) =
    let e = c.E
    let vecs = Array.zeroCreate<V option> 13
    let cache = Array.zeroCreate<V option> 52
    fun (i: int) ->
        match cache.[i] with
        | Some v -> v
        | None ->
            let q = i / 4
            let vec =
                match vecs.[q] with
                | Some v -> v
                | None -> let v = e.Load4 2 (e.C (16 * q)) in vecs.[q] <- Some v; v
            let v = e.Ext vec (i % 4)
            cache.[i] <- Some v
            v

/// 11 blur_h_r8 (X, RW, P0 multiples of 4; S1 pitch a multiple of 4).
/// The 52 source bytes sx-24 .. sx+27 come from 13 aligned dword loads (word
/// x clamped into the row); bytes left of 0 / right of W-1 are replaced by
/// the edge bytes.  Bytes are consumed in order so few values stay live.
let blurH () =
    let e = E()
    let c = Ctx(e)
    e.If (e.Cmp BinOp.Lt c.Gx (e.Shr c.RW (e.C 2))) (fun () ->
      e.If (e.Cmp BinOp.Lt c.Gy c.RH) (fun () ->
        let w = weights c
        let bx = e.Shl c.Gx (e.C 2)
        let sx = e.Add (c.P 0) bx
        let sy = e.Add (c.P 1) c.Gy
        let sw = e.And (c.WH 1) (e.C 65535)
        let last = e.Sub sw (e.C 1)
        let lastWord = e.And last (e.C -4)
        let b0 = c.ReadByteAt 1 (c.Addr 1 (e.C 0) sy)
        let bl = c.ReadByteAt 1 (c.Addr 1 last sy)
        let acc = Array.init 4 (fun _ -> e.C 0)
        for m in 0 .. 12 do
            let wx = e.Add sx (e.C (4 * m - 24))
            let word = e.Load 1 (c.Addr 1 (e.Max (e.C 0) (e.Min lastWord wx)) sy)
            for j in 0 .. 3 do
                let i = 4 * m + j
                // pixels k with tap t = i - k - 24 in [-24, 24]
                let ks = [ for k in 0 .. 3 do if i - k >= 0 && i - k <= 48 then yield k ]
                if not ks.IsEmpty then
                    let x = e.Add wx (e.C j)
                    let v0 = c.Chan word j
                    let v1 = e.Sel (e.Cmp BinOp.Lt x (e.C 0)) b0 v0
                    let v = e.Sel (e.Cmp BinOp.Gt x last) bl v1
                    for k in ks do acc.[k] <- e.Add acc.[k] (e.Mul (w (i - k)) v)
        e.Store 0 (c.Addr 0 (e.Add c.X bx) (e.Add c.Y c.Gy)) (c.Pack (Array.map (blurOut c) acc))))
    { Name = "gkp_c_blur_h_r8"; Stage = Compute (LX, LY, 1); Inputs = []; Outputs = []; Uniforms = []
      Buffers = bufs [ 0; 1; 2 ]; Textures = []; Body = e.Body(); NextId = e.NextId; SharedBytes = 0 }

/// 12 blur_v_r8 (X, RW, P0 multiples of 4)
let blurV () =
    let e = E()
    let c = Ctx(e)
    e.If (e.Cmp BinOp.Lt c.Gx (e.Shr c.RW (e.C 2))) (fun () ->
      e.If (e.Cmp BinOp.Lt c.Gy c.RH) (fun () ->
        let w = weights c
        let bx = e.Shl c.Gx (e.C 2)
        let sx = e.Add (c.P 0) bx
        let sy = e.Add (c.P 1) c.Gy
        let last = e.Sub (e.Shr (c.WH 1) (e.C 16)) (e.C 1)
        let acc = Array.init 4 (fun _ -> e.C 0)
        for t in 0 .. 48 do
            let y = e.Min last (e.Max (e.C 0) (e.Add sy (e.C (t - 24))))
            let row = e.Load 1 (c.Addr 1 sx y)
            for k in 0 .. 3 do acc.[k] <- e.Add acc.[k] (e.Mul (w t) (c.Chan row k))
        e.Store 0 (c.Addr 0 (e.Add c.X bx) (e.Add c.Y c.Gy)) (c.Pack (Array.map (blurOut c) acc))))
    { Name = "gkp_c_blur_v_r8"; Stage = Compute (LX, LY, 1); Inputs = []; Outputs = []; Uniforms = []
      Buffers = bufs [ 0; 1; 2 ]; Textures = []; Body = e.Body(); NextId = e.NextId; SharedBytes = 0 }

/// (id, kernel)
let all () =
    [ 1, fill (); 2, copy (); 3, over (); 4, scale (); 5, convert (); 6, overMask (); 7, overSolid (); 8, bgraNv12 ()
      9, nv12Half (); 10, rrectMask (); 11, blurH (); 12, blurV () ]
