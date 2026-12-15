[<AutoOpen>]
module Gfx

// ============================================================================
// Drawing layer over whatever GPU backend is bound (gpu_drv.fs globals):
// rects, copies, lines, 8x16 text (os/font.fs), a scrolling text console,
// and gfxPresent (dirty-rect present through gpuDoFlush).
//
// All drawing goes to gpuFbAddr (the backend's draw / back buffer) and marks
// gpu_drv's dirty box.  Nothing is visible until gfxPresent ().
// Colors are 0x00RRGGBB.  fsc: keep functions small.
// ============================================================================

let gfxRgb (r: int) (g: int) (b: int) = ((r &&& 0xFF) <<< 16) ||| ((g &&& 0xFF) <<< 8) ||| (b &&& 0xFF)

let gfxReady () = if gpuReady = 1 && gpuFbAddr <> 0 then 1 else 0

// --- Rectangles ---
let gfxFill (x: int) (y: int) (w: int) (h: int) (c: int) =
    let _ = gpuDoFillRect x y w h c
    ()

let gfxRectOutline (x: int) (y: int) (w: int) (h: int) (c: int) =
    gfxFill x y w 1 c
    gfxFill x (y + h - 1) w 1 c
    gfxFill x y 1 h c
    gfxFill (x + w - 1) y 1 h c

let gfxClear (c: int) = gfxFill 0 0 gpuFbWidth gpuFbHeight c

// Blit from another surface into the framebuffer (backend fast path).
let gfxBlit (src: int) (srcStride: int) (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) =
    let _ = gpuDoBlit src sx sy dx dy w h srcStride
    ()

// Copy a rect inside the framebuffer.  Overlap-safe when moving up
// (dy <= sy, rows copied top-down) or down (rows copied bottom-up).
let gfxCopyRowsDown (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) =
    let mutable r = 0
    while r < h do
        let src = gpuFbAddr + (sy + r) * gpuFbStride + sx * 4
        let dst = gpuFbAddr + (dy + r) * gpuFbStride + dx * 4
        gpuCopySpan dst src w
        r <- r + 1

let gfxCopyRowsUp (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) =
    let mutable r = h - 1
    while r >= 0 do
        let src = gpuFbAddr + (sy + r) * gpuFbStride + sx * 4
        let dst = gpuFbAddr + (dy + r) * gpuFbStride + dx * 4
        gpuCopySpan dst src w
        r <- r - 1

// Source and destination must lie inside the framebuffer (no clipping).
let gfxCopyRect (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) =
    if dy <= sy then gfxCopyRowsDown sx sy dx dy w h
    else gfxCopyRowsUp sx sy dx dy w h
    gpuMarkDirty dx dy w h

// --- Pixels and lines ---
let gfxPlot (x: int) (y: int) (c: int) =
    if x >= 0 && y >= 0 && x < gpuFbWidth && y < gpuFbHeight then
        ptrWrite32 (gpuFbAddr + y * gpuFbStride + x * 4) c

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
let gfxGlyphRow (px: int) (bits: int) (fg: int) (bg: int) =
    let mutable i = 0
    while i < 8 do
        let on = (bits >>> (7 - i)) &&& 1
        let col = if on = 1 then fg else bg
        ptrWrite32 (px + i * 4) col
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
    let mutable r = 0
    while r < fontH do
        gfxGlyphRow (gpuFbAddr + (y + r) * gpuFbStride + x * 4) fontGlyphs.[g + r] fg bg
        r <- r + 1

let gfxChar (x: int) (y: int) (ch: int) (fg: int) (bg: int) =
    let inside = x >= 0 && y >= 0 && x + 8 <= gpuFbWidth && y + 16 <= gpuFbHeight
    if inside then gfxCharFast x y ch fg bg
    else gfxCharClipped x y ch fg bg
    gpuMarkDirty x y 8 16

let gfxStrLen (s: string) = ((ptrRead64 (objAddr s)) >>> 16) &&& 0xFFFF
let gfxStrByte (s: string) (i: int) = ptrRead8 (objAddr s + 16 + i)

// Returns the x after the last character.
let gfxText (x: int) (y: int) (s: string) (fg: int) (bg: int) =
    let n = gfxStrLen s
    let mutable i = 0
    while i < n do
        gfxChar (x + i * 8) y (gfxStrByte s i) fg bg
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
        let _ = gpuDoFlush x y (gpuDirtyX1 - x) (gpuDirtyY1 - y)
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

let conNewline () =
    conCol <- 0
    conRow <- conRow + 1
    if conRow >= conRows then
        conScroll ()
        conRow <- conRows - 1

let conGlyph (c: int) =
    if conCol >= conCols then conNewline ()
    gfxChar (conX + conCol * 8) (conY + conRow * 16) c conFg conBg
    conCol <- conCol + 1

let conPutcOn (c: int) =
    if c = 10 then conNewline ()
    elif c = 13 then conCol <- 0
    else conGlyph c

let conPutc (c: int) =
    if conOn = 1 then conPutcOn c

let conPutS (s: string) =
    let n = gfxStrLen s
    let mutable i = 0
    while i < n do
        conPutc (gfxStrByte s i)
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

// ============================================================================
// Demo scene (deterministic: the visual acceptance test compares it with a
// golden image).  Scales with the mode; clipped on small framebuffers.
// ============================================================================
let gfxDemoTitle (w: int) =
    gfxFill 0 0 w 32 0x101828
    gfxFill 0 32 w 2 0x40A0FF
    let x = gfxText 12 8 "fsc OS" 0xFFFFFF 0x101828
    let _ = gfxText (x + 8) 8 "- Intel display takeover, double-buffered, dirty-rect present" 0x90C8FF 0x101828
    ()

// Layout from the mode (gfxLayout): the 1024x768 golden is the reference
// (fan r=120 at (680,200), frame box at (560,340), log band from y=518).
let mutable gfxFanR = 120
let mutable gfxFanX = 680
let mutable gfxFanY = 200
let mutable gfxFrameX = 560
let mutable gfxFrameY = 340
let mutable gfxBandTop = 518      // log band: [gfxBandTop, height), full width

let gfxLayout () =
    let w = gpuFbWidth
    let h = gpuFbHeight
    gfxFanR <- gpuMax 16 ((h * 5) / 32)
    gfxFanY <- 80 + gfxFanR
    gfxFanX <- gpuMax (560 + gfxFanR) (w - 224 - gfxFanR)
    gfxFrameX <- gfxFanX - gfxFanR
    gfxFrameY <- gfxFanY + gfxFanR + 20
    gfxBandTop <- gpuMin (gpuMax 518 (gfxFrameY + 64)) (gpuMax 0 (h - 48))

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

let gfxDemoBox (i: int) (y: int) =
    let colors = [| 0xFF0000; 0x00FF00; 0x0000FF; 0xFFFF00; 0x00FFFF; 0xFF00FF; 0xFFFFFF; 0x808080 |]
    let x = 16 + i * 64
    gfxFill x y 56 56 colors.[i]
    gfxRectOutline (x - 2) (y - 2) 60 60 0xFFFFFF
    let _ = gfxNum (x + 4) (y + 20) i 0x000000 colors.[i]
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

let gfxDemoScene () =
    if gfxReady () = 1 then
        let w = gpuFbWidth
        let h = gpuFbHeight
        let t0 = cpuRdtsc ()
        gfxGradientV 0 0 w h 0x102040 0x206060
        gfxLayout ()
        gfxDemoTitle w
        gfxDemoMode 48
        gfxDemoBoxes 96
        gfxGradientH 16 176 (w / 2) 24 0x000000 0xFFFFFF
        gfxGradientH 16 204 (w / 2) 24 0xFF0000 0x0000FF
        gfxDemoFan gfxFanX gfxFanY gfxFanR
        gfxDemoConsole 24 360
        let t1 = cpuRdtsc ()
        gfxPresent ()
        putS "[GFX] demo scene presented draw="
        putd ((t1 - t0) / 1000)
        putS "kcyc present="
        putd ((cpuRdtsc () - t1) / 1000)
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

let gfxDemoAnimate () =
    if gfxReady () = 1 then
        let n = 5
        let mutable i = 1
        while i <= n do
            gfxDemoFrame i n
            let t0 = cpuRdtsc ()
            gfxPresent ()
            putS "[GFX] frame "
            putd i
            putS " present="
            putd ((cpuRdtsc () - t0) / 1000)
            putS "kcyc\n"
            i <- i + 1

// ============================================================================
// Kernel log mirror: base.fs putc hands every byte to putcHook once
// putcHookActive = 1.  The log gets its own console band at the bottom of the
// screen (below the demo scene, sized to what is left of the mode), enabled
// only after the demo scene and the animation, so everything above the band
// stays deterministic; the visual acceptance test masks the band
// (accept_os.sh takes the rectangle from the "band=" log line).
// One present per line (the hook sees CR before LF; CR only rewinds).
// ============================================================================
let gfxLogPutc (c: int) =
    conPutc c
    if c = 10 then gfxPresent ()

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
        putcHook <- gfxLogPutc
        putcHookActive <- 1

// Called once after gpuDetect: incremental demo frames, then the log mirror.
// Laptop panels: step the backlight (30%, 70%) once the demo is up, then
// back to the level firmware left; a no-op without a backlight.
let gfxBrightnessDemo () =
    let orig = gpuBrightnessPct
    if orig >= 0 then
        let _ = gpuSetBrightness 30
        let _ = gpuSetBrightness 70
        let _ = gpuSetBrightness orig
        putS "[GFX] brightness demo: 30% -> 70% -> "
        putd orig
        putS "% (as found)\n"

// ============================================================================
// Compositor demo client (gpu_drv.fs GPU_SURF_*): surfaces are bufs, painted
// by the client and handed to the GPU proc.  Off by default (it changes the
// screen, so the demo goldens would not hold); QEMU
// -fw_cfg name=opt/fsc/compdemo,string=1 turns it on.  It runs as its own
// proc once the scheduler starts and the GPU proc is up.
// ============================================================================
let mutable gfxCompDemoForce = 0

let gfxSurfPaint (h: int) (w: int) (hh: int) (c0: int) (c1: int) (edge: int) =
    let p0 = bufAddr h
    let stride = w * 4
    let mutable y = 0
    while y < hh do
        let c = if y < 3 || y >= hh - 3 then edge else gfxLerpRgb c0 c1 y hh
        let row = p0 + y * stride
        let mutable x = 0
        while x < w do
            let px = if x < 3 || x >= w - 3 then edge else c
            ptrWrite32 (row + x * 4) px
            x <- x + 1
        y <- y + 1

let gfxCompLog (what: string) (rc: int) =
    putS "[GFX] compositor client: "
    putS what
    putS " -> "
    putd rc
    nl ()

let gfxCompSurf (w: int) (h: int) (c0: int) (c1: int) =
    let b = bufAlloc (w * h * 4)
    if b <> 0 then gfxSurfPaint b w h c0 c1 0xFFFFFF
    b

let gfxCompClient () =
    let mutable spins = 0
    while gpuReqRingG = 0 && spins < 100000 do
        yield_ ()
        spins <- spins + 1
    let a = gpuCall GPU_SURF_CREATE 120 140 320 200
    gfxCompLog "create A 320x200 at 120,140" a
    gfxCompLog "present A blue" (gpuCall GPU_SURF_PRESENT a (gfxCompSurf 320 200 0x2050C0 0x60A0FF) 0 0)
    gfxCompLog "present A green (replaces blue)" (gpuCall GPU_SURF_PRESENT a (gfxCompSurf 320 200 0x208040 0x80E0A0) 0 0)
    let b = gpuCall GPU_SURF_CREATE 300 220 260 160
    gfxCompLog "create B 260x160 at 300,220" b
    gfxCompLog "present B orange (over A)" (gpuCall GPU_SURF_PRESENT b (gfxCompSurf 260 160 0xC06020 0xFFC080) 0 0)
    gfxCompLog "move A to 160,180" (gpuCall GPU_SURF_MOVE a 160 180 0)
    gfxCompLog "destroy B" (gpuCall GPU_SURF_DESTROY b 0 0 0)
    gfxCompLog "present to a stale sid" (gpuCall GPU_SURF_PRESENT b (gfxCompSurf 16 16 0 0) 0 0)
    putS "[GFX] compositor client done: composes="
    putd gpuSurfComposes
    putS " bufs released by the GPU proc="
    putd gpuSurfReleased
    nl ()
    bufStatsPrint ()

let gfxCompDemoStart () =
    let on = if gfxCompDemoForce = 1 || fwcfgFind "opt/fsc/compdemo" <> 0 then 1 else 0
    if on = 1 && gfxReady () = 1 then
        let pid = spawnWith 0 0 0 gfxCompClient
        putS "[GFX] compositor demo client pid="
        putd pid
        nl ()

let gfxAfterBind () =
    gfxDemoAnimate ()
    gfxBrightnessDemo ()
    gfxLogMirrorOn ()
    gfxCompDemoStart ()
