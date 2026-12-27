[<AutoOpen>]
module GpuMain

// ============================================================================
// GPU proc entry (track J).  Everything display runs in the GPU proc: the
// kernel calls gpuStart to wire the process and its clients. The process owns
// its surface table and allocates it after the backend has bound.  The proc detects and binds the backend
// itself (backend dispatch is by gpuBackend, no closures: gpu_disp.fs), then
// initializes the selected desktop and serves clients (gpu_comp.fs
// gpuProc).  Last of the GPU files: after every backend, gfx.fs and
// gpu_comp.fs.  Also the compositor demo clients (gfx*), which use the
// client API.
// ============================================================================

// ============================================================================
// Compositor demo client (gpu_drv.fs GPU_SURF_*): surfaces are bufs, painted
// by the client and handed to the GPU proc.  Off by default (it changes the
// screen, so the demo goldens would not hold). The boot composer selects
// it explicitly. It runs as its own proc after the GPU proc is up.
// ============================================================================
let gfxSurfPaint (h: int) (w: int) (hh: int) (c0: int) (c1: int) (edge: int) =
    let p0 = bufAddrK (bufH h)
    let stride = w * 4
    let mutable y = 0
    while y < hh do
        let c = if y < 3 || y >= hh - 3 then edge else gfxLerpRgb c0 c1 y hh
        let row = kAdd p0 ((y * stride) * 1<bytes>)
        let mutable x = 0
        while x < w do
            let px = if x < 3 || x >= w - 3 then edge else c
            kWr32 row ((x * 4) * 1<bytes>) px
            x <- x + 1
        gpuYieldPoint ()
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

let private gfxCompPresent c sid h =
    let rc = gpuReq c GPU_SURF_PRESENT sid h 0 0
    if h <> 0 then bufRelease h
    rc

// Re-send a previously handed-off handle without granting another reference.
let private gfxCompDuplicatePresent c sid buf =
    let m = msgAlloc 32
    if m <= 0 then -1
    else
        msgWriteI32 m 0 GPU_SURF_PRESENT
        msgWriteI32 m 4 sid
        msgWriteI32 m 8 buf
        msgWriteI32 m 12 0
        msgWriteI32 m 16 0
        let rc = gpuCall c m 0
        if bufRefs buf = 1 then rc else -1

let private gfxCompTryWindow c =
    let m = msgAlloc COMP_SURF_CREATE_SIZE
    if m <= 0 then 0
    else
        let mutable q = kStruct<CompSurfCreate> (compMsgInit (msgPayloadK m) COMP_SURF_CREATE_HDR)
        q.W <- 320
        q.H <- 200
        q.Flags <- COMP_F_DECORATED
        q.X <- 0
        q.Y <- 0
        q.Pad <- 0
        gpuCall c m 0

let private gfxProbe (stop, result) =
    let mutable maxDelay = 0L
    let mutable rounds = 0
    // Measure scheduler round trips under console load, not an idle
    // busy loop. Each committed burst triggers a sample.
    let stopped = endpointRecvEvent stop
    let mutable pos = logRingPos
    let mutable running = true
    while running do
        if syncUntil (Choose(stopped, logChangeEvent pos)) deadlineNever = 3 then
            pos <- logRingPos
            let t0 = int64 (cycles ())
            yield_ ()
            let delta = int64 (cycles ()) - t0
            if delta > maxDelay then maxDelay <- delta
            rounds <- rounds + 1
        else running <- false
    endpointTrySend result (int (maxDelay / int64 (gpuMax 1 tscPerUs))) |> ignore
    endpointTrySend result rounds |> ignore

let private gfxCompClientB (port, foreign) =
    bufCapStrict ()
    let c = gpuOpen port
    gfxCompLog "B open" (if gpuClientAvailable c then 1 else 0)
    let b = gpuReq c GPU_SURF_CREATE 300 220 260 160
    gfxCompLog "B create 260x160 at 300,220" b
    gfxCompLog "B present orange (over A)" (gfxCompPresent c b (gfxCompSurf 260 160 0xC06020 0xFFC080))
    gfxCompLog "B destroy A's surface (not its own)" (gpuReq c GPU_SURF_DESTROY foreign 0 0 0)
    gfxCompLog "B present to a stale sid" (gfxCompPresent c 7 (gfxCompSurf 16 16 0 0))
    let pending = gfxCompSurf 260 160 0xB06020 0xFFC080
    let queued = pending <> 0 && gpuQueueDemoPresent c b pending
    if pending <> 0 then bufRelease pending
    gfxCompLog "B exits with a queued present" (if queued then 1 else 0)

let private gfxHamLines = 200

let private gfxHammer (k: int) =
    for i = 0 to gfxHamLines - 1 do
        putS "[HAM] proc "
        putd k
        putS " line "
        putd i
        nl ()
        if (i &&& 7) = 7 then yield_ ()

let private gfxCompClient (aPort, bPort) =
    bufCapStrict ()
    let struct (stopCtl, stopProbe, stopRx) = endpointCreate 4
    let struct (resultCtl, resultTx, resultRx) = endpointCreate 4
    let probe =
        spawnWithEndpointWiring "gfx-probe" 0 (heapSize 1048576L<bytes>) 0L<bytes>
            (fun owner ->
                let rx = endpointMoveRecv stopRx owner false
                let tx = endpointMoveSend resultTx owner false
                if int64 rx <> 0L && int64 tx <> 0L then Some (rx, tx) else None) gfxProbe
    let workers = Array.zeroCreate<ProcIdentity> 3
    for k = 0 to workers.Length - 1 do
        workers.[k] <- Rt.spawnWithIdentity "gfx-hammer" 0 (heapSize 1048576L<bytes>) 0L<bytes> k gfxHammer
    let c = gpuOpen aPort
    gfxCompLog "A open" (if gpuClientAvailable c then 1 else 0)
    gfxCompLog "absent port cannot create" (gpuReq (gpuOpen gpuNoPort) GPU_SURF_CREATE 0 0 20 20)
    gfxCompLog "frame-only port cannot create an input window" (gfxCompTryWindow c)
    let stale = gpuReq c GPU_SURF_CREATE 120 140 320 200
    gpuReq c GPU_SURF_DESTROY stale 0 0 0 |> ignore
    let a = gpuReq c GPU_SURF_CREATE 120 140 320 200
    gfxCompLog "A create 320x200 at 120,140" (if a >= 0 && a <> stale then 1 else 0)
    gfxCompLog "A cannot move reused slot with stale token" (gpuReq c GPU_SURF_MOVE stale 0 0 0)
    let blue = gfxCompSurf 320 200 0x2050C0 0x60A0FF
    gfxCompLog "A present blue" (gfxCompPresent c a blue)
    gfxCompLog "A replay without a new buffer grant" (gfxCompDuplicatePresent c a blue)
    gfxCompLog "A present green (replaces blue)" (gfxCompPresent c a (gfxCompSurf 320 200 0x208040 0x80E0A0))
    let b =
        spawnWithEndpointWiring "gfx-client-b" 0 (heapSize 1048576L<bytes>) 0L<bytes>
            (fun owner ->
                let port = gpuBindPort bPort owner
                if gpuPortAvailable port then Some (port, a) else None) gfxCompClientB
    if b = 0L<procidentity> then gpuClosePort bPort
    let timeout = deadlineInMs 5000L<ms>
    let reaped = if b = 0L<procidentity> then 0 else gpuReq c GPU_DEMO_REAPED 0 0 0 0
    gfxCompLog "B reaped by the GPU proc" reaped
    gfxCompLog "A move to 160,180" (gpuReq c GPU_SURF_MOVE a 160 180 0)
    let mutable completed = 0
    for worker in workers do
        if worker <> 0L<procidentity> && waitRetired worker timeout then completed <- completed + 1
    putS "[GFX] putc hammer: procs done="
    putd completed
    putS " of 3\n"
    if probe <> 0L<procidentity> then
        endpointTrySend stopProbe 0 |> ignore
        let longest = syncUntil (endpointRecvEvent resultRx) timeout
        let rounds = syncUntil (endpointRecvEvent resultRx) timeout
        putS "[GFX] latency probe: worst wait="
        putd longest
        putS "us rounds="
        putd rounds
        nl ()
    endpointRevoke stopCtl |> ignore
    endpointRevoke resultCtl |> ignore
    bufStatsPrint ()
    gpuReq c GPU_DEMO_REPORT 0 0 0 0 |> ignore
    if gpuClientAvailable c then syncUntil Never deadlineNever |> ignore

let private gfxCompDemoStart a b =
    if gpuPortAvailable a && gpuPortAvailable b then
        let pid =
            spawnWithEndpointWiring "gfx-client" 0 (heapSize 1048576L<bytes>) 0L<bytes>
                (fun owner ->
                    let a = gpuBindPort a owner
                    let b = gpuMovePort b owner
                    if gpuPortAvailable a && gpuPortAvailable b then Some (a, b) else None) gfxCompClient
        if pid = 0L<procidentity> then
            gpuClosePort a
            gpuClosePort b
        putS "[GFX] compositor demo client pid="
        putd (int (procIdentityPid pid))
        nl ()

let private gfxAfterBind demoA demoB =
    gfxDemoAnimate ()
    gfxBrightnessDemo ()
    gfxLogMirrorOn ()
    gfxCompDemoStart demoA demoB

// Bind the backend gpuDetect picked (direct calls, no registration closures).
let private gpuBindDetected audio =
    if gpuBackend = 2 then
        let gen = IntelScanout.generation gpuPciDid
        if gen = 12 then mdBind audio else intelBindScanout gen (gtIsGen9Device gpuPciDid)
    elif gpuBackend = 3 then amdGpuBind ()
    elif gpuBackend = 1 then virtioGpuBind ()
    elif gpuBackend = 4 then swGpuBind ()

// Probe order as at boot before: the ivshmem / vfio-user fake devices first
// (host-side experiments), then UEFI GOP info and the PCI display scan.
let private gpuDetectAndBind (root: DisplayRoot) audio =
    for bdf in root.Shared do
        if gpuReady = 0 then gpuTryBindIvshmemFakeAt (bdfBus bdf) (bdfDev bdf) (bdfFn bdf) |> ignore
    for display in root.Displays do
        let bdf = display.Bdf
        if gpuReady = 0 then gpuTryBindDisplayFakeAt (bdfBus bdf) (bdfDev bdf) (bdfFn bdf) |> ignore
    if gpuReady = 0 then
        gopReadInfo root.Gop
        gpuDetect root.Displays
        gpuBindDetected audio

// Opt-in headless test: exercise the normal dirty-present path and compare
// pixels in the actually latched scanout after hardware, recovery, hardware.
let gpuIntelTestScanout (x0: int) (y0: int) (w: int) (h: int) (color: int) =
    let fb = intelBufCpuK intelFront
    let mutable bad = 0
    let mutable y = y0
    while y < y0 + h do
        let row =
            if intelTiling = planeTileX then intelTileRowBaseX fb y
            elif intelTiling = planeTileY then intelTileRowBaseY fb y
            else kAdd fb (y * intelFbStride * 1<bytes>)
        let mutable x = x0
        while x < x0 + w do
            let b = x * 4
            let off =
                if intelTiling = planeTileX then (b / 512) * 4096 + b % 512
                elif intelTiling = planeTileY then (b / 128) * 4096 + ((b % 128) / 16) * 512 + b % 16
                else b
            if (kRd32 row (off * 1<bytes>) &&& 0xFFFFFF) <> color then bad <- bad + 1
            x <- x + 1
        y <- y + 1
    bad

let private gpuIntelForeignSurface (gt: GtSurfacePort) =
    let r = gtcSurfaceFill gt 121 29 31 19 0xAA3311
    putS (if r = 0 then "[GPU-INTEL-T] foreign endpoint denied\n" else "[GPU-INTEL-T] foreign endpoint accessed\n")

let gpuIntelTestBlit (port: GtSurfacePort option) =
    match port with
    | None -> putS "[GPU-INTEL-T] no scoped BCS port FAIL\n"
    | Some gt ->
        bufCapStrict ()
        let src = bufAlloc 4096
        if src = 0 then putS "[GPU-INTEL-T] source allocation FAIL\n"
        else
            let source = bufAddrPtr src
            let shadow = gpuFbK ()
            let pitch = gpuFbStride
            let bg = 0x103057
            let fg = 0x234168
            let expectedX = 121
            let expectedY = 29
            let front0 = intelLiveSurf ()
            bufFill src 0 4096 0
            let mutable row = 0
            while row < 11 do
                let mutable col = 0
                while col < 13 do
                    kWr32 source (((row + 3) * 128 + (col + 2) * 4) * 1<bytes>) fg
                    col <- col + 1
                row <- row + 1
            let filled = gpuComposeFill port expectedX expectedY 31 19 bg
            let copied = gpuComposeCopy port src 128<bytes> 2 3 (expectedX + 6) (expectedY + 4) 13 11
            let released = bufRefs src = 1
            let bounds = gtcSurfaceCopy gt src 128<bytes> 31 3 expectedX expectedY 13 11 = 0
            let invalid = gtcSurfaceFill gt -1 expectedY 31 19 fg = 0
            let rogue = Rt.spawnWithIdentity "gt-denied" 0 (heapSize 1048576L<bytes>) 0L<bytes> gt gpuIntelForeignSurface
            if int64 rogue <> 0L then waitRetired rogue deadlineNever |> ignore
            let outside = if gtcProofLost then 1 else gttCountNot shadow pitch expectedX expectedY 31 4 bg
            let inside = if gtcProofLost then 1 else gttCountDiff source 128 2 3 shadow pitch (expectedX + 6) (expectedY + 4) 13 11
            let first = gpuComposeFlush port expectedX expectedY 31 19
            let front1 = intelLiveSurf ()
            let firstBad =
                gpuIntelTestScanout expectedX expectedY 31 4 bg +
                gpuIntelTestScanout (expectedX + 6) (expectedY + 4) 13 11 fg
            // The next accepted command stalls before copying. Its error
            // response must wait for quiescence, with no scanout change.
            let stopped = gtcSurfaceCopy gt src 128<bytes> 2 3 expectedX expectedY 13 11
            let unchanged = not gtcProofLost && intelLiveSurf () = front1 && gttCountNot shadow pitch expectedX expectedY 31 4 bg = 0
            let releasedAgain = bufRefs src = 1
            bufRelease src
            let filledAgain = gpuComposeFill port expectedX expectedY 31 19 fg
            let second = gpuComposeFlush port expectedX expectedY 31 19
            let finalBad = gpuIntelTestScanout expectedX expectedY 31 19 fg
            let bad = outside + inside + firstBad + finalBad
            putS "[GPU-INTEL-T] fill/copy, bounds, cancelled="
            putd stopped
            putS " bad="
            putd bad
            let ok =
                filled && copied && released && releasedAgain && bounds && invalid && int64 rogue <> 0L &&
                first = 1 && front0 <> front1 && stopped = 2 && unchanged &&
                filledAgain && second = 1 && intelLiveSurf () = front0 && bad = 0
            putS (if ok then " PASS\n" else " FAIL\n")

// Render proof: a private-heap client owns both back buffers. Its only
// display authority is one child compositor lane; a second frame-only lane
// exercises rejection, and the optional parent lane only grants the fixed
// VirGL draw operation.
type private GfxRenderProbeMode =
    | RenderProbeOff
    | RenderProbeSoftware
    | RenderProbeVirgl
    | RenderProbeVirgl3d

let private gfxRenderProbeMode () =
    let key = fwcfgFind "opt/fsc/render-probe"
    if key = 0 then RenderProbeOff
    else
        fwcfgSel key
        match fwcfgByte () with
        | 115 -> RenderProbeSoftware // software
        | 118 ->
            // "virgl" vs "virgl3d"
            let b1 = fwcfgByte ()
            let b2 = fwcfgByte ()
            let b3 = fwcfgByte ()
            let b4 = fwcfgByte ()
            let b5 = fwcfgByte ()
            if b1 = 105 && b2 = 114 && b3 = 103 && b4 = 108 && b5 = 51 then RenderProbeVirgl3d
            else RenderProbeVirgl
        | _ ->
            putS "[RENDER-PROBE] expected software, virgl, or virgl3d FAIL\n"
            RenderProbeOff

let private gfxProbeWidth = 160<px>
let private gfxProbeHeight = 120<px>
let private gfxProbeStride = gfxProbeWidth * 4<bytes/px>
let private gfxProbeBytes = gfxProbeStride * (int gfxProbeHeight)
let private gfxProbeClear = 0x102040
let private gfxProbeRed = 0xFF0000
let private gfxProbeGreen = 0x00FF00
let private gfxProbeOrange = 0xFF8000

[<Struct>]
type private GfxProbePoint = { X: int<px>; Y: int<px> }

[<Struct>]
type private GfxProbeTriangle =
    { A: GfxProbePoint; B: GfxProbePoint; C: GfxProbePoint; Z: int; Color: int }

let private gfxProbeEdge (a: GfxProbePoint) (b: GfxProbePoint) (x: int<px>) (y: int<px>) =
    (b.X - a.X) * (y - 2 * a.Y) - (b.Y - a.Y) * (x - 2 * a.X)

let private gfxProbeDepthSample (t: GfxProbeTriangle) x y depth color =
    if t.Z < depth && gfxProbeEdge t.A t.B x y >= 0<px^2> &&
       gfxProbeEdge t.B t.C x y >= 0<px^2> && gfxProbeEdge t.C t.A x y >= 0<px^2> then
        struct (t.Z, t.Color)
    else struct (depth, color)

// Orthographic software reference: fixed integer depth, sampling at pixel
// centers in doubled coordinates. Flip draw order on the second frame so
// unconditionally overwriting covered pixels cannot pass both frames.
let private gfxProbeRaster (target: KPtr) reverse nearColor farColor =
    let near =
        { A = { X = 20<px>; Y = 16<px> }; B = { X = 120<px>; Y = 16<px> }
          C = { X = 20<px>; Y = 100<px> }; Z = 1; Color = nearColor }
    let far =
        { A = { X = 64<px>; Y = 24<px> }; B = { X = 144<px>; Y = 24<px> }
          C = { X = 64<px>; Y = 104<px> }; Z = 3; Color = farColor }
    let struct (first, second) = if reverse then struct (near, far) else struct (far, near)
    let mutable y = 0<px>
    while y < gfxProbeHeight do
        let row = kAdd target (int y * gfxProbeStride)
        let sampleY = 2 * y + 1<px>
        let mutable x = 0<px>
        while x < gfxProbeWidth do
            let sampleX = 2 * x + 1<px>
            let struct (depth, color) = gfxProbeDepthSample first sampleX sampleY 4 gfxProbeClear
            let struct (_, color) = gfxProbeDepthSample second sampleX sampleY depth color
            kWr32 row (x * 4<bytes/px>) color
            x <- x + 1<px>
        y <- y + 1<px>

let private gfxProbePixel target (x: int<px>) (y: int<px>) rgb =
    let offset = int y * gfxProbeStride + x * 4<bytes/px>
    (kRd32 target offset &&& 0xFFFFFF) = rgb

let private gfxProbeSoftwarePixels target tint =
    let near = if tint then 0x7F4080 else gfxProbeRed
    let far = if tint then 0x00BF80 else gfxProbeGreen
    gfxProbePixel target 32<px> 32<px> near &&
    gfxProbePixel target 70<px> 40<px> near &&
    gfxProbePixel target 100<px> 48<px> far &&
    gfxProbePixel target 148<px> 108<px> gfxProbeClear

let private gfxProbeVirgl gpu buf =
    let check commands expected =
        let mutable ok = gpuDrawSolids gpu buf gfxProbeClear commands && bufRefs buf = 1
        if ok then
            let target = bufAddrPtr buf
            for y = 0 to int gfxProbeHeight - 1 do
                for x = 0 to int gfxProbeWidth - 1 do
                    if not (gfxProbePixel target (x * 1<px>) (y * 1<px>) (expected x y)) then ok <- false
        ok
    // Change clips within one submission: a partially offscreen rectangle,
    // then a disjoint one. A dropped or stale scissor would show green.
    let changed =
        [| Rbt.Renderer.Virgl.SetClip (-8, 18, 40, 135)
           Rbt.Renderer.Virgl.FillRect (0, 0, 160, 120, gfxProbeRed)
           Rbt.Renderer.Virgl.SetClip (180, -8, 275, 160)
           Rbt.Renderer.Virgl.FillRect (0, 0, 160, 120, gfxProbeGreen) |]
    let commands =
        [| Rbt.Renderer.Virgl.SetClip (14, 34, 118, 99)
           Rbt.Renderer.Virgl.Triangle (30, 15, 30, 105, 130, 60, gfxProbeOrange)
           Rbt.Renderer.Virgl.FillRect (-8, 81, 76, 99, 0x388cfa)
           Rbt.Renderer.Virgl.FillRect (58, 90, 144, 110, 0x64de95) |]
    // Independent pixel-center test. All four scissor boundaries cut ink.
    let expected x y =
        let dy = if y < 60 then 119 - 2*y else 2*y - 119
        if x < 14 || x >= 118 || y < 34 || y >= 99 then gfxProbeClear
        elif x >= 58 && y >= 90 then 0x64de95
        elif x < 76 && y >= 81 then 0x388cfa
        elif x >= 30 && (259 - 2*x) * 45 > dy * 100 then gfxProbeOrange
        else gfxProbeClear
    vgpuCheckTextures (gpuDrawSolids gpu buf) buf &&
    check changed (fun x y -> if x < 40 && y >= 18 then gfxProbeRed else gfxProbeClear) &&
    check commands expected

let private gfxProbeCreate client =
    let m = msgAlloc COMP_SURF_CREATE_SIZE
    if m <= 0 then -1
    else
        let mutable q = kStruct<CompSurfCreate> (compMsgInit (msgPayloadK m) COMP_SURF_CREATE_HDR)
        q.W <- int gfxProbeWidth
        q.H <- int gfxProbeHeight
        q.Flags <- COMP_F_OPAQUE ||| COMP_F_DECORATED
        q.X <- 12
        q.Y <- 28
        q.Pad <- 0
        gpuCreateWindow client m

let private gfxProbeConfigure client sid =
    let deadline = deadlineInMs 4000L<ms>
    let events = gpuClientEvents client
    let mutable waiting = true
    let mutable serial = -1
    while waiting && not (deadlinePassed deadline) do
        let n = syncUntil events deadline
        let m = gpuClientReadEvent client n
        if m <= 0 then waiting <- false
        else
            let p = msgPayloadK m
            if n = COMP_EV_CONFIGURE_SIZE && compMsgOk p COMP_EV_CONFIGURE_HDR = 1 then
                let q = kStruct<CompEvConfigure> p
                if q.Sid = sid then
                    if q.W = int gfxProbeWidth && q.H = int gfxProbeHeight then serial <- q.Serial
                    waiting <- false
            msgRelease m
    serial

let private gfxProbePresent client sid serial buf grant =
    gpuPresentFrame client sid serial buf (int gfxProbeStride) grant

let private gfxProbeReport check ok =
    putS "[RENDER-PROBE] "
    putS check
    putS (if ok then " PASS\n" else " FAIL\n")

let private checkX = 6
let private checkY = int gfxProbeHeight - Wisp.Checkbox.size - 2

// This backend paints only into the client's unshared XRGB grant. It has no
// framebuffer or input-device endpoint, even when running under another desktop.
let drawCheckbox origin (stride: int<bytes>) tint =
    Widget.paint 1 (if tint then 256 else 0) (fun x y color -> kWr32 origin (y * stride + x * 4<bytes>) color)

let private gfxProbeControls target tint =
    let origin = kAdd target (checkY * gfxProbeStride + checkX * 4<bytes>)
    drawCheckbox origin gfxProbeStride tint
    let label = "Tint"
    for i = 0 to label.Length - 1 do
        let glyph = strByteAt label i * fontH
        let left = Wisp.Checkbox.size + 4 + i * fontW
        for row = 0 to fontH - 1 do
            gfxGlyphRow (kAdd origin (row * gfxProbeStride + left * 4<bytes>)) fontGlyphs.[glyph + row] 0xE4E6EA gfxProbeClear

let private gfxProbeSoftwareFrame client sid serial buf reverse tint renderer =
    if bufRefs buf <> 1 then false
    else
        let target = bufAddrPtr buf
        if kIsNull target then false
        else
            // The triangles are flat shaded. Blend once per solid color.
            let shade color =
                if not tint then color
                else
                    match renderer with
                    | None -> int (Rbt.Renderer.PixelRaster.blend 0x80004080u (uint32 color))
                    | Some image ->
                        match boxCall image (0x8000408000000000L ||| int64 color) with
                        | Some pixel -> int pixel
                        | None -> failwith "released renderer"
            gfxProbeRaster target reverse (shade gfxProbeRed) (shade gfxProbeGreen)
            gfxProbeControls target tint
            gfxProbeSoftwarePixels target tint && gfxProbePresent client sid serial buf true = 1 &&
            bufRefs buf = 2

// Stall the reader deliberately. The sender must accept later paints without
// waiting, coalesce only the matching surface and retain all queued grants.
// Exercise the real inline-record endpoints, including closure mid-stream.
let private gfxProbeFrameQueue () =
    let struct (port, server) = gpuWirePort true false false "" 0 0 true
    let reply = gpuServerResp server
    let request = gpuServerReq server
    let m = msgAlloc COMP_SURF_PRESENT_SIZE
    let buffers = Array.init 4 (fun _ -> bufAllocTry 64)
    let mutable ok = m > 0 && endpointTrySend reply 3 = 1
    for buf in buffers do
        if buf = 0 then ok <- false
    if ok then
        let client = gpuOpen port
        let events = gpuFrameEvents client
        let post sid i = gpuQueueFrame client sid 1 buffers.[i] 16 1 1 1 1
        let receive sid i damage =
            if endpointTryRecv request <> COMP_SURF_PRESENT_SIZE then false
            else
                let p = msgPayloadK m
                let struct (status, grant) = endpointReadRecordBuf request p (COMP_SURF_PRESENT_SIZE * 1<bytes>)
                let q = kStruct<CompSurfPresent> p
                let matched =
                    status = 1 && grant = buffers.[i] && q.Sid = sid && q.Buf = int64 grant &&
                    q.Dx = damage && q.Dy = damage && q.Dw = damage && q.Dh = damage
                if grant <> 0 then bufRelease grant
                matched && endpointTrySend reply 3 = 1 && trySync events = GPU_FRAME_RELEASED
        ok <- endpointTryRecv request = 0 && post 1 0 && post 1 1 && post 2 2 && post 1 3 &&
              bufRefs buffers.[0] = 2 && bufRefs buffers.[1] = 1 &&
              bufRefs buffers.[2] = 2 && bufRefs buffers.[3] = 2 &&
              receive 1 0 1 && receive 1 3 0 && receive 2 2 1 &&
              not (gpuFramePending client) && endpointTryRecv request = NOT_READY &&
              post 1 0 && post 1 1
        gpuClose client
    else gpuClosePort port
    gpuCloseServerPorts [| server |]
    for buf in buffers do
        if buf <> 0 then
            if bufRefs buf <> 1 then ok <- false
            bufRelease buf
    if m > 0 then msgRelease m
    ok

let private gfxProbeRejections client wrong stale sid serial shown spare =
    let tiny = bufAllocTry (int pageBytes)
    if tiny = 0 then false
    else
        let rejected =
            gfxProbePresent client stale serial spare true = 0 && bufRefs spare = 1 &&
            gfxProbePresent wrong sid serial spare true = 0 && bufRefs spare = 1 &&
            gfxProbePresent client sid serial spare false = 0 && bufRefs spare = 1 &&
            gfxProbePresent client sid serial tiny true = 0 && bufRefs tiny = 1 &&
            bufRefs shown = 2
        bufRelease tiny
        rejected

let private gfxProbeKeepWindow client sid serial first second mode renderer =
    let events = gpuClientEvents client
    let mutable serving = true
    let mutable overCheck = false
    let mutable tint = false
    let mutable spare = second
    while serving do
        let n = syncUntil events deadlineNever
        let m = gpuClientReadEvent client n
        if m <= 0 then serving <- false
        else
            let p = msgPayloadK m
            let mutable toggle = false
            if n = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then
                let q = kStruct<CompEvClose> p
                if q.Sid = sid then serving <- false
            elif n = COMP_EV_KEY_SIZE && compMsgOk p COMP_EV_KEY_HDR = 1 then
                let q = kStruct<CompEvKey> p
                if q.Sid = sid && q.Code = 30 && q.Value = 1 then putS "[NEST] key delivered\n"
            elif n = COMP_EV_POINTER_SIZE && compMsgOk p COMP_EV_POINTER_HDR = 1 then
                let q = kStruct<CompEvPointer> p
                if q.Sid = sid then
                    overCheck <- Wisp.Checkbox.contains ((q.X >>> 8) - checkX) ((q.Y >>> 8) - checkY)
            elif n = COMP_EV_FOCUS_SIZE && compMsgOk p COMP_EV_FOCUS_HDR = 1 then
                let q = kStruct<CompEvFocus> p
                if q.Sid = sid && q.In = 0 then overCheck <- false
            elif n = COMP_EV_BUTTON_SIZE && compMsgOk p COMP_EV_BUTTON_HDR = 1 then
                let q = kStruct<CompEvButton> p
                toggle <- q.Sid = sid && q.Code = 0x110 && q.Value = 1 && overCheck
            msgRelease m
            if toggle && mode = RenderProbeSoftware then
                tint <- not tint
                let old = if spare = first then second else first
                serving <- gfxProbeSoftwareFrame client sid serial spare false tint renderer && bufRefs old = 1
                match renderer with
                | Some _ when tint -> gfxProbeReport "loaded renderer tint" serving
                | _ -> ()
                if not serving then gfxProbeReport "checkbox repaint" false
                spare <- old

let private gfxLoadRenderer worker =
    let env = CapRpc.remote worker
    let modules = CapRpc.byName env "resolve" (CapRpc.Text "modules")
    let result = CapRpc.byName modules "load" (CapRpc.Text "rbt.renderer")
    CapRpc.release modules |> ignore
    CapRpc.release env |> ignore
    match result with
    | CapRpc.Image image -> image
    | _ -> failwith "renderer load"

let private gfxRenderProbeClient (port, rejectPort, renderPort, mode, renderEnv) =
    bufCapStrict ()
    gfxProbeReport "render seam" (vgpuCheckRenderSeam ())
    gfxProbeReport "bounded frame queue" (gfxProbeFrameQueue ())
    let renderer = Option.map gfxLoadRenderer renderEnv
    let client = gpuOpen port
    let wrong = gpuOpen rejectPort
    if not (gpuClientAvailable client && gpuClientAvailable wrong) then
        gfxProbeReport "nested compositor connection" false
        gpuClosePort renderPort
    else
        // Recreate a window in the same lane; configure records from the
        // discarded generation can still be queued on the event endpoint.
        let stale = gfxProbeCreate client
        let sid = if stale >= 0 && gpuDestroyWindow client stale then gfxProbeCreate client else -1
        let serial = if sid >= 0 && sid <> stale then gfxProbeConfigure client sid else -1
        if serial < 0 then
            gfxProbeReport "window create/configure" false
            gpuClosePort renderPort
        else
            let first = bufAllocTry (int gfxProbeBytes)
            let second = bufAllocTry (int gfxProbeBytes)
            let drawn = first <> 0 && second <> 0 && gfxProbeSoftwareFrame client sid serial first false false renderer
            // The outstanding accepted frame's reply must not be mistaken
            // for the following rejection on this same lane.
            let rejected =
                drawn && gpuQueueFrame client sid serial first (int gfxProbeStride) 0 0 0 0 &&
                gfxProbeRejections client wrong stale sid serial first second
            gpuClose wrong
            // The present reply arrives after the nested compositor drops
            // its previous reference. Never repaint while it still has one.
            let released =
                drawn && gfxProbeSoftwareFrame client sid serial second true false renderer && bufRefs first = 1
            gfxProbeReport "software reference" released
            gfxProbeReport "compositor rejected stale/wrong/undersized and released grants" (rejected && released)
            let ready =
                if mode = RenderProbeVirgl then
                    let gpu = gpuOpen renderPort
                    let clipped = rejected && released && gpuClientAvailable gpu && gfxProbeVirgl gpu first
                    gfxProbeReport "VirGL scissor pixels" clipped
                    let drawn =
                        clipped && gfxProbePresent client sid serial first true = 1 &&
                        bufRefs first = 2 && bufRefs second = 1
                    gpuClose gpu
                    gfxProbeReport "nested VirGL" drawn
                    drawn
                else
                    let drawn = rejected && released && gfxProbeSoftwareFrame client sid serial first false false renderer &&
                                bufRefs second = 1
                    gfxProbeReport "nested software" drawn
                    drawn
            if ready then gfxProbeKeepWindow client sid serial first second mode renderer
            gpuDestroyWindow client sid |> ignore
            if first <> 0 then bufRelease first
            if second <> 0 then bufRelease second
    gpuClose wrong
    gpuClose client
    Option.iter boxRelease renderer

let private gfxRenderNested (outer, ports, themeName) =
    gpuNestedProc outer ports 320 240 themeName

// Build a standalone VirGL3D command stream with real TGSI vertex+fragment
// shaders, Z32_FLOAT depth testing, U16 indexed draw, and fragment constant
// buffer modulation. Runs strictly in the probe client (no compiler in driver).
let private gfxPackTgsiWords (text: string) =
    let dwords = (text.Length + 4) / 4
    let out = Array.zeroCreate<int> dwords
    for i = 0 to dwords - 1 do
        let mutable w = 0
        for j = 0 to 3 do
            let idx = i * 4 + j
            if idx < text.Length then w <- w ||| (int text.[idx] <<< (j * 8))
        out.[i] <- w
    out

let private gfxProbeVirgl3dScene (w: int) (h: int) =
    let vs =
        "VERT\n" +
        "DCL IN[0..1]\n" +
        "DCL OUT[0], POSITION\n" +
        "DCL OUT[1], GENERIC[0]\n" +
        "0: MOV OUT[0], IN[0]\n" +
        "1: MOV OUT[1], IN[1]\n" +
        "2: END\n"
    let fs =
        "FRAG\n" +
        "DCL IN[0], GENERIC[0], LINEAR\n" +
        "DCL CONST[0]\n" +
        "DCL OUT[0], COLOR\n" +
        "0: MUL OUT[0], IN[0], CONST[0]\n" +
        "1: END\n"
    let vsWords = gfxPackTgsiWords vs
    let fsWords = gfxPackTgsiWords fs
    let verts =
        [| // Near triangle (drawn FIRST, Z = 0.2, yellow -> * (1, 0.5, 1, 1) = orange 0xFF8000)
           0xBF0CCCCD; 0xBF0CCCCD; 0x3E4CCCCD; 0x3F800000; 0x3F800000; 0x3F800000; 0x00000000; 0x3F800000 // (-0.55, -0.55, 0.2)
           0x3F0CCCCD; 0xBF0CCCCD; 0x3E4CCCCD; 0x3F800000; 0x3F800000; 0x3F800000; 0x00000000; 0x3F800000 // ( 0.55, -0.55, 0.2)
           0x00000000; 0x3F266666; 0x3E4CCCCD; 0x3F800000; 0x3F800000; 0x3F800000; 0x00000000; 0x3F800000 // ( 0.00,  0.65, 0.2)
           // Far triangle (drawn SECOND, Z = 0.8, cyan -> * (1, 0.5, 1, 1) = azure 0x0080FF)
           0xBF59999A; 0x3F400000; 0x3F4CCCCD; 0x3F800000; 0x00000000; 0x3F800000; 0x3F800000; 0x3F800000 // (-0.85,  0.75, 0.8)
           0x3F59999A; 0x3F400000; 0x3F4CCCCD; 0x3F800000; 0x00000000; 0x3F800000; 0x3F800000; 0x3F800000 // ( 0.85,  0.75, 0.8)
           0x00000000; 0xBF59999A; 0x3F4CCCCD; 0x3F800000; 0x00000000; 0x3F800000; 0x3F800000; 0x3F800000 // ( 0.00, -0.85, 0.8)
        |]
    let total = 256 + vsWords.Length + fsWords.Length + verts.Length
    let buf = Array.zeroCreate<int> total
    let mutable at = 0
    let emit v =
        buf.[at] <- v
        at <- at + 1
    let pkt cmd obj len = emit (cmd ||| (obj <<< 8) ||| (len <<< 16))
    let create obj len = pkt VIRGL_CCMD_CREATE_OBJECT obj len
    let bind obj handle = pkt VIRGL_CCMD_BIND_OBJECT obj 1; emit handle
    // Color surface (handle 1 -> logical res 1, BGRA8=1) + Z32F depth surface (handle 2 -> logical res 2, Z32F=18)
    create VIRGL_OBJ_SURFACE 5
    emit 1; emit 1; emit 1; emit 0; emit 0
    create VIRGL_OBJ_SURFACE 5
    emit 2; emit 2; emit 18; emit 0; emit 0
    pkt VIRGL_CCMD_SET_FRAMEBUFFER_STATE 0 3
    emit 1; emit 2; emit 1
    // Blend: opaque RGBA write mask 0xF
    create VIRGL_OBJ_BLEND 11
    emit 3; emit 0; emit 0; emit (15 <<< 27)
    for _ = 1 to 7 do emit 0
    bind VIRGL_OBJ_BLEND 3
    // DSA: depth enable (bit 0) | depth writemask (bit 1) | PIPE_FUNC_LESS=1 (bits 2..4) = 0x07
    create VIRGL_OBJ_DSA 5
    emit 4; emit 0x07; emit 0; emit 0; emit 0
    bind VIRGL_OBJ_DSA 4
    // Rasterizer: fill, scissor on, half-pixel center, bottom-edge rule
    create VIRGL_OBJ_RASTERIZER 9
    emit 5; emit 0x60004002; emit 0x3F800000; emit 0; emit 0
    emit 0x3F800000; emit 0; emit 0; emit 0
    // Viewport for 320x240: scale (160, 120, 0.5), translate (160, 120, 0.5)
    pkt VIRGL_CCMD_SET_VIEWPORT_STATE 0 7
    emit 0
    emit 0x43200000; emit 0x42F00000; emit 0x3F000000 // scale: 160.0, 120.0, 0.5
    emit 0x43200000; emit 0x42F00000; emit 0x3F000000 // trans: 160.0, 120.0, 0.5
    // Full-surface clear: color0 + depth (mask = 4 | 1 = 5), navy (0.08, 0.12, 0.22, 1.0), depth = 1.0
    pkt VIRGL_CCMD_CLEAR 0 8
    emit 5
    emit 0x3DA3D70A; emit 0x3DF5C28F; emit 0x3E6147AE; emit 0x3F800000
    emit 0; emit 0x3FF00000; emit 0
    bind VIRGL_OBJ_RASTERIZER 5
    // Upload vertices inline into logical res 3
    pkt VIRGL_CCMD_RESOURCE_INLINE_WRITE 0 (11 + verts.Length)
    emit 3; emit 0; emit 0; emit (verts.Length * 4); emit 0
    emit 0; emit 0; emit 0; emit (verts.Length * 4); emit 1; emit 1
    for i = 0 to verts.Length - 1 do emit verts.[i]
    // Vertex elements: pos (off 0), color (off 16), R32G32B32A32_FLOAT (31)
    create VIRGL_OBJ_VERTEX_ELEMENTS 9
    emit 6
    emit 0; emit 0; emit 0; emit 31
    emit 16; emit 0; emit 0; emit 31
    bind VIRGL_OBJ_VERTEX_ELEMENTS 6
    pkt VIRGL_CCMD_SET_VERTEX_BUFFERS 0 3
    emit 32; emit 0; emit 3
    // Bind U16 index buffer (logical res 4, uploaded via TRANSFER_TO_HOST_3D)
    pkt VIRGL_CCMD_SET_INDEX_BUFFER 0 3
    emit 4; emit 2; emit 0
    // TGSI vertex & fragment shaders
    create VIRGL_OBJ_SHADER (5 + vsWords.Length)
    emit 7; emit 0; emit (vs.Length + 1); emit 300; emit 0
    for i = 0 to vsWords.Length - 1 do emit vsWords.[i]
    pkt VIRGL_CCMD_BIND_SHADER 0 2
    emit 7; emit 0
    create VIRGL_OBJ_SHADER (5 + fsWords.Length)
    emit 8; emit 1; emit (fs.Length + 1); emit 300; emit 0
    for i = 0 to fsWords.Length - 1 do emit fsWords.[i]
    pkt VIRGL_CCMD_BIND_SHADER 0 2
    emit 8; emit 1
    // Fragment constant buffer slot 0: tint = (1.0, 0.5, 1.0, 1.0)
    pkt VIRGL_CCMD_SET_CONSTANT_BUFFER 0 6
    emit 1; emit 0
    emit 0x3F800000; emit 0x3F000000; emit 0x3F800000; emit 0x3F800000
    // Full-target scissor
    pkt VIRGL_CCMD_SET_SCISSOR_STATE 0 3
    emit 0; emit 0; emit (w ||| (h <<< 16))
    // Indexed DRAW_VBO: 6 indices (2 overlapping Z-tested triangles)
    pkt VIRGL_CCMD_DRAW_VBO 0 12
    emit 0; emit 6; emit 4; emit 1; emit 1; emit 0
    emit 0; emit 0; emit 0; emit 0; emit 5; emit 0
    Array.sub buf 0 at

let private gfxChannelNear actual expected tol =
    let d = if actual > expected then actual - expected else expected - actual
    d <= tol

let private gfxRgbNear px er eg eb tol =
    let r = (px >>> 16) &&& 0xFF
    let g = (px >>> 8) &&& 0xFF
    let b = px &&& 0xFF
    gfxChannelNear r er tol && gfxChannelNear g eg tol && gfxChannelNear b eb tol

let private gfxLogPixel label x y px =
    putS "[VIRGL3D] px "
    putS label; putS " ("; putd x; putc 44; putd y; putS ")="
    putx32 (px &&& 0xFFFFFF); nl ()

let private gfxRunVirgl3dProbe () =
    bufCapStrict ()
    let w = 320
    let h = 240
    let colorBytes = w * h * 4
    let vertBytes = 6 * 32
    let idxBytes = 12
    let cbBytes = 16
    let seam = renderTableCreate 2
    let seamOk = vgpuCheckRenderSeam ()
    gfxProbeReport "render seam" seamOk
    let uploadBuf = bufAllocTry 4096
    let rbBuf = bufAllocTry colorBytes
    if uploadBuf = 0 || rbBuf = 0 then
        putS "[VIRGL3D] buffer alloc FAIL\n"
        gfxProbeReport "virgl3d" false
        if uploadBuf <> 0 then bufRelease uploadBuf
        if rbBuf <> 0 then bufRelease rbBuf
    else
        // Upload buffer layout: U16 indices [0,1,2,3,4,5] at offset 0 (12 bytes),
        // constant buffer floats (1.0, 0.5, 1.0, 1.0) at offset 16 (16 bytes).
        let upPtr = bufAddrPtr uploadBuf
        kZero upPtr 64<bytes>
        kWr16 upPtr 0<bytes> 0
        kWr16 upPtr 2<bytes> 1
        kWr16 upPtr 4<bytes> 2
        kWr16 upPtr 6<bytes> 3
        kWr16 upPtr 8<bytes> 4
        kWr16 upPtr 10<bytes> 5
        kWr32 upPtr 16<bytes> 0x3F800000
        kWr32 upPtr 20<bytes> 0x3F000000
        kWr32 upPtr 24<bytes> 0x3F800000
        kWr32 upPtr 28<bytes> 0x3F800000
        let resources =
            [| { ClientResId = 1; Target = RENDER_TARGET_TEX2D; Format = RENDER_FMT_BGRA8_UNORM
                 Bind = RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SCANOUT
                 Width = w; Height = h; ByteSize = colorBytes; UploadOffset = 0; UploadBytes = 0 }
               { ClientResId = 2; Target = RENDER_TARGET_TEX2D; Format = RENDER_FMT_DEPTH32F
                 Bind = RENDER_BIND_DEPTH_STENCIL
                 Width = w; Height = h; ByteSize = colorBytes; UploadOffset = 0; UploadBytes = 0 }
               { ClientResId = 3; Target = RENDER_TARGET_BUFFER; Format = RENDER_FMT_R8_UNORM
                 Bind = RENDER_BIND_VERTEX_BUFFER
                 Width = vertBytes; Height = 1; ByteSize = vertBytes; UploadOffset = 0; UploadBytes = 0 }
               { ClientResId = 4; Target = RENDER_TARGET_BUFFER; Format = RENDER_FMT_R8_UNORM
                 Bind = RENDER_BIND_INDEX_BUFFER
                 Width = idxBytes; Height = 1; ByteSize = idxBytes; UploadOffset = 0; UploadBytes = idxBytes }
               { ClientResId = 5; Target = RENDER_TARGET_BUFFER; Format = RENDER_FMT_R8_UNORM
                 Bind = RENDER_BIND_CONSTANT_BUFFER
                 Width = cbBytes; Height = 1; ByteSize = cbBytes; UploadOffset = 16; UploadBytes = cbBytes } |]
        // Negative security checks: bad opcode and unmapped foreign resource ID must fail closed.
        let badOpcode = [| 0x000000FF |]
        let badRes = [| (VIRGL_CCMD_CREATE_OBJECT ||| (VIRGL_OBJ_SURFACE <<< 8) ||| (5 <<< 16)); 1; 99; 1; 0; 0 |]
        let rejOp = vgpuSubmitUser3dFor seam 0 resources badOpcode uploadBuf rbBuf 0 = RENDER_ERR_BAD_OPCODE
        let rejRes = vgpuSubmitUser3dFor seam 0 resources badRes uploadBuf rbBuf 0 = RENDER_ERR_BAD_HANDLE
        let rejClean = seam.LiveResources = 0 && seam.PendingOps = 0
        let rejOk = rejOp && rejRes && rejClean
        putS (if rejOk then "[VIRGL3D] user3d rejection checks PASS\n" else "[VIRGL3D] user3d rejection checks FAIL\n")
        // Positive submission: real TGSI VS+FS, Z32F depth test, indexed draw, constbuf tint.
        kZero (bufAddrPtr rbBuf) (colorBytes * 1<bytes>)
        let stream = gfxProbeVirgl3dScene w h
        putS "[VIRGL3D] submitting words="; putd stream.Length; nl ()
        let rc = vgpuSubmitUser3dFor seam 0 resources stream uploadBuf rbBuf 0
        putS "[VIRGL3D] submit rc="; putd rc; nl ()
        let rbPtr = bufAddrPtr rbBuf
        let px x y = kRd32 rbPtr ((y * w + x) * 4<bytes>)
        let pClear = px 10 10
        let pCenter = px 160 120
        let pNearTop = px 100 70
        let pFarL = px 80 190
        let pFarR = px 240 190
        gfxLogPixel "clear" 10 10 pClear
        gfxLogPixel "center" 160 120 pCenter
        gfxLogPixel "nearTop" 100 70 pNearTop
        gfxLogPixel "farL" 80 190 pFarL
        gfxLogPixel "farR" 240 190 pFarR
        let pixOk =
            rc = RENDER_OK &&
            seam.LiveResources = 0 && seam.PendingOps = 0 &&
            gfxRgbNear pClear 20 31 56 4 &&
            gfxRgbNear pCenter 255 128 0 4 &&
            gfxRgbNear pNearTop 255 128 0 4 &&
            gfxRgbNear pFarL 0 128 255 4 &&
            gfxRgbNear pFarR 0 128 255 4
        putS (if pixOk then "[VIRGL3D] user3d Z32F indexed constbuf readback PASS\n" else "[VIRGL3D] user3d Z32F indexed constbuf readback FAIL\n")
        // Present the 320x240 rendered scene 2x scaled (640x480) centered on scanout for visual QMP inspection.
        let fb = gpuFbK ()
        let stride = gpuFbStride
        if not (kIsNull fb) && gpuFbWidth >= 640 && gpuFbHeight >= 480 then
            let ox = (gpuFbWidth - 640) / 2
            let oy = (gpuFbHeight - 480) / 2
            for y = 0 to gpuFbHeight - 1 do
                let row = kAdd fb (y * stride * 1<bytes>)
                for x = 0 to gpuFbWidth - 1 do
                    kWr32 row (x * 4<bytes>) 0x0A0E17
            for y = 0 to h - 1 do
                let r0 = kAdd fb (((oy + y * 2) * stride) * 1<bytes>)
                let r1 = kAdd fb (((oy + y * 2 + 1) * stride) * 1<bytes>)
                for x = 0 to w - 1 do
                    let c = px x y
                    let dx = (ox + x * 2) * 4<bytes>
                    kWr32 r0 dx c
                    kWr32 r0 (dx + 4<bytes>) c
                    kWr32 r1 dx c
                    kWr32 r1 (dx + 4<bytes>) c
            vgpuDoFlush 0 0 gpuFbWidth gpuFbHeight |> ignore
        bufRelease uploadBuf
        bufRelease rbBuf
        gfxProbeReport "virgl3d" (seamOk && rejOk && pixOk)

let private gfxRenderProofStart outer render mode renderEnv themeName =
    let struct (client, server) = gpuWirePort true false false "Depth triangles" 0 0 true
    let struct (wrong, wrongServer) = gpuWirePort false false false "" 0 0 true
    let servers = [| server; wrongServer |]
    let nested =
        if gpuPortAvailable outer && gpuPortAvailable client && gpuPortAvailable wrong then
            spawnWithEndpointWiring "nested-compositor" 0 (heapSize 16777216L<bytes>) 524288L<bytes>
                (fun owner ->
                    let parent = gpuBindPort outer owner
                    let child = gpuMoveServerPort server owner
                    let reject = gpuMoveServerPort wrongServer owner
                    if gpuPortAvailable parent && gpuServerPortMoved server child && gpuServerPortMoved wrongServer reject then
                        Some (parent, [| child; reject |], themeName)
                    else None) gfxRenderNested
        else 0L<procidentity>
    if nested = 0L<procidentity> then
        gpuClosePort outer
        gpuCloseServerPorts servers
    let app =
        if nested <> 0L<procidentity> then
            spawnWithEndpointWiring "render-probe" 0 (heapSize 1048576L<bytes>) 0L<bytes>
                (fun owner ->
                    let client = gpuBindPort client owner
                    let wrong = gpuBindPort wrong owner
                    let render = gpuBindPort render owner
                    if gpuPortAvailable client && gpuPortAvailable wrong &&
                       (mode <> RenderProbeVirgl || gpuPortAvailable render) then
                        let env = Option.map (fun worker -> CapRpc.wireClient worker owner false) renderEnv
                        Some (client, wrong, render, mode, env)
                    else None) gfxRenderProbeClient
        else 0L<procidentity>
    if app = 0L<procidentity> then
        gpuClosePort client
        gpuClosePort wrong
        gpuClosePort render
        gfxProbeReport "nested compositor and render process wiring" false

type GpuPresentation =
    | GpuDemoDesktop
    | GpuCompositorDemo
    | GpuSurfaceProof
    | GpuApplicationDesktop

let private readFrozenBytes (buf: FrozenBuf) : byte[] option =
    if buf = noFrozenBuf then None
    else
        let len = bufFrozenLength buf
        let scratch = pageAllocK ()
        if len <= 0 || kIsNull scratch then
            if not (kIsNull scratch) then pageFreeK scratch
            None
        else
            let out = Array.zeroCreate<byte> len
            let mutable off = 0
            let mutable ok = true
            while ok && off < len do
                let chunk = min (int pageBytes) (len - off)
                if not (bufFrozenCopyOut buf (off * 1<bytes>) scratch (chunk * 1<bytes>)) then
                    ok <- false
                else
                    for i = 0 to chunk - 1 do
                        out.[off + i] <- byte (kRd8 scratch (i * 1<bytes>))
                    off <- off + chunk
            pageFreeK scratch
            if ok then Some out else None

let private loadUiFontFace (buf: FrozenBuf) : Rbt.Renderer.Text.FontData option =
    if buf = noFrozenBuf then None
    elif not (bufFrozenTake buf) then failwith "gpu ui font grant"
    else
        let face =
            match readFrozenBytes buf with
            | None -> None
            | Some bytes ->
                if Rbt.Renderer.Pcf.isPcfData bytes then
                    Some (Rbt.Renderer.Text.loadPcf bytes)
                else
                    let registry = WebFont.create ()
                    let h = WebFont.register registry bytes
                    if h >= 3 then WebFont.scalableFace registry h else None
        bufFrozenRelease buf
        face

let private loadUiFonts (regBuf: FrozenBuf) (boldBuf: FrozenBuf) (wm2TitleBuf: FrozenBuf) (menuBuf: FrozenBuf) : DesktopHost.UiFonts option =
    let regOpt = loadUiFontFace regBuf
    let boldOpt = loadUiFontFace boldBuf
    let wm2Opt = loadUiFontFace wm2TitleBuf
    let menuOpt = loadUiFontFace menuBuf
    match regOpt with
    | None ->
        putS "[GPU-P] UI fonts fallback=embedded Noto Sans PCF\n"
        None
    | Some regFace ->
        let boldFace = boldOpt |> Option.defaultValue regFace
        let report role (face: Rbt.Renderer.Text.FontData option) fallback =
            putS " "; putS role; putS "="
            match face with
            | Some f ->
                match f.Face with
                | Rbt.Renderer.Text.ScalableFace _ -> putS "TrueType"
                | Rbt.Renderer.Text.BitmapFace _ -> putS "PCF"
            | None -> putS fallback
        putS "[GPU-P] UI fonts loaded (Fonts/1)"
        report "regular" regOpt "embedded"
        report "bold" boldOpt "regular"
        report "title" wm2Opt "default"
        report "menu" menuOpt "default"
        nl ()
        Some { DesktopHost.Regular = regFace; DesktopHost.Bold = boldFace; DesktopHost.Wm2Title = wm2Opt; DesktopHost.Menu = menuOpt }

let private gpuMain (root, capture, ports, inputs, consoleOutput, audioPort, firmware, demoA, demoB, presentation, outer, render, proof, renderEnv, uiRegFont, uiBoldFont, uiWm2TitleFont, uiMenuFont, themeName) =
    let audio = displayAudioState audioPort
    let uiFonts = loadUiFonts uiRegFont uiBoldFont uiWm2TitleFont uiMenuFont
    putS "[GPU-P] detect + bind in the GPU proc\n"
    gpuYieldOff <- 1
    gpuDetectAndBind root audio
    if gpuReady = 1 then
        gpuReportScanout root.Gop
        gpuScanAddr <- gpuFbK ()
        gpuScanStride <- gpuFbStride
        gpuScanW <- gpuFbWidth
        gpuScanH <- gpuFbHeight
        match presentation with
        | GpuSurfaceProof ->
            let renderer = gtBoot firmware 4
            fwClosePort firmware
            gpuIntelTestBlit renderer
        | _ ->
            let applications = presentation = GpuApplicationDesktop
            if not applications then gfxDemoScene ()
            let renderer = gtBoot firmware 0
            fwClosePort firmware
            if not applications then gfxAfterBind demoA demoB
            gpuPresentStart renderer
            gpuYieldOff <- 0
            gpuSliceT0 <- int64 (cycles ())
            if proof = RenderProbeVirgl3d then
                gfxRunVirgl3dProbe ()
                syncUntil Never deadlineNever |> ignore
            elif proof <> RenderProbeOff then
                gfxRenderProofStart outer render proof renderEnv themeName
            gpuProc capture ports inputs consoleOutput renderer audio applications uiFonts themeName
    else
        gpuYieldOff <- 0
        putS "[GPU-P] no display\n"
        fwClosePort firmware
        gpuCloseServerPorts ports
        Option.iter captureClosePorts capture
        gpuClosePort demoA
        gpuClosePort demoB
        gpuClosePort outer
        gpuClosePort render
        if proof <> RenderProbeOff then gfxProbeReport "no display" false


type GpuBootPorts = { Guest0: GpuPort; Guest1: GpuPort; Linux: GpuPort; Console: GpuPort }

let gpuStart (inputs: RecvEndpoint list) (consoleOutput: SendEndpoint) capture (audioPort: DisplayAudioPort) firmware guest0 guest1 mixed presentation renderEnv appFile (extra: GpuServerPort[]) (uiRegFont: FrozenBuf) (uiBoldFont: FrozenBuf) (uiWm2TitleFont: FrozenBuf) (uiMenuFont: FrozenBuf) (themeName: string) =
    let root = gpuDisplayRoot ()
    let proof = gfxRenderProbeMode ()
    let presentation = if proof = RenderProbeOff then presentation else GpuApplicationDesktop
    let demo = presentation = GpuCompositorDemo
    let applications = presentation = GpuApplicationDesktop
    let struct (demoA, demoInA) = gpuWirePort false false true "" 0 0 demo
    let struct (demoB, demoInB) = gpuWirePort false false true "" 0 0 demo
    let struct (guestA, guestInA) =
        if mixed then gpuWirePort true false false "ReactOS 1" (-72) (-48) guest0
        else gpuWirePort true false false (if applications then "Application 1" else "") 0 0 guest0
    let struct (guestB, guestInB) =
        if mixed then gpuWirePort true false false "ReactOS 2" 984 (-48) guest1
        else gpuWirePort true false false (if applications then "Application 2" else "") 448 72 guest1
    let struct (linux, linuxIn) = gpuWirePort true false false "Linux VM" 560 448 mixed
    let struct (console, consoleIn) = gpuWirePort false true false "" 0 0 (presentation <> GpuSurfaceProof)
    let struct (outer, outerIn) = gpuWirePort true false false "Nested compositor" 100 100 (proof = RenderProbeSoftware || proof = RenderProbeVirgl)
    let struct (render, ports) =
        if proof = RenderProbeVirgl then
            let struct (render, renderIn) = gpuWireRenderPort ()
            struct (render, [| demoInA; demoInB; guestInA; guestInB; consoleIn; linuxIn; outerIn; renderIn |])
        elif proof = RenderProbeSoftware then
            struct (gpuNoPort, [| demoInA; demoInB; guestInA; guestInB; consoleIn; linuxIn; outerIn |])
        else struct (gpuNoPort, [| demoInA; demoInB; guestInA; guestInB; consoleIn; linuxIn |])
    let struct (appClients, appServers) =
        if appFile <> 0L then AppHost.wire () else struct ([||], [||])
    let ports = if appServers.Length = 0 then ports else Array.append ports appServers
    let ports = if extra.Length = 0 then ports else Array.append ports extra
    let wire owner =
        let moved = Array.zeroCreate<GpuServerPort> ports.Length
        let mutable wired = true
        for i = 0 to ports.Length - 1 do
            let port = gpuMoveServerPort ports.[i] owner
            moved.[i] <- port
            if not (gpuServerPortMoved ports.[i] port) then wired <- false
        let keys = List.map (fun rx -> inputMoveRecv rx owner) inputs
        let keyOut = inputMoveSend consoleOutput owner
        let a = gpuMovePort demoA owner
        let b = gpuMovePort demoB owner
        let outer = gpuMovePort outer owner
        let render = gpuMovePort render owner
        let audio = if audioPort.Send = 0L<sendendpoint> then displayAudioAbsent else displayAudioMove audioPort owner
        let captured = Option.map (fun p -> captureMoveServer p owner) capture
        match fwMovePort firmware owner true with
        | Some fw when wired &&
                       (not demo || (gpuPortAvailable a && gpuPortAvailable b)) ->
            let regOk = uiRegFont = noFrozenBuf || bufFrozenShare uiRegFont owner
            let boldOk =
                if not regOk then false
                elif uiBoldFont = noFrozenBuf || bufFrozenShare uiBoldFont owner then true
                else
                    if uiRegFont <> noFrozenBuf then bufFrozenReclaim uiRegFont owner
                    false
            let titleOk =
                if not boldOk then false
                elif uiWm2TitleFont = noFrozenBuf || bufFrozenShare uiWm2TitleFont owner then true
                else
                    if uiBoldFont <> noFrozenBuf then bufFrozenReclaim uiBoldFont owner
                    if uiRegFont <> noFrozenBuf then bufFrozenReclaim uiRegFont owner
                    false
            let menuOk =
                if not titleOk then false
                elif uiMenuFont = noFrozenBuf || bufFrozenShare uiMenuFont owner then true
                else
                    if uiWm2TitleFont <> noFrozenBuf then bufFrozenReclaim uiWm2TitleFont owner
                    if uiBoldFont <> noFrozenBuf then bufFrozenReclaim uiBoldFont owner
                    if uiRegFont <> noFrozenBuf then bufFrozenReclaim uiRegFont owner
                    false
            if not menuOk then None
            else
                let env = Option.map (fun worker -> CapRpc.wireClient worker owner true) renderEnv
                Some (root, captured, moved, keys, keyOut, audio, fw, a, b, presentation, outer, render, proof, env, uiRegFont, uiBoldFont, uiWm2TitleFont, uiMenuFont, themeName)
        | _ -> None
    let pid = spawnWithEndpointWiring "gpu" 0 (heapSize 33554432L<bytes>) 524288L<bytes> wire gpuMain
    putS "[GPU] pid="
    putd (int (procIdentityPid pid))
    nl ()
    if pid = 0L<procidentity> then
        gpuCloseServerPorts ports
        gpuClosePort demoA
        gpuClosePort demoB
        gpuClosePort guestA
        gpuClosePort guestB
        gpuClosePort linux
        gpuClosePort console
        gpuClosePort outer
        gpuClosePort render
        kernelPanic "GPU endpoint wiring"
    if appFile <> 0L then AppHost.start appClients (AppHost.readPages appFile) [||]
    { Guest0 = guestA; Guest1 = guestB; Linux = linux; Console = console }

// Panic path (ap.fs): no closures, no locks; draws were already made to the
// scanout by the panic screen code.  virtio-gpu needs a transfer + flush to
// show them (best effort: the GPU proc may have been mid-command).
let gpuPanicFlush () =
    if gpuReady = 1 && gpuBackend = 1 then
        vgpuPanicPresent ()
