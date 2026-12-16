R = [
# --- globals
("""let mutable intelFbCpu0 = 0        // CPU address: BAR2 aperture + GGTT (stolen) or the RAM itself
let mutable intelFbCpu1 = 0
let mutable intelAper = 0          // GMADR (BAR2) base, identity mapped; 0 = none
""",
"""let mutable intelFbCpu0 : KPtr = kptrNull   // CPU address: BAR2 aperture + GGTT (stolen) or the RAM itself
let mutable intelFbCpu1 : KPtr = kptrNull
let mutable intelAper : KPtr = kptrNull     // GMADR (BAR2) base, identity mapped; null = none
"""),
("""let mutable intelShadow = 0        // tiled only: linear draw buffer (gpuFbAddr)
""",
"""let mutable intelShadow : KPtr = kptrNull   // tiled only: linear draw buffer (gpuFbK ())
"""),
# --- BAR0 typed setter (raw intelBar0 mirror stays for gt_* / the ISR stub)
("""let intelSetBar0 (raw: int) =
    intelBar0 <- raw
    intelMmio <- mmioOf (int64 raw)
""",
"""let intelSetBar0 (raw: int) =
    intelBar0 <- raw
    intelMmio <- mmioOf (int64 raw)
let intelSetBar0P (p: PAddr) =
    intelMmio <- mmioOf (int64 p)
    intelBar0 <- int (int64 p)     // raw mirror for gt_* (J3) until they move to intelMmio
"""),
# --- memcpy: no raw-int copy helper left (kCopy)
("""let intelMemcpy (dst: int) (src: int) (bytes: int) =
    let mutable i = 0
    while i < bytes do
        ptrWrite64 (dst + i) (ptrRead64 (src + i))
        i <- i + 8

""", ""),
# --- aperture predicates
("""let intelIsAper (addr: int) =
    if intelAper <> 0 && addr >= intelAper && int64 addr < int64 intelAper + intelAperBytes then 1 else 0

// (CPU addresses stay int until the framebuffer set moves them to KPtr.)
let intelCpuOf (phys: int64) (ggtt: int) (bytes: int) =
    if intelIsDgfx = 1 then intelAper + int phys
    elif intelInStolen phys = 1 && intelAper <> 0 && int64 (ggtt + bytes) <= intelAperBytes then intelAper + ggtt
    else int phys
""",
"""let intelHasAper () = if int64 intelAper <> 0L then 1 else 0

let intelIsAper (addr: KPtr) =
    if intelHasAper () = 1 && kDiff addr intelAper >= 0L && kDiff addr intelAper < intelAperBytes then 1 else 0

// CPU address of a buffer: LMEM offset or GGTT address inside the aperture,
// else the (identity-mapped) RAM itself.
let intelCpuOf (phys: int64) (ggtt: int) (bytes: int) : KPtr =
    if intelIsDgfx = 1 then kAddL intelAper phys
    elif intelInStolen phys = 1 && intelHasAper () = 1 && int64 (ggtt + bytes) <= intelAperBytes then kAdd intelAper ggtt
    else kvaOfPaddr (paddrOf phys)
"""),
("""        intelAperMapOk <- intelMapWc2M (intelAper + k * 0x200000)
""",
"""        intelAperMapOk <- intelMapWc2M (int (int64 (kAddL intelAper (int64 k * 0x200000L))))   // int32-port: page tables (P3)
"""),
("""    let bar = gpuReadBar gpuPciBus gpuPciDev gpuPciFunc 2
    let size = if bar = 0 then 0L else intelBarSize 0x18
    intelAper <- bar
    intelAperBytes <- size
    let ok = if bar <> 0 && size > 0L then intelMapAper () else 0
    if ok = 0 then
        intelAper <- 0
        intelAperBytes <- 0L
    putS "[GPU-INTEL] aperture (GMADR, BAR2) "
    putx bar
""",
"""    let bar = gpuReadBarP gpuPciBus gpuPciDev gpuPciFunc 2
    let size = if int64 bar = 0L then 0L else intelBarSize 0x18
    intelAper <- kvaOfPaddr bar          // identity mapped
    intelAperBytes <- size
    let ok = if int64 bar <> 0L && size > 0L then intelMapAper () else 0
    if ok = 0 then
        intelAper <- kptrNull
        intelAperBytes <- 0L
    putS "[GPU-INTEL] aperture (GMADR, BAR2) "
    intelPutxL (int64 bar)
"""),
("""        if intelAper = 0 then intelAperInit ()
        let pg = if intelLmemReady = 1 then intelLmemAlloc 16 else 0x10000L
        if pg <> 0L && intelAper <> 0 && pg + 0x10000L <= intelAperBytes then
            memzero (intelAper + int pg) 0x10000
""",
"""        if intelHasAper () = 0 then intelAperInit ()
        let pg = if intelLmemReady = 1 then intelLmemAlloc 16 else 0x10000L
        if pg <> 0L && intelHasAper () = 1 && pg + 0x10000L <= intelAperBytes then
            kZero (kAddL intelAper pg) 0x10000
"""),
("""    intelShadow <- pageAllocContiguous pages
    if intelShadow = 0 then 0
    else
    memzero intelShadow (pages * 4096)
""",
"""    intelShadow <- pageAllocContiguousK pages
    if int64 intelShadow = 0L then 0
    else
    kZero intelShadow (pages * 4096)
"""),
("""    if intelIsAper intelFbCpu0 = 0 then memzero intelFbCpu0 (intelFbPages * 4096)
    if intelIsAper intelFbCpu1 = 0 then memzero intelFbCpu1 (intelFbPages * 4096)
""",
"""    if intelIsAper intelFbCpu0 = 0 then kZero intelFbCpu0 (intelFbPages * 4096)
    if intelIsAper intelFbCpu1 = 0 then kZero intelFbCpu1 (intelFbPages * 4096)
"""),
("""    putS " cpu="
    putx (intelBufCpu idx)
""",
"""    putS " cpu="
    intelPutxL (int64 (intelBufCpu idx))
"""),
# --- cache flush (RC-HOT line loops)
("""let intelFlushLinesOpt (a: int) (e: int) =
    let mutable p = a
    while p < e do
        cpuClflushopt p
        p <- p + 64

let intelFlushLinesLegacy (a: int) (e: int) =
    let mutable p = a
    while p < e do
        cpuClflush p
        p <- p + 64

// Write back the lines of [addr, addr+len); no fence (callers fence once).
let intelFlushSpan (addr: int) (len: int) =
    if len > 0 && intelIsAper addr = 0 then
        let a = addr &&& ~~~63
        let e = addr + len
        if intelClflushopt = 1 then intelFlushLinesOpt a e else intelFlushLinesLegacy a e
        intelFlushBytes <- intelFlushBytes + len
        intelFlushLines <- intelFlushLines + (e - a + 63) / 64

let gpuIntelFlushRange (addr: int) (len: int) =
""",
"""// RC-HOT (RC.md hot-loop rule): KPtr in, raw words only inside the function.
let intelFlushLinesOpt (a: KPtr) (e: KPtr) =
    let c64 = rawWord 64L
    let pe = kRaw e
    let mutable p = kRaw a
    while p < pe do
        cpuClflushopt p
        p <- p + c64

// RC-HOT
let intelFlushLinesLegacy (a: KPtr) (e: KPtr) =
    let c64 = rawWord 64L
    let pe = kRaw e
    let mutable p = kRaw a
    while p < pe do
        cpuClflush p
        p <- p + c64

// Write back the lines of [addr, addr+len); no fence (callers fence once).
let intelFlushSpan (addr: KPtr) (len: int) =
    if len > 0 && intelIsAper addr = 0 then
        let a = kptrOf (int64 addr &&& ~~~63L)
        let e = kAdd addr len
        if intelClflushopt = 1 then intelFlushLinesOpt a e else intelFlushLinesLegacy a e
        intelFlushBytes <- intelFlushBytes + len
        intelFlushLines <- intelFlushLines + int ((kDiff e a + 63L) / 64L)

let gpuIntelFlushRange (addr: KPtr) (len: int) =
"""),
# --- tiling
("""// if/else inside the loop body made fsc's loop ~6x slower).
let intelTileRowBaseX (buf: int) (y: int) =
    buf + (y / 8) * (intelFbStride / 512) * 4096 + (y % 8) * 512

let intelTileRowBaseY (buf: int) (y: int) =
    buf + (y / 32) * (intelFbStride / 128) * 4096 + (y % 32) * 16

let intelTileRowXTo (rowBase: int) (lin: int) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        ptrWrite32 (rowBase + (xb / 512) * 4096 + (xb % 512)) (ptrRead32 (lin + xb))
        xb <- xb + 4

let intelTileRowXFrom (rowBase: int) (lin: int) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        ptrWrite32 (lin + xb) (ptrRead32 (rowBase + (xb / 512) * 4096 + (xb % 512)))
        xb <- xb + 4

let intelTileRowYTo (rowBase: int) (lin: int) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        ptrWrite32 (rowBase + (xb / 128) * 4096 + ((xb % 128) / 16) * 512 + (xb % 16)) (ptrRead32 (lin + xb))
        xb <- xb + 4

let intelTileRowYFrom (rowBase: int) (lin: int) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        ptrWrite32 (lin + xb) (ptrRead32 (rowBase + (xb / 128) * 4096 + ((xb % 128) / 16) * 512 + (xb % 16)))
        xb <- xb + 4
""",
"""// if/else inside the loop body made fsc's loop ~6x slower).
// The per-pixel loops are RC-HOT: KPtr parameters, converted once with kRaw;
// cursors, offsets and steps are raw words (rawWord constants, made once per
// call) so they type-check under both preludes.  Raw words never leave the
// function.
let intelTileRowBaseX (buf: KPtr) (y: int) : KPtr =
    kAdd buf ((y / 8) * (intelFbStride / 512) * 4096 + (y % 8) * 512)

let intelTileRowBaseY (buf: KPtr) (y: int) : KPtr =
    kAdd buf ((y / 32) * (intelFbStride / 128) * 4096 + (y % 32) * 16)

// RC-HOT
let intelTileRowXTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let rb = kRaw rowBase
    let ln = kRaw lin
    let c4 = rawWord 4L
    let c512 = rawWord 512L
    let c4096 = rawWord 4096L
    let e = rawWord (int64 b1)
    let mutable xb = rawWord (int64 b0)
    while xb < e do
        ptrWrite32 (rb + (xb / c512) * c4096 + (xb % c512)) (ptrRead32 (ln + xb))
        xb <- xb + c4

// RC-HOT
let intelTileRowXFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let rb = kRaw rowBase
    let ln = kRaw lin
    let c4 = rawWord 4L
    let c512 = rawWord 512L
    let c4096 = rawWord 4096L
    let e = rawWord (int64 b1)
    let mutable xb = rawWord (int64 b0)
    while xb < e do
        ptrWrite32 (ln + xb) (ptrRead32 (rb + (xb / c512) * c4096 + (xb % c512)))
        xb <- xb + c4

// RC-HOT
let intelTileRowYTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let rb = kRaw rowBase
    let ln = kRaw lin
    let c4 = rawWord 4L
    let c16 = rawWord 16L
    let c128 = rawWord 128L
    let c512 = rawWord 512L
    let c4096 = rawWord 4096L
    let e = rawWord (int64 b1)
    let mutable xb = rawWord (int64 b0)
    while xb < e do
        ptrWrite32 (rb + (xb / c128) * c4096 + ((xb % c128) / c16) * c512 + (xb % c16)) (ptrRead32 (ln + xb))
        xb <- xb + c4

// RC-HOT
let intelTileRowYFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let rb = kRaw rowBase
    let ln = kRaw lin
    let c4 = rawWord 4L
    let c16 = rawWord 16L
    let c128 = rawWord 128L
    let c512 = rawWord 512L
    let c4096 = rawWord 4096L
    let e = rawWord (int64 b1)
    let mutable xb = rawWord (int64 b0)
    while xb < e do
        ptrWrite32 (ln + xb) (ptrRead32 (rb + (xb / c128) * c4096 + ((xb % c128) / c16) * c512 + (xb % c16)))
        xb <- xb + c4
"""),
("""let intelTileRunsXTo (rowBase: int) (lin: int) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        let n = gpuMin (512 - (xb % 512)) (b1 - xb)
        gpuCopySpan64 (rowBase + (xb / 512) * 4096 + (xb % 512)) (lin + xb) n
        xb <- xb + n

let intelTileRunsXFrom (rowBase: int) (lin: int) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        let n = gpuMin (512 - (xb % 512)) (b1 - xb)
        gpuCopySpan64 (lin + xb) (rowBase + (xb / 512) * 4096 + (xb % 512)) n
        xb <- xb + n
""",
"""let intelTileRunsXTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        let n = gpuMin (512 - (xb % 512)) (b1 - xb)
        gpuCopySpan64K (kAdd rowBase ((xb / 512) * 4096 + (xb % 512))) (kAdd lin xb) n
        xb <- xb + n

let intelTileRunsXFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        let n = gpuMin (512 - (xb % 512)) (b1 - xb)
        gpuCopySpan64K (kAdd lin xb) (kAdd rowBase ((xb / 512) * 4096 + (xb % 512))) n
        xb <- xb + n
"""),
("""let intelTileRunsYTo (rowBase: int) (lin: int) (b0: int) (b1: int) =
    let mutable s = lin + b0
    let mutable d = rowBase + b0 * 32
    let e = lin + b1
    while s < e do
        ptrWrite64 d (ptrRead64 s)
        ptrWrite64 (d + 8) (ptrRead64 (s + 8))
        s <- s + 16
        d <- d + 512

let intelTileRunsYFrom (rowBase: int) (lin: int) (b0: int) (b1: int) =
    let mutable s = lin + b0
    let mutable d = rowBase + b0 * 32
    let e = lin + b1
    while s < e do
        ptrWrite64 s (ptrRead64 d)
        ptrWrite64 (s + 8) (ptrRead64 (d + 8))
        s <- s + 16
        d <- d + 512
""",
"""// RC-HOT
let intelTileRunsYTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let c8 = rawWord 8L
    let c16 = rawWord 16L
    let c512 = rawWord 512L
    let mutable s = kRaw (kAdd lin b0)
    let mutable d = kRaw (kAdd rowBase (b0 * 32))
    let e = kRaw (kAdd lin b1)
    while s < e do
        ptrWrite64 d (ptrRead64 s)
        ptrWrite64 (d + c8) (ptrRead64 (s + c8))
        s <- s + c16
        d <- d + c512

// RC-HOT
let intelTileRunsYFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let c8 = rawWord 8L
    let c16 = rawWord 16L
    let c512 = rawWord 512L
    let mutable s = kRaw (kAdd lin b0)
    let mutable d = kRaw (kAdd rowBase (b0 * 32))
    let e = kRaw (kAdd lin b1)
    while s < e do
        ptrWrite64 s (ptrRead64 d)
        ptrWrite64 (s + c8) (ptrRead64 (d + c8))
        s <- s + c16
        d <- d + c512
"""),
("""let intelTileBytesX (rb: int) (lin: int) (b0: int) (b1: int) (toTiled: int) =""",
 """let intelTileBytesX (rb: KPtr) (lin: KPtr) (b0: int) (b1: int) (toTiled: int) ="""),
("""let intelTileBytesY (rb: int) (lin: int) (b0: int) (b1: int) (toTiled: int) =""",
 """let intelTileBytesY (rb: KPtr) (lin: KPtr) (b0: int) (b1: int) (toTiled: int) ="""),
("""let intelTileBodyX (rb: int) (lin: int) (a0: int) (a1: int) (toTiled: int) =""",
 """let intelTileBodyX (rb: KPtr) (lin: KPtr) (a0: int) (a1: int) (toTiled: int) ="""),
("""let intelTileBodyY (rb: int) (lin: int) (a0: int) (a1: int) (toTiled: int) =""",
 """let intelTileBodyY (rb: KPtr) (lin: KPtr) (a0: int) (a1: int) (toTiled: int) ="""),
("""let intelTileBody (rb: int) (lin: int) (a0: int) (a1: int) (toTiled: int) =""",
 """let intelTileBody (rb: KPtr) (lin: KPtr) (a0: int) (a1: int) (toTiled: int) ="""),
("""let intelTileEdge (rb: int) (lin: int) (b0: int) (b1: int) (toTiled: int) =""",
 """let intelTileEdge (rb: KPtr) (lin: KPtr) (b0: int) (b1: int) (toTiled: int) ="""),
("""let intelTileSpanTiled (buf: int) (x0: int) (x1: int) (y: int) (toTiled: int) =
    let rb = if intelTiling = planeTileX then intelTileRowBaseX buf y else intelTileRowBaseY buf y
    let lin = intelShadow + y * intelShadowStride
""",
"""let intelTileSpanTiled (buf: KPtr) (x0: int) (x1: int) (y: int) (toTiled: int) =
    let rb = if intelTiling = planeTileX then intelTileRowBaseX buf y else intelTileRowBaseY buf y
    let lin = kAdd intelShadow (y * intelShadowStride)
"""),
("""let intelTileSpanLinear (buf: int) (x0: int) (x1: int) (y: int) (toTiled: int) =
    let fb = buf + y * intelFbStride + x0 * 4
    let lin = intelShadow + y * intelShadowStride + x0 * 4
    if toTiled = 1 then gpuCopySpan64 fb lin ((x1 - x0) * 4)
    else gpuCopySpan64 lin fb ((x1 - x0) * 4)

let intelTileSpan (buf: int) (x0: int) (x1: int) (y: int) (toTiled: int) =""",
"""let intelTileSpanLinear (buf: KPtr) (x0: int) (x1: int) (y: int) (toTiled: int) =
    let fb = kAdd buf (y * intelFbStride + x0 * 4)
    let lin = kAdd intelShadow (y * intelShadowStride + x0 * 4)
    if toTiled = 1 then gpuCopySpan64K fb lin ((x1 - x0) * 4)
    else gpuCopySpan64K lin fb ((x1 - x0) * 4)

let intelTileSpan (buf: KPtr) (x0: int) (x1: int) (y: int) (toTiled: int) ="""),
("""let intelFlushBoxLinear (buf: int) (stride: int) (x0: int) (y0: int) (x1: int) (y1: int) =
    let mutable y = y0
    while y < y1 do
        intelFlushSpan (buf + y * stride + x0 * 4) ((x1 - x0) * 4)
""",
"""let intelFlushBoxLinear (buf: KPtr) (stride: int) (x0: int) (y0: int) (x1: int) (y1: int) =
    let mutable y = y0
    while y < y1 do
        intelFlushSpan (kAdd buf (y * stride + x0 * 4)) ((x1 - x0) * 4)
"""),
("""let intelFlushRowX (rb: int) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        let n = gpuMin (512 - (xb % 512)) (b1 - xb)
        intelFlushSpan (rb + (xb / 512) * 4096 + (xb % 512)) n
""",
"""let intelFlushRowX (rb: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        let n = gpuMin (512 - (xb % 512)) (b1 - xb)
        intelFlushSpan (kAdd rb ((xb / 512) * 4096 + (xb % 512))) n
"""),
("""let intelFlushBoxX (buf: int) (x0: int) (y0: int) (x1: int) (y1: int) =""",
 """let intelFlushBoxX (buf: KPtr) (x0: int) (y0: int) (x1: int) (y1: int) ="""),
("""let intelFlushBandY (tileRow: int) (ya: int) (yb: int) (b0: int) (b1: int) =
    let mutable xb = (b0 / 16) * 16
    while xb < b1 do
        intelFlushSpan (tileRow + (xb / 128) * 4096 + ((xb % 128) / 16) * 512 + ya * 16) ((yb - ya) * 16)
""",
"""let intelFlushBandY (tileRow: KPtr) (ya: int) (yb: int) (b0: int) (b1: int) =
    let mutable xb = (b0 / 16) * 16
    while xb < b1 do
        intelFlushSpan (kAdd tileRow ((xb / 128) * 4096 + ((xb % 128) / 16) * 512 + ya * 16)) ((yb - ya) * 16)
"""),
("""let intelFlushBoxY (buf: int) (x0: int) (y0: int) (x1: int) (y1: int) =""",
 """let intelFlushBoxY (buf: KPtr) (x0: int) (y0: int) (x1: int) (y1: int) ="""),
("""        let tileRow = buf + band * (intelFbStride / 128) * 4096
""",
"""        let tileRow = kAdd buf (band * (intelFbStride / 128) * 4096)
"""),
("""let intelFlushBox (buf: int) (x0: int) (y0: int) (x1: int) (y1: int) =""",
 """let intelFlushBox (buf: KPtr) (x0: int) (y0: int) (x1: int) (y1: int) ="""),
("""let intelTileBox (buf: int) (x0: int) (y0: int) (x1: int) (y1: int) (toTiled: int) =""",
 """let intelTileBox (buf: KPtr) (x0: int) (y0: int) (x1: int) (y1: int) (toTiled: int) ="""),
("""let intelTileDirty (buf: int) =
    if intelShadow <> 0 && gpuDirtyAny = 1 then""",
 """let intelTileDirty (buf: KPtr) =
    if int64 intelShadow <> 0L && gpuDirtyAny = 1 then"""),
# --- firmware image (checksums int64: ptrRead64 is a 64-bit word)
("""let mutable intelKeptSumSrc = 0
""", """let mutable intelKeptSumSrc = 0L
"""),
("""let intelSum (addr: int) (bytes: int) =
    let mutable s = 0
    let mutable i = 0
    while i < bytes do
        s <- s + ptrRead64 (addr + i)
        i <- i + 8
    s
""",
"""// RC-HOT
let intelSum (addr: KPtr) (bytes: int) =
    let c8 = rawWord 8L
    let e = kRaw (kAdd addr bytes)
    let mutable p = kRaw addr
    let mutable s = 0L
    while p < e do
        s <- s + int64 (ptrRead64 p)
        p <- p + c8
    s
"""),
("""let intelOldPageCpu (k: int) (phys: int64) =
    if intelIsDgfx = 1 then intelAper + int phys
    elif intelAper <> 0 && int64 (intelOrigSurf + (k + 1) * 4096) <= intelAperBytes then intelAper + intelOrigSurf + k * 4096
    else int phys
""",
"""let intelOldPageCpu (k: int) (phys: int64) : KPtr =
    if intelIsDgfx = 1 then kAddL intelAper phys
    elif intelHasAper () = 1 && int64 (intelOrigSurf + (k + 1) * 4096) <= intelAperBytes then kAdd intelAper (intelOrigSurf + k * 4096)
    else kvaOfPaddr (paddrOf phys)
"""),
("""        intelMemcpy (intelFbCpu0 + k * 4096) src 4096
""",
"""        kCopy (kAdd intelFbCpu0 (k * 4096)) src 4096
"""),
("""let intelLogKeptImage (dstSum: int) =""", """let intelLogKeptImage (dstSum: int64) ="""),
("""    putS " unmapped, sum src="
    putx intelKeptSumSrc
    putS " dst="
    putx dstSum
""",
"""    putS " unmapped, sum src="
    intelPutxL intelKeptSumSrc
    putS " dst="
    intelPutxL dstSum
"""),
("""    let mutable s = 0
    let mutable k = 0
    while k < intelFbPages do
        if intelOldPagePhys k <> 0 then s <- s + intelSum (intelFbCpu0 + k * 4096) 4096
""",
"""    let mutable s = 0L
    let mutable k = 0
    while k < intelFbPages do
        if intelOldPagePhys k <> 0L then s <- s + intelSum (kAdd intelFbCpu0 (k * 4096)) 4096
"""),
# --- present path
("""let intelFlushDirtyCached (buf: int) =""", """let intelFlushDirtyCached (buf: KPtr) ="""),
("""let intelFlushDirty (buf: int) =""", """let intelFlushDirty (buf: KPtr) ="""),
("""let intelSyncDirty (dst: int) (src: int) =
    let x0 = gpuDirtyX0
    let n = gpuDirtyX1 - gpuDirtyX0
    let mutable y = gpuDirtyY0
    while y < gpuDirtyY1 && gpuDirtyAny = 1 do
        let off = y * intelFbStride + x0 * 4
        gpuCopySpan (dst + off) (src + off) n
""",
"""let intelSyncDirty (dst: KPtr) (src: KPtr) =
    let x0 = gpuDirtyX0
    let n = gpuDirtyX1 - gpuDirtyX0
    let mutable y = gpuDirtyY0
    while y < gpuDirtyY1 && gpuDirtyAny = 1 do
        let off = y * intelFbStride + x0 * 4
        gpuCopySpanK (kAdd dst off) (kAdd src off) n
"""),
("""let intelDrawBuf () = if intelShadow <> 0 then intelShadow else intelBufCpu (1 - intelFront)
let intelDrawStride () = if intelShadow <> 0 then intelShadowStride else intelFbStride
""",
"""let intelDrawBuf () : KPtr = if int64 intelShadow <> 0L then intelShadow else intelBufCpu (1 - intelFront)
let intelDrawStride () = if int64 intelShadow <> 0L then intelShadowStride else intelFbStride
"""),
("""let intelDrawGgtt () = if intelShadow <> 0 then 0 else intelBufGgtt (1 - intelFront)""",
 """let intelDrawGgtt () = if int64 intelShadow <> 0L then 0 else intelBufGgtt (1 - intelFront)"""),
("""let intelSecCpu : int[] = Array.zeroCreate 4
""",
"""let intelSecCpu : int64[] = Array.zeroCreate 4      // raw KPtr values; read through intelSecCpuK
"""),
("""let intelPlaneW (p: int) =""",
"""let intelSecCpuK (p: int) : KPtr = kptrOf intelSecCpu.[p]

let intelPlaneW (p: int) ="""),
("""let intelSecCopyBox (p: int) (src: int) (srcStride: int) (x0: int) (y0: int) (x1: int) (y1: int) =
    let cx1 = gpuMin x1 intelSecW.[p]
    let cy1 = gpuMin y1 intelSecH.[p]
    let fb = intelSecCpu.[p]
    let st = intelSecStride.[p]
    let mutable y = y0
    while y < cy1 && x0 < cx1 do
        gpuCopySpan64 (fb + y * st + x0 * 4) (src + y * srcStride + x0 * 4) ((cx1 - x0) * 4)
        intelFlushSpan (fb + y * st + x0 * 4) ((cx1 - x0) * 4)
""",
"""let intelSecCopyBox (p: int) (src: KPtr) (srcStride: int) (x0: int) (y0: int) (x1: int) (y1: int) =
    let cx1 = gpuMin x1 intelSecW.[p]
    let cy1 = gpuMin y1 intelSecH.[p]
    let fb = intelSecCpuK p
    let st = intelSecStride.[p]
    let mutable y = y0
    while y < cy1 && x0 < cx1 do
        gpuCopySpan64K (kAdd fb (y * st + x0 * 4)) (kAdd src (y * srcStride + x0 * 4)) ((cx1 - x0) * 4)
        intelFlushSpan (kAdd fb (y * st + x0 * 4)) ((cx1 - x0) * 4)
"""),
("""let intelMirrorBox (src: int) (srcStride: int)""", """let intelMirrorBox (src: KPtr) (srcStride: int)"""),
("""    intelSecCpu.[p] <- intelCpuOf fb intelSecGgtt.[p] (pages * 4096)
    memzero intelSecCpu.[p] (pages * 4096)
""",
"""    intelSecCpu.[p] <- int64 (intelCpuOf fb intelSecGgtt.[p] (pages * 4096))
    kZero (intelSecCpuK p) (pages * 4096)
"""),
("""    if intelIsAper intelSecCpu.[p] = 1 then putS " via aperture" else putS \"\"""",
 """    if intelIsAper (intelSecCpuK p) = 1 then putS " via aperture" else putS \"\""""),
("""    if intelShadow <> 0 && intelPendAny = 1 then gpuDirtyUnion""",
 """    if int64 intelShadow <> 0L && intelPendAny = 1 then gpuDirtyUnion"""),
("""let intelResync (newBack: int) (newFront: int) =
    if intelShadow <> 0 then intelShadowPend ()""",
 """let intelResync (newBack: KPtr) (newFront: KPtr) =
    if int64 intelShadow <> 0L then intelShadowPend ()"""),
("""    if intelFlips <= 8 then intelLogPresent ()
    gpuFbAddr <- intelDrawBuf ()
""",
"""    if intelFlips <= 8 then intelLogPresent ()
    gpuSetFb (intelDrawBuf ())
"""),
("""let intelPublish () =
    gpuFbAddr <- intelDrawBuf ()
""",
"""let intelPublish () =
    gpuSetFb (intelDrawBuf ())
"""),
("""    intelPutHex " draw fb=" gpuFbAddr
""",
"""    intelPutHex " draw fb=" (int (int64 (gpuFbK ())))   // low 32 bits, as before
"""),
("""    if intelAper = 0 then intelAperInit ()
    let ok = intelAllocFbs ()""",
 """    if intelHasAper () = 0 then intelAperInit ()
    let ok = intelAllocFbs ()"""),
("""    let fake = fakeGpuTryBind "Intel" intelBar0
    if fake = 0 && gpuFbAddr <> 0 then""",
 """    let fake = fakeGpuTryBindP "Intel" (paddrOf (int64 intelMmio))
    if fake = 0 && int64 (gpuFbK ()) <> 0L then"""),
("""    intelSetBar0 gpuPciBar0
""",
"""    intelSetBar0P gpuPciBar0P
"""),
]
