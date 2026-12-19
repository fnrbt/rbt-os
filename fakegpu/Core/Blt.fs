/// Gen12 (TGL/ADL) blitter (BCS) 2D commands: XY_SRC_COPY_BLT, XY_COLOR_BLT,
/// XY_FAST_COPY_BLT, XY_FAST_COLOR_BLT, XY_BLOCK_COPY_BLT, executed on guest
/// memory through the engine's address space.
///
/// Layouts (Gen12 has no bit-6 swizzle):
///   linear   offset = y*pitch + x*cpp
///   X tile   4 KiB = 512 B x 8 rows, row-major inside the tile
///   Y tile   4 KiB = 128 B x 32 rows of 16 B (OWord) columns:
///            (xb/16)*512 + y*16 + xb%16 inside the tile
/// Command layouts: Mesa genxml gen120.xml (XY_BLOCK_COPY_BLT,
/// XY_FAST_COLOR_BLT), IGT lib/intel_reg.h + lib/intel_blt.c (XY_FAST_COPY,
/// XY_SRC_COPY, XY_COLOR_BLT), i915 intel_gpu_commands.h.  x2/y2 are
/// exclusive.  XY_SRC_COPY/XY_COLOR "tiled" means X unless BCS_SWCTRL
/// selects Y (bit 0 source, bit 1 destination).
module FakeGpu.Blt

open System
open FakeGpu.Ppgtt

type Tiling =
    | Linear
    | TileX
    | TileY
    | Tile4
    | Tile64

type Surface = { Base: uint64; Pitch: int64; Tiling: Tiling; Cpp: int }

/// Result of one blitter command.
type BltResult =
    | Done of costNs: int64
    /// A command (or mode) the model does not execute: lint, then the engine
    /// treats it as a hang.
    | Unsupported of string

/// Byte runs covering bytes [xb, xb+n) of row y: (va, offset in the row, length).
let private rowRuns (s: Surface) (y: int) (xb: int64) (n: int64) (f: uint64 -> int -> int -> unit) =
    match s.Tiling with
    | Linear -> f (s.Base + uint64 (int64 y * s.Pitch + xb)) 0 (int n)
    | TileX | TileY ->
        let tw, th = (if s.Tiling = TileX then 512L, 8 else 128L, 32)
        let mutable done' = 0L
        while done' < n do
            let x = xb + done'
            let tileRow = int64 (y / th) * s.Pitch * int64 th
            let tileCol = (x / tw) * 4096L
            let inX = x % tw
            let off, run =
                if s.Tiling = TileX then int64 (y % th) * 512L + inX, tw - inX
                else (inX / 16L) * 512L + int64 (y % th) * 16L + inX % 16L, 16L - inX % 16L
            let len = min run (n - done')
            f (s.Base + uint64 (tileRow + tileCol + off)) (int done') (int len)
            done' <- done' + len
    | _ -> ()

let private readRow (mem: GtMem) (sp: Space) (s: Surface) (y: int) (x: int) (w: int) =
    let buf = Array.zeroCreate<byte> (w * s.Cpp)
    rowRuns s y (int64 x * int64 s.Cpp) (int64 (w * s.Cpp)) (fun va off len -> mem.Read(sp, va, buf, off, len) |> ignore)
    buf

let private writeRow (mem: GtMem) (sp: Space) (s: Surface) (y: int) (x: int) (buf: byte[]) =
    rowRuns s y (int64 x * int64 s.Cpp) (int64 buf.Length) (fun va off len -> mem.Write(sp, va, buf, off, len) |> ignore)

let private s16 (v: uint32) = int (int16 (uint16 v))
let private addr (lo: uint32) (hi: uint32) = (uint64 hi <<< 32) ||| uint64 lo

/// ROP3 applied bytewise: bit (P<<2 | S<<1 | D) of `rop` gives the result.
let private rop3 (rop: int) (p: byte) (s: byte) (d: byte) =
    let mutable r = 0
    for i in 0..7 do
        let pb = (int p >>> i) &&& 1
        let sb = (int s >>> i) &&& 1
        let db = (int d >>> i) &&& 1
        r <- r ||| (((rop >>> ((pb <<< 2) ||| (sb <<< 1) ||| db)) &&& 1) <<< i)
    byte r

/// Byte mask for 32 bpp writes (WRITE_RGB = bytes 0..2, WRITE_ALPHA = byte 3).
let private writeMask (cpp: int) (dw0: uint32) =
    if cpp <> 4 then [| true; true; true; true |]
    else
        let rgb = dw0 &&& (1u <<< 20) <> 0u
        let a = dw0 &&& (1u <<< 21) <> 0u
        [| rgb; rgb; rgb; a |]

let private costOf (bytes: int64) = 200L + bytes / 8L

/// Copy a w x h rectangle (optionally through a ROP / write mask).
let private copyRect (mem: GtMem) (sp: Space) (src: Surface) (sx: int) (sy: int)
                     (dst: Surface) (dx: int) (dy: int) (w: int) (h: int) (rop: int) (mask: bool[]) =
    let simple = rop = 0xCC && Array.forall id mask
    // Overlapping copies within one surface: pick the row order that is safe.
    let rows = if src.Base = dst.Base && sy < dy then [ h - 1 .. -1 .. 0 ] else [ 0 .. h - 1 ]
    for r in rows do
        let sb = readRow mem sp src (sy + r) sx w
        if simple then writeRow mem sp dst (dy + r) dx sb
        else
            let db = readRow mem sp dst (dy + r) dx w
            for i in 0 .. db.Length - 1 do
                if mask.[i % mask.Length] then db.[i] <- rop3 rop 0uy sb.[i] db.[i]
            writeRow mem sp dst (dy + r) dx db
    costOf (int64 w * int64 h * int64 dst.Cpp * (if simple then 2L else 3L))

let private fillRect (mem: GtMem) (sp: Space) (dst: Surface) (x1: int) (y1: int) (w: int) (h: int)
                     (color: byte[]) (rop: int) (mask: bool[]) =
    let simple = rop = 0xF0 && Array.forall id mask
    let pattern = Array.init (w * dst.Cpp) (fun i -> color.[i % dst.Cpp])
    for r in 0 .. h - 1 do
        if simple then writeRow mem sp dst (y1 + r) x1 pattern
        else
            let db = readRow mem sp dst (y1 + r) x1 w
            for i in 0 .. db.Length - 1 do
                if mask.[i % mask.Length] then db.[i] <- rop3 rop pattern.[i] 0uy db.[i]
            writeRow mem sp dst (y1 + r) x1 db
    costOf (int64 w * int64 h * int64 dst.Cpp)

let private legacyCpp (depth: uint32) = match depth with 0u -> 1 | 1u | 2u -> 2 | _ -> 4

/// BCS_SWCTRL (0x22200) bits: 0 = source Y-major, 1 = destination Y-major.
let private legacyTiling (tiled: bool) (yBit: bool) = if not tiled then Linear elif yBit then TileY else TileX

/// Pitch: bytes for linear, dwords for tiled surfaces (XY_SRC_COPY, XY_COLOR, XY_FAST_COPY).
let private pitchOf (t: Tiling) (p: int) = if t = Linear then int64 p else int64 p * 4L

let private fastTiling (field: uint32) (newY: bool) =
    match field with
    | 0u -> Linear
    | 1u -> TileX
    | 2u -> if newY then Tile4 else TileY
    | _ -> Tile64

let private fastCpp (d: uint32) = match d with 0u -> Some 1 | 1u -> Some 2 | 3u -> Some 4 | 4u -> Some 8 | 5u -> Some 16 | _ -> None
let private blockCpp (d: uint32) = match d with 0u -> Some 1 | 1u -> Some 2 | 2u -> Some 4 | 3u -> Some 8 | 4u -> Some 12 | 5u -> Some 16 | _ -> None
let private blockTiling (f: uint32) = match f with 0u -> Linear | 1u -> TileY | 2u -> Tile4 | _ -> Tile64

let private supported (ts: Tiling list) = ts |> List.forall (fun t -> t = Linear || t = TileX || t = TileY)

/// Execute one 2D command (`c` holds the whole command, dword 0 first).
let exec (mem: GtMem) (sp: Space) (bcsSwctrl: uint32) (c: uint32[]) : BltResult =
    let op = (c.[0] >>> 22) &&& 0x7Fu
    let dw i = if i < c.Length then c.[i] else 0u
    match op with
    | 0x53u when c.Length >= 10 ->                                   // XY_SRC_COPY_BLT
        let depth = (dw 1 >>> 24) &&& 3u
        let cpp = legacyCpp depth
        let dt = legacyTiling (dw 0 &&& (1u <<< 11) <> 0u) (bcsSwctrl &&& 2u <> 0u)
        let st = legacyTiling (dw 0 &&& (1u <<< 15) <> 0u) (bcsSwctrl &&& 1u <> 0u)
        let dst = { Base = addr (dw 4) (dw 5); Pitch = pitchOf dt (s16 (dw 1)); Tiling = dt; Cpp = cpp }
        let src = { Base = addr (dw 8) (dw 9); Pitch = pitchOf st (s16 (dw 7)); Tiling = st; Cpp = cpp }
        let x1, y1 = s16 (dw 2), s16 (dw 2 >>> 16)
        let x2, y2 = s16 (dw 3), s16 (dw 3 >>> 16)
        let sx, sy = s16 (dw 6), s16 (dw 6 >>> 16)
        let w, h = x2 - x1, y2 - y1
        if w <= 0 || h <= 0 then Done 100L
        else Done(copyRect mem sp src sx sy dst x1 y1 w h (int ((dw 1 >>> 16) &&& 0xFFu)) (writeMask cpp (dw 0)))
    | 0x50u when c.Length >= 7 ->                                    // XY_COLOR_BLT
        let depth = (dw 1 >>> 24) &&& 3u
        let cpp = legacyCpp depth
        let dt = legacyTiling (dw 0 &&& (1u <<< 11) <> 0u) (bcsSwctrl &&& 2u <> 0u)
        let dst = { Base = addr (dw 4) (dw 5); Pitch = pitchOf dt (s16 (dw 1)); Tiling = dt; Cpp = cpp }
        let x1, y1 = s16 (dw 2), s16 (dw 2 >>> 16)
        let x2, y2 = s16 (dw 3), s16 (dw 3 >>> 16)
        let w, h = x2 - x1, y2 - y1
        if w <= 0 || h <= 0 then Done 100L
        else Done(fillRect mem sp dst x1 y1 w h (BitConverter.GetBytes(dw 6)) (int ((dw 1 >>> 16) &&& 0xFFu)) (writeMask cpp (dw 0)))
    | 0x42u when c.Length >= 10 ->                                   // XY_FAST_COPY_BLT
        match fastCpp ((dw 1 >>> 24) &&& 7u) with
        | None -> Unsupported $"XY_FAST_COPY_BLT color depth {(dw 1 >>> 24) &&& 7u}"
        | Some cpp ->
            let dt = fastTiling ((dw 0 >>> 13) &&& 3u) (dw 1 &&& (1u <<< 30) <> 0u)
            let st = fastTiling ((dw 0 >>> 20) &&& 3u) (dw 1 &&& (1u <<< 31) <> 0u)
            if not (supported [ dt; st ]) then Unsupported $"XY_FAST_COPY_BLT tiling src={st} dst={dt}"
            else
                let dst = { Base = addr (dw 4) (dw 5); Pitch = pitchOf dt (int (dw 1 &&& 0xFFFFu)); Tiling = dt; Cpp = cpp }
                let src = { Base = addr (dw 8) (dw 9); Pitch = pitchOf st (int (dw 7 &&& 0xFFFFu)); Tiling = st; Cpp = cpp }
                let x1, y1 = s16 (dw 2), s16 (dw 2 >>> 16)
                let x2, y2 = s16 (dw 3), s16 (dw 3 >>> 16)
                let sx, sy = s16 (dw 6), s16 (dw 6 >>> 16)
                let w, h = x2 - x1, y2 - y1
                if w <= 0 || h <= 0 then Done 100L
                else Done(copyRect mem sp src sx sy dst x1 y1 w h 0xCC [| true |])
    | 0x41u when c.Length >= 12 ->                                   // XY_BLOCK_COPY_BLT
        if (dw 0 >>> 12) &&& 3u <> 0u then Unsupported $"XY_BLOCK_COPY_BLT special mode {(dw 0 >>> 12) &&& 3u}"
        elif (dw 1 >>> 18) &&& 7u <> 0u || (dw 8 >>> 18) &&& 7u <> 0u then Unsupported "XY_BLOCK_COPY_BLT aux (compression) mode"
        else
        match blockCpp ((dw 0 >>> 19) &&& 7u) with
        | None -> Unsupported $"XY_BLOCK_COPY_BLT color depth {(dw 0 >>> 19) &&& 7u}"
        | Some cpp ->
            let dt = blockTiling (dw 1 >>> 30)
            let st = blockTiling (dw 8 >>> 30)
            if not (supported [ dt; st ]) then Unsupported $"XY_BLOCK_COPY_BLT tiling src={st} dst={dt}"
            else
                let dst = { Base = addr (dw 4) (dw 5); Pitch = int64 (dw 1 &&& 0x3FFFFu) + 1L; Tiling = dt; Cpp = cpp }
                let src = { Base = addr (dw 9) (dw 10); Pitch = int64 (dw 8 &&& 0x3FFFFu) + 1L; Tiling = st; Cpp = cpp }
                let x1, y1 = s16 (dw 2), s16 (dw 2 >>> 16)
                let x2, y2 = s16 (dw 3), s16 (dw 3 >>> 16)
                let sx, sy = s16 (dw 7), s16 (dw 7 >>> 16)
                let dxo, dyo = int (dw 6 &&& 0x3FFFu), int ((dw 6 >>> 16) &&& 0x3FFFu)
                let sxo, syo = int (dw 11 &&& 0x3FFFu), int ((dw 11 >>> 16) &&& 0x3FFFu)
                let w, h = x2 - x1, y2 - y1
                if w <= 0 || h <= 0 then Done 100L
                else Done(copyRect mem sp src (sx + sxo) (sy + syo) dst (x1 + dxo) (y1 + dyo) w h 0xCC [| true |])
    | 0x44u when c.Length >= 11 ->                                   // XY_FAST_COLOR_BLT
        match blockCpp ((dw 0 >>> 19) &&& 7u) with
        | None -> Unsupported $"XY_FAST_COLOR_BLT color depth {(dw 0 >>> 19) &&& 7u}"
        | Some cpp ->
            let dt = blockTiling (dw 1 >>> 30)
            if not (supported [ dt ]) then Unsupported $"XY_FAST_COLOR_BLT tiling {dt}"
            else
                let dst = { Base = addr (dw 4) (dw 5); Pitch = int64 (dw 1 &&& 0x3FFFFu) + 1L; Tiling = dt; Cpp = cpp }
                let x1, y1 = s16 (dw 2), s16 (dw 2 >>> 16)
                let x2, y2 = s16 (dw 3), s16 (dw 3 >>> 16)
                let xo, yo = int (dw 6 &&& 0x3FFFu), int ((dw 6 >>> 16) &&& 0x3FFFu)
                let color = Array.init cpp (fun i -> byte (dw (7 + i / 4) >>> (8 * (i % 4))))
                let w, h = x2 - x1, y2 - y1
                if w <= 0 || h <= 0 then Done 100L
                else Done(fillRect mem sp dst (x1 + xo) (y1 + yo) w h color 0xF0 [| true |])
    | _ -> Unsupported $"2D opcode 0x{op:x2} (dw0=0x{c.[0]:x8}, {c.Length} dwords)"

/// XY_CTRL_SURF_COPY_BLT (Xe-HP flat CCS, DG2 only; i915 intel_migrate.c
/// emit_copy_ccs, intel_gpu_commands.h): copy (dw0 17:8)+1 blocks of 256
/// CCS bytes.  Each side is DIRECT (dw0 bit 21 src / 20 dst = 1: plain
/// memory at the address) or INDIRECT (0: the CCS metadata of the LMEM main
/// surface at the address, 1 CCS byte per 256 main bytes).  Addresses: dw1 +
/// dw2[15:0] (source), dw3 + dw4[15:0] (destination).
///
/// Flat CCS lives in LMEM at XEHP_FLAT_CCS_BASE_ADDR (`ccsBase`, LMEM
/// offset); the model places the CCS byte of LMEM offset p at
/// ccsBase + p/256.  The real interleaving of that region is not public
/// (declared gap): it is only reached through this command, so the
/// mapping is self-consistent.  The model never compresses (main data stays
/// uncompressed), so CCS bytes only change through this command.
let ctrlSurfCopy (mem: GtMem) (sp: Space) (ccsBase: uint64) (c: uint32[]) : BltResult =
    let dw i = if i < c.Length then c.[i] else 0u
    let bytes = (int ((dw 0 >>> 8) &&& 0x3FFu) + 1) * 256
    let srcDirect = dw 0 &&& (1u <<< 21) <> 0u
    let dstDirect = dw 0 &&& (1u <<< 20) <> 0u
    let src = addr (dw 1) (dw 2 &&& 0xFFFFu)
    let dst = addr (dw 3) (dw 4 &&& 0xFFFFu)
    // CCS address (tagged LMEM) of the n-th CCS byte of the main surface at va.
    let ccsOf (va: uint64) (n: int) =
        let mainVa = va + uint64 n * 256UL
        let r = mem.Walk(sp, mainVa &&& ~~~0xFFFUL)
        if r = UInt64.MaxValue || not (Mem.isLocal r) then None
        else
            let p = ((r &&& ~~~1UL) &&& ~~~Mem.LocalTag) + (mainVa &&& 0xFFFUL)
            Some((ccsBase + p / 256UL) ||| Mem.LocalTag)
    let buf = Array.zeroCreate<byte> bytes
    let mutable ok = true
    if srcDirect then ok <- mem.Read(sp, src, buf, 0, bytes)
    else
        // 16 CCS bytes per 4 KiB main page: contiguous within a page.
        let mutable n = 0
        while ok && n < bytes do
            match ccsOf src n with
            | Some a ->
                let k = min (bytes - n) 16
                let page = mem.PhysPage a
                if isNull page then ok <- false
                else Buffer.BlockCopy(page, int (a &&& 0xFFFUL), buf, n, k)
                n <- n + k
            | None -> ok <- false
    let kind (d: bool) = if d then "direct" else "indirect"
    if not ok then Unsupported("XY_CTRL_SURF_COPY_BLT source 0x" + src.ToString("x") + " (" + kind srcDirect + ") not in LMEM / unmapped")
    else
        if dstDirect then ok <- mem.Write(sp, dst, buf, 0, bytes)
        else
            let mutable n = 0
            while ok && n < bytes do
                match ccsOf dst n with
                | Some a ->
                    let k = min (bytes - n) 16
                    mem.PhysWrite(a, buf, n, k)
                    n <- n + k
                | None -> ok <- false
        if ok then Done(costOf (int64 bytes))
        else Unsupported("XY_CTRL_SURF_COPY_BLT destination 0x" + dst.ToString("x") + " (" + kind dstDirect + ") not in LMEM / unmapped")
