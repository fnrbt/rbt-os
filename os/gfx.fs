[<AutoOpen>]
module Gfx

// ============================================================================
// Drawing layer over whatever GPU backend is bound (gpu_drv.fs globals):
// rects, copies, lines, 8x16 text (os/font.fs), a scrolling text console,
// and gfxPresent (dirty-rect present through gpuFlush).
//
// All drawing goes to gpuFbK () (the backend's draw / back buffer) and marks
// gpu_drv's dirty box.  Nothing is visible until gfxPresent ().
// Colors are 0x00RRGGBB.
// ============================================================================

let gfxRgb (r: int) (g: int) (b: int) = ((r &&& 0xFF) <<< 16) ||| ((g &&& 0xFF) <<< 8) ||| (b &&& 0xFF)

let gfxReady () = if gpuReady = 1 && int64 (gpuFbK ()) <> 0L then 1 else 0

// --- Rectangles ---
let gfxFill (x: int) (y: int) (w: int) (h: int) (c: int) =
    let _ = gpuFillRect x y w h c
    ()

let gfxRectOutline (x: int) (y: int) (w: int) (h: int) (c: int) =
    gfxFill x y w 1 c
    gfxFill x (y + h - 1) w 1 c
    gfxFill x y 1 h c
    gfxFill (x + w - 1) y 1 h c

let gfxClear (c: int) = gfxFill 0 0 gpuFbWidth gpuFbHeight c

// Blit from another surface into the framebuffer (backend fast path).
let gfxBlit (src: KPtr) (srcStride: int) (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) =
    let _ = gpuBlitK src sx sy dx dy w h srcStride
    ()

// Copy a rect inside the framebuffer.  Overlap-safe when moving up
// (dy <= sy, rows copied top-down) or down (rows copied bottom-up).
let gfxCopyRowsDown (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) =
    let mutable r = 0
    let fb = gpuFbK ()
    while r < h do
        let src = kAdd fb (((sy + r) * gpuFbStride + sx * 4) * 1<bytes>)
        let dst = kAdd fb (((dy + r) * gpuFbStride + dx * 4) * 1<bytes>)
        gpuCopySpanK dst src w
        gpuYieldPoint ()
        r <- r + 1

let gfxCopyRowsUp (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) =
    let mutable r = h - 1
    let fb = gpuFbK ()
    while r >= 0 do
        let src = kAdd fb (((sy + r) * gpuFbStride + sx * 4) * 1<bytes>)
        let dst = kAdd fb (((dy + r) * gpuFbStride + dx * 4) * 1<bytes>)
        gpuCopySpanK dst src w
        gpuYieldPoint ()
        r <- r - 1

// Source and destination must lie inside the framebuffer (no clipping).
let gfxCopyRect (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) =
    if dy <= sy then gfxCopyRowsDown sx sy dx dy w h
    else gfxCopyRowsUp sx sy dx dy w h
    gpuMarkDirty dx dy w h

// --- Pixels and lines ---
let gfxPlot (x: int) (y: int) (c: int) =
    if x >= 0 && y >= 0 && x < gpuFbWidth && y < gpuFbHeight then
        kWr32 (gpuFbK ()) ((y * gpuFbStride + x * 4) * 1<bytes>) c

let gfxPixel (x: int) (y: int) (c: int) =
    gfxPlot x y c
    gpuMarkDirty x y 1 1

let gfxAbs (v: int) = if v < 0 then 0 - v else v
let gfxSign (v: int) = if v < 0 then -1 else 1

// Bresenham; the bounding box is marked dirty once.
let gfxLine (x0: int) (y0: int) (x1: int) (y1: int) (c: int) =
    let dx = gfxAbs (x1 - x0)
    let dy = 0 - (gfxAbs (y1 - y0))
    let sx = gfxSign (x1 - x0)
    let sy = gfxSign (y1 - y0)
    let mutable x = x0
    let mutable y = y0
    let mutable err = dx + dy
    let mutable go = 1
    while go = 1 do
        gfxPlot x y c
        if x = x1 && y = y1 then go <- 0
        let e2 = 2 * err
        if go = 1 && e2 >= dy then
            err <- err + dy
            x <- x + sx
        if go = 1 && e2 <= dx then
            err <- err + dx
            y <- y + sy
    gpuMarkDirty (gpuMin x0 x1) (gpuMin y0 y1) (dx + 1) (1 - dy)

// --- Gradients ---
let gfxLerp (a: int) (b: int) (t: int) (n: int) = a + ((b - a) * t) / n

let gfxLerpRgb (c0: int) (c1: int) (t: int) (n: int) =
    let r = gfxLerp ((c0 >>> 16) &&& 0xFF) ((c1 >>> 16) &&& 0xFF) t n
    let g = gfxLerp ((c0 >>> 8) &&& 0xFF) ((c1 >>> 8) &&& 0xFF) t n
    let b = gfxLerp (c0 &&& 0xFF) (c1 &&& 0xFF) t n
    gfxRgb r g b

let gfxGradientV (x: int) (y: int) (w: int) (h: int) (c0: int) (c1: int) =
    let n = gpuMax 1 (h - 1)
    let mutable r = 0
    while r < h do
        gfxFill x (y + r) w 1 (gfxLerpRgb c0 c1 r n)
        r <- r + 1

let gfxGradientH (x: int) (y: int) (w: int) (h: int) (c0: int) (c1: int) =
    let n = gpuMax 1 (w - 1)
    let mutable i = 0
    while i < w do
        gfxFill (x + i) y 1 h (gfxLerpRgb c0 c1 i n)
        i <- i + 1

// --- Text (8x16, opaque background) ---
let gfxGlyphRow (px: KPtr) (bits: int) (fg: int) (bg: int) =
    let mutable i = 0
    while i < 8 do
        let on = (bits >>> (7 - i)) &&& 1
        let col = if on = 1 then fg else bg
        kWr32 px ((i * 4) * 1<bytes>) col
        i <- i + 1

let gfxCharClipped (x: int) (y: int) (ch: int) (fg: int) (bg: int) =
    let g = (ch &&& 0x7F) * fontH
    let mutable r = 0
    while r < fontH do
        let bits = fontGlyphs.[g + r]
        let mutable i = 0
        while i < 8 do
            let on = (bits >>> (7 - i)) &&& 1
            let col = if on = 1 then fg else bg
            gfxPlot (x + i) (y + r) col
            i <- i + 1
        r <- r + 1

let gfxCharFast (x: int) (y: int) (ch: int) (fg: int) (bg: int) =
    let g = (ch &&& 0x7F) * fontH
    let fb = gpuFbK ()
    let mutable r = 0
    while r < fontH do
        gfxGlyphRow (kAdd fb (((y + r) * gpuFbStride + x * 4) * 1<bytes>)) fontGlyphs.[g + r] fg bg
        r <- r + 1

let gfxChar (x: int) (y: int) (ch: int) (fg: int) (bg: int) =
    let inside = x >= 0 && y >= 0 && x + 8 <= gpuFbWidth && y + 16 <= gpuFbHeight
    if inside then gfxCharFast x y ch fg bg
    else gfxCharClipped x y ch fg bg
    gpuMarkDirty x y 8 16

// Returns the x after the last character.
let gfxText (x: int) (y: int) (s: string) (fg: int) (bg: int) =
    let n = int (strByteLen s)
    let mutable i = 0
    while i < n do
        gfxChar (x + i * 8) y (strByteAt s i) fg bg
        i <- i + 1
    x + n * 8

let gfxNumDigits (v: int) =
    let mutable n = 1
    let mutable t = v / 10
    while t > 0 do
        n <- n + 1
        t <- t / 10
    n

// Non-negative decimal.  Returns the x after the last digit.
let gfxNum (x: int) (y: int) (v: int) (fg: int) (bg: int) =
    let n = gfxNumDigits v
    let mutable t = v
    let mutable i = n - 1
    while i >= 0 do
        gfxChar (x + i * 8) y (48 + t % 10) fg bg
        t <- t / 10
        i <- i - 1
    x + n * 8

// --- Present ---
// Pushes the dirty box to the screen (flip / flush, backend-specific).
let gfxPresent () =
    if gpuDirtyAny = 1 then
        let x = gpuDirtyX0
        let y = gpuDirtyY0
        let _ = gpuFlush x y (gpuDirtyX1 - x) (gpuDirtyY1 - y)
        ()

// ============================================================================
// Text console: a character grid in a pixel region; scrolls by copying the
// region up one text line.  Does not present; call conFlush ().
// ============================================================================
let mutable conX = 0
let mutable conY = 0
let mutable conCols = 0
let mutable conRows = 0
let mutable conCol = 0
let mutable conRow = 0
let mutable conFg = 0xC0C0C0
let mutable conBg = 0
let mutable conOn = 0
let mutable conScrolls = 0

let conInit (x: int) (y: int) (cols: int) (rows: int) (fg: int) (bg: int) =
    conX <- x
    conY <- y
    conCols <- gpuMax 1 cols
    conRows <- gpuMax 1 rows
    conCol <- 0
    conRow <- 0
    conFg <- fg
    conBg <- bg
    conOn <- gfxReady ()
    if conOn = 1 then gfxFill x y (conCols * 8) (conRows * 16) bg

// Whole screen, 8x16 cells.
let conInitScreen (fg: int) (bg: int) =
    conInit 0 0 (gpuFbWidth / 8) (gpuFbHeight / 16) fg bg

let conScroll () =
    let w = conCols * 8
    gfxCopyRect conX (conY + 16) conX conY w ((conRows - 1) * 16)
    gfxFill conX (conY + (conRows - 1) * 16) w 16 conBg
    conScrolls <- conScrolls + 1

let mutable conBatch = 0      // 1: scrolling was done up front (conDrainQueued)

let conNewline () =
    conCol <- 0
    conRow <- conRow + 1
    if conRow >= conRows then
        if conBatch = 0 then conScroll ()
        conRow <- conRows - 1

// conRow < 0: a line that scrolled off within the current batch (not drawn).
let conGlyph (c: int) =
    if conCol >= conCols then conNewline ()
    if conRow >= 0 then gfxChar (conX + conCol * 8) (conY + conRow * 16) c conFg conBg
    conCol <- conCol + 1

let conPutcOn (c: int) =
    if c = 10 then conNewline ()
    elif c = 13 then conCol <- 0
    else conGlyph c

let conPutc (c: int) =
    if conOn = 1 then conPutcOn c

let conPutS (s: string) =
    let n = int (strByteLen s)
    let mutable i = 0
    while i < n do
        conPutc (strByteAt s i)
        i <- i + 1

let conPutd (v: int) =
    let n = gfxNumDigits v
    let mutable div = 1
    let mutable k = 1
    while k < n do
        div <- div * 10
        k <- k + 1
    while div > 0 do
        conPutc (48 + (v / div) % 10)
        div <- div / 10

let conPutHexDigit (d: int) =
    let c = if d < 10 then 48 + d else 87 + d
    conPutc c

let conPutx32 (v: int) =
    conPutc 48
    conPutc 120
    let mutable sh = 28
    while sh >= 0 do
        conPutHexDigit ((v >>> sh) &&& 0xF)
        sh <- sh - 4

let conFlush () = gfxPresent ()

// ----------------------------------------------------------------------------
// Batched rendering of the GPU proc's log queue (gpu_drv.fs gpuConDrain):
// simulate the cursor over the queued bytes to count the scrolls, scroll once
// by that many lines, then draw the bytes with scrolling off (lines that
// scrolled off within the batch are skipped).  One band move per batch
// instead of one per line.
// ----------------------------------------------------------------------------
let mutable conSimCol = 0
let mutable conSimRow = 0
let mutable conSimK = 0

let conSimNewline () =
    conSimCol <- 0
    conSimRow <- conSimRow + 1
    if conSimRow >= conRows then
        conSimK <- conSimK + 1
        conSimRow <- conRows - 1

let conSimByte (c: int) =
    if c = 10 then conSimNewline ()
    elif c = 13 then conSimCol <- 0
    else
        if conSimCol >= conCols then conSimNewline ()
        conSimCol <- conSimCol + 1

let conSimScrolls (t0: int) (n: int) =
    conSimCol <- conCol
    conSimRow <- conRow
    conSimK <- 0
    let mutable i = 0
    while i < n do
        conSimByte (gpuLogByte (t0 + i))
        i <- i + 1
        // The prepass can cover 16 KiB before drawing the first row.
        if (i &&& 63) = 0 then gpuYieldPoint ()
    conSimK

let conScrollBy (k: int) =
    let w = conCols * 8
    if k >= conRows then gfxFill conX conY w (conRows * 16) conBg
    else
        gfxCopyRect conX (conY + 16 * k) conX conY w ((conRows - k) * 16)
        gfxFill conX (conY + (conRows - k) * 16) w (16 * k) conBg
    conScrolls <- conScrolls + k
    conRow <- conRow - k

let conDrainBytes (t0: int) (n: int) =
    let mutable i = 0
    while i < n do
        conPutc (gpuLogByte (t0 + i))
        gpuYieldPoint ()
        i <- i + 1

let conDrainQueued () =
    let n = gpuMin (gpuLogAvail ()) 16384
    let t0 = gpuLogTail
    let k = conSimScrolls t0 n
    if k > 0 then conScrollBy k
    conBatch <- 1
    conDrainBytes t0 n
    conBatch <- 0
    gpuLogTail <- t0 + n
    gpuConBytes <- gpuConBytes + n

// ============================================================================
// Demo scene (deterministic: the visual acceptance test compares it with a
// golden image).  Scales with the mode; clipped on small framebuffers.
// ============================================================================
// One subtitle per backend (Intel's is the one in the Intel goldens).
let gfxDemoSubtitle (x: int) =
    let s =
        if gpuBackend = 2 then "- Intel display takeover, double-buffered, dirty-rect present"
        elif gpuBackend = 1 then "- virtio-gpu 2D, dirty-rect transfer + flush"
        elif gpuBackend = 6 then "- Intel primary plane, firmware mode, linear aperture"
        elif gpuBackend = 4 then "- UEFI GOP framebuffer (bochs/std VGA)"
        else "- framebuffer"
    let _ = gfxText x 8 s 0x90C8FF 0x101828
    ()

let gfxDemoTitle (w: int) =
    gfxFill 0 0 w 32 0x101828
    gfxFill 0 32 w 2 0x40A0FF
    let x = gfxText 12 8 "fsc OS" 0xFFFFFF 0x101828
    gfxDemoSubtitle (x + 8)

// Layout from the mode (gfxLayout): the 1024x768 golden is the reference
// (fan r=120 at (680,200), frame box at (560,340), log band from y=518).
let mutable gfxFanR = 120
let mutable gfxFanX = 680
let mutable gfxFanY = 200
let mutable gfxFrameX = 560
let mutable gfxFrameY = 340
let mutable gfxBandTop = 518      // log band: [gfxBandTop, height), full width

let private gfxFanRadius h = gpuMax 16 ((h * 5) / 32)
let private gfxFanCenterY r = 80 + r
let private gfxFrameTop r = gfxFanCenterY r + r + 20
let private gfxLogTop h frameY = gpuMin (gpuMax 518 (frameY + 64)) (gpuMax 0 (h - 48))
let gfxLogBandTop h = gfxLogTop h (gfxFrameTop (gfxFanRadius h))

let gfxLayout () =
    let w = gpuFbWidth
    let h = gpuFbHeight
    gfxFanR <- gfxFanRadius h
    gfxFanY <- gfxFanCenterY gfxFanR
    gfxFanX <- gpuMax (560 + gfxFanR) (w - 224 - gfxFanR)
    gfxFrameX <- gfxFanX - gfxFanR
    gfxFrameY <- gfxFrameTop gfxFanR
    gfxBandTop <- gfxLogTop h gfxFrameY

let gfxDemoMode (y: int) =
    let bg = 0x183040
    gfxFill 16 y (gpuFbWidth / 2 + 8) 24 bg
    let x0 = gfxText 24 (y + 4) "mode " 0xE0E0E0 bg
    let x1 = gfxNum x0 (y + 4) gpuFbWidth 0xFFFF80 bg
    let x2 = gfxText x1 (y + 4) "x" 0xE0E0E0 bg
    let x3 = gfxNum x2 (y + 4) gpuFbHeight 0xFFFF80 bg
    let x4 = gfxText x3 (y + 4) " XRGB8888 stride " 0xE0E0E0 bg
    let x5 = gfxNum x4 (y + 4) gpuFbStride 0xFFFF80 bg
    let x6 = gfxText x5 (y + 4) " backend " 0xE0E0E0 bg
    let _ = gfxNum x6 (y + 4) gpuBackend 0xFFFF80 bg
    ()

// Module-level (not per call: an array literal in a body allocates each call).
let gfxDemoColors = [| 0xFF0000; 0x00FF00; 0x0000FF; 0xFFFF00; 0x00FFFF; 0xFF00FF; 0xFFFFFF; 0x808080 |]

let gfxDemoBox (i: int) (y: int) =
    let x = 16 + i * 64
    gfxFill x y 56 56 gfxDemoColors.[i]
    gfxRectOutline (x - 2) (y - 2) 60 60 0xFFFFFF
    let _ = gfxNum (x + 4) (y + 20) i 0x000000 gfxDemoColors.[i]
    ()

let gfxDemoBoxes (y: int) =
    let mutable i = 0
    while i < 8 do
        gfxDemoBox i y
        i <- i + 1

let gfxDemoFan (cx: int) (cy: int) (r: int) =
    let mutable i = 0
    while i <= 16 do
        let ex = cx - r + (2 * r * i) / 16
        let c = gfxLerpRgb 0xFF4040 0x40FF40 i 16
        gfxLine cx cy ex (cy - r) c
        gfxLine cx cy ex (cy + r) c
        i <- i + 1
    gfxRectOutline (cx - r) (cy - r) (2 * r + 1) (2 * r + 1) 0xFFFFFF

let gfxDemoConsole (x: int) (y: int) =
    gfxRectOutline (x - 3) (y - 3) (48 * 8 + 6) (8 * 16 + 6) 0x40A0FF
    conInit x y 48 8 0x80FF80 0x000000
    conPutS "fsc console: 48x8 cells, scrolls by region copy\n"
    let mutable i = 1
    while i <= 12 do
        conPutS "line "
        conPutd i
        conPutS " of 12: the quick brown fox"
        conPutc 10
        i <- i + 1
    conPutS "scrolls="
    conPutd conScrolls

let gfxDrawDemoScene () =
    let w = gpuFbWidth
    let h = gpuFbHeight
    gfxGradientV 0 0 w h 0x102040 0x206060
    gfxLayout ()
    gfxDemoTitle w
    gfxDemoMode 48
    gfxDemoBoxes 96
    gfxGradientH 16 176 (w / 2) 24 0x000000 0xFFFFFF
    gfxGradientH 16 204 (w / 2) 24 0xFF0000 0x0000FF
    gfxDemoFan gfxFanX gfxFanY gfxFanR
    gfxDemoConsole 24 360

let gfxDemoScene () =
    if gfxReady () = 1 then
        let t0 = int64 (cycles ())
        gfxDrawDemoScene ()
        let t1 = int64 (cycles ())
        gfxPresent ()
        putS "[GFX] demo scene presented draw="
        putd (int ((t1 - t0) / 1000L))
        putS "kcyc present="
        putd (int ((int64 (cycles ()) - t1) / 1000L))
        putS "kcyc\n"

// Incremental updates after boot (called once the IDT is up, so a backend
// can switch flip completion to interrupts): small dirty rects per present.
let gfxDemoFrame (i: int) (n: int) =
    let bg = 0x183040
    let fx = gfxFrameX
    let fy = gfxFrameY
    gfxFill fx fy 240 40 bg
    gfxRectOutline fx fy 240 40 0x40A0FF
    let x = gfxText (fx + 12) (fy + 4) "frame " 0xE0E0E0 bg
    let x2 = gfxNum x (fy + 4) i 0xFFFF80 bg
    let x3 = gfxText x2 (fy + 4) "/" 0xE0E0E0 bg
    let _ = gfxNum x3 (fy + 4) n 0xFFFF80 bg
    gfxFill (fx + 12) (fy + 24) ((216 * i) / n) 8 0x40FF40

let private gfxDemoFrameCount = 5
let gfxDrawDemoFinalFrame () = gfxDemoFrame gfxDemoFrameCount gfxDemoFrameCount

let gfxDemoAnimate () =
    if gfxReady () = 1 then
        let n = gfxDemoFrameCount
        let mutable i = 1
        while i <= n do
            gfxDemoFrame i n
            let t0 = int64 (cycles ())
            gfxPresent ()
            putS "[GFX] frame "
            putd i
            putS " present="
            putd (int ((int64 (cycles ()) - t0) / 1000L))
            putS "kcyc\n"
            i <- i + 1

// ============================================================================
// Kernel log console: a band at the bottom of the screen (below the demo
// scene, sized to what is left of the mode), set up in the GPU proc after
// the demo scene and the animation, so everything above the band stays
// deterministic; the visual acceptance test masks the band (accept_os.sh
// takes the rectangle from the "band=" log line).  The GPU proc tails the
// log ring into it (gpu_drv.fs gpuConDrain); putc never draws.
// ============================================================================

let gfxLogMirrorOn () =
    if gfxReady () = 1 then
        gfxLayout ()
        let top = gfxBandTop
        let rows = gpuMax 1 ((gpuFbHeight - top - 2) / 16)
        gfxFill 0 top gpuFbWidth 2 0x40A0FF
        conInit 0 (top + 2) (gpuFbWidth / 8) rows 0xC0C0C0 0x000000
        gfxPresent ()
        putS "[GFX] kernel log mirrored to the screen console band=0,"
        putd top
        putc 44
        putd gpuFbWidth
        putc 44
        putd (gpuFbHeight - top)
        putS " rows="
        putd rows
        nl ()
        gpuConBandY <- top                 // the GPU proc adopts the band as a surface
        gpuConBandH <- gpuFbHeight - top

// Called once after gpuDetect: incremental demo frames, then the log mirror.
// Laptop panels: step the backlight (30%, 70%) once the demo is up, then
// back to the level firmware left; a no-op without a backlight.
let gfxBrightnessDemo () =
    let orig = gpuBrightnessPct
    // Firmware scanout is read-only until an explicit brightness request.
    if orig >= 0 && gpuBackend <> 6 then
        let _ = gpuSetBrightness 30
        let _ = gpuSetBrightness 70
        let _ = gpuSetBrightness orig
        putS "[GFX] brightness demo: 30% -> 70% -> "
        putd orig
        putS "% (as found)\n"
