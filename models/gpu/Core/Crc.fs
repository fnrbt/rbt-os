/// Pipe CRC (gen9+ "HSW style" CRC unit): with PIPE_CRC_CTL(pipe) enabled,
/// at the end of every frame the hardware latches a CRC of the selected
/// source into PIPE_CRC_RES(pipe) and raises GEN8_PIPE_CDCLK_CRC_DONE.
/// i915 exposes it as debugfs crtc-N/crc (IGT igt_pipe_crc_*), which tests use
/// to compare what the pipe *scans out* for two ways of drawing the same
/// picture.  So the value must be (a) stable for identical output and
/// (b) a function of the composited pixels only, not of how they were made:
///
///   source DMUX ("pipe", the default): pipe background (SKL_BOTTOM_COLOR),
///     universal planes 1..7 bottom to top at PLANE_POS/PLANE_SIZE (alpha
///     blended when PLANE_COLOR_CTL enables it), cursor on top (ARGB,
///     premultiplied); window = PIPESRC.
///   source PLANE_n: plane n alone over black.
///
/// The CRC is CRC-32 over 8-bit R,G,B of every pixel, row-major (the real
/// hardware CRC polynomial/width differ; no test depends on absolute values).
/// Formats: XRGB/ARGB 8888 (both orders), XRGB 2101010, RGB565; linear,
/// X and Y tiled.  Plane/pipe scalers are not modelled (scaled planes are
/// composited unscaled).
module FakeGpu.Crc

open System
open FakeGpu.Regs

let PIPE_CRC_CTL (pipe: int) = 0x60050 + 0x1000 * pipe
let PIPE_CRC_RES (pipe: int) = 0x60064 + 0x1000 * pipe
let PIPE_CRC_ENABLE = 1u <<< 31
let GEN8_PIPE_CDCLK_CRC_DONE = 1u <<< 28

let private crcTable =
    Array.init 256 (fun n ->
        let mutable c = uint32 n
        for _ in 0 .. 7 do
            c <- if c &&& 1u <> 0u then 0xEDB88320u ^^^ (c >>> 1) else c >>> 1
        c)

let private tiledOffset (tile: uint32) (stride: int64) (xb: int64) (y: int64) =
    match tile with
    | 0x400u ->
        let tilesPerRow = stride / 512L
        (y / 8L * tilesPerRow + xb / 512L) * 4096L + (y % 8L) * 512L + xb % 512L
    | 0x1000u ->
        let tilesPerRow = stride / 128L
        (y / 32L * tilesPerRow + xb / 128L) * 4096L + ((xb % 128L) / 16L) * 512L + (y % 32L) * 16L + xb % 16L
    | _ -> y * stride + xb

/// Surface bytes as the plane engine fetches them: through the GGTT, or on
/// display 13 for tiled surfaces through the DPT (Dpt.fs).
let private readGgtt (g: Gpu) (tile: uint32) (address: int64) (dst: byte[]) (count: int) =
    Dpt.read g (g.Desc.DisplayVer >= 13 && tile <> 0u) address 0L dst 0 count

/// One layer to composite: window in pipe coordinates and a pixel fetch
/// returning premultiplied ARGB (alpha in bits 31:24).
type private Layer =
    { X: int; Y: int; W: int; H: int
      Fetch: int -> int -> uint32
      Blend: bool }

let PLANE_CTL_YUV420_Y_PLANE = 1u <<< 19

/// Read `rows` rows of a plane surface into a fresh buffer; None if unmapped.
let private readSurface (g: Gpu) (surf: int64) (stride: int64) (tile: uint32) (rows: int64) (rowEndBytes: int64) =
    let unit = match tile with 0x400u -> 8L | 0x1000u -> 32L | _ -> 1L
    // Linear: the last row ends at its last fetched byte; PLANE_OFFSET.x may
    // run past the stride (the remainder of a 4K-aligned surface base), and
    // the linear fetch simply continues into the next row's bytes.
    let total =
        if unit = 1L then stride * (rows - 1L) + max stride rowEndBytes
        else stride * ((rows + unit - 1L) / unit * unit)
    if stride = 0L || total <= 0L || total > 256L * 1024L * 1024L then None
    else
        let b = Array.zeroCreate<byte> (int total)
        if readGgtt g tile surf b (int total) then Some b else None

/// NV12 (ICL+ planar): this plane carries the interleaved CbCr surface at
/// half resolution; the linked Y plane (PLANE_CTL YUV420_Y_PLANE) on the
/// same pipe carries luma.  YCbCr -> RGB per PLANE_COLOR_CTL: CSC mode
/// (601/709/2020; HDR planes use the input CSC, programmed by i915 with the
/// same encodings, 709 assumed) and the range (limited unless
/// YUV_RANGE_CORRECTION_DISABLE).
let private nv12Plane (g: Gpu) (pipe: int) (plane: int) (_buf: byte[] ref) : Layer option =
    let b = 0x70180 + pipe * 0x1000 + plane * 0x100
    let yb =
        [ 0 .. 6 ] |> List.map (fun p -> 0x70180 + pipe * 0x1000 + p * 0x100)
        |> List.tryFind (fun r -> let c = g.U32 r in c &&& I915_PLANE_CTL_ENABLE <> 0u && c &&& PLANE_CTL_YUV420_Y_PLANE <> 0u)
    match yb with
    | None -> None
    | Some yb ->
        let size = g.U32(b + 0x10)
        let w = int (size &&& 0xFFFFu) + 1
        let h = int (size >>> 16) + 1
        let pos = g.U32(b + 0x0C)
        let px, py = int (pos &&& 0xFFFFu), int (pos >>> 16)
        let tileOf r = g.U32 r &&& I915_PLANE_CTL_TILED_MASK
        let strideOf r = int64 (g.U32(r + 0x8) &&& I915_PLANE_STRIDE_MASK) * int64 (strideUnitForTile (tileOf r))
        let surfOf (r: int) (pl: int) = int64 (g.U32(I915_PLANE_SURFLIVE pipe pl) &&& I915_PLANE_SURF_ADDR_MASK)
        let yPlane = (yb - 0x70180 - pipe * 0x1000) / 0x100
        let yTile, uvTile = tileOf yb, tileOf b
        let yStride, uvStride = strideOf yb, strideOf b
        let yOff, uvOff = g.U32(yb + 0x24), g.U32(b + 0x24)
        let yox, yoy = int64 (yOff &&& 0xFFFFu), int64 (yOff >>> 16)
        let cox, coy = int64 (uvOff &&& 0xFFFFu), int64 (uvOff >>> 16)
        match readSurface g (surfOf yb yPlane) yStride yTile (yoy + int64 h) (yox + int64 w),
              readSurface g (surfOf b plane) uvStride uvTile (coy + int64 ((h + 1) / 2)) ((cox + int64 ((w + 1) / 2)) * 2L) with
        | Some ys, Some uvs ->
            let cc = g.U32(b + 0x4C)
            let full = cc &&& (1u <<< 28) <> 0u
            // (Kr, Kb) of the encoding
            let kr, kb =
                match (cc >>> 17) &&& 7u with
                | 1u -> 0.299, 0.114
                | 3u -> 0.2627, 0.0593
                | _ -> 0.2126, 0.0722
            let kg = 1.0 - kr - kb
            let clamp (v: float) = if v < 0.0 then 0u elif v > 255.0 then 255u else uint32 (Math.Round v)
            let fetch (x: int) (y: int) =
                let yv = float ys.[int (tiledOffset yTile yStride (yox + int64 x) (yoy + int64 y))]
                let co = int (tiledOffset uvTile uvStride ((cox + int64 (x / 2)) * 2L) (coy + int64 (y / 2)))
                let cb, cr = float uvs.[co] - 128.0, float uvs.[co + 1] - 128.0
                let yy, cb, cr =
                    if full then yv, cb, cr
                    else (yv - 16.0) * 255.0 / 219.0, cb * 255.0 / 224.0, cr * 255.0 / 224.0
                let r = yy + 2.0 * (1.0 - kr) * cr
                let bb = yy + 2.0 * (1.0 - kb) * cb
                let gg = (yy - kr * r - kb * bb) / kg
                0xFF000000u ||| (clamp r <<< 16) ||| (clamp gg <<< 8) ||| clamp bb
            Some { X = px; Y = py; W = w; H = h; Fetch = fetch; Blend = false }
        | _ -> None

let private universalPlane (g: Gpu) (pipe: int) (plane: int) (buf: byte[] ref) : Layer option =
    let b = 0x70180 + pipe * 0x1000 + plane * 0x100
    let ctl = g.U32 b
    let fmt = (ctl >>> 24) &&& 0xFu
    let tile = ctl &&& I915_PLANE_CTL_TILED_MASK
    if ctl &&& I915_PLANE_CTL_ENABLE = 0u then None
    elif ctl &&& PLANE_CTL_YUV420_Y_PLANE <> 0u then None        // slave Y plane: read through its UV master
    elif fmt = 1u then nv12Plane g pipe plane buf
    elif (fmt <> 4u && fmt <> 2u && fmt <> 14u) || (tile <> 0u && tile <> 0x400u && tile <> 0x1000u) then None
    else
        let bpp = if fmt = 14u then 2 else 4
        let rgbx = ctl &&& (1u <<< 20) <> 0u
        let stride = int64 (g.U32(b + 0x8) &&& I915_PLANE_STRIDE_MASK) * int64 (strideUnitForTile tile)
        let size = g.U32(b + 0x10)
        let w = int (size &&& 0xFFFFu) + 1
        let h = int (size >>> 16) + 1
        let pos = g.U32(b + 0x0C)
        let px, py = int (pos &&& 0xFFFFu), int (pos >>> 16)
        let offs = g.U32(b + 0x24)
        let ox, oy = int64 (offs &&& 0xFFFFu), int64 (offs >>> 16)
        let alphaMode = (g.U32(b + 0x4C) >>> 4) &&& 3u
        let surf = int64 (g.U32(I915_PLANE_SURFLIVE pipe plane) &&& I915_PLANE_SURF_ADDR_MASK)
        let rows = match tile with 0x400u -> 8L | 0x1000u -> 32L | _ -> 1L
        let total =
            if rows = 1L then stride * (oy + int64 h - 1L) + max stride ((ox + int64 w) * int64 bpp)
            else stride * ((oy + int64 h + rows - 1L) / rows * rows)
        if stride = 0L || total <= 0L || total > 256L * 1024L * 1024L then None
        else
            if buf.Value.Length < int total then buf.Value <- Array.zeroCreate (int total)
            let src = buf.Value
            if not (readGgtt g tile surf src (int total)) then None
            else
                let fetch (x: int) (y: int) =
                    let o = int (tiledOffset tile stride ((ox + int64 x) * int64 bpp) (oy + int64 y))
                    if fmt = 14u then
                        let v = int src.[o] ||| (int src.[o + 1] <<< 8)
                        let r = ((v >>> 11) &&& 0x1F) * 255 / 31
                        let gg = ((v >>> 5) &&& 0x3F) * 255 / 63
                        let bb = (v &&& 0x1F) * 255 / 31
                        0xFF000000u ||| (uint32 r <<< 16) ||| (uint32 gg <<< 8) ||| uint32 bb
                    elif fmt = 2u then
                        let v = BitConverter.ToUInt32(src, o)
                        let hi = (v >>> 22) &&& 0x3FFu
                        let lo = v &&& 0x3FFu
                        let r = (if rgbx then lo else hi) >>> 2
                        let bb = (if rgbx then hi else lo) >>> 2
                        0xFF000000u ||| (r <<< 16) ||| ((((v >>> 12) &&& 0x3FFu) >>> 2) <<< 8) ||| bb
                    else
                        let r = if rgbx then src.[o] else src.[o + 2]
                        let bb = if rgbx then src.[o + 2] else src.[o]
                        let a = if alphaMode = 0u then 0xFFuy else src.[o + 3]
                        let mulA (c: byte) = if alphaMode = 2u then uint32 c * uint32 a / 255u else uint32 c   // SW_PREMULTIPLY: straight alpha in memory
                        (uint32 a <<< 24) ||| (mulA r <<< 16) ||| (mulA src.[o + 1] <<< 8) ||| mulA bb
                Some { X = px; Y = py; W = w; H = h; Fetch = fetch; Blend = alphaMode <> 0u }

let private cursor (g: Gpu) (pipe: int) (buf: byte[] ref) : Layer option =
    let cntr = g.U32(0x70080 + 0x1000 * pipe)
    let size = match cntr &&& 0x27u with 0x27u | 0x07u -> 64 | 0x22u | 0x02u -> 128 | 0x23u | 0x03u -> 256 | _ -> 0
    if size = 0 then None
    else
        let argb = cntr &&& 0x20u <> 0u
        let pos = g.U32(0x70088 + 0x1000 * pipe)
        let x = int (pos &&& 0x7FFFu) * (if pos &&& 0x8000u <> 0u then -1 else 1)
        let y = int ((pos >>> 16) &&& 0x7FFFu) * (if pos &&& 0x80000000u <> 0u then -1 else 1)
        let basea = int64 (g.U32(0x70084 + 0x1000 * pipe) &&& 0xFFFFF000u)
        let total = size * size * 4
        if buf.Value.Length < total then buf.Value <- Array.zeroCreate total
        let src = buf.Value
        if not (readGgtt g 0u basea src total) then None
        else
            let fetch (cx: int) (cy: int) =
                let v = BitConverter.ToUInt32(src, (cy * size + cx) * 4)
                if argb then v else v ||| 0xFF000000u
            Some { X = x; Y = y; W = size; H = size; Fetch = fetch; Blend = argb }

/// Composite the CRC source of `pipe` and return its CRC, or None when the
/// source cannot be read (nothing latched then).
let compute (g: Gpu) (pipe: int) : uint32 option =
    let ctl = g.U32(PIPE_CRC_CTL pipe)
    let src = (ctl >>> 28) &&& 7u
    let srcSize = g.U32(0x6001C + 0x1000 * pipe)
    let w = int (srcSize >>> 16) + 1
    let h = int (srcSize &&& 0xFFFFu) + 1
    if w <= 1 || h <= 1 || w > 8192 || h > 8192 then None
    else
        // PLANE_n source numbering (bits 30:28): 0->1, 2->2, 6->3, 7->4, 5->5, 3->6, 1->7; 4 = DMUX
        let planeOf = function 0u -> 1 | 2u -> 2 | 6u -> 3 | 7u -> 4 | 5u -> 5 | 3u -> 6 | 1u -> 7 | _ -> 0
        let bufs = Array.init 9 (fun _ -> ref Array.empty<byte>)
        let layers =
            if src = 4u then
                [ for p in 0 .. 6 do
                    match universalPlane g pipe p bufs.[p] with Some l -> yield l | None -> ()
                  match cursor g pipe bufs.[8] with Some l -> yield l | None -> () ]
            else
                let n = planeOf src
                if n = 0 then [] else (universalPlane g pipe (n - 1) bufs.[n - 1] |> Option.toList)
        let bottom =
            if src = 4u then
                let c = g.U32(0x70034 + 0x1000 * pipe)
                ((c >>> 22) &&& 0xFFu) <<< 16 ||| (((c >>> 12) &&& 0xFFu) <<< 8) ||| ((c >>> 2) &&& 0xFFu)
            else 0u
        let row = Array.zeroCreate<uint32> w
        let mutable crc = 0xFFFFFFFFu
        for y in 0 .. h - 1 do
            Array.Fill(row, bottom)
            for l in layers do
                let ly = y - l.Y
                if ly >= 0 && ly < l.H then
                    let x0 = max 0 l.X
                    let x1 = min w (l.X + l.W)
                    for x in x0 .. x1 - 1 do
                        let s = l.Fetch (x - l.X) ly
                        if not l.Blend || s >>> 24 = 0xFFu then row.[x] <- s &&& 0xFFFFFFu
                        else
                            let a = s >>> 24
                            let d = row.[x]
                            let ch (sh: int) =
                                let sc = (s >>> sh) &&& 0xFFu
                                let dc = (d >>> sh) &&& 0xFFu
                                min 255u (sc + dc * (255u - a) / 255u)
                            row.[x] <- (ch 16 <<< 16) ||| (ch 8 <<< 8) ||| ch 0
            for x in 0 .. w - 1 do
                let p = row.[x]
                crc <- crcTable.[int ((crc ^^^ (p >>> 16)) &&& 0xFFu)] ^^^ (crc >>> 8)
                crc <- crcTable.[int ((crc ^^^ (p >>> 8)) &&& 0xFFu)] ^^^ (crc >>> 8)
                crc <- crcTable.[int ((crc ^^^ p) &&& 0xFFu)] ^^^ (crc >>> 8)
        Some(crc ^^^ 0xFFFFFFFFu)

/// Vblank hook: latch the CRC of the frame just finished.
let onVblank (g: Gpu) (pipe: int) =
    if pipe >= 0 && pipe < 4 && g.U32(PIPE_CRC_CTL pipe) &&& PIPE_CRC_ENABLE <> 0u then
        let crc =
            try compute g pipe
            with e ->
                // A model gap must not stop vblank processing: log it and
                // produce no CRC (i915 then times out on this one sample).
                g.Log("[vfio-fakegpu] i915 crc: pipe " + string pipe + " not computed: " + e.Message)
                None
        match crc with
        | Some c ->
            g.Put(PIPE_CRC_RES pipe, c)
            Irq.pipeEvent g pipe GEN8_PIPE_CDCLK_CRC_DONE |> ignore
        | None -> ()

let wanted (g: Gpu) (pipe: int) =
    pipe >= 0 && pipe < 4 && g.U32(PIPE_CRC_CTL pipe) &&& PIPE_CRC_ENABLE <> 0u
