/// BAR2 = GMADR, the CPU's window onto the GGTT, with the Gen6+ fence
/// detiler: a CPU access inside a valid fence (FENCE_REG_GEN6_LO/HI, 32 on
/// Gen12 parts with a mappable aperture; i915 intel_ggtt_fencing.c) sees the
/// X- or Y-tiled surface behind it as linear rows of the fence's pitch (no
/// bit-6 swizzling on Gen12).  BAR2 offset X is GGTT address X: the PTE at
/// BAR0 GGTT_BASE + (X >> 12) * 8 gives the backing page, accessed by DMA.
/// Invalid PTE (or a local-memory PTE, meaningless on an iGPU): writes are
/// dropped and reads return 0, and with --hw-lint `aperture_unmapped` fires
/// once.  The PTE is read from the GGTT itself on every access, so there is no
/// translation cache to invalidate.
module FakeGpu.Aperture

open FakeGpu.Regs

let private pageSize = 4096L

/// Backing physical address of GGTT page `page`, or None.
let inline private translate (g: Gpu) (page: int64) =
    let pteOff = int64 I915_GGTT_BASE + page * int64 I915_GGTT_PTE_SIZE
    let pte = if pteOff + 8L <= int64 (I915_GGTT_BASE + I915_GGTT_SIZE) && pteOff + 8L <= g.Bar0Len then g.Bar0.ReadU64 pteOff else 0UL
    if pte &&& I915_GGTT_PTE_VALID <> 0UL && pte &&& I915_GGTT_PTE_LM = 0UL then
        ValueSome(pte &&& I915_GGTT_PTE_ADDR_MASK)
    else ValueNone

let private unmapped (g: Gpu) (isWrite: bool) (addr: int64) =
    g.ApertureUnmapped <- g.ApertureUnmapped + 1L
    if g.ApertureUnmapped = 1L then
        let pte = int64 I915_GGTT_BASE + (addr / pageSize) * int64 I915_GGTT_PTE_SIZE
        let pteV = if pte + 8L <= g.Bar0Len then g.Bar0.ReadU64 pte else 0UL
        Lint.report g "aperture_unmapped" 0
            ((if isWrite then "write" else "read") + " via BAR2 aperture at GGTT 0x" + addr.ToString("x")
             + " whose PTE 0x" + pteV.ToString("x16") + " is not valid (hardware: write dropped / read 0)")

/// FENCE_REG_GEN6_LO(0): 32 fences of 8 bytes.
let FENCE_BASE = 0x100000
let FENCE_COUNT = 32

/// The valid fence covering GGTT address `a`: (start, end exclusive, pitch, Y-major).
let fenceAt (g: Gpu) (a: int64) : struct (int64 * int64 * int64 * bool) voption =
    let mutable r = ValueNone
    let mutable i = 0
    while r.IsNone && i < FENCE_COUNT do
        let lo = g.U32(FENCE_BASE + 8 * i)
        if lo &&& 1u <> 0u then
            let hi = g.U32(FENCE_BASE + 8 * i + 4)
            let start = int64 (lo &&& 0xFFFFF000u)
            let fin = int64 (hi &&& 0xFFFFF000u) + pageSize
            if a >= start && a < fin then
                r <- ValueSome(struct (start, fin, (int64 (hi &&& 0xFFFu) + 1L) * 128L, lo &&& 2u <> 0u))
        i <- i + 1
    r

/// Tiled offset of linear offset `lin` in a surface of `pitch` bytes per row,
/// and the bytes left in the same tile span (X: 512 B rows of 8, Y: 16 B
/// OWords in 128 B x 32-row tiles).
let tiledOffset (pitch: int64) (y: bool) (lin: int64) : struct (int64 * int64) =
    let row = lin / pitch
    let xb = lin % pitch
    if y then
        struct ((row / 32L) * pitch * 32L + (xb / 128L) * 4096L + ((xb % 128L) / 16L) * 512L + (row % 32L) * 16L + xb % 16L,
                16L - xb % 16L)
    else
        struct ((row / 8L) * pitch * 8L + (xb / 512L) * 4096L + (row % 8L) * 512L + xb % 512L,
                512L - xb % 512L)

/// Untiled access through the GGTT.
let private accessLinear (g: Gpu) (isWrite: bool) (off: uint64) (buf: byte[]) (bufOff: int) (len: int) =
    let mutable a = int64 off
    let mutable pos = bufOff
    let mutable remaining = len
    while remaining > 0 do
        let po = a &&& (pageSize - 1L)
        let n = int (min (int64 remaining) (pageSize - po))
        match translate g (a >>> 12) with
        | ValueSome phys ->
            let ok =
                match g.Dma with
                | Some d -> if isWrite then d.Write(phys + uint64 po, buf, pos, n) else d.Read(phys + uint64 po, buf, pos, n)
                | None -> false
            if not ok then
                // No DMA path (e.g. before bus mastering in vfio-user mode).
                g.ApertureDmaFailed <- g.ApertureDmaFailed + 1L
                if not isWrite then System.Array.Clear(buf, pos, n)
        | ValueNone ->
            unmapped g isWrite a
            if not isWrite then System.Array.Clear(buf, pos, n)
        a <- a + int64 n
        pos <- pos + n
        remaining <- remaining - n

/// Aperture access of `len` bytes at BAR2 offset `off` (any width, may cross pages).
let access (g: Gpu) (isWrite: bool) (off: uint64) (buf: byte[]) (bufOff: int) (len: int) =
    let mutable rem = len
    let mutable lin = int64 off
    let mutable p = bufOff
    while rem > 0 do
        match fenceAt g lin with
        | ValueSome(struct (start, fin, pitch, y)) ->
            let struct (t, span) = tiledOffset pitch y (lin - start)
            let n = int (min (int64 rem) (min span (fin - lin)))
            accessLinear g isWrite (uint64 (start + t)) buf p n
            lin <- lin + int64 n; p <- p + n; rem <- rem - n
        | ValueNone ->
            // To the page end (fences are page-aligned).
            let n = int (min (int64 rem) (pageSize - (lin &&& (pageSize - 1L))))
            accessLinear g isWrite (uint64 lin) buf p n
            lin <- lin + int64 n; p <- p + n; rem <- rem - n
