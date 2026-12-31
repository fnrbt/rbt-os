module DesktopArt

// Offline art behind the showcase wallpapers.
//
// The sources are immutable frozen grants held per process. They stay outside
// the managed heap and are read through a small scratch buffer, so a caller
// pays only for the output raster, which PrismSurface caches. A process without
// a grant gets a plain matte.

open Rbt.Renderer

/// Art indices: 0 prism, 1 sumi, 2 solstice.
let count = 3

[<Literal>]
let private SourceWidth = 1280
[<Literal>]
let private SourceHeight = 800
[<Literal>]
let private RowBytes = 5120

/// Exact asset size: 1280x800 rows of B, G, R, 255 with no header.
let sourceBytes = 4096000

/// The asset name, below opt/fsc/ in fw_cfg and firmware/ on the ESP.
let fileName (art: int) : string =
    match art with
    | 1 -> "sumi.rbta"
    | 2 -> "solstice.rbta"
    | _ -> "prism.rbta"

// Only the numbers can reach a child's heap, never the authority: a process
// which holds no reference of its own fails the length check in `valid`.
[<PerProc>]
let mutable private held : FrozenBuf[] = [||]

/// The caller holds this grant, and it has the one accepted size.
let valid (source: FrozenBuf) : bool =
    source <> noFrozenBuf && bufFrozenLength source = sourceBytes

// ---- grant sets, for a parent wiring a child ----------------------------------

/// Offer the caller's art to a child being wired. Art is optional, so a grant
/// which cannot be shared leaves its slot empty instead of failing the spawn.
/// Pass the result to the child, which calls `take`.
let share (sources: FrozenBuf[]) (child: ProcIdentity) : FrozenBuf[] =
    Array.init count (fun art ->
        if art < sources.Length && valid sources.[art] && bufFrozenShare sources.[art] child then sources.[art]
        else noFrozenBuf)

/// Cancel shares which an aborted child has not taken. Harmless if there are none.
let reclaim (sources: FrozenBuf[]) (child: ProcIdentity) : unit =
    for i = 0 to sources.Length - 1 do bufFrozenReclaim sources.[i] child

/// Drop the caller's own references to a set.
let releaseAll (sources: FrozenBuf[]) : unit =
    for i = 0 to sources.Length - 1 do bufFrozenRelease sources.[i]

// ---- art held by this process ---------------------------------------------------

/// Release everything this process holds. Later wallpapers are mattes.
let release () : unit =
    let old = held
    held <- [||]
    releaseAll old

/// In the child: accept the offered grants and hold the valid ones.
let take (offered: FrozenBuf[]) : unit =
    release ()
    held <-
        Array.init count (fun art ->
            if art >= offered.Length || offered.[art] = noFrozenBuf || not (bufFrozenTake offered.[art]) then noFrozenBuf
            elif valid offered.[art] then offered.[art]
            else
                bufFrozenRelease offered.[art]
                noFrozenBuf)

let has (art: int) : bool = art >= 0 && art < held.Length && valid held.[art]

/// Hold a reference the caller already owns, which is consumed either way.
let adopt (art: int) (source: FrozenBuf) : bool =
    if art < 0 || art >= count || not (valid source) then
        bufFrozenRelease source
        false
    else
        if held.Length <> count then
            release ()
            held <- Array.create count noFrozenBuf
        let old = held.[art]
        held.[art] <- source
        bufFrozenRelease old
        true

/// The held set, borrowed: to `share` with a nested desktop, not to release.
let grants () : FrozenBuf[] = Array.init held.Length (fun i -> held.[i])

// ---- raster ---------------------------------------------------------------------

let private matte (art: int) : Color =
    match art with
    | 1 -> Color.rgb 32uy 34uy 37uy     // graphite
    | 2 -> Color.rgb 122uy 84uy 36uy    // warm ochre
    | _ -> Color.rgb 13uy 22uy 42uy     // dark ink blue

/// The usual output: two rows per copy, one load and one store per pixel.
let private copyExact (source: FrozenBuf) (scratch: KPtr) (px: uint32[]) : bool =
    let mutable ok = true
    let mutable row = 0
    while ok && row < SourceHeight do
        if bufFrozenCopyOut source (row * RowBytes * 1<bytes>) scratch (2 * RowBytes * 1<bytes>) then
            let first = row * SourceWidth
            for i = 0 to 2 * SourceWidth - 1 do
                px.[first + i] <- uint32 (kRd32 scratch (i * 4<bytes>)) ||| 0xFF000000u
            row <- row + 2
        else ok <- false
    ok

/// Centred cover with bilinear filtering. Positions are 16.16 fixed point and
/// weights 8 bits. Both axes use one step, so the aspect ratio is preserved.
let private copyCover (source: FrozenBuf) (scratch: KPtr) (px: uint32[]) (w: int) (h: int) : bool =
    let step = min ((SourceWidth <<< 16) / w) ((SourceHeight <<< 16) / h)
    // Centre the crop, then sample at pixel centres.
    let left = ((SourceWidth <<< 16) - w * step) / 2 + step / 2 - 32768
    let top = ((SourceHeight <<< 16) - h * step) / 2 + step / 2 - 32768
    let lastX = (SourceWidth - 1) <<< 16
    let lastY = (SourceHeight - 1) <<< 16
    let mutable upper = scratch
    let mutable lower = kAdd scratch (RowBytes * 1<bytes>)
    let mutable upperRow = -1
    let mutable lowerRow = -1
    let mutable ok = true
    let mutable sy = top
    let mutable row = 0
    while ok && row < h do
        let y = if sy < 0 then 0 elif sy > lastY then lastY else sy
        let y0 = y >>> 16
        let y1 = if y0 < SourceHeight - 1 then y0 + 1 else y0
        // The next row down usually starts at the row just used below.
        if y0 <> upperRow && y0 = lowerRow then
            let p = upper
            upper <- lower
            lower <- p
            lowerRow <- upperRow
            upperRow <- y0
        if y0 <> upperRow then
            ok <- bufFrozenCopyOut source (y0 * RowBytes * 1<bytes>) upper (RowBytes * 1<bytes>)
            upperRow <- y0
        if ok && y1 <> lowerRow then
            ok <- bufFrozenCopyOut source (y1 * RowBytes * 1<bytes>) lower (RowBytes * 1<bytes>)
            lowerRow <- y1
        if ok then
            let fy = uint32 ((y >>> 8) &&& 255)
            let gy = 256u - fy
            let first = row * w
            let mutable sx = left
            for col = 0 to w - 1 do
                let x = if sx < 0 then 0 elif sx > lastX then lastX else sx
                let o0 = (x >>> 16) * 4
                let o1 = if o0 < RowBytes - 4 then o0 + 4 else o0
                let fx = uint32 ((x >>> 8) &&& 255)
                let gx = 256u - fx
                let a = uint32 (kRd32 upper (o0 * 1<bytes>))
                let b = uint32 (kRd32 upper (o1 * 1<bytes>))
                let c = uint32 (kRd32 lower (o0 * 1<bytes>))
                let d = uint32 (kRd32 lower (o1 * 1<bytes>))
                // Red and blue share a word: 255 * 256 leaves each lane intact.
                let rbTop = (((a &&& 0x00FF00FFu) * gx + (b &&& 0x00FF00FFu) * fx) >>> 8) &&& 0x00FF00FFu
                let rbLow = (((c &&& 0x00FF00FFu) * gx + (d &&& 0x00FF00FFu) * fx) >>> 8) &&& 0x00FF00FFu
                let gTop = (((a &&& 0x0000FF00u) * gx + (b &&& 0x0000FF00u) * fx) >>> 8) &&& 0x0000FF00u
                let gLow = (((c &&& 0x0000FF00u) * gx + (d &&& 0x0000FF00u) * fx) >>> 8) &&& 0x0000FF00u
                let rb = ((rbTop * gy + rbLow * fy) >>> 8) &&& 0x00FF00FFu
                let g = ((gTop * gy + gLow * fy) >>> 8) &&& 0x0000FF00u
                px.[first + col] <- 0xFF000000u ||| rb ||| g
                sx <- sx + step
        sy <- sy + step
        row <- row + 1
    ok

/// Copy one rendered row from an off-heap staging pointer into an arbitrary
/// (contiguous or scatter-gather) destination buf at byte offset `dstOff`.
let private copyRowToBuf (dstBuf: int) (dstOff: int) (srcRow: KPtr) (rowBytes: int) : bool =
    let mutable done_ = 0
    let mutable ok = true
    while ok && done_ < rowBytes do
        let sp = bufSpan dstBuf (dstOff + done_)
        let take = min (rowBytes - done_) sp
        let dst = bufAtPtr dstBuf (dstOff + done_) take
        if take <= 0 || kIsNull dst then ok <- false
        else
            kCopy dst (kAdd srcRow (done_ * 1<bytes>)) (take * 1<bytes>)
            done_ <- done_ + take
    ok

/// Render the art directly into an off-heap FrozenBuf with zero managed pixel
/// array allocations (works up to 5K 5120x2880 via scatter-gather bufs).
let wallpaperOffHeap (art: int) (width: int) (height: int) : Composit.Shell.PrismSurface.OffHeapBackdrop =
    let art = if art < 0 || art >= count then 0 else art
    let w = max 1 width
    let h = max 1 height
    let fill = Composit.Shell.PrismSurface.mattePixel art
    let fallback : Composit.Shell.PrismSurface.OffHeapBackdrop =
        { Buf = noFrozenBuf; Width = w; Height = h; Stride = w * 4; FillColor = fill }
    if not (has art) then fallback
    else
        let rowBytes = w * 4
        let totalBytes = rowBytes * h
        let outBuf = bufAllocPrivate (totalBytes * 1<bytes>)
        let scratch = bufAllocPrivate (2 * RowBytes * 1<bytes>)
        let rowStage = bufAllocPrivate (rowBytes * 1<bytes>)
        let p = if scratch <> 0 then bufAddrPtr scratch else kptrNull
        let rowP = if rowStage <> 0 then bufAddrPtr rowStage else kptrNull
        let mutable ok = outBuf <> 0 && not (kIsNull p) && not (kIsNull rowP)
        if ok then
            let source = held.[art]
            if w = SourceWidth && h = SourceHeight then
                let mutable row = 0
                while ok && row < SourceHeight do
                    if bufFrozenCopyOut source (row * RowBytes * 1<bytes>) p (RowBytes * 1<bytes>) then
                        for col = 0 to SourceWidth - 1 do
                            let px = uint32 (kRd32 p (col * 4<bytes>)) ||| 0xFF000000u
                            kWr32 rowP (col * 4<bytes>) (int px)
                        ok <- copyRowToBuf outBuf (row * rowBytes) rowP rowBytes
                        row <- row + 1
                    else ok <- false
            else
                let step = min ((SourceWidth <<< 16) / w) ((SourceHeight <<< 16) / h)
                let left = ((SourceWidth <<< 16) - w * step) / 2 + step / 2 - 32768
                let top = ((SourceHeight <<< 16) - h * step) / 2 + step / 2 - 32768
                let lastX = (SourceWidth - 1) <<< 16
                let lastY = (SourceHeight - 1) <<< 16
                let mutable upper = p
                let mutable lower = kAdd p (RowBytes * 1<bytes>)
                let mutable upperRow = -1
                let mutable lowerRow = -1
                let mutable sy = top
                let mutable row = 0
                while ok && row < h do
                    let y = if sy < 0 then 0 elif sy > lastY then lastY else sy
                    let y0 = y >>> 16
                    let y1 = if y0 < SourceHeight - 1 then y0 + 1 else y0
                    if y0 <> upperRow && y0 = lowerRow then
                        let swap = upper
                        upper <- lower
                        lower <- swap
                        lowerRow <- upperRow
                        upperRow <- y0
                    if y0 <> upperRow then
                        ok <- bufFrozenCopyOut source (y0 * RowBytes * 1<bytes>) upper (RowBytes * 1<bytes>)
                        upperRow <- y0
                    if ok && y1 <> lowerRow then
                        ok <- bufFrozenCopyOut source (y1 * RowBytes * 1<bytes>) lower (RowBytes * 1<bytes>)
                        lowerRow <- y1
                    if ok then
                        let fy = uint32 ((y >>> 8) &&& 255)
                        let gy = 256u - fy
                        let mutable sx = left
                        for col = 0 to w - 1 do
                            let x = if sx < 0 then 0 elif sx > lastX then lastX else sx
                            let o0 = (x >>> 16) * 4
                            let o1 = if o0 < RowBytes - 4 then o0 + 4 else o0
                            let fx = uint32 ((x >>> 8) &&& 255)
                            let gx = 256u - fx
                            let a = uint32 (kRd32 upper (o0 * 1<bytes>))
                            let b = uint32 (kRd32 upper (o1 * 1<bytes>))
                            let c = uint32 (kRd32 lower (o0 * 1<bytes>))
                            let d = uint32 (kRd32 lower (o1 * 1<bytes>))
                            let rbTop = (((a &&& 0x00FF00FFu) * gx + (b &&& 0x00FF00FFu) * fx) >>> 8) &&& 0x00FF00FFu
                            let rbLow = (((c &&& 0x00FF00FFu) * gx + (d &&& 0x00FF00FFu) * fx) >>> 8) &&& 0x00FF00FFu
                            let gTop = (((a &&& 0x0000FF00u) * gx + (b &&& 0x0000FF00u) * fx) >>> 8) &&& 0x0000FF00u
                            let gLow = (((c &&& 0x0000FF00u) * gx + (d &&& 0x0000FF00u) * fx) >>> 8) &&& 0x0000FF00u
                            let rb = ((rbTop * gy + rbLow * fy) >>> 8) &&& 0x00FF00FFu
                            let g = ((gTop * gy + gLow * fy) >>> 8) &&& 0x0000FF00u
                            kWr32 rowP (col * 4<bytes>) (int (0xFF000000u ||| rb ||| g))
                            sx <- sx + step
                        ok <- copyRowToBuf outBuf (row * rowBytes) rowP rowBytes
                    sy <- sy + step
                    row <- row + 1
        if scratch <> 0 then bufRelease scratch
        if rowStage <> 0 then bufRelease rowStage
        if not ok then
            if outBuf <> 0 then bufRelease outBuf
            fallback
        else
            let frozen = bufFreeze outBuf
            if frozen = noFrozenBuf then
                bufRelease outBuf
                fallback
            else
                { Buf = frozen; Width = w; Height = h; Stride = rowBytes; FillColor = fill }

/// An opaque raster of the art, or its matte when this process has no usable grant.
let wallpaper (art: int) (width: int) (height: int) : Framebuffer =
    let art = if art < 0 || art >= count then 0 else art
    let w = max 1 width
    let h = max 1 height
    let frame = Framebuffer.create w h (matte art)
    if has art then
        let px = frame.Px
        let background = px.[0]
        // A private buffer rather than raw pages, so an exit reclaims it.
        let scratch = bufAllocPrivate (2 * RowBytes * 1<bytes>)
        let p = if scratch <> 0 then bufAddrPtr scratch else kptrNull
        let ok =
            if kIsNull p then false
            elif w = SourceWidth && h = SourceHeight then copyExact held.[art] p px
            else copyCover held.[art] p px w h
        if scratch <> 0 then bufRelease scratch
        // Never show part of an image.
        if not ok then
            for i = 0 to px.Length - 1 do px.[i] <- background
    frame
