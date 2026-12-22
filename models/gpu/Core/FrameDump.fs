/// Frame dumps (`--frame-dump-dir DIR`, `--frame-dump-max N`): a PNG of the
/// scanned-out plane at every completed flip and at stop, named
/// frame_<seq>_<pipe><plane>.png (seq is 4-digit, increasing).  At most N
/// flip frames are written; the stop frame is always written.  PNGs are RGB8,
/// encoded without dependencies (ZLibStream + a table CRC32), NativeAOT-safe.
module FakeGpu.FrameDump

open System
open System.IO
open System.IO.Compression
open FakeGpu.Regs

let private crcTable =
    Array.init 256 (fun n ->
        let mutable c = uint32 n
        for _ in 0..7 do c <- if c &&& 1u <> 0u then 0xEDB88320u ^^^ (c >>> 1) else c >>> 1
        c)

let private be32 (v: uint32) = [| byte (v >>> 24); byte (v >>> 16); byte (v >>> 8); byte v |]

let private crcUpdate (c: uint32) (data: byte[]) (off: int) (len: int) =
    let mutable c = c
    for i in off .. off + len - 1 do c <- crcTable.[int ((c ^^^ uint32 data.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
    c

let private chunk (out: Stream) (kind: string) (data: byte[]) (len: int) =
    out.Write(be32 (uint32 len), 0, 4)
    let k = Text.Encoding.ASCII.GetBytes kind
    out.Write(k, 0, 4)
    out.Write(data, 0, len)
    let c = crcUpdate (crcUpdate 0xFFFFFFFFu k 0 4) data 0 len
    out.Write(be32 (c ^^^ 0xFFFFFFFFu), 0, 4)

/// Zlib sink that emits each 64 KiB of compressed data as its own IDAT chunk
/// (PNG concatenates IDATs), so nothing image-sized is ever buffered.
type private IdatSink(out: Stream) =
    inherit Stream()
    let buf = Array.zeroCreate<byte> 65536
    let mutable n = 0
    member _.Drain() =
        if n > 0 then chunk out "IDAT" buf n; n <- 0
    override _.CanRead = false
    override _.CanSeek = false
    override _.CanWrite = true
    override _.Length = raise (NotSupportedException())
    override _.Position with get () = raise (NotSupportedException()) and set _ = raise (NotSupportedException())
    override _.Flush() = ()
    override _.Read(_: byte[], _: int, _: int) : int = raise (NotSupportedException())
    override _.Seek(_: int64, _: SeekOrigin) : int64 = raise (NotSupportedException())
    override _.SetLength(_: int64) = raise (NotSupportedException())
    override this.Write(data: byte[], off: int, len: int) =
        let mutable o = off
        let mutable left = len
        while left > 0 do
            let k = min left (buf.Length - n)
            Buffer.BlockCopy(data, o, buf, n, k)
            n <- n + k; o <- o + k; left <- left - k
            if n = buf.Length then this.Drain()

/// Stream an RGB8 PNG to `out`; `fillRow y row` writes 3*w bytes at row[1..].
let writePng (out: Stream) (w: int) (h: int) (fillRow: int -> byte[] -> unit) =
    out.Write([| 0x89uy; 0x50uy; 0x4Euy; 0x47uy; 0x0Duy; 0x0Auy; 0x1Auy; 0x0Auy |], 0, 8)
    let ihdr = Array.concat [ be32 (uint32 w); be32 (uint32 h); [| 8uy; 2uy; 0uy; 0uy; 0uy |] ]
    chunk out "IHDR" ihdr ihdr.Length
    let sink = new IdatSink(out)
    (
        use zs = new ZLibStream(sink, CompressionLevel.Fastest, true)
        let row = Array.zeroCreate<byte> (1 + w * 3)
        for y in 0 .. h - 1 do
            row.[0] <- 0uy                      // filter: none
            fillRow y row
            zs.Write(row, 0, row.Length)
    )
    sink.Drain()
    chunk out "IEND" [||] 0

/// Encode an RGB8 image (rgb.Length = w*h*3) as PNG.
let encodePng (w: int) (h: int) (rgb: byte[]) : byte[] =
    use out = new MemoryStream()
    writePng out w h (fun y row -> Buffer.BlockCopy(rgb, y * w * 3, row, 1, w * 3))
    out.ToArray()

/// Byte offset of pixel byte (x byte column, y row) in a tiled surface.
let private tiledOffset (tile: uint32) (stride: int64) (xb: int64) (y: int64) =
    match tile with
    | 0x400u ->   // X tile: 512 B x 8 rows, row-major inside the tile
        let tilesPerRow = stride / 512L
        (y / 8L * tilesPerRow + xb / 512L) * 4096L + (y % 8L) * 512L + xb % 512L
    | 0x1000u ->  // legacy Y tile: 128 B x 32 rows, 16 B columns of 32 rows
        let tilesPerRow = stride / 128L
        (y / 32L * tilesPerRow + xb / 128L) * 4096L + ((xb % 128L) / 16L) * 512L + (y % 32L) * 16L + xb % 16L
    | _ -> y * stride + xb

/// A plane snapshot: raw surface bytes (pooled) plus a row converter.
type Frame =
    { W: int
      H: int
      /// Fill row[1 .. 3*W] with RGB8 for line y.
      FillRow: int -> byte[] -> unit
      /// Return the pooled surface buffer (call once, after the last FillRow).
      Release: unit -> unit }

/// Snapshot plane (pipe, plane) under the model lock: only the raw surface
/// copy happens here; conversion/encoding run later without the lock.  None
/// if the plane is disabled, unsupported or unmapped.  Buffers come from
/// ArrayPool so steady-state dumping does not churn the large-object heap
/// (a blocking GC would stall the guest's MMIO in the in-QEMU build).
let snapshot (g: Gpu) (pipe: int) (plane: int) : Frame option =
    let b = 0x70180 + pipe * 0x1000 + plane * 0x100
    let ctl = g.U32 b
    let fmt = (ctl >>> 24) &&& 0xFu
    let tile = ctl &&& I915_PLANE_CTL_TILED_MASK
    if ctl &&& I915_PLANE_CTL_ENABLE = 0u || (fmt <> 4u && fmt <> 2u && fmt <> 14u)
       || (tile <> 0u && tile <> 0x400u && tile <> 0x1000u) then None
    else
        let bpp = if fmt = 14u then 2 else 4
        let rgbx = ctl &&& (1u <<< 20) <> 0u          // PLANE_CTL_ORDER_RGBX
        let stride = int64 (g.U32(b + 0x8) &&& I915_PLANE_STRIDE_MASK) * int64 (strideUnitForTile tile)
        let size = g.U32(b + 0x10)
        let w = int (size &&& 0xFFFFu) + 1
        let h = int (size >>> 16) + 1
        let offs = g.U32(b + 0x24)
        let ox, oy = int64 (offs &&& 0xFFFFu), int64 (offs >>> 16)
        let surf = int64 (g.U32(I915_PLANE_SURFLIVE pipe plane) &&& I915_PLANE_SURF_ADDR_MASK)
        // Up to the last byte the engine fetches (Dpt.fetchSpan): pages past
        // it need not be mapped (panning inside a larger fb).
        let total = snd (Dpt.fetchSpan tile stride (int64 bpp) ox oy (int64 w) (int64 h)) + 1L
        let dpt = Dpt.usesDpt g ctl
        if stride = 0L || total <= 0L || total > 256L * 1024L * 1024L then None
        else
            let src = Buffers.ArrayPool<byte>.Shared.Rent(int total)
            if not (Dpt.read g dpt surf 0L src 0 (int total)) then
                Buffers.ArrayPool<byte>.Shared.Return src
                None
            else
                let fill (y: int) (row: byte[]) =
                    for x in 0 .. w - 1 do
                        let o = int (tiledOffset tile stride ((ox + int64 x) * int64 bpp) (oy + int64 y))
                        let d = 1 + x * 3
                        if fmt = 14u then
                            let v = int src.[o] ||| (int src.[o + 1] <<< 8)
                            row.[d] <- byte (((v >>> 11) &&& 0x1F) * 255 / 31)
                            row.[d + 1] <- byte (((v >>> 5) &&& 0x3F) * 255 / 63)
                            row.[d + 2] <- byte ((v &&& 0x1F) * 255 / 31)
                        elif fmt = 2u then
                            let v = BitConverter.ToUInt32(src, o)
                            let hi = (v >>> 22) &&& 0x3FFu
                            let lo = v &&& 0x3FFu
                            row.[d] <- byte ((if rgbx then lo else hi) >>> 2)
                            row.[d + 1] <- byte (((v >>> 12) &&& 0x3FFu) >>> 2)
                            row.[d + 2] <- byte ((if rgbx then hi else lo) >>> 2)
                        else
                            // XRGB8888 in memory: B G R X (RGBX order: R G B X)
                            row.[d] <- (if rgbx then src.[o] else src.[o + 2])
                            row.[d + 1] <- src.[o + 1]
                            row.[d + 2] <- (if rgbx then src.[o + 2] else src.[o])
                Some { W = w; H = h; FillRow = fill; Release = fun () -> Buffers.ArrayPool<byte>.Shared.Return src }

/// Read plane (pipe, plane) as RGB8 (synchronously).
let capture (g: Gpu) (pipe: int) (plane: int) =
    snapshot g pipe plane
    |> Option.map (fun f ->
        let rgb = Array.zeroCreate<byte> (f.W * f.H * 3)
        let row = Array.zeroCreate<byte> (1 + f.W * 3)
        for y in 0 .. f.H - 1 do
            f.FillRow y row
            Buffer.BlockCopy(row, 1, rgb, y * f.W * 3, f.W * 3)
        f.Release ()
        f.W, f.H, rgb)

let private pendingLock = obj ()
let private pending = Collections.Generic.List<Threading.Tasks.Task>()

/// Wait until every queued frame file is on disk.
let flush () =
    let ts = lock pendingLock (fun () -> let a = pending.ToArray() in pending.Clear(); a)
    Threading.Tasks.Task.WaitAll ts

/// Write one frame if under the cap (or `force`).  Caller holds the lock.
let dump (g: Gpu) (pipe: int) (plane: int) (force: bool) =
    match g.Opts.FrameDumpDir with
    | Some dir when force || g.FrameDumps < g.Opts.FrameDumpMax ->
        let sw = Diagnostics.Stopwatch.StartNew()
        match snapshot g pipe plane with
        | Some f ->
            let w, h = f.W, f.H
            let us = sw.Elapsed.Ticks / 10L
            g.FrameSeq <- g.FrameSeq + 1
            let name = "frame_" + g.FrameSeq.ToString("D4") + "_" + pipeName pipe + string (plane + 1) + ".png"
            let path = Path.Combine(dir, name)
            if not force then g.FrameDumps <- g.FrameDumps + 1
            g.Log("[vfio-fakegpu] i915 frame-dump " + path + " " + string w + "x" + string h + " snapshot_us=" + string us)
            // Encode + write off the model lock: a synchronous 1024x768 deflate
            // stalls MMIO for tens of ms, which breaks i915's vblank evasion.
            let write () =
                try
                    try
                        Directory.CreateDirectory dir |> ignore
                        use fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 65536)
                        writePng fs w h f.FillRow
                    finally f.Release ()
                with e -> Console.Error.WriteLine("[vfio-fakegpu] frame-dump " + path + " failed: " + e.Message)
            lock pendingLock (fun () ->
                pending.Add(Threading.Tasks.Task.Run(write)) |> ignore
                pending.RemoveAll(fun t -> t.IsCompleted) |> ignore)
        | None -> ()
    | _ -> ()

/// Stop: dump every enabled plane on every running pipe.
let dumpAll (g: Gpu) =
    for pipe in 0..3 do
        if g.Pipes.[pipe].Enabled then
            for plane in 0..3 do dump g pipe plane true
    flush ()
