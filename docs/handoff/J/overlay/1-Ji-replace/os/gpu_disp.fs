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
        else 0
    gpuDirtyClear ()
    rc

let gpuFlush (x: int) (y: int) (w: int) (h: int) =
    if intelDispOn = 1 then intelDoFlush x y w h
    else gpuFlushOther x y w h

let gpuFlip (buf: int) =
    if intelDispOn = 1 then intelDoFlip buf else 0

let gpuSetMode (w: int) (h: int) (bpp: int) =
    if intelDispOn = 1 then intelDoSetMode w h bpp
    elif vgpuBound = 1 then vgpuDoSetMode w h bpp
    elif fakeGpuActive () = 1 then fakeGpuActiveSetMode w h bpp
    else 0

// Panel backlight, percent 0..100 (laptops); 0 when there is none.
let gpuSetBrightness (percent: int) =
    if intelDispOn = 1 then intelSetBrightness (gpuClamp percent 0 100) else 0

let gpuFillRect (x: int) (y: int) (w: int) (h: int) (c: int) = swFillRect x y w h c
let gpuBlitK (sf: KPtr) (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) (ss: int) =
    swBlit sf sx sy dx dy w h ss
// Raw-int form for gpu_comp until it is ported.
let gpuBlit (sf: int) (sx: int) (sy: int) (dx: int) (dy: int) (w: int) (h: int) (ss: int) =
    gpuBlitK (kptrOf (int64 sf)) sx sy dx dy w h ss
