/// How a display plane reaches its surface's memory.
///
/// Display version 13 (ADL-P) fetches every non-linear (tiled) surface
/// through a DPT, a display page table (i915 intel_fb_uses_dpt: DISPLAY_VER
/// >= 13 && modifier != LINEAR; intel_dpt.c).  The DPT is an object of
/// gen8 GGTT-format PTEs (8 bytes per 4 KiB page) that is itself mapped in
/// the GGTT.  PLANE_SURF then holds the GGTT address of the DPT entry for
/// the surface's first page (skl_surf_address: DPT offset >> 9, with the
/// surface 2 MiB aligned in the DPT space so the entry is 4 KiB aligned), and
/// surface page i is the page named by the PTE at PLANE_SURF + 8 * i.
/// Linear surfaces, and every surface before display 13, are plain GGTT
/// addresses.
module FakeGpu.Dpt

open FakeGpu.Regs

/// Does a plane with this PLANE_CTL fetch through a DPT?
let usesDpt (g: Gpu) (ctl: uint32) = g.Desc.DisplayVer >= 13 && ctl &&& I915_PLANE_CTL_TILED_MASK <> 0u

let private pageSize = int64 I915_GGTT_PAGE_SIZE

/// Rows per 4 KiB tile for a PLANE_CTL tiling (1 = linear).
let tileRows (tile: uint32) = match tile with 0x400u -> 8L | 0x1000u | 0x1400u -> 32L | _ -> 1L

/// The byte span [first, last] of the surface (relative to PLANE_SURF) the
/// engine fetches for the visible w x h window at PLANE_OFFSET (ox, oy).
/// Linear: rows oy .. oy+h-1, columns ox .. ox+w-1.  Tiled: 4 KiB tiles
/// (X: 512 B x 8 rows, Y: 128 B x 32 rows) laid out row-major with `stride`
/// bytes per row of tiles: the tile rows the window touches, and in the
/// last one the tiles up to the window's right edge.
let fetchSpan (tile: uint32) (stride: int64) (cpp: int64) (ox: int64) (oy: int64) (w: int64) (h: int64) =
    let rows = tileRows tile
    if rows = 1L then oy * stride + ox * cpp, (oy + h - 1L) * stride + (ox + w) * cpp - 1L
    else
        let tileW = 4096L / rows
        let rowBytes = stride * rows
        (oy / rows) * rowBytes + (ox * cpp / tileW) * 4096L,
        ((oy + h - 1L) / rows) * rowBytes + ((ox + w) * cpp + tileW - 1L) / tileW * 4096L - 1L

/// Why surface page `page` cannot be fetched, or its physical address.
let surfacePage (g: Gpu) (dpt: bool) (surf: int64) (page: int64) : Result<uint64, string> =
    if not dpt then
        let gp = surf / pageSize + page
        match g.Ggtt.TryGetValue gp with
        | true, phys -> Ok phys
        | _ -> Error("GGTT page 0x" + gp.ToString("x") + " which has no valid PTE")
    else
        let entry = surf + 8L * page
        match g.Ggtt.TryGetValue(entry / pageSize) with
        | false, _ ->
            Error("surface page " + string page + " whose DPT entry (GGTT 0x" + entry.ToString("x") + ") lies in a GGTT page with no valid PTE")
        | true, phys ->
            match Mem.readBytes g (phys + uint64 (entry % pageSize)) 8 with
            | Some b ->
                let pte = System.BitConverter.ToUInt64(b, 0)
                match Mem.ggttPte g pte with
                | ValueSome a -> Ok a
                | ValueNone -> Error("surface page " + string page + " whose DPT entry (GGTT 0x" + entry.ToString("x") + ") is not valid (0x" + pte.ToString("x16") + ")")
            | None -> Error("surface page " + string page + " whose DPT (GGTT 0x" + entry.ToString("x") + ") is outside guest RAM")

/// Copy `count` bytes at surface offset `off` into dst[dstOff..]; false if
/// any page is unreachable.
let read (g: Gpu) (dpt: bool) (surf: int64) (off: int64) (dst: byte[]) (dstOff: int) (count: int) =
    let mutable cursor = off
    let mutable filled = 0
    let mutable ok = true
    while ok && filled < count do
        let pageOff = cursor % pageSize
        match surfacePage g dpt surf (cursor / pageSize) with
        | Error _ -> ok <- false
        | Ok phys ->
            let chunk = int (min (int64 (count - filled)) (pageSize - pageOff))
            if Mem.read g (phys + uint64 pageOff) dst (dstOff + filled) chunk then
                cursor <- cursor + int64 chunk
                filled <- filled + chunk
            else ok <- false
    ok

/// `count` bytes of the surface at offset `off` (None if unreachable).
let readBytes (g: Gpu) (dpt: bool) (surf: int64) (off: int64) (count: int) : byte[] option =
    let buf = Array.zeroCreate<byte> count
    if read g dpt surf off buf 0 count then Some buf else None
