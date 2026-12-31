/// Boot splash on a virtio GPU, 2D commands only, polled. Shows one full frame, then updates a small
/// rectangle of it; the test host confirms each frame over the PL011.
///
/// Memory: the caller lends 6 MiB of physically contiguous, page-aligned, identity-mapped scratch.
///     +0      queue 0, one page
///     +4096   command (64 bytes), then its reply (408 bytes at most)
///     +8192   framebuffer, B8G8R8A8, stride = width * 4
/// The device keeps using it after `display` returns, on success and on failure, so the caller must
/// not reuse it before a device reset.
///
/// Freestanding: no heap, strings, globals or runtime support. With the MMU off, memory accesses
/// must be naturally aligned.
module ArmDisplay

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
let private FrameLimit = 0x5FE000UL // 6 MiB - FrameOffset

// virtio. Literal copies of the VirtioGpuWire replies: those are module values, which need a runtime.
[<Literal>]
let private GpuDevice = 16UL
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

// PL011.
[<Literal>]
let private DR = 0x00
[<Literal>]
let private FR = 0x18
[<Literal>]
let private CR = 0x30
[<Literal>]
let private Busy = 0x08
[<Literal>]
let private RxEmpty = 0x10
[<Literal>]
let private RxEnable = 0x200

// Splash geometry in pixels. The letters and the bar are one block, centered on the screen.
[<Literal>]
let private Cell = 12UL
[<Literal>]
let private LetterStep = 84UL       // 5 cells and a gap of 2
[<Literal>]
let private LettersWidth = 228UL    // 3 * 60 + 2 * 24
[<Literal>]
let private BlockHeight = 132UL     // letters 84, gap 36, bar 12
[<Literal>]
let private BarDrop = 120UL
[<Literal>]
let private BarWidth = 240UL
[<Literal>]
let private BarHeight = 12UL
[<Literal>]
let private BarStep = 80UL

// 0xAARRGGBB, which is B, G, R, A in memory.
[<Literal>]
let private Navy = 0xFF0A1433UL
[<Literal>]
let private Red = 0xFFE8433AUL
[<Literal>]
let private Green = 0xFF3CC46BUL
[<Literal>]
let private Blue = 0xFF4A90F5UL
[<Literal>]
let private BarTrack = 0xFF243156UL
[<Literal>]
let private BarFill = 0xFF7F8FC4UL
[<Literal>]
let private BarBright = 0xFFF2C14EUL

// 5x7 glyphs, top row first, leftmost pixel in the highest bit.
[<Literal>]
let private GlyphR = 0b11110_10001_10001_11110_10100_10010_10001UL
[<Literal>]
let private GlyphB = 0b11110_10001_10001_11110_10001_10001_11110UL
[<Literal>]
let private GlyphT = 0b11111_00100_00100_00100_00100_00100_00100UL

// ---- memory -----------------------------------------------------------------

let private read32 (at: uint64) (off: int<bytes>) : uint64 =
    uint64 (kRd32 (kptrOf (int64 at)) off) &&& 0xFFFFFFFFUL

let private read64 (at: uint64) (off: int<bytes>) : uint64 =
    uint64 (kRd64 (kptrOf (int64 at)) off)

let private write32 (at: uint64) (off: int<bytes>) (value: uint64) : unit =
    kWr32 (kptrOf (int64 at)) off (int value)

let private write64 (at: uint64) (off: int<bytes>) (value: uint64) : unit =
    kWr64 (kptrOf (int64 at)) off (int64 value)

let private dmaAddress (at: uint64) : uint64 =
    uint64 (dmaRaw (dmaOfKva (kptrOf (int64 at))))

/// `at` and `size` are multiples of 8.
let private clear (at: uint64) (size: uint64) : unit =
    let mutable off = 0UL
    while off < size do
        write64 (at + off) 0<bytes> 0UL
        off <- off + 8UL

// ---- drawing ----------------------------------------------------------------

let private fillRect (frame: uint64) (stride: uint64) (x: uint64) (y: uint64) (w: uint64) (h: uint64) (color: uint64) : unit =
    let mutable row = 0UL
    while row < h do
        let mutable at = frame + (y + row) * stride + x * 4UL
        let stop = at + w * 4UL
        while at < stop do
            write32 at 0<bytes> color
            at <- at + 4UL
        row <- row + 1UL

let private drawGlyph (frame: uint64) (stride: uint64) (x: uint64) (y: uint64) (glyph: uint64) (color: uint64) : unit =
    let mutable bits = glyph
    let mutable row = 0UL
    while row < 7UL do
        let mutable column = 0UL
        while column < 5UL do
            if (bits &&& 0x400000000UL) <> 0UL then
                fillRect frame stride (x + column * Cell) (y + row * Cell) Cell Cell color
            bits <- bits <<< 1
            column <- column + 1UL
        row <- row + 1UL

let private blockTop (height: uint64) : uint64 = (height - BlockHeight) >>> 1
let private barLeft (width: uint64) : uint64 = (width - BarWidth) >>> 1
let private barTop (height: uint64) : uint64 = blockTop height + BarDrop

let private drawSplash (frame: uint64) (width: uint64) (height: uint64) : unit =
    let stride = width * 4UL
    let left = (width - LettersWidth) >>> 1
    let top = blockTop height
    fillRect frame stride 0UL 0UL width height Navy
    drawGlyph frame stride left top GlyphR Red
    drawGlyph frame stride (left + LetterStep) top GlyphB Green
    drawGlyph frame stride (left + 2UL * LetterStep) top GlyphT Blue
    fillRect frame stride (barLeft width) (barTop height) BarWidth BarHeight BarTrack
    fillRect frame stride (barLeft width) (barTop height) BarStep BarHeight BarFill

// ---- GPU commands -------------------------------------------------------------
// Each command clears the command slot, writes its fields after the 24-byte header, and executes.

let private newCommand (scratch: uint64) : uint64 =
    let command = scratch + CommandOffset
    clear command CommandSize
    command

let private writeRect (command: uint64) (x: uint64) (y: uint64) (w: uint64) (h: uint64) : unit =
    write32 command 24<bytes> x
    write32 command 28<bytes> y
    write32 command 32<bytes> w
    write32 command 36<bytes> h

/// A fenced command must have its fence echoed; `fence` is 0UL for the others.
let private replyValid (reply: uint64) (replyType: uint64) (fence: uint64) : bool =
    read32 reply 0<bytes> = replyType
    && (if fence = 0UL then (read32 reply 4<bytes> &&& 1UL) = 0UL
        else
            (read32 reply 4<bytes> &&& 1UL) = 1UL
            && read64 reply 8<bytes> = fence
            && read32 reply 16<bytes> = 0UL)

/// Run the command in the command slot. `header` is a VirtioGpuWire header for context 0.
let private execute (dev: uint64) (scratch: uint64) (header: int) (fence: uint64) (replyType: uint64) (replySize: uint64) : bool =
    let command = scratch + CommandOffset
    let reply = scratch + ReplyOffset
    clear reply replySize
    write32 command 0<bytes> (uint64 (VirtioGpuWire.opcode header))
    write32 command 4<bytes> (uint64 (VirtioGpuWire.flags header))
    write64 command 8<bytes> fence
    // `desc` takes identity-mapped addresses, not DMA addresses.
    ArmVirtio.desc scratch 0UL command (uint64 (VirtioGpuWire.size header)) DescNext 1UL
    && ArmVirtio.desc scratch 1UL reply replySize DescWrite 0UL
    && ArmVirtio.submit dev 0UL scratch 0UL
    && ArmVirtio.waitUsed dev scratch 0UL replySize replySize = replySize
    && replyValid reply replyType fence

/// Mode of scanout 0 as width ||| (height <<< 16); 0UL if it is disabled, out of range or too large
/// for the framebuffer.
let private displayMode (dev: uint64) (scratch: uint64) : uint64 =
    clear (scratch + CommandOffset) CommandSize
    if not (execute dev scratch (VirtioGpuWire.header 0x100 24 0 0) 0UL ReplyDisplay DisplayReplySize) then 0UL
    else
        let reply = scratch + ReplyOffset
        let width = read32 reply 32<bytes>
        let height = read32 reply 36<bytes>
        if read32 reply 40<bytes> = 0UL then 0UL
        elif width < 400UL || width > 4096UL || height < 300UL || height > 4096UL then 0UL
        elif width * height * 4UL > FrameLimit then 0UL
        else width ||| (height <<< 16)

let private createResource (dev: uint64) (scratch: uint64) (width: uint64) (height: uint64) : bool =
    let command = newCommand scratch
    write32 command 24<bytes> ResourceId
    write32 command 28<bytes> 1UL // B8G8R8A8_UNORM
    write32 command 32<bytes> width
    write32 command 36<bytes> height
    execute dev scratch (VirtioGpuWire.header 0x101 40 0 0) 0UL ReplyOk ReplySize

let private attachFrame (dev: uint64) (scratch: uint64) (size: uint64) : bool =
    let command = newCommand scratch
    write32 command 24<bytes> ResourceId
    write32 command 28<bytes> 1UL // one memory entry
    write64 command 32<bytes> (dmaAddress (scratch + FrameOffset))
    write32 command 40<bytes> size
    execute dev scratch (VirtioGpuWire.header 0x106 48 0 0) 0UL ReplyOk ReplySize

/// Copy a rectangle from the framebuffer to the resource. The fence makes the reply wait for it.
let private transfer (dev: uint64) (scratch: uint64) (width: uint64) (x: uint64) (y: uint64) (w: uint64) (h: uint64) (fence: uint64) : bool =
    let command = newCommand scratch
    writeRect command x y w h
    write64 command 40<bytes> ((y * width + x) * 4UL)
    write32 command 48<bytes> ResourceId
    execute dev scratch (VirtioGpuWire.header 0x105 56 1 0) fence ReplyOk ReplySize

let private setScanout (dev: uint64) (scratch: uint64) (width: uint64) (height: uint64) : bool =
    let command = newCommand scratch
    writeRect command 0UL 0UL width height
    write32 command 40<bytes> 0UL // scanout
    write32 command 44<bytes> ResourceId
    execute dev scratch (VirtioGpuWire.header 0x103 48 0 0) 0UL ReplyOk ReplySize

let private flush (dev: uint64) (scratch: uint64) (x: uint64) (y: uint64) (w: uint64) (h: uint64) : bool =
    let command = newCommand scratch
    writeRect command x y w h
    write32 command 40<bytes> ResourceId
    execute dev scratch (VirtioGpuWire.header 0x104 48 0 0) 0UL ReplyOk ReplySize

// ---- handshake ------------------------------------------------------------------

/// Poll for `ack`, skipping other bytes and bytes received with an error (DR bits 8 to 11). The host
/// needs longer to check a frame than ArmVirt.waitClear waits.
let private waitAck (uart: MmioBase) (ack: byte) : bool =
    let mutable polls = 20000000
    let mutable found = false
    while not found && polls > 0 do
        if (mmioRd32 uart FR &&& RxEmpty) = 0 then
            found <- (mmioRd32 uart DR &&& 0xFFF) = int ack
        polls <- polls - 1
    found

/// Send "GPU", the digit and a newline, then wait for the digit. The receiver is on only meanwhile.
let private handshake (uart: MmioBase) (digit: byte) : bool =
    if not (ArmVirt.waitClear uart Busy) then false
    else
        let control = mmioRd32 uart CR
        mmioWr32 uart CR (control ||| RxEnable)
        let ok =
            ArmVirt.put uart 'G'B
            && ArmVirt.put uart 'P'B
            && ArmVirt.put uart 'U'B
            && ArmVirt.put uart digit
            && ArmVirt.put uart '\n'B
            && waitAck uart digit
        mmioWr32 uart CR control
        ok

// ---- frames ---------------------------------------------------------------------

let private firstFrame (dev: uint64) (scratch: uint64) (width: uint64) (height: uint64) : bool =
    drawSplash (scratch + FrameOffset) width height
    createResource dev scratch width height
    && attachFrame dev scratch (width * height * 4UL)
    && transfer dev scratch width 0UL 0UL width height 1UL
    && setScanout dev scratch width height
    && flush dev scratch 0UL 0UL width height

/// Brighten the middle third of the bar and update only that rectangle.
let private secondFrame (dev: uint64) (scratch: uint64) (width: uint64) (height: uint64) : bool =
    let x = barLeft width + BarStep
    let y = barTop height
    fillRect (scratch + FrameOffset) (width * 4UL) x y BarStep BarHeight BarBright
    transfer dev scratch width x y BarStep BarHeight 2UL
    && flush dev scratch x y BarStep BarHeight

/// Start the negotiated device and show both frames. The mode, or 0UL on any failure.
let private run (dev: uint64) (scratch: uint64) (uart: MmioBase) : uint64 =
    let scanouts = ArmVirtio.config32 dev 8UL
    if scanouts = 0UL || scanouts > 16UL then 0UL
    elif not (ArmVirtio.setup dev 0UL scratch && ArmVirtio.start dev) then 0UL
    else
        let mode = displayMode dev scratch
        let width = mode &&& 0xFFFFUL
        let height = mode >>> 16
        if mode <> 0UL
           && firstFrame dev scratch width height
           && handshake uart '1'B
           && secondFrame dev scratch width height
           && handshake uart '2'B
        then mode
        else 0UL

/// Width ||| (height <<< 16) of the display, or 0UL on any failure. The caller has set up the PL011
/// for transmission.
[<NoAllocSysV("arm_display")>]
let display (dtb: uint64) (scratch: uint64) : uint64 =
    let uartBase = ArmPlatform.uartBase dtb DtbLimit
    if uartBase = 0UL || scratch = 0UL || (scratch &&& (PageSize - 1UL)) <> 0UL then 0UL
    else
        let dev = ArmVirtio.find dtb DtbLimit GpuDevice
        // `negotiate` marks the device failed itself; later errors are marked here.
        if dev = 0UL || not (ArmVirtio.negotiate dev 0UL) then 0UL
        else
            let mode = run dev scratch (mmioOf (int64 uartBase))
            if mode = 0UL then ArmVirtio.fail dev
            mode
