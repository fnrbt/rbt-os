/// The image source: a deterministic, content-checkable test pattern.
///
/// Layout (W x H, any size >= 64x32, even W):
///   * rows 0..15 and H-16..H-1: the frame counter.  16 cells across, cell i
///     (MSB first) is bit i of (seq & 0xffff); rows 0-7 carry the bits,
///     rows 8-15 their complement (Y 235 = 1, Y 16 = 0, chroma 128), the
///     bottom band repeats both.  A frame whose top and bottom counters
///     differ is torn; a gap in the sequence is a dropped frame; a repeat
///     is a duplicate.  Cells are >= 4 px wide and 8 rows tall, so they
///     survive JPEG at any quality the camera uses.
///   * rows 16..31: a horizontal luma ramp with a chroma sweep (static);
///   * the rest: 8 vertical colour bars (75 % SMPTE-like order) with a
///     16x16 grey square moving one cell per frame along a row in the
///     middle (a visual cue; the oracle checks the whole frame).
/// The same function regenerates frame N bit-exactly in the oracle
/// (harness/uvc_pattern.py implements the same rules).
///
/// Mono (IR) frames use the luma plane only.
namespace FakeUsb

module Pattern =
    let bandRows = 16

    /// BT.601 limited-range Y, Cb, Cr of the 8 bars.
    let bars =
        [| (180, 128, 128)   // white 75 %
           (162, 44, 142)    // yellow
           (131, 156, 44)    // cyan
           (112, 72, 58)     // green
           (84, 184, 198)    // magenta
           (65, 100, 212)    // red
           (35, 212, 114)    // blue
           (16, 128, 128) |] // black

    let cellBit (seq: int) (cell: int) = (seq >>> (15 - cell)) &&& 1

    /// Pixel (Y, Cb, Cr) at (x, y) of frame `seq`.
    let pixel (w: int) (h: int) (seq: int) (x: int) (y: int) : struct (int * int * int) =
        let band =
            if y < bandRows then Some y
            elif y >= h - bandRows then Some (y - (h - bandRows))
            else None
        match band with
        | Some by ->
            let cell = min 15 (x * 16 / w)
            let b = cellBit seq cell
            let b = if by >= 8 then 1 - b else b
            struct ((if b = 1 then 235 else 16), 128, 128)
        | None when y < 2 * bandRows ->
            // luma ramp + chroma sweep: exercises JPEG AC coefficients
            struct (16 + x * 219 / max 1 (w - 1), 128 + (x * 64 / w) - 32, 128 - (x * 64 / w) + 32)
        | None ->
            let midY = h / 2 - 8
            let cells = max 1 (w / 16)
            let sx = (seq % cells) * 16
            if y >= midY && y < midY + 16 && x >= sx && x < sx + 16 then struct (128, 128, 128)
            else
                let (yy, cb, cr) = bars.[min 7 (x * 8 / w)]
                struct (yy, cb, cr)

    /// Fill a YUYV (4:2:2, Y0 U Y1 V) frame.  Chroma of a pair is taken from
    /// its left pixel (all pattern edges are on even x for even W multiples
    /// of 16; otherwise the left pixel wins, as a camera's subsampler would).
    let fillYuyv (w: int) (h: int) (seq: int) (buf: byte[]) =
        let stride = w * 2
        for y in 0 .. h - 1 do
            let row = y * stride
            let mutable x = 0
            while x < w do
                let struct (y0, cb, cr) = pixel w h seq x y
                let struct (y1, _, _) = pixel w h seq (x + 1) y
                buf.[row + x * 2] <- byte y0
                buf.[row + x * 2 + 1] <- byte cb
                buf.[row + x * 2 + 2] <- byte y1
                buf.[row + x * 2 + 3] <- byte cr
                x <- x + 2

    /// Only rows that differ between frames: the counter bands and the
    /// moving square's rows.  Used to update a frame buffer in place.
    let dynamicRows (h: int) =
        [| yield! [| 0 .. bandRows - 1 |]
           yield! [| h / 2 - 8 .. h / 2 + 7 |]
           yield! [| h - bandRows .. h - 1 |] |]

    let updateYuyv (w: int) (h: int) (seq: int) (buf: byte[]) =
        let stride = w * 2
        for y in dynamicRows h do
            if y >= 0 && y < h then
                let row = y * stride
                let mutable x = 0
                while x < w do
                    let struct (y0, cb, cr) = pixel w h seq x y
                    let struct (y1, _, _) = pixel w h seq (x + 1) y
                    buf.[row + x * 2] <- byte y0
                    buf.[row + x * 2 + 1] <- byte cb
                    buf.[row + x * 2 + 2] <- byte y1
                    buf.[row + x * 2 + 3] <- byte cr
                    x <- x + 2

    /// 8-bit luma only (GREY / Y8), e.g. the IR sensor.
    let fillGrey (w: int) (h: int) (seq: int) (buf: byte[]) =
        for y in 0 .. h - 1 do
            for x in 0 .. w - 1 do
                let struct (yy, _, _) = pixel w h seq x y
                buf.[y * w + x] <- byte yy

    /// Decode the counter of a luma plane (for tests / the OS-side verdict).
    /// Returns (top, bottom) or -1 where a cell pair is inconsistent.
    let readCounter (w: int) (h: int) (luma: int -> int -> int) =
        let read (y0: int) =
            let mutable v = 0
            let mutable ok = true
            for cell in 0 .. 15 do
                let cx = (cell * w + w / 2) / 16
                let b = if luma cx (y0 + 3) >= 128 then 1 else 0
                let nb = if luma cx (y0 + 11) >= 128 then 1 else 0
                if b = nb then ok <- false
                v <- (v <<< 1) ||| b
            if ok then v else -1
        (read 0, read (h - bandRows))
