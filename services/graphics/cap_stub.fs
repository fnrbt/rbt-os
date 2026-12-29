[<AutoOpen>]
module CapStub

// ============================================================================
// Deterministic frame source for the recorder check. It uses the same scoped
// capture ports, buffer pool, deadlines and read grants as the compositor;
// only the renderer differs (harness/h264/scene.py mirrors the scene).
// ============================================================================

// --- scene (keep in sync with harness/h264/scene.py) -----------------------
let capSceneBg (x: int) (y: int) (w: int) (h: int) =
    let r = 30 + (x * 60) / w
    let g = 40 + (y * 80) / h
    (255 <<< 24) ||| (r <<< 16) ||| (g <<< 8) ||| 120

let capSceneWin (x: int) (y: int) =
    if y < 10 then 0xFF3050C0
    elif (x / 4 + y / 6) % 5 = 0 then 0xFF202020
    else 0xFFF0F0F0

let capSceneText (x: int) (sy: int) =
    if (x * 7 + sy * 13 + (x / 6) * (sy / 9) * 3) % 11 < 3 then 0xFF000000 else 0xFFFFFFFF

// render scene frame f (w x h) into BGRA memory at a (stride bytes)
let capSceneRender (a: KPtr) (stride: int) (w: int) (h: int) (f: int) =
    let mutable y = 0
    while y < h do
        let row = kAdd a ((y * stride) * 1<bytes>)
        let mutable x = 0
        while x < w do
            kWr32 row ((x * 4) * 1<bytes>) (capSceneBg x y w h)
            x <- x + 1
        y <- y + 1
    // a "window" (w/2 x h/2) moving 3 px right, 1 px down per frame (wraps)
    let ww = w / 2
    let wh = h / 2
    let wx = (10 + f * 3) % w
    let wy = (20 + f) % h
    y <- 0
    while y < wh do
        let yy = wy + y
        if yy < h then
            let row = kAdd a ((yy * stride) * 1<bytes>)
            let mutable x = 0
            while x < ww do
                let xx = wx + x
                if xx < w then kWr32 row ((xx * 4) * 1<bytes>) (capSceneWin x y)
                x <- x + 1
        y <- y + 1
    // scrolling "text" block, 2 px per frame
    let tx = w - w / 3
    let ty = h - h / 3
    y <- 0
    while y < h / 4 do
        let row = kAdd a (((ty + y) * stride) * 1<bytes>)
        let mutable x = 0
        while x < w / 4 do
            kWr32 row (((tx + x) * 4) * 1<bytes>) (capSceneText x (y + f * 2))
            x <- x + 1
        y <- y + 1

let private capStubDraw (_: CaptureScanout) w h frame b =
    capSceneRender (kAdd (bufAddrPtr b) captureFrameHeader) (w * 4) w h frame

let capStubProc (ports: CaptureServerPorts) =
    let c = gpuCaptureCreate ports
    let view = { CapturePixels = kptrNull; CaptureStride = 0<bytes>; CaptureWidth = 320; CaptureHeight = 240 }
    putS "[CAPSTUB] up\n"
    while c.Attached do
        let d = if c.Active then c.Due else deadlineNever
        let word = syncUntil (endpointRecvEvent ports.CaptureCommand) d
        if word <> NOT_READY then gpuCaptureRequest c view.CaptureWidth view.CaptureHeight word
        gpuCaptureTick c view capStubDraw
