/// Gen12 (Xe-LP, TGL/ADL) surfaces for the 3D pipeline: surface formats
/// (RenderFormatTable, generated from Mesa isl), RENDER_SURFACE_STATE
/// decoding, the 2D mip/array layout and tiled addressing the sampler,
/// render cache and depth/stencil units use, and texel decode / encode.
///
/// Layout rules (Mesa isl, Gen9+ "GFX4_2D" dim layout; ADL has no Tile4 /
/// Tile64; KBL stencil uses W, ADL stencil uses Y; no bit-6 swizzle):
///   linear  off = y*pitch + xb
///   X tile  4 KiB = 512 B x 8 rows, row-major inside the tile
///   Y tile  4 KiB = 128 B x 32 rows of 16 B (OWord) columns:
///           (xb/16)*512 + y*16 + xb%16 inside the tile
///   mips    LOD0 at (0,0), LOD1 at (0, h0), LOD2 at (w1, h0), LODn at
///           (w1, h0 + h2 + .. + h(n-1)), sizes aligned to HALIGN/VALIGN
///           elements; array slices / 3D depth slices QPitch rows apart.
module FakeGpu.RenderSurf

open System
open FakeGpu.Ppgtt

// ---------------------------------------------------------------- formats --

/// Channel data types (RenderFormatTable).
module Ct =
    let [<Literal>] X = 0
    let [<Literal>] Raw = 1
    let [<Literal>] Unorm = 2
    let [<Literal>] Snorm = 3
    let [<Literal>] Ufloat = 4
    let [<Literal>] Sfloat = 5
    let [<Literal>] Ufixed = 6
    let [<Literal>] Sfixed = 7
    let [<Literal>] Uint = 8
    let [<Literal>] Sint = 9
    let [<Literal>] Uscaled = 10
    let [<Literal>] Sscaled = 11

[<AllowNullLiteral>]
type FormatInfo(id: int, name: string, bpb: int, bw: int, bh: int, srgb: bool, compressed: bool, ch: int[]) =
    member _.Id = id
    member _.Name = name
    /// Bits per block (element).
    member _.Bpb = bpb
    member _.Cpp = bpb / 8
    member _.Bw = bw
    member _.Bh = bh
    member _.Srgb = srgb
    member _.Compressed = compressed
    /// Channel c (0 r, 1 g, 2 b, 3 a, 4 l, 5 i, 6 p): type, start bit, bits.
    member _.Type (c: int) = ch.[3 * c]
    member _.Start (c: int) = ch.[3 * c + 1]
    member _.Bits (c: int) = ch.[3 * c + 2]
    member _.Has (c: int) = ch.[3 * c + 2] > 0 && ch.[3 * c] <> Ct.X
    /// The format returns integers (UINT / SINT channels).
    member this.IsInt =
        let mutable r = false
        for c in 0 .. 5 do
            if this.Has c && (this.Type c = Ct.Uint || this.Type c = Ct.Sint) then r <- true
        r
    member this.IsSint =
        let mutable r = false
        for c in 0 .. 5 do
            if this.Has c && this.Type c = Ct.Sint then r <- true
        r

let private formats : FormatInfo[] =
    let a = Array.zeroCreate 512
    for struct (id, name, bpb, bw, bh, srgb, txc, ch) in RenderFormatTable.table do
        a.[id] <- FormatInfo(id, name, bpb, bw, bh, srgb <> 0, txc <> 0, ch)
    a

/// Format info for a SURFACE_FORMAT value (null if unknown).
let format (id: int) = if id >= 0 && id < formats.Length then formats.[id] else null

// ---------------------------------------------------- numeric conversions --

let inline f2u (f: float32) = BitConverter.SingleToUInt32Bits f
let inline u2f (u: uint32) = BitConverter.UInt32BitsToSingle u

let halfToFloat (h: uint32) : float32 = float32 (BitConverter.UInt16BitsToHalf(uint16 h))
let floatToHalf (f: float32) : uint32 = uint32 (BitConverter.HalfToUInt16Bits(Half.op_Explicit f))

/// Unsigned small float (R11G11B10 / R9G9B9E5 style): 5-bit exponent, n-bit mantissa.
let private ufloatToFloat (bits: int) (v: uint64) : float32 =
    let mb = bits - 5
    let m = int (v &&& ((1UL <<< mb) - 1UL))
    let e = int (v >>> mb) &&& 31
    if e = 0 then float32 (float m / float (1 <<< mb) * Math.Pow(2.0, -14.0))
    elif e = 31 then (if m = 0 then Single.PositiveInfinity else Single.NaN)
    else float32 ((1.0 + float m / float (1 <<< mb)) * Math.Pow(2.0, float (e - 15)))

let private floatToUfloat (bits: int) (f: float32) : uint64 =
    let mb = bits - 5
    if Single.IsNaN f then (31UL <<< mb) ||| 1UL
    elif f <= 0.0f then 0UL
    elif Single.IsPositiveInfinity f then 31UL <<< mb
    else
        // via half: same exponent bias, truncate the mantissa (round to nearest even)
        let h = floatToHalf f
        let e = (h >>> 10) &&& 31u
        let m = h &&& 0x3FFu
        let shift = 10 - mb
        let mr = (m + (1u <<< (shift - 1)) - 1u + ((m >>> shift) &&& 1u)) >>> shift
        let v = (uint64 e <<< mb) + uint64 mr
        min v ((31UL <<< mb) - 1UL)

let srgbToLinear (c: float32) =
    if c <= 0.04045f then c / 12.92f else float32 (Math.Pow((float c + 0.055) / 1.055, 2.4))

let linearToSrgb (c: float32) =
    let c = if Single.IsNaN c then 0.0f else max 0.0f (min 1.0f c)
    if c < 0.0031308f then c * 12.92f else float32 (1.055 * Math.Pow(float c, 1.0 / 2.4) - 0.055)

let private extract (b: byte[]) (off: int) (start: int) (bits: int) : uint64 =
    // little-endian bit field of up to 64 bits starting at bit `start`
    let mutable v = 0UL
    let firstByte = start / 8
    let lastByte = (start + bits - 1) / 8
    let mutable acc = 0UL
    let n = lastByte - firstByte + 1
    if n <= 8 then
        for i in 0 .. n - 1 do acc <- acc ||| (uint64 b.[off + firstByte + i] <<< (8 * i))
        v <- acc >>> (start % 8)
    else
        // > 64 bits span (only 64-bit channels at odd offsets): take low 64 bits
        for i in 0 .. 7 do acc <- acc ||| (uint64 b.[off + firstByte + i] <<< (8 * i))
        v <- acc
    if bits >= 64 then v else v &&& ((1UL <<< bits) - 1UL)

let private insert (b: byte[]) (off: int) (start: int) (bits: int) (v: uint64) =
    for i in 0 .. bits - 1 do
        let bit = start + i
        let bi = off + bit / 8
        let m = byte (1 <<< (bit % 8))
        if (v >>> i) &&& 1UL <> 0UL then b.[bi] <- b.[bi] ||| m else b.[bi] <- b.[bi] &&& ~~~m

let private sext (bits: int) (v: uint64) : int64 = if bits >= 64 then int64 v else (int64 (v <<< (64 - bits))) >>> (64 - bits)

/// One channel as a float (unorm/snorm/float/scaled/fixed) or 32-bit int bits (uint/sint).
let private channelValue (t: int) (bits: int) (v: uint64) : uint32 =
    match t with
    | Ct.Unorm -> f2u (float32 (float v / float ((1UL <<< bits) - 1UL)))
    | Ct.Snorm ->
        let s = sext bits v
        f2u (max -1.0f (float32 (float s / float ((1L <<< (bits - 1)) - 1L))))
    | Ct.Sfloat ->
        if bits = 32 then uint32 v
        elif bits = 16 then f2u (halfToFloat (uint32 v))
        elif bits = 64 then f2u (float32 (BitConverter.UInt64BitsToDouble v))
        else uint32 v
    | Ct.Ufloat -> f2u (ufloatToFloat bits v)
    | Ct.Uint -> uint32 v
    | Ct.Sint -> uint32 (int32 (sext bits v))
    | Ct.Uscaled -> f2u (float32 v)
    | Ct.Sscaled -> f2u (float32 (sext bits v))
    | Ct.Ufixed -> f2u (float32 (float v / 65536.0))
    | Ct.Sfixed -> f2u (float32 (float (sext bits v) / 65536.0))
    | _ -> uint32 v

/// Decode the element at b[off..]: RGBA as 32-bit channel values (float bits,
/// or integers for UINT/SINT formats); missing channels are 0 and alpha 1.
/// L, I, A, LA formats expand as the sampler does. sRGB is not decoded here.
let decode (f: FormatInfo) (b: byte[]) (off: int) (out: uint32[]) =
    let one = if f.IsInt then 1u else f2u 1.0f
    out.[0] <- 0u; out.[1] <- 0u; out.[2] <- 0u; out.[3] <- one
    for c in 0 .. 3 do
        if f.Has c then out.[c] <- channelValue (f.Type c) (f.Bits c) (extract b off (f.Start c) (f.Bits c))
    if f.Has 4 then
        let l = channelValue (f.Type 4) (f.Bits 4) (extract b off (f.Start 4) (f.Bits 4))
        out.[0] <- l; out.[1] <- l; out.[2] <- l
    if f.Has 5 then
        let i = channelValue (f.Type 5) (f.Bits 5) (extract b off (f.Start 5) (f.Bits 5))
        out.[0] <- i; out.[1] <- i; out.[2] <- i; out.[3] <- i

let private clampf (lo: float32) (hi: float32) (x: float32) = if Single.IsNaN x then 0.0f else max lo (min hi x)

/// Encode RGBA channel values (float bits / ints as `decode` returns them)
/// into the element at b[off..]; `writeMask` bit c enables channel c (RGBA).
/// Channels the format lacks are ignored; unwritten bits keep their value.
let encode (f: FormatInfo) (v: uint32[]) (writeMask: int) (b: byte[]) (off: int) =
    for c in 0 .. 3 do
        if f.Has c && (writeMask >>> c) &&& 1 <> 0 then
            let bits = f.Bits c
            let x = v.[c]
            let enc =
                match f.Type c with
                | Ct.Unorm ->
                    let m = float ((1UL <<< bits) - 1UL)
                    uint64 (Math.Round(float (clampf 0.0f 1.0f (u2f x)) * m, MidpointRounding.ToEven))
                | Ct.Snorm ->
                    let m = float ((1L <<< (bits - 1)) - 1L)
                    let s = int64 (Math.Round(float (clampf -1.0f 1.0f (u2f x)) * m, MidpointRounding.ToEven))
                    uint64 s &&& ((1UL <<< bits) - 1UL)
                | Ct.Sfloat ->
                    if bits = 32 then uint64 x
                    elif bits = 16 then uint64 (floatToHalf (u2f x))
                    elif bits = 64 then BitConverter.DoubleToUInt64Bits(float (u2f x))
                    else uint64 x
                | Ct.Ufloat -> floatToUfloat bits (u2f x)
                | Ct.Uint ->
                    let m = if bits >= 32 then 0xFFFFFFFFUL else (1UL <<< bits) - 1UL
                    min (uint64 x) m
                | Ct.Sint ->
                    let s = int64 (int32 x)
                    let hi = (1L <<< (bits - 1)) - 1L
                    let lo = -(1L <<< (bits - 1))
                    uint64 (max lo (min hi s)) &&& (if bits >= 64 then UInt64.MaxValue else (1UL <<< bits) - 1UL)
                | Ct.Uscaled -> uint64 (max 0.0f (u2f x))
                | Ct.Sscaled -> uint64 (int64 (u2f x)) &&& ((1UL <<< bits) - 1UL)
                | _ -> uint64 x
            insert b off (f.Start c) bits enc
    // L / I / A-only formats on the render path: write from R (A for alpha-only)
    if f.Has 4 && writeMask &&& 1 <> 0 then
        let t = f.Type 4
        if t = Ct.Unorm then
            let m = float ((1UL <<< f.Bits 4) - 1UL)
            insert b off (f.Start 4) (f.Bits 4) (uint64 (Math.Round(float (clampf 0.0f 1.0f (u2f v.[0])) * m)))
    if f.Has 5 && writeMask &&& 1 <> 0 then
        let t = f.Type 5
        if t = Ct.Unorm then
            let m = float ((1UL <<< f.Bits 5) - 1UL)
            insert b off (f.Start 5) (f.Bits 5) (uint64 (Math.Round(float (clampf 0.0f 1.0f (u2f v.[0])) * m)))

// --------------------------------------------------------- surface state --

module Tile =
    let [<Literal>] Linear = 0
    let [<Literal>] W = 1
    let [<Literal>] X = 2
    let [<Literal>] Y = 3

module SurfType =
    let [<Literal>] S1D = 0
    let [<Literal>] S2D = 1
    let [<Literal>] S3D = 2
    let [<Literal>] Cube = 3
    let [<Literal>] Buffer = 4
    let [<Literal>] Strbuf = 5
    let [<Literal>] Null = 7

/// A decoded RENDER_SURFACE_STATE (or a depth/stencil buffer described the same way).
type Surf =
    { Type: int
      FormatId: int
      Fmt: FormatInfo
      Tile: int
      /// Tiled Resource Mode (0 none, 1 TileYF, 2 TileYS).
      Trm: int
      Width: int
      Height: int
      Depth: int
      Pitch: int
      /// Array / depth slice pitch in element rows.
      QPitch: int
      Base: uint64
      MipCount: int
      MinLod: int
      HAlign: int
      VAlign: int
      IsArray: bool
      MinArray: int
      RtvExtent: int
      XOff: int
      YOff: int
      /// Shader channel selects (R, G, B, A): 0 zero, 1 one, 4 red, 5 green, 6 blue, 7 alpha.
      Scs: int[]
      AuxMode: int
      AuxBase: uint64
      AuxPitch: int
      ClearValueAddrEnable: bool
      ClearValueAddr: uint64
      NumSamples: int
      /// Raw dwords (16).
      Raw: uint32[] }

let private alignEnc (v: uint32) = match v with 1u -> 4 | 2u -> 8 | 3u -> 16 | _ -> 4

/// Decode a 64-byte RENDER_SURFACE_STATE.
let decodeSurfaceState (d: uint32[]) : Surf =
    let dw i = if i < d.Length then d.[i] else 0u
    let ty = int (dw 0 >>> 29)
    let fid = int ((dw 0 >>> 18) &&& 0x3FFu)
    let width = int (dw 2 &&& 0x3FFFu)
    let height = int ((dw 2 >>> 16) &&& 0x3FFFu)
    let depth = int (dw 3 >>> 21)
    let pitch = int (dw 3 &&& 0x3FFFFu) + 1
    let w, h, dep =
        if ty = SurfType.Buffer || ty = SurfType.Strbuf then
            // buffer: entries-1 = depth[26:21]:height[20:7]:width[6:0]
            let n = ((depth &&& 0x7FF) <<< 21) ||| (height <<< 7) ||| (width &&& 0x7F)
            n + 1, 1, 1
        else width + 1, height + 1, depth + 1
    { Type = ty
      FormatId = fid
      Fmt = format fid
      Tile = int ((dw 0 >>> 12) &&& 3u)
      Trm = int ((dw 5 >>> 18) &&& 3u)
      Width = w
      Height = h
      Depth = dep
      Pitch = pitch
      QPitch = int (dw 1 &&& 0x7FFFu) <<< 2
      Base = uint64 (dw 8) ||| (uint64 (dw 9) <<< 32)
      MipCount = int (dw 5 &&& 0xFu)
      MinLod = int ((dw 5 >>> 4) &&& 0xFu)
      HAlign = alignEnc ((dw 0 >>> 14) &&& 3u)
      VAlign = alignEnc ((dw 0 >>> 16) &&& 3u)
      IsArray = dw 0 &&& (1u <<< 28) <> 0u
      MinArray = int ((dw 4 >>> 18) &&& 0x7FFu)
      RtvExtent = int ((dw 4 >>> 7) &&& 0x7FFu)
      XOff = int ((dw 5 >>> 25) &&& 0x7Fu) * 4
      YOff = int ((dw 5 >>> 21) &&& 7u) * 4
      Scs = [| int ((dw 7 >>> 25) &&& 7u); int ((dw 7 >>> 22) &&& 7u); int ((dw 7 >>> 19) &&& 7u); int ((dw 7 >>> 16) &&& 7u) |]
      AuxMode = int (dw 6 &&& 7u)
      AuxBase = (uint64 (dw 10) ||| (uint64 (dw 11) <<< 32)) &&& ~~~0xFFFUL
      AuxPitch = int ((dw 6 >>> 3) &&& 0x1FFu) + 1
      ClearValueAddrEnable = dw 10 &&& (1u <<< 10) <> 0u
      ClearValueAddr = (uint64 (dw 12) ||| (uint64 (dw 13 &&& 0xFFFFu) <<< 32)) &&& ~~~0x3FUL
      NumSamples = 1 <<< int ((dw 4 >>> 3) &&& 7u)
      Raw = Array.copy d }

/// Read the 16-dword surface state at `va`.
let readSurfaceState (mem: GtMem) (space: Space) (va: uint64) : Surf =
    let b = Array.zeroCreate 64
    mem.Read(space, va, b, 0, 64) |> ignore
    decodeSurfaceState (Array.init 16 (fun i -> BitConverter.ToUInt32(b, 4 * i)))

/// Size of LOD l in pixels (at least 1).
let lodSize (s: Surf) (l: int) = max 1 (s.Width >>> l), max 1 (s.Height >>> l), (if s.Type = SurfType.S3D then max 1 (s.Depth >>> l) else s.Depth)

let private alignUp (v: int) (a: int) = (v + a - 1) / a * a

/// Element (block) size of a LOD, aligned for the 2D layout.
let private lodAligned (s: Surf) (l: int) =
    let w, h, _ = lodSize s l
    let bw, bh = (if isNull s.Fmt then 1, 1 else s.Fmt.Bw, s.Fmt.Bh)
    alignUp ((w + bw - 1) / bw) s.HAlign, alignUp ((h + bh - 1) / bh) s.VAlign

/// Element offset (x, y) of LOD l inside an array slice (GFX4_2D layout).
let lodOffset (s: Surf) (l: int) : int * int =
    if l = 0 then 0, 0
    else
        let _, h0 = lodAligned s 0
        if l = 1 then 0, h0
        else
            let w1, _ = lodAligned s 1
            let mutable y = h0
            for k in 2 .. l - 1 do
                let _, hk = lodAligned s k
                y <- y + hk
            w1, y

/// QPitch in element rows (falls back to the full mip chain height when 0).
let qpitchRows (s: Surf) =
    if s.QPitch > 0 then s.QPitch
    else
        let _, h0 = lodAligned s 0
        if s.MipCount = 0 then h0
        else
            let _, h1 = lodAligned s 1
            let mutable t = h1
            for k in 2 .. s.MipCount do
                let _, hk = lodAligned s k
                t <- t + hk
            h0 + max h1 t

/// Byte offset (from Base) of element-row y, byte xb of the surface's
/// 2D element space, per tiling.
let tiledOffset (tile: int) (pitch: int) (xb: int64) (y: int64) : int64 =
    match tile with
    | Tile.W ->
        // ISL tilew_swiz: 64x64 logical stencil bytes, two rows
        // interleaved per physical pitch. Bits 5..11 = y[5:2], x[5:3].
        let tileBase = (y / 64L * (int64 pitch / 128L) + xb / 64L) * 4096L
        tileBase + ((xb &&& 56L) <<< 6) + ((y &&& 60L) <<< 3)
        + ((xb &&& 4L) <<< 2) + ((y &&& 2L) <<< 2)
        + ((xb &&& 2L) <<< 1) + ((y &&& 1L) <<< 1) + (xb &&& 1L)
    | Tile.X ->
        let tilesPerRow = int64 pitch / 512L
        (y / 8L * tilesPerRow + xb / 512L) * 4096L + (y % 8L) * 512L + xb % 512L
    | Tile.Y ->
        let tilesPerRow = int64 pitch / 128L
        (y / 32L * tilesPerRow + xb / 128L) * 4096L + (xb % 128L) / 16L * 512L + (y % 32L) * 16L + xb % 16L
    | _ -> y * int64 pitch + xb

/// GPU VA of element (ex, ey) of slice `slice` at LOD `lod` (element coordinates).
let elementVa (s: Surf) (ex: int) (ey: int) (slice: int) (lod: int) : uint64 =
    let ox, oy = lodOffset s lod
    let x = ex + ox + s.XOff
    let y = ey + oy + s.YOff + slice * qpitchRows s
    let cpp = if isNull s.Fmt then 4 else s.Fmt.Cpp
    s.Base + uint64 (tiledOffset s.Tile s.Pitch (int64 x * int64 cpp) (int64 y))

/// Small per-draw cache of guest pages for texel access (reads through the
/// engine's space; writes go through GtMem and update the cache).
type TexMem(mem: GtMem, space: Space) =
    let buf = Array.zeroCreate<byte> 16
    member _.Mem = mem
    member _.Space = space
    member _.Buf = buf
    member _.ReadElem(va: uint64, n: int) : byte[] =
        mem.Read(space, va, buf, 0, n) |> ignore
        buf
    member _.WriteElem(va: uint64, src: byte[], n: int) =
        mem.Write(space, va, src, 0, n) |> ignore
