/// Rendering authority for one output. A surface target owns only the local
/// back buffer. Scanout, command submission and readback require a device.
module Drawing

type private Device = {
    Desktop: CompositImage.Instance
    Renderer: GtSurfacePort option
    Accelerate: bool
    Scratch: KPtr
    mutable Commands: KPtr
    mutable Atlas: int
    mutable AtlasUsed: int
    mutable Software: KPtr
}

type Target = private | Screen of Device | Surface of pixels: KPtr * stride: int

let surface pixels width = Surface (pixels, width * 4)
let scanout desktop renderer accelerate scratch =
    Screen { Desktop = desktop; Renderer = renderer; Accelerate = accelerate; Scratch = scratch
             Commands = kptrNull; Atlas = 0; AtlasUsed = 0; Software = kptrNull }

let close target =
    match target with
    | Screen d when d.Atlas <> 0 -> bufRelease d.Atlas
    | _ -> ()

let private destination target =
    match target with
    | Surface (pixels, pitch) -> struct (pixels, pitch)
    | Screen d -> struct ((if kIsNull d.Software then gpuFbK () else d.Software), gpuFbStride)

let overlay target blit x0 y0 x1 y1 =
    let struct (pixels, pitch) = destination target
    blit (int64 pixels) pitch x0 y0 x1 y1

let private mark target x0 y0 x1 y1 =
    match target with
    | Screen d when kIsNull d.Software -> gpuDirtyUnion x0 y0 x1 y1
    | _ -> ()

let private yieldRow target row =
    match target with
    | Screen _ -> gpuYieldPoint ()
    | Surface _ -> if row &&& 63 = 63 then procCheckpoint () |> ignore

let alpha target =
    match target with
    | Screen d when not (kIsNull d.Commands) -> gpuRcsReady ()
    | _ -> true

let fill target x y w h color =
    match target with
    | Screen d when not (kIsNull d.Commands) -> gtcFrameFill d.Commands x y w h (color &&& 0xFFFFFF)
    | Screen d when kIsNull d.Software -> gpuFillRect x y w h color |> ignore
    | _ ->
        let struct (pixels, stride) = destination target
        for row = y to y + h - 1 do
            gpuFillSpanK (kAdd pixels ((row * stride + x * 4) * 1<bytes>)) w color
            yieldRow target row

// Managed raster tiles cannot be pinned for DMA. Pack just their damaged
// texels into one grant, reused only after the frame completion. Client
// pixels are sampled in place, including scatter-backed surfaces.
let blend target bx0 by0 bx1 by1 x y (pixels: Rbt.Renderer.Types.Framebuffer) =
    match target with
    | Screen state when not (kIsNull state.Commands) ->
        let x0 = max bx0 x
        let y0 = max by0 y
        let w = min bx1 (x + pixels.W) - x0
        let h = min by1 (y + pixels.H) - y0
        if w > 0 && h > 0 && gtcFrameFits state.Commands 1 then
            if state.Atlas = 0 then
                let atlas = bufAllocFrameTry (min 4194304 (max 1048576 (gpuFbWidth * gpuFbHeight)))
                if atlas <> 0 then
                    if bufIsContig atlas = 1 then state.Atlas <- atlas else bufRelease atlas
            let offset = state.AtlasUsed
            let size = w * h * 4
            if state.Atlas = 0 || size > bufCap state.Atlas - offset then gtcFrameInvalid state.Commands
            else
                let dst = kAdd (bufAddrPtr state.Atlas) (offset * 1<bytes>)
                for row = 0 to h - 1 do
                    let start = (row + y0 - y) * pixels.W + x0 - x
                    let out = kAdd dst (row * w * 4<bytes>)
                    for col = 0 to w - 1 do
                        kWr32 out (col * 4<bytes>) (int pixels.Px.[start + col])
                state.AtlasUsed <- (offset + size + 63) &&& ~~~63
                gtcFrameBlend state.Commands state.Atlas (4 * w) offset x0 y0 w h
    | _ ->
        let struct (pixelsOut, stride) = destination target
        Overlay.blit (int64 pixelsOut) stride bx0 by0 bx1 by1 x y pixels


let private scatter target b stride x y ix0 iy0 ix1 iy1 =
    let struct (fb, pitch) = destination target
    let mutable row = iy0
    while row < iy1 do
        let mutable col = ix0
        while col < ix1 do
            let off = (row - y) * stride + (col - x) * 4
            let n = gpuMin (ix1 - col) (bufSpan b off / 4)
            let src = bufAtK (bufH b) off (n * 4)
            let dst = kAdd fb ((row * pitch + col * 4) * 1<bytes>)
            gpuCopySpanK dst src n
            col <- col + n
        yieldRow target row
        row <- row + 1
    mark target ix0 iy0 ix1 iy1

/// Copy checked pixels which start `source` bytes into a frozen buffer.
/// Used for both rare repairs and off-heap showcase wallpapers (zero managed heap).
let copyFrozen target backing source stride x y ix0 iy0 ix1 iy1 =
    match target with
    | Screen state when not (kIsNull state.Commands) ->
        let w = ix1 - ix0
        let h = iy1 - iy0
        if w > 0 && h > 0 && gtcFrameFits state.Commands 1 then
            if state.Atlas = 0 then
                let atlas = bufAllocFrameTry (min 4194304 (max 1048576 (gpuFbWidth * gpuFbHeight)))
                if atlas <> 0 then
                    if bufIsContig atlas = 1 then state.Atlas <- atlas else bufRelease atlas
            let offset = state.AtlasUsed
            let size = w * h * 4
            if state.Atlas = 0 || size > bufCap state.Atlas - offset then gtcFrameInvalid state.Commands
            else
                let dst = kAdd (bufAddrPtr state.Atlas) (offset * 1<bytes>)
                let mutable ok = true
                let mutable row = 0
                while ok && row < h do
                    let srcOff = source + (iy0 + row - y) * stride + (ix0 - x) * 4
                    ok <- bufFrozenCopyOut backing (srcOff * 1<bytes>) (kAdd dst (row * w * 4<bytes>)) (w * 4<bytes>)
                    row <- row + 1
                if ok then
                    state.AtlasUsed <- (offset + size + 63) &&& ~~~63
                    gtcFrameBlend state.Commands state.Atlas (4 * w) offset ix0 iy0 w h
                else gtcFrameInvalid state.Commands
        elif w > 0 && h > 0 then gtcFrameInvalid state.Commands
    | _ ->
        let struct (fb, pitch) = destination target
        for row = iy0 to iy1 - 1 do
            let off = source + (row - y) * stride + (ix0 - x) * 4
            let dst = kAdd fb ((row * pitch + ix0 * 4) * 1<bytes>)
            bufFrozenCopyOut backing (off * 1<bytes>) dst ((ix1 - ix0) * 4<bytes>) |> ignore
            yieldRow target row
        mark target ix0 iy0 ix1 iy1

// A GPU image capability, even a revoked one. Its page holds no pixels,
// although its capacity would satisfy the extent check of a small window.
// This only keeps it off the pixel paths; vgpuImageFits authorizes its use.
let isImage b = vgpuIsImage b

// DrawClient has validated this half-open rectangle against both the
// current damage and the retained image, including superseded sizes.
let copy target b raw stride x y ix0 iy0 ix1 iy1 =
    match target with
    // Callers draw a placeholder themselves. Never read a token as pixels.
    | _ when isImage b -> fill target ix0 iy0 (ix1 - ix0) (iy1 - iy0) 0
    | Screen d when b <> 0 && not (kIsNull d.Commands) ->
        gtcFrameCopy d.Commands b stride (ix0 - x) (iy0 - y) ix0 iy0 (ix1 - ix0) (iy1 - iy0)
    | _ when b <> 0 && bufChunks b > 1 -> scatter target b stride x y ix0 iy0 ix1 iy1
    | _ ->
        let pix = if b = 0 then raw else bufAddrK (bufH b)
        match target with
        | Screen d when kIsNull d.Software ->
            gpuBlitK pix (ix0 - x) (iy0 - y) ix0 iy0 (ix1 - ix0) (iy1 - iy0) stride |> ignore
        | _ ->
            let struct (pixels, pitch) = destination target
            let src = kAdd pix (((iy0 - y) * stride + (ix0 - x) * 4) * 1<bytes>)
            let dst = kAdd pixels ((iy0 * pitch + ix0 * 4) * 1<bytes>)
            kCopyRows dst (pitch * 1<bytes>) src (stride * 1<bytes>) ((ix1 - ix0) * 4<bytes>) (iy1 - iy0)

let private offload state =
    state.Accelerate && state.Renderer.IsSome && gpuBcsReady () && not (kIsNull gpuDirtyRegions)

let canQueue target =
    match target with
    | Screen d -> offload d
    | _ -> false


// A CPU subpass uses a private destination. It must not swap the global
// framebuffer or invalidate the submitted damage and the next frame's repair.
let private cpu state target regions paint =
    state.Software <- target
    for i = 0 to gpuRegionCount regions - 1 do
        let struct (x0, y0, x1, y1) = gpuRegionBox regions i
        paint x0 y0 x1 y1
    state.Software <- kptrNull

let private planScanout state facts = DrawClient.call state.Desktop DrawWire.Scanout facts 0

// An unsuccessful submission never published its commands. Repaint the
// canonical shadow before presenting it again, even after losing the GT.
let private restore state paint =
    match planScanout state 0 with
    | 0L -> ()
    | DrawWire.Repair ->
        paint 0 0 gpuFbWidth gpuFbHeight
        gpuMarkDirty 0 0 gpuFbWidth gpuFbHeight
    | _ -> failwith "invalid shadow repair"

let private submit state paint reserve =
    match state.Renderer with
    | Some gt when offload state ->
        if not (gpuBcsIdle ()) then 0
        else
            let boxes = kAdd state.Scratch gpuRegionBytes
            let damage = kAdd boxes gpuRegionBytes
            gpuRegionCopy damage gpuDirtyRegions
            let back = intelPresentPrepare ()
            if back < 0 then 0
            else
                let request = gtcFrameBegin gt
                let blend = gpuRcsReady ()
                let facts = DrawWire.CanQueue ||| (if blend then DrawWire.CanBlend else 0)
                match planScanout state facts with
                | DrawWire.Render when blend ->
                    gtcFrameRender request
                    state.AtlasUsed <- 0
                    state.Commands <- request
                    for i = 0 to gpuRegionCount damage - 1 do
                        let struct (x0, y0, x1, y1) = gpuRegionBox damage i
                        paint x0 y0 x1 y1
                    state.Commands <- kptrNull
                | DrawWire.Split when not blend ->
                    for i = 0 to gpuRegionCount damage - 1 do
                        let struct (x0, y0, x1, y1) = gpuRegionBox damage i
                        reserve boxes x0 y0 x1 y1
                        state.Commands <- request
                        DrawClient.opaque state.Desktop boxes x0 y0 x1 y1 paint
                        state.Commands <- kptrNull
                        if gpuRegionCount boxes <> 0 then cpu state (gtcFramePixels gt) boxes paint
                | _ -> failwith "invalid scanout pass"
                // A fragmented scene may exceed one command page. Keep
                // the snapshot current and offload its uploads; the next
                // frame can use shared sources again without a mode change.
                let full = not (gtcFrameFits request (gpuDirtyCount ()))
                let verify = gpuBcsVerify ()
                if full || verify then
                    let facts = (if full then DrawWire.PageFull else 0) ||| (if verify then DrawWire.Verify else 0)
                    let passes = DrawClient.call state.Desktop DrawWire.CompletePass facts 0
                    if passes &&& ~~~(DrawWire.Upload ||| DrawWire.Compare) <> 0L ||
                       (full && passes &&& DrawWire.Upload = 0L) ||
                       (not verify && passes &&& DrawWire.Compare <> 0L) then
                        failwith "invalid scanout completion"
                    if passes &&& DrawWire.Upload <> 0L then
                        cpu state (gtcFramePixels gt) damage paint
                        gtcFrameBegin gt |> ignore
                    if passes &&& DrawWire.Compare <> 0L then cpu state intelShadow gpuDirtyRegions paint
                if gpuBcsSubmit gt back request then 1
                else
                    restore state paint
                    intelPresentUpload back 0
                    intelPresentArm back
                    1
    | _ ->
        restore state paint
        gpuComposeFlushDirty state.Renderer

let present target paint reserve =
    match target with
    | Screen d -> submit d paint reserve
    | Surface _ -> 0

let capture target c paint =
    match target with
    | Surface _ -> ()
    | Screen d ->
        let scanout = { CapturePixels = gpuFbK (); CaptureStride = gpuFbStride * 1<bytes>
                        CaptureWidth = gpuFbWidth; CaptureHeight = gpuFbHeight }
        match DrawClient.call d.Desktop DrawWire.Readback 0 0 with
        | DrawWire.Snapshot when not (kIsNull d.Scratch) && not (kIsNull intelShadow) ->
            gpuCaptureTick c scanout (fun output w h frame buffer ->
                let region = kAdd d.Scratch gpuRegionBytes
                gpuRegionClear region
                gpuRegionAdd region 0 0 w h
                cpu d intelShadow region paint
                captureCopyScanout output w h frame buffer)
        | 0L -> gpuCaptureTick c scanout captureCopyScanout
        | _ -> failwith "invalid capture source"

/// Visible rectangles of GPU images over one desktop. The CPU scene has a
/// black placeholder beneath each; everything drawn later cuts into them.
module Slices =
    // Handle, source x/y, target x/y, width, height, whole image width/height.
    [<Literal>]
    let Fields = 9
    [<Literal>]
    let Capacity = 96
    let private deviceFields = 7

    // Overflow: a fragment was lost since the last clear. Later cuts can shrink
    // the count again, so the count does not show it.
    type Set = private { Items: int[]; Packed: int[]; mutable Count: int; mutable Overflow: bool }

    let create () =
        { Items = Array.zeroCreate (Capacity * Fields)
          Packed = Array.zeroCreate (Capacity * deviceFields); Count = 0; Overflow = false }
    let clear s =
        s.Count <- 0
        s.Overflow <- false
    let count s = s.Count
    let overflowed s = s.Overflow
    let items s = s.Items

    // An excess fragment keeps its placeholder. It must not be drawn over
    // whatever was meant to cover it.
    let add s handle sx sy dx dy w h imageW imageH =
        if w > 0 && h > 0 then
            if s.Count >= Capacity then s.Overflow <- true
            else
                let p = s.Count * Fields
                let items = s.Items
                items.[p] <- handle
                items.[p + 1] <- sx
                items.[p + 2] <- sy
                items.[p + 3] <- dx
                items.[p + 4] <- dy
                items.[p + 5] <- w
                items.[p + 6] <- h
                items.[p + 7] <- imageW
                items.[p + 8] <- imageH
                s.Count <- s.Count + 1

    let private hits s i l t r b =
        let p = i * Fields
        let x = s.Items.[p + 3]
        let y = s.Items.[p + 4]
        max l x < min r (x + s.Items.[p + 5]) && max t y < min b (y + s.Items.[p + 6])

    let private touches s l t r b =
        let mutable i = 0
        while i < s.Count && not (hits s i l t r b) do i <- i + 1
        i < s.Count

    let subtract s l t r b =
        if l < r && t < b then
            let items = s.Items
            let mutable i = 0
            while i < s.Count do
                if not (hits s i l t r b) then i <- i + 1
                else
                    let p = i * Fields
                    let handle = items.[p]
                    let x = items.[p + 3]
                    let y = items.[p + 4]
                    let sx = items.[p + 1] - x
                    let sy = items.[p + 2] - y
                    let right = x + items.[p + 5]
                    let bottom = y + items.[p + 6]
                    let imageW = items.[p + 7]
                    let imageH = items.[p + 8]
                    // Reuse the slot for the last slice and test it next. The
                    // appended pieces cannot hit, so each slice splits once.
                    s.Count <- s.Count - 1
                    if i <> s.Count then
                        let last = s.Count * Fields
                        for f = 0 to Fields - 1 do items.[p + f] <- items.[last + f]
                    let piece x0 y0 x1 y1 =
                        add s handle (sx + x0) (sy + y0) x0 y0 (x1 - x0) (y1 - y0) imageW imageH
                    let il = max l x
                    let it = max t y
                    let ir = min r right
                    let ib = min b bottom
                    piece x y right it
                    piece x ib right bottom
                    piece x it il ib
                    piece ir it right ib

    // Host images cannot be blended with CPU pixels without a readback. Give
    // a pixel to whichever side has at least half of it: frames and cursors
    // cut the image, while soft shadows leave it alone. Rows whose edges move
    // by up to two pixels share one cut, to bound the number of fragments.
    let private solid (pixels: Rbt.Renderer.Types.Framebuffer) i = pixels.Px.[i] >>> 24 >= 128u

    let occludeTile s bx by br bb x y (pixels: Rbt.Renderer.Types.Framebuffer) =
        let x0 = max bx x
        let y0 = max by y
        let x1 = min br (x + pixels.W)
        let y1 = min bb (y + pixels.H)
        if x0 < x1 && y0 < y1 && touches s x0 y0 x1 y1 then
            let mutable top = -1
            let mutable first = 0
            let mutable last = 0
            let mutable left = 0
            let mutable right = 0
            for row = y0 to y1 - 1 do
                let start = (row - y) * pixels.W - x
                let mutable l = x0
                while l < x1 && not (solid pixels (start + l)) do l <- l + 1
                let mutable r = x1
                while r > l && not (solid pixels (start + r - 1)) do r <- r - 1
                if top >= 0 && (l >= r || abs (l - first) > 2 || abs (r - last) > 2) then
                    subtract s left top right row
                    top <- -1
                if l < r then
                    if top < 0 then
                        top <- row
                        first <- l
                        last <- r
                        left <- l
                        right <- r
                    else
                        left <- min left l
                        right <- max right r
            if top >= 0 then subtract s left top right y1

    /// The device form: seven words per slice, without the image extents.
    let pack s =
        for i = 0 to s.Count - 1 do
            for f = 0 to deviceFields - 1 do
                s.Packed.[i * deviceFields + f] <- s.Items.[i * Fields + f]
        s.Packed

    // A shell overlay is an opaque callback which may span the whole screen
    // but paint only a bar and a menu. Draw it over black and over white: a
    // pixel that ends up the same is covered. Reuse the answer until it changes.
    let private rects = 64
    let private bandRows = 16
    let private stepRows = 4
    let private cellPixels = 16

    type Coverage = private { Rects: int[]; mutable Known: bool; mutable Used: int }

    let coverage () = { Rects = Array.zeroCreate (rects * 4); Known = false; Used = 0 }
    let forget c = c.Known <- false

    let private cover c l t r b =
        let q = c.Rects
        let mutable i = 0
        while i < c.Used && not (q.[i * 4] = l && q.[i * 4 + 2] = r && q.[i * 4 + 3] = t) do i <- i + 1
        if i < c.Used then q.[i * 4 + 3] <- b
        elif c.Used < rects then
            q.[i * 4] <- l
            q.[i * 4 + 1] <- t
            q.[i * 4 + 2] <- r
            q.[i * 4 + 3] <- b
            c.Used <- c.Used + 1
        else
            // Too intricate. Hide more of the images, never the overlay.
            let p = (rects - 1) * 4
            q.[p] <- min q.[p] l
            q.[p + 1] <- min q.[p + 1] t
            q.[p + 2] <- max q.[p + 2] r
            q.[p + 3] <- max q.[p + 3] b

    let private scanSingle c probe pitch width origin y0 y1 =
        let mutable l = width
        let mutable t = y1
        let mutable r = 0
        let mutable b = y0
        let mutable x = 0
        while x < width do
            let finish = min width (x + cellPixels)
            let mutable found = false
            for y = y0 to y1 - 1 do
                let row = (y - origin) * pitch
                let mutable col = x
                // Fast-skip untouched transparent pixel pairs (64-bit zero check)
                while col + 1 < finish do
                    let off = (row + col * 4) * 1<bytes>
                    let pair = kRd64 probe off
                    if pair <> 0L then
                        let p0 = int pair
                        let a0 = (p0 >>> 24) &&& 255
                        if a0 >= 128 || (a0 = 0 && p0 <> 0) then
                            found <- true
                            l <- min l col
                            r <- max r (col + 1)
                            t <- min t y
                            b <- max b (y + 1)
                        let p1 = int (pair >>> 32)
                        let a1 = (p1 >>> 24) &&& 255
                        if a1 >= 128 || (a1 = 0 && p1 <> 0) then
                            found <- true
                            l <- min l (col + 1)
                            r <- max r (col + 2)
                            t <- min t y
                            b <- max b (y + 1)
                    col <- col + 2
                if col < finish then
                    let p0 = kRd32 probe ((row + col * 4) * 1<bytes>)
                    let a0 = (p0 >>> 24) &&& 255
                    if a0 >= 128 || (a0 = 0 && p0 <> 0) then
                        found <- true
                        l <- min l col
                        r <- max r (col + 1)
                        t <- min t y
                        b <- max b (y + 1)
            if l < r && (not found || finish = width) then
                cover c l t r b
                l <- width
                t <- y1
                r <- 0
                b <- y0
            x <- finish

    // Single-pass alpha probe: prefill one band buffer with transparent 0, blit
    // the overlay ONCE (eliminating the double black+white blit+scan), and fast-skip
    // zero pixel pairs via 64-bit loads.
    let private refresh c width height (blit: int64 -> int -> int -> int -> int -> int -> unit) =
        if not c.Known then
            c.Used <- 0
            let pitch = width * 4
            let size = pitch * bandRows
            let pages = (size + 4095) / 4096
            let probe = pageAllocContiguousK pages
            // Try again next frame, but keep the shell visible in this one.
            if kIsNull probe then cover c 0 0 width height
            else
                for band = 0 to (height + bandRows - 1) / bandRows - 1 do
                    let y0 = band * bandRows
                    let y1 = min height (y0 + bandRows)
                    let origin = int64 y0 * int64 pitch
                    kFill32 probe (width * (y1 - y0)) 0
                    blit (int64 probe - origin) pitch 0 y0 width y1
                    for step = 0 to (y1 - y0 + stepRows - 1) / stepRows - 1 do
                        let top = y0 + step * stepRows
                        scanSingle c probe pitch width y0 top (min y1 (top + stepRows))
                pageFreeContiguousK probe (pages * 1<pages>)
                c.Known <- true

    let occludeOverlay s c width height blit =
        if s.Count > 0 then
            refresh c width height blit
            for i = 0 to c.Used - 1 do
                let p = i * 4
                subtract s c.Rects.[p] c.Rects.[p + 1] c.Rects.[p + 2] c.Rects.[p + 3]

/// GPU slices belonging to one frame in flight between nested compositors.
/// Only this trusted code can write a record. The frame's handle finds it, and
/// only the named receiver, already holding that frame, can consume it. Every
/// image travels as an ordinary buffer grant, which pins it across the hop.
module FrameLayers =
    let private slots = 128
    let private slotOff i = 64<bytes> + i * 8<bytes>
    let private wordOff i field = 64<bytes> + (i * Slices.Fields + field) * 4<bytes>

    // Raw pages only: each compositor has its own managed heap.
    let mutable private table = kptrNull

    let private frameOf p = kRd32 p 0<bytes>
    let private senderOf p = kRd32 p 4<bytes>
    let private receiverOf p = kRd32 p 8<bytes>
    let private countOf p = kRd32 p 12<bytes>
    let private handleOf p i = kRd32 p (wordOff i 0)

    let private ready () =
        if kIsNull table then
            let page = pageAllocK ()
            if not (kIsNull page) then
                kZero page pageBytes
                ipcLock ipcInitLock
                let mine = kIsNull table
                if mine then table <- page
                ipcUnlock ipcInitLock
                if not mine then pageFreeK page
        not (kIsNull table)

    let private link page =
        spinLockK table
        let mutable i = 0
        while i < slots && not (kIsNull (kRdPtr table (slotOff i))) do i <- i + 1
        if i < slots then kWrPtr table (slotOff i) page
        spinUnlockK table
        i < slots

    // Removal under the lock transfers the whole page to the caller. A zero
    // receiver matches any, for the sender reclaiming its own record.
    let private unlink frame sender receiver =
        let mutable found = kptrNull
        spinLockK table
        let mutable i = 0
        while i < slots && kIsNull found do
            let p = kRdPtr table (slotOff i)
            if not (kIsNull p) && frameOf p = frame && senderOf p = sender &&
               (receiver = 0 || receiverOf p = receiver) then
                kWrPtr table (slotOff i) kptrNull
                found <- p
            i <- i + 1
        spinUnlockK table
        found

    let private unlinkDead me =
        let mutable found = kptrNull
        spinLockK table
        let mutable i = 0
        while i < slots && kIsNull found do
            let p = kRdPtr table (slotOff i)
            if not (kIsNull p) && bufValid (frameOf p) = 0 &&
               (receiverOf p = me || senderOf p = me || not (bufDestinationLive (receiverOf p))) then
                kWrPtr table (slotOff i) kptrNull
                found <- p
            i <- i + 1
        spinUnlockK table
        found

    let private firstUse p i =
        let mutable j = 0
        while j < i && handleOf p j <> handleOf p i do j <- j + 1
        j = i

    // The sender takes back grants which its receiver never saw.
    let private revoke p =
        if senderOf p = bufMe () then
            for i = 0 to countOf p - 1 do
                if firstUse p i then bufCancelGrant (handleOf p i) (receiverOf p)
            vgpuReapImages ()
        pageFreeK p

    /// Drop the references held by a consumed set of slices.
    let release (layers: int[]) =
        let count = layers.Length / Slices.Fields
        for i = 0 to count - 1 do
            let handle = layers.[i * Slices.Fields]
            if handle <> 0 then
                let mutable first = true
                for j = 0 to i - 1 do
                    if layers.[j * Slices.Fields] = handle then first <- false
                if first then bufRelease handle
        if count > 0 then vgpuReapImages ()

    // Turn the pending grants into references of our own. A slice whose
    // grant is missing has no handle, and is never drawn or released.
    let private accept p =
        let sender = senderOf p
        let count = countOf p
        let layers = Array.zeroCreate<int> (count * Slices.Fields)
        for i = 0 to count - 1 do
            for f = 0 to Slices.Fields - 1 do
                layers.[i * Slices.Fields + f] <- kRd32 p (wordOff i f)
        for i = 0 to count - 1 do
            if firstUse p i then
                let handle = handleOf p i
                if bufTakeFrom handle sender <> 1 then
                    for j = i to count - 1 do
                        if layers.[j * Slices.Fields] = handle then layers.[j * Slices.Fields] <- 0
        pageFreeK p
        layers

    /// Recover records whose frame was destroyed before anyone read it.
    let sweep () =
        if not (kIsNull table) then
            let me = bufMe ()
            let mutable p = unlinkDead me
            while not (kIsNull p) do
                if receiverOf p = me then release (accept p) else revoke p
                p <- unlinkDead me

    /// Withdraw a record after a failed send, or before reusing its frame.
    let cancel frame =
        if not (kIsNull table) then
            let p = unlink frame (bufMe ()) 0
            if not (kIsNull p) then revoke p

    /// Attach slices to an exclusively owned frame, just before sending it.
    let publish frame receiver slices =
        let count = Slices.count slices
        if count = 0 then true
        elif receiver <= 0 || not (ready ()) then false
        else
            let page = pageAllocK ()
            if kIsNull page then false
            else
                let items = Slices.items slices
                let mutable kept = 0
                for i = 0 to count - 1 do
                    let handle = items.[i * Slices.Fields]
                    let mutable granted = false
                    for j = 0 to kept - 1 do
                        if handleOf page j = handle then granted <- true
                    if granted || bufShareTo handle receiver = 1 then
                        for f = 0 to Slices.Fields - 1 do
                            kWr32 page (wordOff kept f) items.[i * Slices.Fields + f]
                        kept <- kept + 1
                kWr32 page 0<bytes> frame
                kWr32 page 4<bytes> (bufMe ())
                kWr32 page 8<bytes> receiver
                kWr32 page 12<bytes> kept
                let mutable linked = link page
                if not linked then
                    sweep ()
                    linked <- link page
                if not linked then revoke page
                linked

    /// Consume the record of a frame just received from sender.
    let take frame sender =
        if kIsNull table || bufSpan frame 0 <= 0 then [||]
        else
            let p = unlink frame sender (bufMe ())
            if kIsNull p then [||] else accept p
