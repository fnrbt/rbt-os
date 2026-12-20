[<AutoOpen>]
module GpuDisp

// ============================================================================
// Backend dispatch (track J): direct calls on the bound backend, no closures.
// Placed after every backend file.  Everything that draws (gfx.fs, the
// compositor) calls these; only the GPU proc does, after it has bound.
// ============================================================================

// Present the dirty rectangle (Intel: tile/copy + flip; virtio-gpu: transfer
// + flush; fake ABI: doorbell).  Plain framebuffers (GOP/BGA) need nothing.
// The dirty box is consumed: Intel's present clears it itself, the others
// here.
let gpuFlushOther (x: int) (y: int) (w: int) (h: int) =
    let rc =
        if vgpuBound = 1 then vgpuDoFlush x y w h
        elif fakeGpuActive () = 1 then fakeGpuActiveFlush x y w h
        elif gpuBackend = 6 || gpuBackend = 3 then // drain Intel/AMD WC aperture writes
            cpuSfence ()
            1
        else 0
    gpuDirtyClear ()
    rc

let private gpuIntelPresent (port: GtSurfacePort option) =
    let back = intelPresentPrepare ()
    if back < 0 then 0
    else
        match port with
        | None -> intelPresentFinish back 0
        | Some gt ->
            if gpuDirtyAny = 0 then 0
            else
                let x = gpuDirtyX0
                let y = gpuDirtyY0
                let status = gtcSurfacePresent gt back x y (gpuDirtyX1 - x) (gpuDirtyY1 - y)
                if status = 1 then intelPresentFinish back 1 else 0

let gpuComposeFlush port (x: int) (y: int) (w: int) (h: int) =
    if intelDispOn = 1 then
        gpuMarkDirty x y w h
        gpuIntelPresent port
    else gpuFlushOther x y w h

// Boot artwork and unaccelerated backends do not receive a GT port.
let gpuFlush x y w h = gpuComposeFlush None x y w h

let gpuComposeFlip port =
    if intelDispOn = 1 then gpuIntelPresent port else 0

let gpuSetMode (w: int) (h: int) (bpp: int) =
    if intelDispOn = 1 then intelDoSetMode w h bpp
    elif vgpuBound = 1 then vgpuDoSetMode w h bpp
    elif fakeGpuActive () = 1 then fakeGpuActiveSetMode w h bpp
    else 0

// Panel backlight, percent 0..100 (laptops); 0 when there is none.
let gpuSetBrightness (percent: int) =
    if intelDispOn = 1 || gpuBackend = 6 then intelSetBrightness (gpuClamp percent 0 100) else 0

let gpuFillRect (x: int) (y: int) (w: int) (h: int) (c: int) = swFillRect x y w h c
let gpuBlitK (sf: KPtr) (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) (ss: int) =
    swBlit sf sx sy dx dy w h ss

let gpuComposeFill port x y w h color =
    match port with
    | None ->
        let _ = gpuFillRect x y w h color
        true
    | Some gt ->
        if gtcSurfaceFill gt x y w h color <> 1 then false
        else
            gpuDirtyUnion x y (x + w) (y + h)
            true

let gpuComposeCopy port source (pitch: int<bytes>) sx sy dx dy w h =
    match port with
    | None -> false
    | Some gt ->
        if gtcSurfaceCopy gt source pitch sx sy dx dy w h <> 1 then false
        else
            gpuDirtyUnion dx dy (dx + w) (dy + h)
            true
