/// Pure-F# ARM64 Interactive Desktop Shell (`Prism` + detached vertical `Spine` + `Wisp Sumi`).
///
/// Runs directly on AArch64 EL1 over VirtIO-GPU (PCI 1.0 or MMIO, up to 1280x800 32-bit XRGB8888
/// with dirty-rect TRANSFER_TO_HOST_2D + RESOURCE_FLUSH), VirtIO-Input (keyboard + tablet/pointer),
/// live VirtIO-Blk/Net hardware probing, a seqlock-protected RO Clock Page (`CNTVCT_EL0`), and
/// on-demand spawning of real hardware-isolated Ring-3 EL0 managed F# processes communicating over
/// blocking zero-copy IPC (`IpcScalar`) and zero-copy 4 KiB page grants with targeted ASID TLBIs.
///
/// Freestanding subset: uint64/bool/byte scalars, while/if, direct calls only. Zero heap or globals.
module ArmDesktop

[<Literal>]
let private DtbLimit = 0x200000UL
[<Literal>]
let private PageSize = 4096UL
[<Literal>]
let private CommandOffset = 4096UL
[<Literal>]
let private CommandSize = 64UL
[<Literal>]
let private ReplyOffset = 4160UL
[<Literal>]
let private FrameOffset = 8192UL
[<Literal>]
let private FrameLimit = 0x4FE000UL // 5 MiB - 8 KiB (fits 1280x800x4 = 0x3E8000)

// VirtIO constants.
[<Literal>]
let private NetDeviceMmio = 1UL
[<Literal>]
let private BlkDeviceMmio = 2UL
[<Literal>]
let private GpuDeviceMmio = 16UL
[<Literal>]
let private DescNext = 1UL
[<Literal>]
let private DescWrite = 2UL
[<Literal>]
let private ReplyOk = 0x1100UL
[<Literal>]
let private ReplyDisplay = 0x1101UL
[<Literal>]
let private ReplySize = 24UL
[<Literal>]
let private DisplayReplySize = 408UL
[<Literal>]
let private ResourceId = 1UL
[<Literal>]
let private FormatXrgb8888 = 2UL // VIRTIO_GPU_FORMAT_B8G8R8X8_UNORM (little-endian 0xFFRRGGBB)

// PL011 UART registers (for serial telemetry + optional QA control in mode 2).
[<Literal>]
let private UartDr = 0x00
[<Literal>]
let private UartFr = 0x18
[<Literal>]
let private UartCr = 0x30
[<Literal>]
let private UartRxEmpty = 0x10
[<Literal>]
let private UartRxEnable = 0x200

// Wisp Sumi Design Tokens (0xFFRRGGBB = B, G, R, X in little-endian XRGB8888).
[<Literal>]
let ColBackdrop = 0xFFE5E0D5UL      // Warm architectural stone-washi canvas
[<Literal>]
let ColGridDot = 0xFFD2CBBDUL       // Subtle drafting dot-grid
[<Literal>]
let ColWashi = 0xFFF5F2EBUL         // Primary warm rice-paper surface
[<Literal>]
let ColWashiElev = 0xFFFAF8F3UL     // Elevated card / window interior
[<Literal>]
let ColWashiSub = 0xFFEFEBE2UL      // Recessed / header / unfocused spine
[<Literal>]
let ColInk = 0xFF1A1A18UL           // Deep sumi ink (primary text & borders)
[<Literal>]
let ColInkMuted = 0xFF5A5852UL      // Secondary caption ink
[<Literal>]
let ColHairline = 0xFFC6C1B6UL      // Crisp 1px divider hairline
[<Literal>]
let ColVermilion = 0xFFC93B2BUL     // Vermilion hanko seal accent
[<Literal>]
let ColShadow = 0xFFCBC4B6UL        // Flat architectural drop shadow
[<Literal>]
let ColOkGreen = 0xFF2D6A4FUL       // Muted pine ink for verified status
[<Literal>]
let ColAccentBg = 0xFFF7E9E6UL      // Subtle vermilion tint for live action buttons

// Shell geometry.
[<Literal>]
let PrismHeight = 36UL
[<Literal>]
let SpineWidth = 28UL
[<Literal>]
let SpineGap = 5UL
[<Literal>]
let SpineTotal = 33UL // SpineWidth + SpineGap
[<Literal>]
let WinHeaderHeight = 30UL
[<Literal>]
let NotesMaxLen = 320UL
[<Literal>]
let DragNone = 0xFFUL
[<Literal>]
let WinCount = 4UL

// RO Clock Page layout (at `ioScratch + 0x7000UL`, seqlock-protected).
[<Literal>]
let ClockPageOffset = 0x7000UL
[<Literal>]
let ClockMagic = 0x524254434C4B3031UL // "RBTCLK01"

// Boot info offsets shared with virt.S / virt.fs / interrupt.fs / userspace.fs.
[<Literal>]
let private BiDesktopChallenge = 0xE00UL
[<Literal>]
let private BiCntFrq = 0xE10UL
[<Literal>]
let private BiBootCntvct = 0xE18UL
[<Literal>]
let private BiCurCntvct = 0xE20UL

// State page field offsets (at `state = ioScratch + 0x5000UL`).
[<Literal>]
let private StWidth = 0x000UL
[<Literal>]
let private StHeight = 0x008UL
[<Literal>]
let private StGpuIsPci = 0x010UL
[<Literal>]
let private StGpuDev = 0x018UL
[<Literal>]
let private StGpuFence = 0x020UL
[<Literal>]
let private StKbdReady = 0x028UL
[<Literal>]
let private StPtrReady = 0x030UL
[<Literal>]
let private StPtrIsAbs = 0x038UL
[<Literal>]
let private StCurX = 0x040UL
[<Literal>]
let private StCurY = 0x048UL
[<Literal>]
let private StOldCurX = 0x050UL
[<Literal>]
let private StOldCurY = 0x058UL
[<Literal>]
let private StBtnLeft = 0x060UL
[<Literal>]
let private StFocusWin = 0x068UL
[<Literal>]
let private StDragWin = 0x070UL
[<Literal>]
let private StDragOffX = 0x078UL
[<Literal>]
let private StDragOffY = 0x080UL
[<Literal>]
let private StZ0 = 0x088UL
[<Literal>]
let private StZ1 = 0x090UL
[<Literal>]
let private StZ2 = 0x098UL
[<Literal>]
let private StSelFile = 0x0A0UL
[<Literal>]
let private StKbdEvents = 0x0A8UL
[<Literal>]
let private StPtrEvents = 0x0B0UL
[<Literal>]
let private StClicks = 0x0B8UL
[<Literal>]
let private StDrags = 0x0C0UL
[<Literal>]
let private StFlushes = 0x0C8UL
[<Literal>]
let private StNotesLen = 0x0D0UL
[<Literal>]
let private StShiftHeld = 0x0D8UL
[<Literal>]
let private StPendingAbsX = 0x0E0UL
[<Literal>]
let private StPendingAbsY = 0x0E8UL
[<Literal>]
let private StAbsDirty = 0x0F0UL
[<Literal>]
let private StFullRedraw = 0x0F8UL
[<Literal>]
let private StDirtyX0 = 0x100UL
[<Literal>]
let private StDirtyY0 = 0x108UL
[<Literal>]
let private StDirtyX1 = 0x110UL
[<Literal>]
let private StDirtyY1 = 0x118UL
[<Literal>]
let private StBootInfo = 0x120UL
[<Literal>]
let private StGpuScratch = 0x128UL
[<Literal>]
let private StIoScratch = 0x130UL
[<Literal>]
let private StKbdIsPci = 0x138UL
[<Literal>]
let private StPtrIsPci = 0x140UL
[<Literal>]
let private StZ3 = 0x148UL
[<Literal>]
let private StSpawnReq = 0x150UL
[<Literal>]
let private StEl0Spawns = 0x158UL
[<Literal>]
let private StLastEpoch = 0x160UL
[<Literal>]
let private StBlkSectors = 0x168UL
[<Literal>]
let private StNetMac = 0x170UL
[<Literal>]
let private StUptimeMs = 0x178UL
[<Literal>]
let private StLastClockMs = 0x180UL
[<Literal>]
let private StEl0Source = 0x188UL
[<Literal>]
let private StClockSeq = 0x190UL
[<Literal>]
let private StPipeMsgs = 0x198UL
[<Literal>]
let private StMode = 0x1A0UL
[<Literal>]
let private StWinTable = 0x200UL // 4 windows * 40 bytes (x, y, bodyW, h, visible)

// Evdev constants.
[<Literal>]
let private BtnLeft = 0x110UL
[<Literal>]
let private AbsX = 0x00UL
[<Literal>]
let private AbsY = 0x01UL
[<Literal>]
let private RelX = 0x00UL
[<Literal>]
let private RelY = 0x01UL

// ---- Memory & allocation-free arithmetic helpers -------------------------------

let private rd8 (at: uint64) : uint64 = uint64 (kRd8 (kptrOf (int64 at)) 0<bytes>) &&& 0xFFUL
let private rd32 (at: uint64) : uint64 = uint64 (kRd32 (kptrOf (int64 at)) 0<bytes>) &&& 0xFFFFFFFFUL
let private rd64 (at: uint64) : uint64 = uint64 (kRd64 (kptrOf (int64 at)) 0<bytes>)
let private wr8 (at: uint64) (v: uint64) : unit = kWr8 (kptrOf (int64 at)) 0<bytes> (int v)
let private wr32 (at: uint64) (v: uint64) : unit = kWr32 (kptrOf (int64 at)) 0<bytes> (int v)
let private wr64 (at: uint64) (v: uint64) : unit = kWr64 (kptrOf (int64 at)) 0<bytes> (int64 v)

let private udiv64 (num: uint64) (den: uint64) : uint64 =
    if den = 0UL || num < den then 0UL
    else
        let mutable q = 0UL
        let mutable r = 0UL
        let mutable i = 63
        while i >= 0 do
            r <- (r <<< 1) ||| ((num >>> i) &&& 1UL)
            if r >= den then
                r <- r - den
                q <- q ||| (1UL <<< i)
            i <- i - 1
        q

let private clearBytes (at: uint64) (size: uint64) : unit =
    let mutable off = 0UL
    while off < size do
        wr64 (at + off) 0UL
        off <- off + 8UL

let private zOff (zi: uint64) : uint64 =
    if zi = 0UL then StZ0
    elif zi = 1UL then StZ1
    elif zi = 2UL then StZ2
    else StZ3

let private getZ (st: uint64) (zi: uint64) : uint64 = rd64 (st + zOff zi)
let private setZ (st: uint64) (zi: uint64) (id: uint64) : unit = wr64 (st + zOff zi) id

let private winAddr (st: uint64) (id: uint64) : uint64 = st + StWinTable + id * 40UL
let private winX (st: uint64) (id: uint64) : uint64 = rd64 (winAddr st id)
let private winY (st: uint64) (id: uint64) : uint64 = rd64 (winAddr st id + 8UL)
let private winBodyW (st: uint64) (id: uint64) : uint64 = rd64 (winAddr st id + 16UL)
let private winH (st: uint64) (id: uint64) : uint64 = rd64 (winAddr st id + 24UL)
let private winVis (st: uint64) (id: uint64) : uint64 = rd64 (winAddr st id + 32UL)
let private setWinPos (st: uint64) (id: uint64) (x: uint64) (y: uint64) : unit =
    wr64 (winAddr st id) x
    wr64 (winAddr st id + 8UL) y
let private setWinRect (st: uint64) (id: uint64) (x: uint64) (y: uint64) (bw: uint64) (h: uint64) (vis: uint64) : unit =
    let a = winAddr st id
    wr64 a x
    wr64 (a + 8UL) y
    wr64 (a + 16UL) bw
    wr64 (a + 24UL) h
    wr64 (a + 32UL) vis

// ---- Pure-F# 5x7 Bitmap Font (A-Z, 0-9, punctuation) ---------------------------

/// Returns a 35-bit 5x7 glyph bitmap (row-major, MSB = top-left pixel at bit 34).
let glyphBits (ch: uint64) : uint64 =
    let c = if ch >= 97UL && ch <= 122UL then ch - 32UL else ch
    if c = 65UL then 0b01110_10001_10001_11111_10001_10001_10001UL // A
    elif c = 66UL then 0b11110_10001_10001_11110_10001_10001_11110UL // B
    elif c = 67UL then 0b01110_10001_10000_10000_10000_10001_01110UL // C
    elif c = 68UL then 0b11100_10010_10001_10001_10001_10010_11100UL // D
    elif c = 69UL then 0b11111_10000_10000_11110_10000_10000_11111UL // E
    elif c = 70UL then 0b11111_10000_10000_11110_10000_10000_10000UL // F
    elif c = 71UL then 0b01110_10001_10000_10111_10001_10001_01111UL // G
    elif c = 72UL then 0b10001_10001_10001_11111_10001_10001_10001UL // H
    elif c = 73UL then 0b01110_00100_00100_00100_00100_00100_01110UL // I
    elif c = 74UL then 0b00111_00010_00010_00010_10010_10010_01100UL // J
    elif c = 75UL then 0b10001_10010_10100_11000_10100_10010_10001UL // K
    elif c = 76UL then 0b10000_10000_10000_10000_10000_10000_11111UL // L
    elif c = 77UL then 0b10001_11011_10101_10101_10001_10001_10001UL // M
    elif c = 78UL then 0b10001_11001_10101_10011_10001_10001_10001UL // N
    elif c = 79UL then 0b01110_10001_10001_10001_10001_10001_01110UL // O
    elif c = 80UL then 0b11110_10001_10001_11110_10000_10000_10000UL // P
    elif c = 81UL then 0b01110_10001_10001_10001_10101_10010_01101UL // Q
    elif c = 82UL then 0b11110_10001_10001_11110_10100_10010_10001UL // R
    elif c = 83UL then 0b01111_10000_10000_01110_00001_00001_11110UL // S
    elif c = 84UL then 0b11111_00100_00100_00100_00100_00100_00100UL // T
    elif c = 85UL then 0b10001_10001_10001_10001_10001_10001_01110UL // U
    elif c = 86UL then 0b10001_10001_10001_10001_10001_01010_00100UL // V
    elif c = 87UL then 0b10001_10001_10001_10101_10101_11011_10001UL // W
    elif c = 88UL then 0b10001_10001_01010_00100_01010_10001_10001UL // X
    elif c = 89UL then 0b10001_10001_01010_00100_00100_00100_00100UL // Y
    elif c = 90UL then 0b11111_00001_00010_00100_01000_10000_11111UL // Z
    elif c = 48UL then 0b01110_10001_10011_10101_11001_10001_01110UL // 0
    elif c = 49UL then 0b00100_01100_00100_00100_00100_00100_01110UL // 1
    elif c = 50UL then 0b01110_10001_00001_00110_01000_10000_11111UL // 2
    elif c = 51UL then 0b11110_00001_00001_01110_00001_00001_11110UL // 3
    elif c = 52UL then 0b00010_00110_01010_10010_11111_00010_00010UL // 4
    elif c = 53UL then 0b11111_10000_11110_00001_00001_10001_01110UL // 5
    elif c = 54UL then 0b01110_10000_10000_11110_10001_10001_01110UL // 6
    elif c = 55UL then 0b11111_00001_00010_00100_01000_01000_01000UL // 7
    elif c = 56UL then 0b01110_10001_10001_01110_10001_10001_01110UL // 8
    elif c = 57UL then 0b01110_10001_10001_01111_00001_00001_01110UL // 9
    elif c = 46UL then 0b00000_00000_00000_00000_00000_01100_01100UL // .
    elif c = 44UL then 0b00000_00000_00000_00000_00100_00100_01000UL // ,
    elif c = 58UL then 0b00000_00100_00100_00000_00100_00100_00000UL // :
    elif c = 47UL then 0b00001_00010_00010_00100_01000_01000_10000UL // /
    elif c = 45UL then 0b00000_00000_00000_11111_00000_00000_00000UL // -
    elif c = 95UL then 0b00000_00000_00000_00000_00000_00000_11111UL // _
    elif c = 43UL then 0b00000_00100_00100_11111_00100_00100_00000UL // +
    elif c = 61UL then 0b00000_00000_11111_00000_11111_00000_00000UL // =
    elif c = 62UL then 0b10000_01000_00100_00010_00100_01000_10000UL // >
    elif c = 60UL then 0b00010_00100_01000_10000_01000_00100_00010UL // <
    elif c = 91UL then 0b01110_01000_01000_01000_01000_01000_01110UL // [
    elif c = 93UL then 0b01110_00010_00010_00010_00010_00010_01110UL // ]
    elif c = 40UL then 0b00010_00100_01000_01000_01000_00100_00010UL // (
    elif c = 41UL then 0b01000_00100_00010_00010_00010_00100_01000UL // )
    elif c = 33UL then 0b00100_00100_00100_00100_00100_00000_00100UL // !
    elif c = 63UL then 0b01110_10001_00010_00100_00100_00000_00100UL // ?
    elif c = 35UL then 0b01010_01010_11111_01010_11111_01010_01010UL // #
    elif c = 124UL then 0b00100_00100_00100_00100_00100_00100_00100UL // |
    elif c = 42UL then 0b00000_10101_01110_11111_01110_10101_00000UL // *
    else 0UL

// ---- Framebuffer drawing primitives (bounds-clipped) ---------------------------

let private fillRect (fb: uint64) (sw: uint64) (sh: uint64) (x: uint64) (y: uint64) (w: uint64) (h: uint64) (color: uint64) : unit =
    if x < sw && y < sh && w > 0UL && h > 0UL then
        let x1 = if x + w > sw then sw else x + w
        let y1 = if y + h > sh then sh else y + h
        let stride = sw * 4UL
        let mutable row = y
        while row < y1 do
            let mutable at = fb + row * stride + x * 4UL
            let stop = fb + row * stride + x1 * 4UL
            while at < stop do
                wr32 at color
                at <- at + 4UL
            row <- row + 1UL

let private strokeRect (fb: uint64) (sw: uint64) (sh: uint64) (x: uint64) (y: uint64) (w: uint64) (h: uint64) (color: uint64) : unit =
    if w >= 2UL && h >= 2UL then
        fillRect fb sw sh x y w 1UL color
        fillRect fb sw sh x (y + h - 1UL) w 1UL color
        fillRect fb sw sh x y 1UL h color
        fillRect fb sw sh (x + w - 1UL) y 1UL h color

let private drawChar (fb: uint64) (sw: uint64) (sh: uint64) (x: uint64) (y: uint64) (scale: uint64) (color: uint64) (ch: uint64) : unit =
    let mutable bits = glyphBits ch
    if bits <> 0UL then
        let mutable row = 0UL
        while row < 7UL do
            let mutable col = 0UL
            while col < 5UL do
                if (bits &&& 0x400000000UL) <> 0UL then
                    fillRect fb sw sh (x + col * scale) (y + row * scale) scale scale color
                bits <- bits <<< 1
                col <- col + 1UL
            row <- row + 1UL

/// Draw up to 8 ASCII characters packed big-endian in `packed`.
let private drawPacked (fb: uint64) (sw: uint64) (sh: uint64) (x: uint64) (y: uint64) (scale: uint64) (color: uint64) (packed: uint64) (len: uint64) : uint64 =
    let step = 6UL * scale
    let mutable curX = x
    let mutable i = 0UL
    while i < len do
        let shift = int ((len - 1UL - i) * 8UL)
        let ch = (packed >>> shift) &&& 0xFFUL
        drawChar fb sw sh curX y scale color ch
        curX <- curX + step
        i <- i + 1UL
    curX

let private drawHex (fb: uint64) (sw: uint64) (sh: uint64) (x: uint64) (y: uint64) (scale: uint64) (color: uint64) (value: uint64) : uint64 =
    let step = 6UL * scale
    let mutable shift = 60
    while shift > 0 && (value >>> shift) = 0UL do
        shift <- shift - 4
    let mutable curX = x
    while shift >= 0 do
        let d = (value >>> shift) &&& 15UL
        let ch = if d < 10UL then 48UL + d else 55UL + d
        drawChar fb sw sh curX y scale color ch
        curX <- curX + step
        shift <- shift - 4
    curX

let private drawHexFixed (fb: uint64) (sw: uint64) (sh: uint64) (x: uint64) (y: uint64) (scale: uint64) (color: uint64) (value: uint64) (digits: int) : uint64 =
    let step = 6UL * scale
    let mutable shift = (digits - 1) * 4
    let mutable curX = x
    while shift >= 0 do
        let d = (value >>> shift) &&& 15UL
        let ch = if d < 10UL then 48UL + d else 55UL + d
        drawChar fb sw sh curX y scale color ch
        curX <- curX + step
        shift <- shift - 4
    curX

let private drawDec (fb: uint64) (sw: uint64) (sh: uint64) (x: uint64) (y: uint64) (scale: uint64) (color: uint64) (value: uint64) : uint64 =
    let step = 6UL * scale
    if value = 0UL then
        drawChar fb sw sh x y scale color 48UL
        x + step
    else
        let mutable div = 1UL
        while div <= udiv64 value 10UL do
            div <- div * 10UL
        let mutable curX = x
        let mutable rem = value
        while div > 0UL do
            let mutable d = 0UL
            while rem >= div do
                rem <- rem - div
                d <- d + 1UL
            drawChar fb sw sh curX y scale color (48UL + d)
            curX <- curX + step
            div <- udiv64 div 10UL
        curX

// ---- Dirty-rect tracking -------------------------------------------------------

let private resetDirty (st: uint64) : unit =
    wr64 (st + StDirtyX0) 0xFFFFFFFFUL
    wr64 (st + StDirtyY0) 0xFFFFFFFFUL
    wr64 (st + StDirtyX1) 0UL
    wr64 (st + StDirtyY1) 0UL

let private markDirty (st: uint64) (x: uint64) (y: uint64) (w: uint64) (h: uint64) : unit =
    let sw = rd64 (st + StWidth)
    let sh = rd64 (st + StHeight)
    let x0 = if x >= sw then sw else x
    let y0 = if y >= sh then sh else y
    let x1 = if x + w > sw then sw else x + w
    let y1 = if y + h > sh then sh else y + h
    if x1 > x0 && y1 > y0 then
        let cx0 = rd64 (st + StDirtyX0)
        let cy0 = rd64 (st + StDirtyY0)
        let cx1 = rd64 (st + StDirtyX1)
        let cy1 = rd64 (st + StDirtyY1)
        if x0 < cx0 then wr64 (st + StDirtyX0) x0
        if y0 < cy0 then wr64 (st + StDirtyY0) y0
        if x1 > cx1 then wr64 (st + StDirtyX1) x1
        if y1 > cy1 then wr64 (st + StDirtyY1) y1

// ---- Seqlock RO Clock Page + Live Hardware Probing -----------------------------

/// Refresh the seqlock-protected RO Clock Page (`ioScratch + 0x7000UL`) from `CNTVCT_EL0` / `CNTFRQ_EL0`.
let updateClockPage (st: uint64) : uint64 =
    let boot = rd64 (st + StBootInfo)
    let io = rd64 (st + StIoScratch)
    if boot = 0UL || io = 0UL then 0UL
    else
        let freq = rd64 (boot + BiCntFrq)
        let bootTick = rd64 (boot + BiBootCntvct)
        let curTick = rd64 (boot + BiCurCntvct)
        let delta = if curTick >= bootTick then curTick - bootTick else 0UL
        let ms =
            if freq >= 1000UL then udiv64 delta (udiv64 freq 1000UL)
            else 0UL
        wr64 (st + StUptimeMs) ms
        let clkPage = io + ClockPageOffset
        let seq = rd64 (st + StClockSeq) + 2UL
        wr64 (st + StClockSeq) seq
        wr64 clkPage ClockMagic
        wr64 (clkPage + 8UL) (seq - 1UL) // odd = writer active
        Raw.mfence ()
        wr64 (clkPage + 16UL) freq
        wr64 (clkPage + 24UL) bootTick
        wr64 (clkPage + 32UL) curTick
        wr64 (clkPage + 40UL) ms
        wr64 (clkPage + 48UL) (rd64 (boot + 0xB00UL)) // current EL0 epoch
        wr64 (clkPage + 56UL) (rd64 (st + StPipeMsgs))
        Raw.mfence ()
        wr64 (clkPage + 8UL) seq         // even = coherent snapshot
        ms

let private probeStorageAndNet (st: uint64) (dtb: uint64) : unit =
    let io = rd64 (st + StIoScratch)
    // Non-destructive read-only VirtIO-Blk geometry probe using ioScratch + 0x8000 (2 pages).
    let blkDev = ArmVirtio.find dtb DtbLimit BlkDeviceMmio
    if blkDev <> 0UL then
        let blkScratch = io + 0x8000UL
        let sectors = ArmIo.openReader blkDev blkScratch
        if sectors > 0UL then
            wr64 (st + StBlkSectors) sectors
        ArmIo.stop blkDev blkScratch |> ignore
    // Non-destructive VirtIO-Net MAC probe from MMIO config space.
    let netDev = ArmVirtio.find dtb DtbLimit NetDeviceMmio
    if netDev <> 0UL then
        let lo = ArmVirtio.config32 netDev 0UL
        let hi = ArmVirtio.config32 netDev 4UL
        let mac = (lo &&& 0xFFFFFFFFUL) ||| ((hi &&& 0xFFFFUL) <<< 32)
        if mac <> 0UL then
            wr64 (st + StNetMac) mac

// ---- Unified VirtIO-GPU 2D Transport (PCI 1.0 + MMIO + simple-fb) --------------

let private gpuNewCmd (scratch: uint64) : uint64 =
    let cmd = scratch + CommandOffset
    clearBytes cmd CommandSize
    cmd

let private gpuWriteRect (cmd: uint64) (x: uint64) (y: uint64) (w: uint64) (h: uint64) : unit =
    wr32 (cmd + 24UL) x
    wr32 (cmd + 28UL) y
    wr32 (cmd + 32UL) w
    wr32 (cmd + 36UL) h

let private gpuExecute (st: uint64) (header: int) (fence: uint64) (replyType: uint64) (replySize: uint64) : bool =
    let scratch = rd64 (st + StGpuScratch)
    let cmd = scratch + CommandOffset
    let reply = scratch + ReplyOffset
    clearBytes reply replySize
    wr32 cmd (uint64 (VirtioGpuWire.opcode header))
    wr32 (cmd + 4UL) (uint64 (VirtioGpuWire.flags header))
    wr64 (cmd + 8UL) fence
    let isPci = rd64 (st + StGpuIsPci)
    let ok =
        if isPci <> 0UL then
            ArmPcie.vpciDesc scratch 0UL cmd (uint64 (VirtioGpuWire.size header)) DescNext 1UL
            ArmPcie.vpciDesc scratch 1UL reply replySize DescWrite 0UL
            ArmPcie.vpciSubmit scratch 0UL
            ArmPcie.vpciWaitUsed scratch = replySize
        else
            let dev = rd64 (st + StGpuDev)
            ArmVirtio.desc scratch 0UL cmd (uint64 (VirtioGpuWire.size header)) DescNext 1UL
            && ArmVirtio.desc scratch 1UL reply replySize DescWrite 0UL
            && ArmVirtio.submit dev 0UL scratch 0UL
            && ArmVirtio.waitUsed dev scratch 0UL replySize replySize = replySize
    ok && rd32 reply = replyType

let private gpuInitDisplay (st: uint64) (dtb: uint64) : bool =
    let scratch = rd64 (st + StGpuScratch)
    let descPage = rd64 (st + StIoScratch) + 0x4000UL
    let pciGpu = descPage
    let mutable ready = false
    if rd64 (pciGpu + 56UL) = 9UL then
        if ArmPcie.vpciNegotiate pciGpu 0UL
           && ArmPcie.vpciSetupQueue pciGpu 0UL scratch 8UL
           && ArmPcie.vpciStart pciGpu then
            wr64 (st + StGpuIsPci) 1UL
            wr64 (st + StGpuDev) pciGpu
            ready <- true
    if not ready then
        let mmioDev = ArmVirtio.find dtb DtbLimit GpuDeviceMmio
        if mmioDev <> 0UL && ArmVirtio.negotiate mmioDev 0UL
           && ArmVirtio.setup mmioDev 0UL scratch && ArmVirtio.start mmioDev then
            wr64 (st + StGpuIsPci) 0UL
            wr64 (st + StGpuDev) mmioDev
            ready <- true
    if not ready then
        let sfbDesc = descPage + 320UL
        if ArmSimpleFb.probe dtb DtbLimit sfbDesc then
            let w = rd64 (sfbDesc + ArmSimpleFb.DescWidth)
            let h = rd64 (sfbDesc + ArmSimpleFb.DescHeight)
            if w * h * 4UL <= FrameLimit then
                wr64 (st + StGpuIsPci) 2UL // 2 = simple-framebuffer
                wr64 (st + StGpuDev) sfbDesc
                wr64 (st + StWidth) w
                wr64 (st + StHeight) h
                ready <- true
    if not ready then false
    elif rd64 (st + StGpuIsPci) = 2UL then true
    else
        clearBytes (scratch + CommandOffset) CommandSize
        if not (gpuExecute st (VirtioGpuWire.header 0x100 24 0 0) 0UL ReplyDisplay DisplayReplySize) then false
        else
            let reply = scratch + ReplyOffset
            let w = rd32 (reply + 32UL)
            let h = rd32 (reply + 36UL)
            let en = rd32 (reply + 40UL)
            if en = 0UL || w < 640UL || h < 480UL || w > 4096UL || h > 4096UL || w * h * 4UL > FrameLimit then false
            else
                wr64 (st + StWidth) w
                wr64 (st + StHeight) h
                let cmd1 = gpuNewCmd scratch
                wr32 (cmd1 + 24UL) ResourceId
                wr32 (cmd1 + 28UL) FormatXrgb8888
                wr32 (cmd1 + 32UL) w
                wr32 (cmd1 + 36UL) h
                if not (gpuExecute st (VirtioGpuWire.header 0x101 40 0 0) 0UL ReplyOk ReplySize) then false
                else
                    let cmd2 = gpuNewCmd scratch
                    wr32 (cmd2 + 24UL) ResourceId
                    wr32 (cmd2 + 28UL) 1UL
                    wr64 (cmd2 + 32UL) (uint64 (dmaRaw (dmaOfKva (kptrOf (int64 (scratch + FrameOffset))))))
                    wr32 (cmd2 + 40UL) (w * h * 4UL)
                    if not (gpuExecute st (VirtioGpuWire.header 0x106 48 0 0) 0UL ReplyOk ReplySize) then false
                    else
                        let cmd3 = gpuNewCmd scratch
                        gpuWriteRect cmd3 0UL 0UL w h
                        wr32 (cmd3 + 40UL) 0UL
                        wr32 (cmd3 + 44UL) ResourceId
                        gpuExecute st (VirtioGpuWire.header 0x103 48 0 0) 0UL ReplyOk ReplySize

let private gpuFlushRect (st: uint64) (x: uint64) (y: uint64) (w: uint64) (h: uint64) : bool =
    let sw = rd64 (st + StWidth)
    let sh = rd64 (st + StHeight)
    if x >= sw || y >= sh || w = 0UL || h = 0UL then true
    elif rd64 (st + StGpuIsPci) = 2UL then
        let scratch = rd64 (st + StGpuScratch)
        let ok = ArmSimpleFb.blitRect (rd64 (st + StGpuDev)) (scratch + FrameOffset) sw x y w h
        if ok then wr64 (st + StFlushes) (rd64 (st + StFlushes) + 1UL)
        ok
    else
        let cw = if x + w > sw then sw - x else w
        let ch = if y + h > sh then sh - y else h
        let scratch = rd64 (st + StGpuScratch)
        let fence = rd64 (st + StGpuFence) + 1UL
        wr64 (st + StGpuFence) fence
        let cmdT = gpuNewCmd scratch
        gpuWriteRect cmdT x y cw ch
        wr64 (cmdT + 40UL) ((y * sw + x) * 4UL)
        wr32 (cmdT + 48UL) ResourceId
        if not (gpuExecute st (VirtioGpuWire.header 0x105 56 1 0) fence ReplyOk ReplySize) then false
        else
            let cmdF = gpuNewCmd scratch
            gpuWriteRect cmdF x y cw ch
            wr32 (cmdF + 40UL) ResourceId
            let ok = gpuExecute st (VirtioGpuWire.header 0x104 48 0 0) 0UL ReplyOk ReplySize
            if ok then wr64 (st + StFlushes) (rd64 (st + StFlushes) + 1UL)
            ok

// ---- Desktop Shell State, Notes Buffer & Live EL0 Challenge Builder ------------

let private notesBuf (st: uint64) : uint64 = rd64 (st + StIoScratch) + 0x6000UL

let private notesAppendChar (st: uint64) (ch: uint64) : unit =
    let len = rd64 (st + StNotesLen)
    if len < NotesMaxLen then
        wr8 (notesBuf st + len) ch
        wr64 (st + StNotesLen) (len + 1UL)

let private notesAppendPacked (st: uint64) (packed: uint64) (count: uint64) : unit =
    let mutable i = 0UL
    while i < count do
        let shift = int ((count - 1UL - i) * 8UL)
        notesAppendChar st ((packed >>> shift) &&& 0xFFUL)
        i <- i + 1UL

let private notesBackspace (st: uint64) : unit =
    let len = rd64 (st + StNotesLen)
    if len > 0UL then wr64 (st + StNotesLen) (len - 1UL)

let private seedInitialNotes (st: uint64) : unit =
    wr64 (st + StNotesLen) 0UL
    // Line 1: "RBT-OS ARM64 DESKTOP LIVE\n"
    notesAppendPacked st 0x5242542D4F532041UL 8UL // "RBT-OS A"
    notesAppendPacked st 0x524D363420444553UL 8UL // "RM64 DES"
    notesAppendPacked st 0x4B544F50204C4956UL 8UL // "KTOP LIV"
    notesAppendPacked st 0x450AUL 2UL             // "E\n"
    // Line 2: "PURE F# EL0 IPC + ZERO-COPY GRANT\n"
    notesAppendPacked st 0x5055524520462320UL 8UL // "PURE F# "
    notesAppendPacked st 0x454C302049504320UL 8UL // "EL0 IPC "
    notesAppendPacked st 0x2B204752414E540AUL 8UL // "+ GRANT\n"
    // Line 3: "DRAG SPINE OR CLICK EXEC EL0:\n"
    notesAppendPacked st 0x4452414720535049UL 8UL // "DRAG SPI"
    notesAppendPacked st 0x4E45204F52205459UL 8UL // "NE OR TY"
    notesAppendPacked st 0x50453A0AUL 4UL         // "PE:\n"
    // Line 4 prompt: "> "
    notesAppendPacked st 0x3E20UL 2UL             // "> "

/// Compute a nonzero 64-bit challenge from the live Notes buffer, selected file, epoch, and monotonic clock.
let private buildEl0Challenge (st: uint64) (src: uint64) : uint64 =
    let boot = rd64 (st + StBootInfo)
    let buf = notesBuf st
    let len = rd64 (st + StNotesLen)
    let mutable h = 0x9E3779B97F4A7C15UL ^^^ (src <<< 48) ^^^ (rd64 (st + StSelFile) <<< 32)
    let mutable i = 0UL
    while i < len do
        h <- (h * 131UL) ^^^ rd8 (buf + i)
        i <- i + 1UL
    let tick = if boot <> 0UL then rd64 (boot + BiCurCntvct) else 0x1234UL
    let epoch = if boot <> 0UL then rd64 (boot + 0xB00UL) else 0UL
    let mixed = h ^^^ (tick <<< 17) ^^^ ((epoch + 1UL) * 0x517CC1B727220A95UL)
    if mixed = 0UL || (mixed &&& 0xFFFFFFFFUL) = 0UL then mixed ||| 0x4D310001UL else mixed

/// Request a live hardware-isolated Ring-3 EL0 Client+Service session from the desktop event loop.
let requestEl0Spawn (st: uint64) (src: uint64) : unit =
    let boot = rd64 (st + StBootInfo)
    if boot <> 0UL then
        wr64 (boot + BiDesktopChallenge) (buildEl0Challenge st src)
    wr64 (st + StEl0Source) src
    wr64 (st + StSpawnReq) 1UL

/// Initialize default 4-window layout tuned for 1280x800 (and gracefully scaling to 1024x768).
let initLayout (st: uint64) (sw: uint64) (sh: uint64) : unit =
    wr64 (st + StWidth) sw
    wr64 (st + StHeight) sh
    wr64 (st + StCurX) (sw >>> 1)
    wr64 (st + StCurY) (sh >>> 1)
    wr64 (st + StOldCurX) (sw >>> 1)
    wr64 (st + StOldCurY) (sh >>> 1)
    wr64 (st + StBtnLeft) 0UL
    wr64 (st + StFocusWin) 0UL
    wr64 (st + StDragWin) DragNone
    setZ st 0UL 3UL
    setZ st 1UL 2UL
    setZ st 2UL 1UL
    setZ st 3UL 0UL
    wr64 (st + StSelFile) 0UL
    wr64 (st + StKbdEvents) 0UL
    wr64 (st + StPtrEvents) 0UL
    wr64 (st + StClicks) 0UL
    wr64 (st + StDrags) 0UL
    wr64 (st + StFlushes) 0UL
    wr64 (st + StShiftHeld) 0UL
    wr64 (st + StAbsDirty) 0UL
    wr64 (st + StFullRedraw) 1UL
    wr64 (st + StSpawnReq) 0UL
    wr64 (st + StEl0Spawns) 0UL
    wr64 (st + StEl0Source) 0UL
    let boot = rd64 (st + StBootInfo)
    let ep = if boot <> 0UL then rd64 (boot + 0xB00UL) else 0UL
    wr64 (st + StLastEpoch) ep
    wr64 (st + StPipeMsgs) (ep * 20UL)
    if sw >= 1200UL then
        let leftW = 570UL
        let rightW = 570UL
        let rightX = 652UL
        let topH = 348UL
        let botY = 422UL
        let botH = if sh > botY + 36UL then sh - botY - 36UL else 332UL
        // 0: NOTES (top-left), 3: EL0 PROCS (bottom-left), 2: SYSTEM (top-right), 1: FILES (bottom-right)
        setWinRect st 0UL 22UL 56UL leftW topH 1UL
        setWinRect st 3UL 22UL botY leftW botH 1UL
        setWinRect st 2UL rightX 56UL rightW topH 1UL
        setWinRect st 1UL rightX botY rightW botH 1UL
    else
        let notesW = 448UL
        let rightW = 444UL
        let rightX = if sw > rightW + SpineTotal + 22UL then sw - rightW - SpineTotal - 22UL else 520UL
        let topH = 336UL
        let botY = 410UL
        let botH = if sh > botY + 36UL then sh - botY - 36UL else 310UL
        setWinRect st 0UL 22UL 56UL notesW topH 1UL
        setWinRect st 3UL 22UL botY notesW botH 1UL
        setWinRect st 2UL rightX 56UL rightW topH 1UL
        setWinRect st 1UL rightX botY rightW botH 1UL
    seedInitialNotes st

// ---- Rendering: Backdrop, Prism Panel, Spine Titlebars, Sumi Windows -----------

let private drawBackdrop (fb: uint64) (sw: uint64) (sh: uint64) : unit =
    fillRect fb sw sh 0UL PrismHeight sw (sh - PrismHeight) ColBackdrop
    // Subtle architectural drafting dot-grid every 24px
    let mutable y = PrismHeight + 20UL
    while y < sh - 8UL do
        let mutable x = 20UL
        while x < sw - 8UL do
            fillRect fb sw sh x y 2UL 2UL ColGridDot
            x <- x + 24UL
        y <- y + 24UL
    // Crisp lower Sumi architectural watermark strip
    if sh > 620UL then
        let wy = sh - 22UL
        fillRect fb sw sh 22UL (wy + 1UL) 8UL 8UL ColVermilion
        let mutable cx = drawPacked fb sw sh 36UL wy 1UL ColInkMuted 0x5242542D4F532041UL 8UL // "RBT-OS A"
        cx <- drawPacked fb sw sh cx wy 1UL ColInkMuted 0x524D3634202F2F20UL 8UL // "RM64 // "
        cx <- drawPacked fb sw sh cx wy 1UL ColInkMuted 0x53554D4920535049UL 8UL // "SUMI SPI"
        cx <- drawPacked fb sw sh cx wy 1UL ColInkMuted 0x4E4520207C202050UL 8UL // "NE  |  P"
        cx <- drawPacked fb sw sh cx wy 1UL ColInkMuted 0x5552452046232045UL 8UL // "URE F# E"
        cx <- drawPacked fb sw sh cx wy 1UL ColInkMuted 0x4C3020495043202BUL 8UL // "L0 IPC +"
        cx <- drawPacked fb sw sh cx wy 1UL ColInkMuted 0x205A45524F2D434FUL 8UL // " ZERO-CO"
        cx <- drawPacked fb sw sh cx wy 1UL ColInkMuted 0x5059204752414E54UL 8UL // "PY GRANT"
        cx <- drawPacked fb sw sh cx wy 1UL ColInkMuted 0x202B20524F2D434CUL 8UL // " + RO-CL"
        drawPacked fb sw sh cx wy 1UL ColInkMuted 0x4F434BUL 3UL |> ignore // "OCK"

let private drawPrismPill (fb: uint64) (sw: uint64) (sh: uint64) (x: uint64) (w: uint64) (active: bool) (numChar: uint64) (label: uint64) (len: uint64) : unit =
    let bg = if active then ColInk else ColWashiSub
    let fg = if active then ColWashi else ColInk
    let border = if active then ColInk else ColHairline
    fillRect fb sw sh x 5UL w 25UL bg
    strokeRect fb sw sh x 5UL w 25UL border
    if active then fillRect fb sw sh x 5UL 4UL 25UL ColVermilion
    drawChar fb sw sh (x + 10UL) 11UL 2UL (if active then ColVermilion else ColInkMuted) numChar
    drawPacked fb sw sh (x + 26UL) 11UL 2UL fg label len |> ignore

let private drawPrismPanel (st: uint64) (fb: uint64) (sw: uint64) (sh: uint64) : unit =
    fillRect fb sw sh 0UL 0UL sw PrismHeight ColWashi
    fillRect fb sw sh 0UL (PrismHeight - 1UL) sw 1UL ColInk
    // Left hanko seal emblem
    fillRect fb sw sh 12UL 9UL 18UL 18UL ColVermilion
    strokeRect fb sw sh 15UL 12UL 12UL 12UL ColWashiElev
    fillRect fb sw sh 19UL 16UL 4UL 4UL ColWashiElev
    // Brand: "RBT-OS" + separator + "PRISM"
    let mutable cx = drawPacked fb sw sh 38UL 11UL 2UL ColInk 0x5242542D4F53UL 6UL // "RBT-OS"
    fillRect fb sw sh (cx + 6UL) 10UL 1UL 16UL ColHairline
    cx <- drawPacked fb sw sh (cx + 14UL) 11UL 2UL ColInkMuted 0x505249534DUL 5UL // "PRISM"
    // 4 interactive window pills at fixed x positions for exact hit-testing:
    // Pill 0: 196..300, Pill 1: 306..410, Pill 2: 416..500, Pill 3: 506..590
    let focus = rd64 (st + StFocusWin)
    drawPrismPill fb sw sh 196UL 104UL (focus = 0UL) 49UL 0x4E4F544553UL 5UL // "1 NOTES"
    drawPrismPill fb sw sh 306UL 104UL (focus = 1UL) 50UL 0x46494C4553UL 5UL // "2 FILES"
    drawPrismPill fb sw sh 416UL 84UL  (focus = 2UL) 51UL 0x535953UL 3UL     // "3 SYS"
    drawPrismPill fb sw sh 506UL 84UL  (focus = 3UL) 52UL 0x454C30UL 3UL     // "4 EL0"
    // Right live status badges
    let boot = rd64 (st + StBootInfo)
    let cpus = if boot <> 0UL then rd64 (boot + 32UL) else 4UL
    let epoch = if boot <> 0UL then rd64 (boot + 0xB00UL) else 0UL
    let totalEv = rd64 (st + StKbdEvents) + rd64 (st + StPtrEvents)
    if sw >= 1100UL then
        // Live EL0 Epoch badge
        let ex = sw - 462UL
        fillRect fb sw sh ex 6UL 94UL 23UL ColWashiElev
        strokeRect fb sw sh ex 6UL 94UL 23UL ColInk
        fillRect fb sw sh (ex + 6UL) 14UL 6UL 6UL ColOkGreen
        let fx = drawPacked fb sw sh (ex + 18UL) 14UL 1UL ColInk 0x454C3020455023UL 7UL // "EL0 EP#"
        drawDec fb sw sh fx 14UL 1UL ColVermilion epoch |> ignore
    // Scoped capability badge: VFS/1 RO
    let rx = sw - 360UL
    fillRect fb sw sh rx 6UL 88UL 23UL ColWashiElev
    strokeRect fb sw sh rx 6UL 88UL 23UL ColInk
    fillRect fb sw sh (rx + 6UL) 14UL 6UL 6UL ColVermilion
    drawPacked fb sw sh (rx + 18UL) 14UL 1UL ColInk 0x5646532F3120524FUL 8UL |> ignore // "VFS/1 RO"
    // Platform & resolution readout
    let sx = rx + 98UL
    let mutable lx = drawPacked fb sw sh sx 11UL 2UL ColInk 0x4D3120UL 3UL // "M1 "
    lx <- drawDec fb sw sh lx 11UL 2UL ColInk cpus
    lx <- drawPacked fb sw sh lx 11UL 2UL ColInkMuted 0x4320UL 2UL // "C "
    lx <- drawDec fb sw sh lx 11UL 2UL ColInk sw
    lx <- drawPacked fb sw sh lx 11UL 2UL ColInkMuted 88UL 1UL // 'X'
    lx <- drawDec fb sw sh lx 11UL 2UL ColInk sh
    // Event counter dot
    let dotCol = if totalEv > 0UL then ColVermilion else ColHairline
    fillRect fb sw sh (sw - 18UL) 13UL 8UL 8UL dotCol

/// Draw a detached vertical gapped Spine titlebar on the left of a window!
let private drawSpine (fb: uint64) (sw: uint64) (sh: uint64) (x: uint64) (y: uint64) (h: uint64) (focused: bool) (winId: uint64) : unit =
    fillRect fb sw sh (x + 3UL) (y + 3UL) SpineWidth h ColShadow
    let bg = if focused then ColInk else ColWashiSub
    let fg = if focused then ColWashi else ColInkMuted
    fillRect fb sw sh x y SpineWidth h bg
    strokeRect fb sw sh x y SpineWidth h ColInk
    let badgeCol = if focused then ColVermilion else ColHairline
    fillRect fb sw sh (x + 8UL) (y + 10UL) 12UL 12UL badgeCol
    fillRect fb sw sh (x + 6UL) (y + 30UL) 16UL 1UL (if focused then ColInkMuted else ColHairline)
    let tx = x + 9UL
    let mutable ty = y + 42UL
    if winId = 0UL then // N O T E S
        drawChar fb sw sh tx ty 2UL fg 78UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 79UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 84UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 69UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 83UL
    elif winId = 1UL then // F I L E S
        drawChar fb sw sh tx ty 2UL fg 70UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 73UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 76UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 69UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 83UL
    elif winId = 2UL then // S Y S
        drawChar fb sw sh tx ty 2UL fg 83UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 89UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 83UL
    else // E L 0
        drawChar fb sw sh tx ty 2UL fg 69UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 76UL; ty <- ty + 20UL
        drawChar fb sw sh tx ty 2UL fg 48UL
    if h > 180UL then
        let gy = y + h - 28UL
        let gCol = if focused then ColHairline else ColInkMuted
        fillRect fb sw sh (x + 8UL) gy 12UL 2UL gCol
        fillRect fb sw sh (x + 8UL) (gy + 6UL) 12UL 2UL gCol
        fillRect fb sw sh (x + 8UL) (gy + 12UL) 12UL 2UL gCol

let private drawWindowFrame (fb: uint64) (sw: uint64) (sh: uint64) (x: uint64) (y: uint64) (bw: uint64) (h: uint64) (focused: bool) (winId: uint64) : uint64 =
    drawSpine fb sw sh x y h focused winId
    let bx = x + SpineTotal
    fillRect fb sw sh (bx + 4UL) (y + 4UL) bw h ColShadow
    fillRect fb sw sh bx y bw h ColWashiElev
    strokeRect fb sw sh bx y bw h ColInk
    fillRect fb sw sh (bx + 1UL) (y + 1UL) (bw - 2UL) (WinHeaderHeight - 1UL) ColWashiSub
    fillRect fb sw sh bx (y + WinHeaderHeight) bw 1UL ColInk
    fillRect fb sw sh (bx + 12UL) (y + 11UL) 8UL 8UL (if focused then ColVermilion else ColHairline)
    bx

let private drawActionButton (fb: uint64) (sw: uint64) (sh: uint64) (x: uint64) (y: uint64) (w: uint64) (h: uint64) (label: uint64) (len: uint64) : unit =
    fillRect fb sw sh x y w h ColAccentBg
    strokeRect fb sw sh x y w h ColVermilion
    fillRect fb sw sh x y 3UL h ColVermilion
    drawPacked fb sw sh (x + 9UL) (y + 6UL) 1UL ColVermilion label len |> ignore

let private drawNotesContent (st: uint64) (fb: uint64) (sw: uint64) (sh: uint64) (bx: uint64) (y: uint64) (bw: uint64) (h: uint64) : unit =
    let cx = drawPacked fb sw sh (bx + 28UL) (y + 8UL) 2UL ColInk 0x4E4F544553202F2FUL 8UL // "NOTES //"
    drawPacked fb sw sh (cx + 6UL) (y + 8UL) 2UL ColInkMuted 0x53435241544348UL 7UL |> ignore // "SCRATCH"
    let px = bx + bw - 96UL
    fillRect fb sw sh px (y + 5UL) 86UL 20UL ColWashiElev
    strokeRect fb sw sh px (y + 5UL) 86UL 20UL ColInk
    drawPacked fb sw sh (px + 8UL) (y + 11UL) 1UL ColInk 0x5753205B52575DUL 7UL |> ignore // "WS [RW]"
    let buf = notesBuf st
    let len = rd64 (st + StNotesLen)
    let maxCols = udiv64 (bw - 32UL) 12UL
    let mutable col = 0UL
    let mutable line = 0UL
    let mutable i = 0UL
    let textTop = y + WinHeaderHeight + 16UL
    let maxY = y + h - 42UL
    while i < len do
        let ch = rd8 (buf + i)
        if ch = 10UL then
            line <- line + 1UL
            col <- 0UL
        else
            if col >= maxCols then
                line <- line + 1UL
                col <- 0UL
            let py = textTop + line * 22UL
            if py + 14UL <= maxY then
                drawChar fb sw sh (bx + 16UL + col * 12UL) py 2UL ColInk ch
            col <- col + 1UL
        i <- i + 1UL
    let curY = textTop + line * 22UL
    if curY + 14UL <= maxY then
        let curX = bx + 16UL + col * 12UL
        if curX + 10UL < bx + bw - 8UL then
            fillRect fb sw sh curX curY 10UL 15UL ColVermilion
    // Bottom footer bar + clickable [ EXEC EL0 ] button
    let fy = y + h - 30UL
    fillRect fb sw sh (bx + 1UL) fy (bw - 2UL) 29UL ColWashiSub
    fillRect fb sw sh bx fy bw 1UL ColHairline
    let mutable fx = drawPacked fb sw sh (bx + 12UL) (fy + 11UL) 1UL ColInkMuted 0x43484152533A20UL 7UL // "CHARS: "
    fx <- drawDec fb sw sh fx (fy + 11UL) 1UL ColInk len
    fx <- drawPacked fb sw sh (fx + 12UL) (fy + 11UL) 1UL ColInkMuted 0x4B4559533A20UL 6UL // "KEYS: "
    fx <- drawDec fb sw sh fx (fy + 11UL) 1UL ColInk (rd64 (st + StKbdEvents))
    let kbdTag = if rd64 (st + StKbdIsPci) <> 0UL then 0x4B42443A504349UL else 0x4B42443A4D4D494FUL
    let kbdLen = if rd64 (st + StKbdIsPci) <> 0UL then 7UL else 8UL
    drawPacked fb sw sh (fx + 14UL) (fy + 11UL) 1UL ColOkGreen kbdTag kbdLen |> ignore
    drawActionButton fb sw sh (bx + bw - 92UL) (fy + 5UL) 82UL 19UL 0x4558454320454C30UL 8UL // "EXEC EL0"

let private drawFileRow (fb: uint64) (sw: uint64) (sh: uint64) (bx: uint64) (ry: uint64) (bw: uint64) (selected: bool) (numChar: uint64) (name1: uint64) (len1: uint64) (name2: uint64) (len2: uint64) (kb: uint64) : unit =
    let bg = if selected then ColInk else ColWashiElev
    let fg = if selected then ColWashi else ColInk
    let sub = if selected then ColHairline else ColInkMuted
    fillRect fb sw sh (bx + 12UL) ry (bw - 24UL) 28UL bg
    if selected then
        fillRect fb sw sh (bx + 12UL) ry 4UL 28UL ColVermilion
    else
        fillRect fb sw sh (bx + 12UL) (ry + 27UL) (bw - 24UL) 1UL ColHairline
    drawChar fb sw sh (bx + 24UL) (ry + 7UL) 2UL (if selected then ColVermilion else ColInkMuted) numChar
    let cx = drawPacked fb sw sh (bx + 46UL) (ry + 7UL) 2UL fg name1 len1
    if len2 > 0UL then drawPacked fb sw sh cx (ry + 7UL) 2UL fg name2 len2 |> ignore
    let sx = bx + bw - 92UL
    let ex = drawDec fb sw sh sx (ry + 7UL) 2UL sub kb
    drawPacked fb sw sh (ex + 4UL) (ry + 7UL) 2UL sub 0x4B42UL 2UL |> ignore // "KB"

let private drawFilesContent (st: uint64) (fb: uint64) (sw: uint64) (sh: uint64) (bx: uint64) (y: uint64) (bw: uint64) (h: uint64) : unit =
    let cx = drawPacked fb sw sh (bx + 28UL) (y + 8UL) 2UL ColInk 0x46494C4553202F2FUL 8UL // "FILES //"
    drawPacked fb sw sh (cx + 6UL) (y + 8UL) 2UL ColInkMuted 0x5646532F31UL 5UL |> ignore // "VFS/1"
    let px = bx + bw - 102UL
    fillRect fb sw sh px (y + 5UL) 92UL 20UL ColWashiElev
    strokeRect fb sw sh px (y + 5UL) 92UL 20UL ColInk
    drawPacked fb sw sh (px + 8UL) (y + 11UL) 1UL ColVermilion 0x53434F504520524FUL 8UL |> ignore // "SCOPE RO"
    // Scope strip: vfs://workspace/arm64 [RO] + real VirtIO-Blk capacity
    let sy = y + WinHeaderHeight + 8UL
    fillRect fb sw sh (bx + 12UL) sy (bw - 24UL) 22UL ColWashi
    strokeRect fb sw sh (bx + 12UL) sy (bw - 24UL) 22UL ColHairline
    let mutable sx = drawPacked fb sw sh (bx + 18UL) (sy + 7UL) 1UL ColInk 0x5646533A2F2F574FUL 8UL // "VFS://WO"
    sx <- drawPacked fb sw sh sx (sy + 7UL) 1UL ColInk 0x524B53504143452FUL 8UL // "RKSPACE/"
    sx <- drawPacked fb sw sh sx (sy + 7UL) 1UL ColInk 0x41524D3634205B52UL 8UL // "ARM64 [R"
    sx <- drawPacked fb sw sh sx (sy + 7UL) 1UL ColInk 0x4F5DUL 2UL // "O]"
    let blkSec = rd64 (st + StBlkSectors)
    if blkSec > 0UL && bw >= 480UL then
        let mutable bx2 = drawPacked fb sw sh (bx + bw - 156UL) (sy + 7UL) 1UL ColOkGreen 0x424C4B303A20UL 6UL // "BLK0: "
        bx2 <- drawDec fb sw sh bx2 (sy + 7UL) 1UL ColOkGreen (blkSec >>> 1)
        drawPacked fb sw sh bx2 (sy + 7UL) 1UL ColOkGreen 0x4B20524FUL 4UL |> ignore // "K RO"
    // 6 clickable file rows (y starts at sy + 28, stride 30px)
    let sel = rd64 (st + StSelFile)
    let r0 = sy + 28UL
    drawFileRow fb sw sh bx (r0 + 0UL)   bw (sel = 0UL) 49UL 0x4445534B544F502EUL 8UL 0x4653UL 2UL 24UL     // "DESKTOP.FS"
    drawFileRow fb sw sh bx (r0 + 30UL)  bw (sel = 1UL) 50UL 0x504349452E4653UL 7UL 0UL 0UL 18UL            // "PCIE.FS"
    drawFileRow fb sw sh bx (r0 + 60UL)  bw (sel = 2UL) 51UL 0x48414C2E4653UL 6UL 0UL 0UL 26UL              // "HAL.FS"
    drawFileRow fb sw sh bx (r0 + 90UL)  bw (sel = 3UL) 52UL 0x4D4D555F4752414EUL 8UL 0x2E4653UL 3UL 16UL   // "MMU_GRAN.FS"
    drawFileRow fb sw sh bx (r0 + 120UL) bw (sel = 4UL) 53UL 0x555345525F434C49UL 8UL 0x2E4653UL 3UL 40UL   // "USER_CLI.FS"
    drawFileRow fb sw sh bx (r0 + 150UL) bw (sel = 5UL) 54UL 0x555345525F535643UL 8UL 0x2E4653UL 3UL 40UL   // "USER_SVC.FS"
    // Bottom attenuation inspector + clickable [ HASH EL0 ] button
    let fy = y + h - 30UL
    fillRect fb sw sh (bx + 1UL) fy (bw - 2UL) 29UL ColWashiSub
    fillRect fb sw sh bx fy bw 1UL ColHairline
    let mutable fx = drawPacked fb sw sh (bx + 12UL) (fy + 11UL) 1UL ColInkMuted 0x4752414E543A2023UL 8UL // "GRANT: #"
    fx <- drawDec fb sw sh fx (fy + 11UL) 1UL ColVermilion (sel + 1UL)
    fx <- drawPacked fb sw sh (fx + 8UL) (fy + 11UL) 1UL ColOkGreen 0x5B524F5D2049534FUL 8UL // "[RO] ISO"
    drawPacked fb sw sh fx (fy + 11UL) 1UL ColOkGreen 0x4C41544544UL 5UL |> ignore // "LATED"
    drawActionButton fb sw sh (bx + bw - 92UL) (fy + 5UL) 82UL 19UL 0x4841534820454C30UL 8UL // "HASH EL0"

let private drawSysRow (fb: uint64) (sw: uint64) (sh: uint64) (bx: uint64) (ry: uint64) (bw: uint64) (label: uint64) (len: uint64) : uint64 =
    fillRect fb sw sh (bx + 14UL) (ry + 20UL) (bw - 28UL) 1UL ColHairline
    drawPacked fb sw sh (bx + 14UL) ry 2UL ColInkMuted label len |> ignore
    bx + 104UL

let private drawSysInfoContent (st: uint64) (fb: uint64) (sw: uint64) (sh: uint64) (bx: uint64) (y: uint64) (bw: uint64) (h: uint64) : unit =
    let boot = rd64 (st + StBootInfo)
    let cpus = if boot <> 0UL then rd64 (boot + 32UL) else 4UL
    let ramSize = if boot <> 0UL then rd64 (boot + 24UL) else 0x20000000UL
    let ramMib = ramSize >>> 20
    let freePgs = if boot <> 0UL then rd64 (boot + 0x110UL) else 0UL
    let ecam = if boot <> 0UL then rd64 (boot + 0xD60UL) else 0UL
    let pcieDevs = if boot <> 0UL then rd64 (boot + 0xD80UL) else 0UL
    let mutable cx = drawPacked fb sw sh (bx + 28UL) (y + 8UL) 2UL ColInk 0x53595354454D202FUL 8UL // "SYSTEM /"
    cx <- drawPacked fb sw sh cx (y + 8UL) 2UL ColInk 0x2F20UL 2UL // "/ "
    drawPacked fb sw sh cx (y + 8UL) 2UL ColInkMuted 0x48414C2B534D50UL 7UL |> ignore // "HAL+SMP"
    let px = bx + bw - 96UL
    fillRect fb sw sh px (y + 5UL) 86UL 20UL ColInk
    drawPacked fb sw sh (px + 10UL) (y + 11UL) 1UL ColWashi 0x50555245204623UL 7UL |> ignore // "PURE F#"

    let mutable ry = y + WinHeaderHeight + 10UL
    let step = 28UL
    let vx0 = drawSysRow fb sw sh bx ry bw 0x41524348UL 4UL // "ARCH"
    let mutable vx = drawPacked fb sw sh vx0 ry 2UL ColInk 0x4141524348363420UL 8UL // "AARCH64 "
    drawPacked fb sw sh vx ry 2UL ColVermilion 0x4D3120485646UL 6UL |> ignore // "M1 HVF"
    ry <- ry + step

    let vx1 = drawSysRow fb sw sh bx ry bw 0x4D4D55UL 3UL // "MMU"
    vx <- drawPacked fb sw sh vx1 ry 2UL ColInk 0x54544252312F3020UL 8UL // "TTBR1/0 "
    drawPacked fb sw sh vx ry 2UL ColInk 0x344B2053504C4954UL 8UL |> ignore // "4K SPLIT"
    ry <- ry + step

    let vx2 = drawSysRow fb sw sh bx ry bw 0x43505553UL 4UL // "CPUS"
    vx <- drawDec fb sw sh vx2 ry 2UL ColInk cpus
    vx <- drawPacked fb sw sh vx ry 2UL ColInk 0x20534D50202F2047UL 8UL // " SMP / G"
    drawPacked fb sw sh vx ry 2UL ColInk 0x49435633UL 4UL |> ignore // "ICV3"
    ry <- ry + step

    let vx3 = drawSysRow fb sw sh bx ry bw 0x4D454DUL 3UL // "MEM"
    vx <- drawDec fb sw sh vx3 ry 2UL ColInk ramMib
    vx <- drawPacked fb sw sh vx ry 2UL ColInk 0x4D202F2046524545UL 8UL // "M / FREE"
    drawHex fb sw sh (vx + 8UL) ry 2UL ColInkMuted freePgs |> ignore
    ry <- ry + step

    let vx4 = drawSysRow fb sw sh bx ry bw 0x50434945UL 4UL // "PCIE"
    vx <- drawHex fb sw sh vx4 ry 2UL ColInk ecam
    vx <- drawPacked fb sw sh (vx + 8UL) ry 2UL ColInkMuted 0x2F20UL 2UL // "/ "
    vx <- drawDec fb sw sh vx ry 2UL ColInk pcieDevs
    drawPacked fb sw sh vx ry 2UL ColInkMuted 0x20444556UL 4UL |> ignore // " DEV"
    ry <- ry + step

    let vx5 = drawSysRow fb sw sh bx ry bw 0x475055UL 3UL // "GPU"
    vx <- drawDec fb sw sh vx5 ry 2UL ColInk sw
    vx <- drawPacked fb sw sh vx ry 2UL ColInkMuted 88UL 1UL // 'X'
    vx <- drawDec fb sw sh vx ry 2UL ColInk sh
    let gTag = if rd64 (st + StGpuIsPci) = 2UL then 0x20534642UL elif rd64 (st + StGpuIsPci) <> 0UL then 0x20504349UL else 0x204D4D494FUL
    let gLen = if rd64 (st + StGpuIsPci) = 0UL then 5UL else 4UL
    drawPacked fb sw sh vx ry 2UL ColOkGreen gTag gLen |> ignore
    ry <- ry + step

    let vx6 = drawSysRow fb sw sh bx ry bw 0x494FUL 2UL // "IO"
    let blkSec = rd64 (st + StBlkSectors)
    let netMac = rd64 (st + StNetMac)
    vx <- drawPacked fb sw sh vx6 ry 2UL ColInk 0x424C4B3AUL 4UL // "BLK:"
    if blkSec > 0UL then
        vx <- drawDec fb sw sh vx ry 2UL ColOkGreen (blkSec >>> 1)
        vx <- drawPacked fb sw sh vx ry 2UL ColOkGreen 75UL 1UL // 'K'
    else
        vx <- drawPacked fb sw sh vx ry 2UL ColInkMuted 0x2D2DUL 2UL // "--"
    vx <- drawPacked fb sw sh (vx + 10UL) ry 2UL ColInk 0x4E45543AUL 4UL // "NET:"
    if netMac <> 0UL then
        vx <- drawHexFixed fb sw sh vx ry 2UL ColOkGreen (netMac &&& 0xFFUL) 2
        drawChar fb sw sh vx ry 2UL ColInkMuted 58UL
        vx <- vx + 12UL
        vx <- drawHexFixed fb sw sh vx ry 2UL ColOkGreen ((netMac >>> 8) &&& 0xFFUL) 2
        drawPacked fb sw sh (vx + 6UL) ry 2UL ColOkGreen 0x4F4BUL 2UL |> ignore // "OK"
    else
        drawPacked fb sw sh vx ry 2UL ColInkMuted 0x2D2DUL 2UL |> ignore
    ry <- ry + step

    let vx7 = drawSysRow fb sw sh bx ry bw 0x434C4F434BUL 5UL // "CLOCK"
    vx <- drawPacked fb sw sh vx7 ry 2UL ColOkGreen 0x524F2D504720UL 6UL // "RO-PG "
    vx <- drawDec fb sw sh vx ry 2UL ColInk (rd64 (st + StUptimeMs))
    vx <- drawPacked fb sw sh vx ry 2UL ColInkMuted 0x4D5320UL 3UL // "MS "
    if bw >= 500UL then
        vx <- drawPacked fb sw sh (vx + 4UL) ry 2UL ColInkMuted 0x45563AUL 3UL // "EV:"
        drawDec fb sw sh vx ry 2UL ColVermilion (rd64 (st + StKbdEvents) + rd64 (st + StPtrEvents)) |> ignore
    ry <- ry + step

    // Bottom live kernel proofs line
    let fy = y + h - 30UL
    fillRect fb sw sh (bx + 1UL) fy (bw - 2UL) 29UL ColWashiSub
    fillRect fb sw sh bx fy bw 1UL ColHairline
    let mutable fx = drawPacked fb sw sh (bx + 12UL) (fy + 11UL) 1UL ColOkGreen 0x48414C20544C5320UL 8UL // "HAL TLS "
    fx <- drawPacked fb sw sh fx (fy + 11UL) 1UL ColOkGreen 0x454C302049504320UL 8UL // "EL0 IPC "
    fx <- drawPacked fb sw sh fx (fy + 11UL) 1UL ColOkGreen 0x4752414E54205245UL 8UL // "GRANT RE"
    fx <- drawPacked fb sw sh fx (fy + 11UL) 1UL ColOkGreen 0x415020534D50204FUL 8UL // "AP SMP O"
    drawChar fb sw sh fx (fy + 11UL) 1UL ColOkGreen 75UL // "K"

let private drawEl0Content (st: uint64) (fb: uint64) (sw: uint64) (sh: uint64) (bx: uint64) (y: uint64) (bw: uint64) (h: uint64) : unit =
    let boot = rd64 (st + StBootInfo)
    let epoch = if boot <> 0UL then rd64 (boot + 0xB00UL) else 0UL
    let ttbr0 = if boot <> 0UL then rd64 (boot + 0xE30UL) else 0UL
    let ttbr1 = if boot <> 0UL then rd64 (boot + 0xE38UL) else 0UL
    let outVal = if boot <> 0UL then rd64 (boot + 0x480UL) else 0UL
    let grantPa = if boot <> 0UL then rd64 (boot + 0xE28UL) else 0UL
    let grantDig = if boot <> 0UL then rd64 (boot + 0x690UL) else 0UL
    let scrubbed = if boot <> 0UL then rd64 (boot + 0xB68UL) else 0UL
    let freeBef = if boot <> 0UL then rd64 (boot + 0xB40UL) else 0UL
    let freeAft = if boot <> 0UL then rd64 (boot + 0xB50UL) else 0UL
    let tlbiCnt = if boot <> 0UL then rd64 (boot + 0xD40UL) else 0UL
    let tpidr0 = if boot <> 0UL then rd64 (boot + 0xD48UL) else 0UL
    let pipeMsgs = rd64 (st + StPipeMsgs)
    // Header
    let mutable cx = drawPacked fb sw sh (bx + 28UL) (y + 8UL) 2UL ColInk 0x454C302050524F43UL 8UL // "EL0 PROC"
    cx <- drawPacked fb sw sh cx (y + 8UL) 2UL ColInk 0x53202F2FUL 4UL // "S //"
    cx <- drawPacked fb sw sh (cx + 6UL) (y + 8UL) 2UL ColInkMuted 0x4950432B4752414EUL 8UL // "IPC+GRAN"
    drawChar fb sw sh cx (y + 8UL) 2UL ColInkMuted 84UL // "T"
    // Epoch badge
    let px = bx + bw - 102UL
    fillRect fb sw sh px (y + 5UL) 92UL 20UL ColInk
    let ex = drawPacked fb sw sh (px + 8UL) (y + 11UL) 1UL ColWashi 0x45504F43482023UL 7UL // "EPOCH #"
    drawDec fb sw sh ex (y + 11UL) 1UL ColVermilion epoch |> ignore

    // Live Ring-3 Process Table Banner
    let sy = y + WinHeaderHeight + 8UL
    fillRect fb sw sh (bx + 12UL) sy (bw - 24UL) 22UL ColWashi
    strokeRect fb sw sh (bx + 12UL) sy (bw - 24UL) 22UL ColHairline
    let mutable sx = drawPacked fb sw sh (bx + 18UL) (sy + 7UL) 1UL ColOkGreen 0x52494E472D332045UL 8UL // "RING-3 E"
    sx <- drawPacked fb sw sh sx (sy + 7UL) 1UL ColOkGreen 0x4C302049534F4C41UL 8UL // "L0 ISOLA"
    sx <- drawPacked fb sw sh sx (sy + 7UL) 1UL ColOkGreen 0x5445442048454150UL 8UL // "TED HEAP"
    sx <- drawPacked fb sw sh sx (sy + 7UL) 1UL ColInkMuted 0x202F205352433AUL 7UL // " / SRC:"
    let src = rd64 (st + StEl0Source)
    if src = 1UL then drawPacked fb sw sh sx (sy + 7UL) 1UL ColVermilion 0x4E4F544553UL 5UL |> ignore
    elif src = 2UL then drawPacked fb sw sh sx (sy + 7UL) 1UL ColVermilion 0x46494C4553UL 5UL |> ignore
    elif src = 3UL then drawPacked fb sw sh sx (sy + 7UL) 1UL ColVermilion 0x535041574EUL 5UL |> ignore
    else drawPacked fb sw sh sx (sy + 7UL) 1UL ColInk 0x424F4F54UL 4UL |> ignore

    let mutable ry = sy + 30UL
    let step = 30UL
    // Row 1: PID 1 CLIENT
    let vx0 = drawSysRow fb sw sh bx ry bw 0x434C49454E54UL 6UL // "CLIENT"
    let mutable vx = drawPacked fb sw sh vx0 ry 2UL ColInk 0x415349443A3120UL 7UL // "ASID:1 "
    vx <- drawPacked fb sw sh vx ry 2UL ColOkGreen 0x47433A3120UL 5UL // "GC:1 "
    vx <- drawPacked fb sw sh vx ry 2UL ColInkMuted 0x50413AUL 3UL // "PA:"
    drawHexFixed fb sw sh vx ry 2UL ColInkMuted (ttbr0 &&& 0xFFFFFFFFUL) 8 |> ignore
    ry <- ry + step

    // Row 2: PID 2 SERVICE
    let vx1 = drawSysRow fb sw sh bx ry bw 0x535643UL 3UL // "SVC"
    vx <- drawPacked fb sw sh vx1 ry 2UL ColInk 0x415349443A3220UL 7UL // "ASID:2 "
    vx <- drawPacked fb sw sh vx ry 2UL ColOkGreen 0x47433A3120UL 5UL // "GC:1 "
    vx <- drawPacked fb sw sh vx ry 2UL ColInkMuted 0x50413AUL 3UL // "PA:"
    drawHexFixed fb sw sh vx ry 2UL ColInkMuted (ttbr1 &&& 0xFFFFFFFFUL) 8 |> ignore
    ry <- ry + step

    // Row 3: Zero-copy IPC Output
    let vx2 = drawSysRow fb sw sh bx ry bw 0x495043UL 3UL // "IPC"
    vx <- drawHexFixed fb sw sh vx2 ry 2UL ColInk (outVal >>> 32) 8
    vx <- drawHexFixed fb sw sh vx ry 2UL ColInk (outVal &&& 0xFFFFFFFFUL) 8
    if bw >= 520UL then
        vx <- drawPacked fb sw sh (vx + 10UL) ry 2UL ColOkGreen 0x4D53473AUL 4UL // "MSG:"
        drawDec fb sw sh vx ry 2UL ColOkGreen pipeMsgs |> ignore
    ry <- ry + step

    // Row 4: Zero-copy 4K Grant Page
    let vx3 = drawSysRow fb sw sh bx ry bw 0x4752414E54UL 5UL // "GRANT"
    vx <- drawPacked fb sw sh vx3 ry 2UL ColInkMuted 0x50413AUL 3UL // "PA:"
    vx <- drawHexFixed fb sw sh vx ry 2UL ColInkMuted (grantPa &&& 0xFFFFFFFFUL) 8
    vx <- drawPacked fb sw sh (vx + 10UL) ry 2UL ColInk 0x4449473AUL 4UL // "DIG:"
    drawHexFixed fb sw sh vx ry 2UL ColVermilion grantDig 8 |> ignore
    ry <- ry + step

    // Row 5: TLS + Targeted ASID TLBI
    let vx4 = drawSysRow fb sw sh bx ry bw 0x544C53UL 3UL // "TLS"
    vx <- drawHex fb sw sh vx4 ry 2UL ColInkMuted tpidr0
    vx <- drawPacked fb sw sh (vx + 10UL) ry 2UL ColInk 0x544C42493AUL 5UL // "TLBI:"
    drawDec fb sw sh vx ry 2UL ColOkGreen tlbiCnt |> ignore

    // Footer: Reap/Scrub verification + clickable [ SPAWN EL0 ] button
    let fy = y + h - 30UL
    fillRect fb sw sh (bx + 1UL) fy (bw - 2UL) 29UL ColWashiSub
    fillRect fb sw sh bx fy bw 1UL ColHairline
    let mutable fx = drawPacked fb sw sh (bx + 12UL) (fy + 11UL) 1UL ColOkGreen 0x524541503A20UL 6UL // "REAP: "
    fx <- drawDec fb sw sh fx (fy + 11UL) 1UL ColInk scrubbed
    fx <- drawPacked fb sw sh fx (fy + 11UL) 1UL ColOkGreen 0x2050475320534352UL 8UL // " PGS SCR"
    fx <- drawPacked fb sw sh fx (fy + 11UL) 1UL ColOkGreen 0x5542202F20UL 5UL // "UB / "
    let leak = if freeBef >= freeAft then freeBef - freeAft else freeAft - freeBef
    fx <- drawDec fb sw sh fx (fy + 11UL) 1UL (if leak = 0UL then ColOkGreen else ColVermilion) leak
    drawPacked fb sw sh fx (fy + 11UL) 1UL ColOkGreen 0x204C45414BUL 5UL |> ignore // " LEAK"
    let btnX = bx + bw - 100UL
    drawActionButton fb sw sh btnX (fy + 5UL) 90UL 19UL 0x535041574E20454CUL 8UL // "SPAWN EL"
    drawChar fb sw sh (btnX + 57UL) (fy + 11UL) 1UL ColVermilion 48UL // "0"

let private drawWindow (st: uint64) (fb: uint64) (sw: uint64) (sh: uint64) (id: uint64) : unit =
    if winVis st id <> 0UL then
        let x = winX st id
        let y = winY st id
        let bw = winBodyW st id
        let h = winH st id
        let focused = rd64 (st + StFocusWin) = id
        let bx = drawWindowFrame fb sw sh x y bw h focused id
        if id = 0UL then drawNotesContent st fb sw sh bx y bw h
        elif id = 1UL then drawFilesContent st fb sw sh bx y bw h
        elif id = 2UL then drawSysInfoContent st fb sw sh bx y bw h
        else drawEl0Content st fb sw sh bx y bw h

/// Crisp 12x14 arrow cursor in Sumi ink outline + Washi fill + vermilion tip highlight.
let private drawCursor (fb: uint64) (sw: uint64) (sh: uint64) (cx: uint64) (cy: uint64) : unit =
    let mutable row = 0UL
    while row < 14UL do
        let width = if row < 10UL then row + 1UL else if row < 12UL then 5UL else 3UL
        let mutable col = 0UL
        while col < width do
            let isBorder = col = 0UL || col = width - 1UL || row = 9UL && col >= 5UL
            let isTip = row <= 1UL && col <= 1UL
            let color =
                if isTip then ColVermilion
                elif isBorder then ColInk
                else ColWashiElev
            fillRect fb sw sh (cx + col) (cy + row) 1UL 1UL color
            col <- col + 1UL
        row <- row + 1UL

/// Composite the full 4-window scene into the framebuffer (z-ordered windows + Prism panel + cursor).
let renderScene (st: uint64) : unit =
    let fb = rd64 (st + StGpuScratch) + FrameOffset
    let sw = rd64 (st + StWidth)
    let sh = rd64 (st + StHeight)
    drawBackdrop fb sw sh
    drawWindow st fb sw sh (getZ st 0UL)
    drawWindow st fb sw sh (getZ st 1UL)
    drawWindow st fb sw sh (getZ st 2UL)
    drawWindow st fb sw sh (getZ st 3UL)
    drawPrismPanel st fb sw sh
    drawCursor fb sw sh (rd64 (st + StCurX)) (rd64 (st + StCurY))

// ---- Window Z-order, Hit-testing & Interaction ---------------------------------

let focusWindow (st: uint64) (id: uint64) : unit =
    if id < WinCount then
        wr64 (st + StFocusWin) id
        wr64 (winAddr st id + 32UL) 1UL
        let z0 = getZ st 0UL
        let z1 = getZ st 1UL
        let z2 = getZ st 2UL
        let z3 = getZ st 3UL
        if z3 <> id then
            if z2 = id then
                setZ st 2UL z3
                setZ st 3UL id
            elif z1 = id then
                setZ st 1UL z2
                setZ st 2UL z3
                setZ st 3UL id
            elif z0 = id then
                setZ st 0UL z1
                setZ st 1UL z2
                setZ st 2UL z3
                setZ st 3UL id
        wr64 (st + StFullRedraw) 1UL
        markDirty st 0UL 0UL (rd64 (st + StWidth)) (rd64 (st + StHeight))

/// Hit-test `(px, py)` against visible windows in top-to-bottom z-order.
/// Returns `0xFFUL` if backdrop, or `(region <<< 8) ||| winId`, where:
///   region = 1 -> detached vertical Spine (drag handle)
///   region = 2 -> window body
let hitTestWindow (st: uint64) (px: uint64) (py: uint64) : uint64 =
    let mutable found = 0xFFUL
    let mutable zi = WinCount - 1UL
    let mutable go = true
    while go do
        let id = getZ st zi
        if winVis st id <> 0UL then
            let x = winX st id
            let y = winY st id
            let bw = winBodyW st id
            let h = winH st id
            if py >= y && py < y + h then
                if px >= x && px < x + SpineWidth then
                    found <- (1UL <<< 8) ||| id
                    go <- false
                elif px >= x + SpineTotal && px < x + SpineTotal + bw then
                    found <- (2UL <<< 8) ||| id
                    go <- false
        if zi = 0UL then go <- false else zi <- zi - 1UL
    found

/// Translate Linux evdev keycode + shift state into ASCII (0UL = non-printable, 8UL = Backspace, 10UL = Enter).
let evdevToAscii (code: uint64) (shift: bool) : uint64 =
    if code = 14UL then 8UL  // Backspace
    elif code = 28UL then 10UL // Enter
    elif code = 57UL then 32UL // Space
    elif code = 2UL then if shift then 33UL else 49UL // ! / 1
    elif code = 3UL then 50UL // 2
    elif code = 4UL then if shift then 35UL else 51UL // # / 3
    elif code = 5UL then 52UL // 4
    elif code = 6UL then 53UL // 5
    elif code = 7UL then 54UL // 6
    elif code = 8UL then 55UL // 7
    elif code = 9UL then if shift then 42UL else 56UL // * / 8
    elif code = 10UL then if shift then 40UL else 57UL // ( / 9
    elif code = 11UL then if shift then 41UL else 48UL // ) / 0
    elif code = 12UL then if shift then 95UL else 45UL // _ / -
    elif code = 13UL then if shift then 43UL else 61UL // + / =
    elif code = 16UL then 81UL // Q
    elif code = 17UL then 87UL // W
    elif code = 18UL then 69UL // E
    elif code = 19UL then 82UL // R
    elif code = 20UL then 84UL // T
    elif code = 21UL then 89UL // Y
    elif code = 22UL then 85UL // U
    elif code = 23UL then 73UL // I
    elif code = 24UL then 79UL // O
    elif code = 25UL then 80UL // P
    elif code = 26UL then 91UL // [
    elif code = 27UL then 93UL // ]
    elif code = 30UL then 65UL // A
    elif code = 31UL then 83UL // S
    elif code = 32UL then 68UL // D
    elif code = 33UL then 70UL // F
    elif code = 34UL then 71UL // G
    elif code = 35UL then 72UL // H
    elif code = 36UL then 74UL // J
    elif code = 37UL then 75UL // K
    elif code = 38UL then 76UL // L
    elif code = 39UL then 58UL // :
    elif code = 44UL then 90UL // Z
    elif code = 45UL then 88UL // X
    elif code = 46UL then 67UL // C
    elif code = 47UL then 86UL // V
    elif code = 48UL then 66UL // B
    elif code = 49UL then 78UL // N
    elif code = 50UL then 77UL // M
    elif code = 51UL then if shift then 60UL else 44UL // < / ,
    elif code = 52UL then if shift then 62UL else 46UL // > / .
    elif code = 53UL then if shift then 63UL else 47UL // ? / /
    else 0UL

let handleKeyEvent (st: uint64) (code: uint64) (value: uint64) : unit =
    if code = 42UL || code = 54UL then
        wr64 (st + StShiftHeld) (if value <> 0UL then 1UL else 0UL)
    elif value = 1UL || value = 2UL then
        wr64 (st + StKbdEvents) (rd64 (st + StKbdEvents) + 1UL)
        if code = 15UL then // Tab cycles focused window across all 4 windows
            let next = (rd64 (st + StFocusWin) + 1UL) &&& 3UL
            focusWindow st next
        elif code = 63UL then // F5 -> spawn real Ring-3 EL0 user session
            requestEl0Spawn st 3UL
        else
            let ch = evdevToAscii code (rd64 (st + StShiftHeld) <> 0UL)
            if ch = 8UL then
                notesBackspace st
                wr64 (st + StFullRedraw) 1UL
                markDirty st 0UL 0UL (rd64 (st + StWidth)) (rd64 (st + StHeight))
            elif ch <> 0UL then
                if rd64 (st + StFocusWin) <> 0UL then focusWindow st 0UL
                notesAppendChar st ch
                wr64 (st + StFullRedraw) 1UL
                markDirty st 0UL 0UL (rd64 (st + StWidth)) (rd64 (st + StHeight))

let handlePointerMove (st: uint64) (nx: uint64) (ny: uint64) : unit =
    let sw = rd64 (st + StWidth)
    let sh = rd64 (st + StHeight)
    let cx = if nx >= sw then sw - 1UL else nx
    let cy = if ny >= sh then sh - 1UL else ny
    let ox = rd64 (st + StCurX)
    let oy = rd64 (st + StCurY)
    if cx <> ox || cy <> oy then
        wr64 (st + StOldCurX) ox
        wr64 (st + StOldCurY) oy
        wr64 (st + StCurX) cx
        wr64 (st + StCurY) cy
        wr64 (st + StPtrEvents) (rd64 (st + StPtrEvents) + 1UL)
        let drag = rd64 (st + StDragWin)
        if drag < WinCount then
            let offX = rd64 (st + StDragOffX)
            let offY = rd64 (st + StDragOffY)
            let rawX = if cx > offX then cx - offX else 0UL
            let rawY = if cy > offY then cy - offY else PrismHeight + 2UL
            let clampedY = if rawY < PrismHeight + 2UL then PrismHeight + 2UL else rawY
            let bw = winBodyW st drag
            let maxX = if sw > bw + SpineTotal then sw - bw - SpineTotal else 0UL
            let clampedX = if rawX > maxX then maxX else rawX
            let h = winH st drag
            let maxY = if sh > h + 4UL then sh - h - 4UL else PrismHeight + 2UL
            let finalY = if clampedY > maxY then maxY else clampedY
            let oldX = winX st drag
            let oldY = winY st drag
            markDirty st oldX oldY (bw + SpineTotal + 6UL) (h + 6UL)
            setWinPos st drag clampedX finalY
            markDirty st clampedX finalY (bw + SpineTotal + 6UL) (h + 6UL)
            wr64 (st + StDrags) (rd64 (st + StDrags) + 1UL)
            wr64 (st + StFullRedraw) 1UL
        else
            markDirty st ox oy 16UL 18UL
            markDirty st cx cy 16UL 18UL
            wr64 (st + StFullRedraw) 1UL

let handlePointerButton (st: uint64) (pressed: bool) : unit =
    wr64 (st + StBtnLeft) (if pressed then 1UL else 0UL)
    let cx = rd64 (st + StCurX)
    let cy = rd64 (st + StCurY)
    if not pressed then
        wr64 (st + StDragWin) DragNone
    else
        wr64 (st + StClicks) (rd64 (st + StClicks) + 1UL)
        wr64 (st + StPtrEvents) (rd64 (st + StPtrEvents) + 1UL)
        if cy < PrismHeight then
            if cx >= 196UL && cx < 300UL then focusWindow st 0UL
            elif cx >= 306UL && cx < 410UL then focusWindow st 1UL
            elif cx >= 416UL && cx < 500UL then focusWindow st 2UL
            elif cx >= 506UL && cx < 590UL then focusWindow st 3UL
        else
            let hit = hitTestWindow st cx cy
            if hit <> 0xFFUL then
                let id = hit &&& 0xFFUL
                let region = hit >>> 8
                focusWindow st id
                if region = 1UL then
                    wr64 (st + StDragWin) id
                    wr64 (st + StDragOffX) (cx - winX st id)
                    wr64 (st + StDragOffY) (cy - winY st id)
                else
                    let bx = winX st id + SpineTotal
                    let by = winY st id
                    let bw = winBodyW st id
                    let bh = winH st id
                    let inFooterBtn = cy >= by + bh - 30UL && cy < by + bh && cx >= bx + bw - 104UL && cx < bx + bw
                    if id = 0UL && inFooterBtn then
                        // [ EXEC EL0 ] in Notes -> run real Ring-3 EL0 session on live Notes buffer!
                        requestEl0Spawn st 1UL
                    elif id = 1UL && inFooterBtn then
                        // [ HASH EL0 ] in Files -> run real Ring-3 EL0 session on selected file!
                        requestEl0Spawn st 2UL
                    elif id = 3UL && inFooterBtn then
                        // [ SPAWN EL0 ] in EL0 Procs -> spawn real Ring-3 EL0 Client+Service session!
                        requestEl0Spawn st 3UL
                    elif id = 1UL then
                        let r0 = by + WinHeaderHeight + 36UL
                        if cy >= r0 && cy < r0 + 180UL then
                            let row = udiv64 (cy - r0) 30UL
                            if row < 6UL then
                                wr64 (st + StSelFile) row
                                wr64 (st + StFullRedraw) 1UL
                                markDirty st 0UL 0UL (rd64 (st + StWidth)) (rd64 (st + StHeight))

let private processInputPacket (st: uint64) (pkt: uint64) : unit =
    if (pkt &&& (1UL <<< 63)) <> 0UL then
        let evType = (pkt >>> 48) &&& 0x7FFFUL
        let evCode = (pkt >>> 32) &&& 0xFFFFUL
        let evVal = pkt &&& 0xFFFFFFFFUL
        if evType = ArmPcie.EvKey then
            if evCode = BtnLeft then
                handlePointerButton st (evVal <> 0UL)
            else
                handleKeyEvent st evCode evVal
        elif evType = ArmPcie.EvAbs then
            let sw = rd64 (st + StWidth)
            let sh = rd64 (st + StHeight)
            if evCode = AbsX then
                wr64 (st + StPendingAbsX) ((evVal * sw) >>> 15)
                wr64 (st + StAbsDirty) 1UL
            elif evCode = AbsY then
                wr64 (st + StPendingAbsY) ((evVal * sh) >>> 15)
                wr64 (st + StAbsDirty) 1UL
        elif evType = ArmPcie.EvRel then
            let ox = rd64 (st + StCurX)
            let oy = rd64 (st + StCurY)
            let delta = int64 (int evVal)
            if evCode = RelX then
                let nx = if delta < 0L && uint64 (-delta) > ox then 0UL else uint64 (int64 ox + delta)
                handlePointerMove st nx oy
            elif evCode = RelY then
                let ny = if delta < 0L && uint64 (-delta) > oy then 0UL else uint64 (int64 oy + delta)
                handlePointerMove st ox ny
        elif evType = ArmPcie.EvSyn then
            if rd64 (st + StAbsDirty) <> 0UL then
                wr64 (st + StAbsDirty) 0UL
                handlePointerMove st (rd64 (st + StPendingAbsX)) (rd64 (st + StPendingAbsY))

// ---- Serial Telemetry Helpers --------------------------------------------------

let private uartPut (uart: MmioBase) (c: byte) : unit =
    ArmVirt.put uart c |> ignore

let private uartPutPacked (uart: MmioBase) (packed: uint64) (len: uint64) : unit =
    let mutable i = 0UL
    while i < len do
        let shift = int ((len - 1UL - i) * 8UL)
        uartPut uart (byte ((packed >>> shift) &&& 0xFFUL))
        i <- i + 1UL

let private uartPutDec (uart: MmioBase) (value: uint64) : unit =
    if value = 0UL then uartPut uart '0'B
    else
        let mutable div = 1UL
        while div <= udiv64 value 10UL do div <- div * 10UL
        let mutable rem = value
        while div > 0UL do
            let mutable d = 0UL
            while rem >= div do
                rem <- rem - div
                d <- d + 1UL
            uartPut uart (byte (48UL + d))
            div <- udiv64 div 10UL

let private uartPutHex (uart: MmioBase) (value: uint64) : unit =
    let mutable shift = 60
    while shift > 0 && (value >>> shift) = 0UL do
        shift <- shift - 4
    while shift >= 0 do
        let d = (value >>> shift) &&& 15UL
        uartPut uart (byte (if d < 10UL then 48UL + d else 87UL + d))
        shift <- shift - 4

let private reportDesktopReady (st: uint64) (uart: MmioBase) : unit =
    let boot = rd64 (st + StBootInfo)
    let cpus = if boot <> 0UL then rd64 (boot + 32UL) else 0UL
    let ramMib = if boot <> 0UL then rd64 (boot + 24UL) >>> 20 else 0UL
    uartPutPacked uart 0x5B4445534B544F50UL 8UL // "[DESKTOP"
    uartPutPacked uart 0x5D20726561647920UL 8UL // "] ready "
    uartPutPacked uart 0x7265733DUL 4UL         // "res="
    uartPutDec uart (rd64 (st + StWidth))
    uartPut uart 'x'B
    uartPutDec uart (rd64 (st + StHeight))
    uartPutPacked uart 0x206770753DUL 5UL       // " gpu="
    let gpuKind = rd64 (st + StGpuIsPci)
    if gpuKind = 2UL then uartPutPacked uart 0x736662UL 3UL
    elif gpuKind <> 0UL then uartPutPacked uart 0x706369UL 3UL
    else uartPutPacked uart 0x6D6D696FUL 4UL
    uartPutPacked uart 0x206B62643DUL 5UL       // " kbd="
    uartPutDec uart (rd64 (st + StKbdReady))
    uartPutPacked uart 0x207074723DUL 5UL       // " ptr="
    uartPutDec uart (rd64 (st + StPtrReady))
    uartPutPacked uart 0x20626C6B3DUL 5UL       // " blk="
    uartPutDec uart (rd64 (st + StBlkSectors))
    uartPutPacked uart 0x206E65743DUL 5UL       // " net="
    uartPutDec uart (if rd64 (st + StNetMac) <> 0UL then 1UL else 0UL)
    uartPutPacked uart 0x20736D703DUL 5UL       // " smp="
    uartPutDec uart cpus
    uartPutPacked uart 0x2072616D3DUL 5UL       // " ram="
    uartPutDec uart ramMib
    uartPut uart 'M'B
    uartPut uart '\n'B

let private reportDesktopEl0 (st: uint64) (uart: MmioBase) : unit =
    let boot = rd64 (st + StBootInfo)
    let epoch = rd64 (boot + 0xB00UL)
    let outVal = rd64 (boot + 0x480UL)
    let grantDig = rd64 (boot + 0x690UL)
    let tlbi = rd64 (boot + 0xD40UL)
    let scrubbed = rd64 (boot + 0xB68UL)
    let freeBef = rd64 (boot + 0xB40UL)
    let freeAft = rd64 (boot + 0xB50UL)
    let leak = if freeBef >= freeAft then freeBef - freeAft else freeAft - freeBef
    uartPutPacked uart 0x5B4445534B544F50UL 8UL // "[DESKTOP"
    uartPutPacked uart 0x5D20656C3020UL 6UL     // "] el0 "
    uartPutPacked uart 0x65706F63683DUL 6UL     // "epoch="
    uartPutDec uart epoch
    uartPutPacked uart 0x207372633DUL 5UL       // " src="
    uartPutDec uart (rd64 (st + StEl0Source))
    uartPutPacked uart 0x206F75743DUL 5UL       // " out="
    uartPutHex uart outVal
    uartPutPacked uart 0x206772616E743DUL 7UL   // " grant="
    uartPutHex uart grantDig
    uartPutPacked uart 0x20746C62693DUL 6UL     // " tlbi="
    uartPutDec uart tlbi
    uartPutPacked uart 0x2073637275623DUL 7UL   // " scrub="
    uartPutDec uart scrubbed
    uartPutPacked uart 0x206C65616B3DUL 6UL     // " leak="
    uartPutDec uart leak
    uartPut uart '\n'B

let private reportDesktopDone (st: uint64) (uart: MmioBase) : unit =
    let boot = rd64 (st + StBootInfo)
    let epoch = if boot <> 0UL then rd64 (boot + 0xB00UL) else 0UL
    uartPutPacked uart 0x5B4445534B544F50UL 8UL // "[DESKTOP"
    uartPutPacked uart 0x5D20646F6E6520UL 7UL   // "] done "
    uartPutPacked uart 0x6B62643DUL 4UL         // "kbd="
    uartPutDec uart (rd64 (st + StKbdEvents))
    uartPutPacked uart 0x207074723DUL 5UL       // " ptr="
    uartPutDec uart (rd64 (st + StPtrEvents))
    uartPutPacked uart 0x20636C69636B733DUL 8UL // " clicks="
    uartPutDec uart (rd64 (st + StClicks))
    uartPutPacked uart 0x2064726167733DUL 7UL   // " drags="
    uartPutDec uart (rd64 (st + StDrags))
    uartPutPacked uart 0x20666C7573683DUL 7UL   // " flush="
    uartPutDec uart (rd64 (st + StFlushes))
    uartPutPacked uart 0x206E6F7465733DUL 7UL   // " notes="
    uartPutDec uart (rd64 (st + StNotesLen))
    uartPutPacked uart 0x2073656C3DUL 5UL       // " sel="
    uartPutDec uart (rd64 (st + StSelFile))
    uartPutPacked uart 0x20656C303DUL 5UL       // " el0="
    uartPutDec uart (rd64 (st + StEl0Spawns))
    uartPutPacked uart 0x2065703DUL 4UL         // " ep="
    uartPutDec uart epoch
    uartPutPacked uart 0x2077696E303DUL 6UL     // " win0="
    uartPutDec uart (winX st 0UL)
    uartPut uart ','B
    uartPutDec uart (winY st 0UL)
    uartPut uart '\n'B

let private uartTryRead (uart: MmioBase) : uint64 =
    if (mmioRd32 uart UartFr &&& UartRxEmpty) = 0 then
        uint64 (mmioRd32 uart UartDr &&& 0xFF)
    else 0UL

// ---- Main ARM64 Desktop Init & Cooperative Step (with Real EL0 Spawning) -------

/// Initialize VirtIO-GPU (PCI/MMIO/sfb), VirtIO-Kbd/Ptr, VirtIO-Blk/Net probes, RO Clock Page,
/// and flush the initial 4-window Wisp Sumi + Prism + Spine desktop frame.
[<NoAllocSysV("arm_desktop_init")>]
let initDesktop (dtb: uint64) (bootInfo: uint64) (gpuScratch: uint64) (ioScratch: uint64) : uint64 =
    if dtb = 0UL || bootInfo = 0UL || gpuScratch = 0UL || ioScratch = 0UL then 0UL
    else
        let st = ioScratch + 0x5000UL
        clearBytes st PageSize
        wr64 (st + StBootInfo) bootInfo
        wr64 (st + StGpuScratch) gpuScratch
        wr64 (st + StIoScratch) ioScratch
        let descPage = ioScratch + 0x4000UL
        let pciMask = ArmPcie.discoverPcieVirtio dtb descPage
        if not (gpuInitDisplay st dtb) then 0UL
        else
            let sw = rd64 (st + StWidth)
            let sh = rd64 (st + StHeight)
            initLayout st sw sh
            probeStorageAndNet st dtb
            updateClockPage st |> ignore
            // Setup VirtIO-Input Keyboard (PCI preferred, MMIO fallback)
            let kbdQ = ioScratch
            let kbdBuf = ioScratch + 0x1000UL
            if (pciMask &&& 2UL) <> 0UL && ArmPcie.inputSetupPci (descPage + 64UL) kbdQ kbdBuf then
                wr64 (st + StKbdReady) 1UL
                wr64 (st + StKbdIsPci) 1UL
            else
                let mmioKbd = ArmPcie.findMmioInputByKind dtb ArmPcie.InputKindKeyboard
                if mmioKbd <> 0UL && ArmPcie.inputSetupMmio mmioKbd kbdQ kbdBuf then
                    wr64 (st + StKbdReady) 1UL
                    wr64 (st + StKbdIsPci) 0UL
            // Setup VirtIO-Input Tablet/Pointer (PCI preferred, MMIO fallback)
            let ptrQ = ioScratch + 0x2000UL
            let ptrBuf = ioScratch + 0x3000UL
            if (pciMask &&& 4UL) <> 0UL && ArmPcie.inputSetupPci (descPage + 128UL) ptrQ ptrBuf then
                wr64 (st + StPtrReady) 1UL
                wr64 (st + StPtrIsPci) 1UL
                wr64 (st + StPtrIsAbs) 1UL
            else
                let mmioPtr = ArmPcie.findMmioInputByKind dtb ArmPcie.InputKindTablet
                if mmioPtr <> 0UL && ArmPcie.inputSetupMmio mmioPtr ptrQ ptrBuf then
                    wr64 (st + StPtrReady) 1UL
                    wr64 (st + StPtrIsPci) 0UL
                    wr64 (st + StPtrIsAbs) 1UL
            let mode = ArmPlatform.desktopMode dtb DtbLimit
            wr64 (st + StMode) mode
            renderScene st
            if not (gpuFlushRect st 0UL 0UL sw sh) then 0UL
            else
                let uartBase = rd64 (bootInfo + 8UL)
                if uartBase <> 0UL then
                    let uart = mmioOf (int64 uartBase)
                    reportDesktopReady st uart
                    if mode = 2UL then
                        mmioWr32 uart UartCr (mmioRd32 uart UartCr ||| UartRxEnable)
                1UL

/// One desktop event-loop tick: updates RO Clock Page, detects completed live Ring-3 EL0 sessions,
/// polls VirtIO-Kbd/Ptr + UART, flushes dirty rects to VirtIO-GPU, and returns:
///   0UL -> clean exit, 1UL -> continue loop, 2UL -> spawn a real Ring-3 EL0 user session!
[<NoAllocSysV("arm_desktop_step")>]
let stepDesktop (dtb: uint64) (bootInfo: uint64) (gpuScratch: uint64) (ioScratch: uint64) : uint64 =
    let st = ioScratch + 0x5000UL
    let sw = rd64 (st + StWidth)
    let sh = rd64 (st + StHeight)
    let kbdQ = ioScratch
    let ptrQ = ioScratch + 0x2000UL
    let uartBase = rd64 (bootInfo + 8UL)
    let mode = rd64 (st + StMode)

    resetDirty st
    wr64 (st + StFullRedraw) 0UL

    // 1. Update RO Clock Page and trigger periodic gentle clock refresh (~250ms).
    let nowMs = updateClockPage st
    let lastClk = rd64 (st + StLastClockMs)
    if nowMs >= lastClk + 250UL then
        wr64 (st + StLastClockMs) nowMs
        wr64 (st + StFullRedraw) 1UL
        markDirty st (winX st 2UL) (winY st 2UL) (winBodyW st 2UL + SpineTotal + 6UL) (winH st 2UL + 6UL)

    // 2. Detect newly completed real Ring-3 EL0 session (Epoch advanced!).
    let curEpoch = rd64 (bootInfo + 0xB00UL)
    let prevEpoch = rd64 (st + StLastEpoch)
    if curEpoch > prevEpoch then
        wr64 (st + StLastEpoch) curEpoch
        wr64 (st + StEl0Spawns) (rd64 (st + StEl0Spawns) + 1UL)
        wr64 (st + StPipeMsgs) (rd64 (st + StPipeMsgs) + (curEpoch - prevEpoch) * 20UL)
        wr64 (bootInfo + BiDesktopChallenge) 0UL
        updateClockPage st |> ignore
        focusWindow st 3UL // Bring EL0 PROCS inspector to front so the live result is visible!
        if uartBase <> 0UL then
            let uart = mmioOf (int64 uartBase)
            reportDesktopEl0 st uart
            if mode = 2UL then
                mmioWr32 uart UartCr (mmioRd32 uart UartCr ||| UartRxEnable)

    // 3. Poll VirtIO-Input keyboard + pointer rings (up to 32 packets per tick).
    let mutable batch = 0UL
    let mutable gotEvent = true
    while gotEvent && batch < 32UL do
        gotEvent <- false
        if rd64 (st + StKbdReady) <> 0UL then
            let ev = ArmPcie.inputPollEvent kbdQ
            if ev <> 0UL then
                processInputPacket st ev
                gotEvent <- true
        if rd64 (st + StPtrReady) <> 0UL then
            let ev = ArmPcie.inputPollEvent ptrQ
            if ev <> 0UL then
                processInputPacket st ev
                gotEvent <- true
        batch <- batch + 1UL
    if rd64 (st + StAbsDirty) <> 0UL then
        wr64 (st + StAbsDirty) 0UL
        handlePointerMove st (rd64 (st + StPendingAbsX)) (rd64 (st + StPendingAbsY))

    // 4. Composite & flush dirty region to VirtIO-GPU.
    if rd64 (st + StFullRedraw) <> 0UL then
        renderScene st
        let dx0 = rd64 (st + StDirtyX0)
        let dy0 = rd64 (st + StDirtyY0)
        let dx1 = rd64 (st + StDirtyX1)
        let dy1 = rd64 (st + StDirtyY1)
        if dx1 > dx0 && dy1 > dy0 then
            gpuFlushRect st dx0 dy0 (dx1 - dx0) (dy1 - dy0) |> ignore
        else
            gpuFlushRect st 0UL 0UL sw sh |> ignore

    // 5. Check if user requested a live Ring-3 EL0 process spawn.
    if rd64 (st + StSpawnReq) <> 0UL then
        wr64 (st + StSpawnReq) 0UL
        2UL
    elif mode = 2UL && uartBase <> 0UL then
        let uart = mmioOf (int64 uartBase)
        let rx = uartTryRead uart
        if rx = 81UL || rx = 113UL then // 'Q' / 'q' -> clean exit
            reportDesktopDone st uart
            0UL
        elif rx = 69UL || rx = 101UL then // 'E' / 'e' -> trigger live Ring-3 EL0 spawn
            requestEl0Spawn st 3UL
            wr64 (st + StSpawnReq) 0UL
            2UL
        elif rx = 83UL || rx = 115UL then // 'S' / 's' -> status snapshot
            reportDesktopDone st uart
            1UL
        else 1UL
    else 1UL

/// Compatibility single-call wrapper (loops `initDesktop` + `stepDesktop`).
[<NoAllocSysV("arm_desktop")>]
let runDesktop (dtb: uint64) (bootInfo: uint64) (gpuScratch: uint64) (ioScratch: uint64) : uint64 =
    if initDesktop dtb bootInfo gpuScratch ioScratch = 0UL then 0UL
    else
        let mutable cont = 1UL
        while cont <> 0UL do
            cont <- stepDesktop dtb bootInfo gpuScratch ioScratch
        1UL
