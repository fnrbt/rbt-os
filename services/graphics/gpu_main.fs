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

let private gfxCompTryWindow c = createWindow c 320 200 COMP_F_DECORATED 0 0 false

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
    | NativeWindow
    | NativeGpuWindow
    | RenderProbeSoftware
    | RenderProbeVirgl
    | RenderProbeVirgl3d

let private gfxRenderProbeMode () =
    let key = fwcfgFind "opt/fsc/render-probe"
    let native = fwcfgFind "opt/rbt-os/native-window"
    if native <> 0 then
        fwcfgSel native
        if fwcfgByte () = 103 then NativeGpuWindow else NativeWindow
    elif key = 0 then RenderProbeOff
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

module private VirglProof =
    open Rbt.Renderer.RenderStream

    // A readback may be scattered, so look up each pixel. An unreadable one
    // gives -1, which is no RGB color.
    let pixel handle offset =
        let p = bufAtK (bufH handle) offset 4
        if kIsNull p then -1 else kRd32 p 0<bytes> &&& 0xffffff

    // Only an explicit readback has CPU pixels. Never map a GPU image.
    let readable image width height =
        not (NativeRender.isImage image) && bufLen (NativeRender.buffer image) = width * height * 4

    // Compare the entire readback with the CPU pixel rules, including clipped
    // texture coordinates and transparent glyph holes. The second frame reuses
    // the same context with new texture dimensions, pixels and ink.
    let checkTextures gpu =
        let draw clear commands =
            NativeRender.drawReadback gpu 160 120 (fun serial -> encodeReadback serial 160 120 clear commands)
        let check w h scale ch ink =
            let clear = 0x14283c
            let backdrop = 0x804020
            let width = w * scale
            let height = h * scale
            let source x y =
                if (x + y) % 5 = 0 then 0u
                elif (x + 2*y) % 3 = 0 then 0x80302060u
                else 0xff000000u ||| uint32 ((x * 13 <<< 16) ||| (y * 17 <<< 8) ||| (x + y))
            let texture = Array.init (w * h) (fun i -> source (i % w) (i / w))
            let glyph =
                Array.init (fontW * fontH) (fun i ->
                    let bits = fontGlyphs.[ch * fontH + i / fontW]
                    if bits &&& (128 >>> (i % fontW)) <> 0 then 0xff000000u ||| uint32 ink else 0u)
            let commands =
                [| SetClip (12, 18, 136, 98)
                   FillRect (0, 0, 80, 120, backdrop)
                   Image (4, 8, 4 + width, 8 + height, w, h, texture)
                   Image (48, 20, 96, 116, fontW, fontH, glyph) |]
            let image = draw clear commands
            let mutable ok =
                match image with
                | Some frame -> readable frame 160 120
                | None -> false
            if ok then
                let pixels = NativeRender.buffer (Option.get image)
                for y = 0 to 119 do
                    for x = 0 to 159 do
                        let mutable color = clear
                        if x >= 12 && x < 136 && y >= 18 && y < 98 then
                            if x < 80 then color <- backdrop
                            if x < 4 + width && y < 8 + height then
                                let src = source ((x - 4) / scale) ((y - 8) / scale)
                                color <- int (Rbt.Renderer.PixelRaster.blend src (uint32 color)) &&& 0xffffff
                            if x >= 48 && x < 96 && y >= 20 then
                                let bits = fontGlyphs.[ch * fontH + (y - 20) / 6]
                                if bits &&& (128 >>> ((x - 48) / 6)) <> 0 then color <- ink
                        let actual = pixel pixels ((y * 160 + x) * 4)
                        if ok && actual <> color then
                            putS "[VIRGL] pixel "
                            putd x; putc 44; putd y
                            putS " expected="; putx32 color
                            putS " actual="; putx32 actual; nl ()
                            ok <- false
            Option.iter NativeRender.release image
            ok
        // The first image is legal; the second is one pixel short of its
        // extent. The whole batch must be refused and the lane stay usable.
        let reject () =
            let commands =
                [| Image (0, 0, 1, 1, 1, 1, Array.create 1 0xff000000u)
                   Image (0, 0, 160, 120, 32, 32, Array.create (32 * 32 - 1) 0xff000000u) |]
            let bad = draw 0 commands
            Option.iter NativeRender.release bad
            (encodeReadback 1 160 120 0 commands).Length = 0 && bad.IsNone && NativeRender.available gpu
        let passed = check 18 13 8 82 0xfab512 && reject () && check 11 8 11 66 0x23efad
        if passed then putS "[VIRGL] texture glyph pixels and reuse PASS\n"
        else putS "[VIRGL] texture glyph pixels and reuse FAIL\n"
        passed

// Check pixels through explicit readbacks, then return the same scene as an
// opaque GPU image. buf is an unrelated CPU frame that must stay unshared.
let private gfxProbeVirgl gpu buf =
    let check (image: NativeRender.Image option) expected =
        let width = int gfxProbeWidth
        let height = int gfxProbeHeight
        let mutable ok =
            match image with
            | Some frame -> bufRefs buf = 1 && VirglProof.readable frame width height
            | None -> false
        if ok then
            let target = NativeRender.buffer (Option.get image)
            for y = 0 to height - 1 do
                for x = 0 to width - 1 do
                    if VirglProof.pixel target ((y * width + x) * 4) <> expected x y then ok <- false
        ok
    // Change clips within one submission: a partially offscreen rectangle,
    // then a disjoint one. A dropped or stale scissor would show green.
    let changed =
        [| Rbt.Renderer.RenderStream.SetClip (-8, 18, 40, 135)
           Rbt.Renderer.RenderStream.FillRect (0, 0, 160, 120, gfxProbeRed)
           Rbt.Renderer.RenderStream.SetClip (180, -8, 275, 160)
           Rbt.Renderer.RenderStream.FillRect (0, 0, 160, 120, gfxProbeGreen) |]
    let commands =
        [| Rbt.Renderer.RenderStream.SetClip (14, 34, 118, 99)
           Rbt.Renderer.RenderStream.Triangle (30, 15, 30, 105, 130, 60, gfxProbeOrange)
           Rbt.Renderer.RenderStream.FillRect (-8, 81, 76, 99, 0x388cfa)
           Rbt.Renderer.RenderStream.FillRect (58, 90, 144, 110, 0x64de95) |]
    // Independent pixel-center test. All four scissor boundaries cut ink.
    let expected x y =
        let dy = if y < 60 then 119 - 2*y else 2*y - 119
        if x < 14 || x >= 118 || y < 34 || y >= 99 then gfxProbeClear
        elif x >= 58 && y >= 90 then 0x64de95
        elif x < 76 && y >= 81 then 0x388cfa
        elif x >= 30 && (259 - 2*x) * 45 > dy * 100 then gfxProbeOrange
        else gfxProbeClear
    let readback w h ops serial = Rbt.Renderer.RenderStream.encodeReadback serial w h gfxProbeClear ops
    let render w h = NativeRender.submitReadback gpu w h (fun serial -> readback w h commands serial)
    let draw ops = NativeRender.drawReadback gpu 160 120 (fun serial -> readback 160 120 ops serial)
    let checkCredits () =
        // A second submit must not steal the first receipt, nor may a
        // replayed fence consume the following successful submission.
        match render 161 121 with
        | None -> false
        | Some fence ->
            let busy = (render 160 120).IsNone
            let first = NativeRender.wait fence
            let second = render 160 120
            let stale = (NativeRender.wait fence).IsNone
            let other = Option.bind NativeRender.wait second
            let exhausted = draw commands
            let preserved =
                match first, other with
                | Some a, Some b ->
                    let p = NativeRender.buffer a
                    p <> NativeRender.buffer b &&
                    VirglProof.readable a 161 121 && VirglProof.readable b 160 120 &&
                    VirglProof.pixel p ((161 * 120 + 160) * 4) = gfxProbeClear &&
                    VirglProof.pixel p ((161 * 60 + 48) * 4) = gfxProbeOrange
                | _ -> false
            Option.iter NativeRender.release exhausted
            Option.iter NativeRender.release first
            Option.iter NativeRender.release other
            busy && stale && preserved && exhausted.IsNone && NativeRender.available gpu
    let valid = VirglProof.checkTextures gpu && checkCredits ()
    if not valid then None
    else
        let clipped = draw changed
        let clippedOk = check clipped (fun x y -> if x < 40 && y >= 18 then gfxProbeRed else gfxProbeClear)
        Option.iter NativeRender.release clipped
        let output = if clippedOk then draw commands else None
        let outputOk = check output expected
        Option.iter NativeRender.release output
        if not outputOk then None
        else
            let encode serial = Rbt.Renderer.RenderStream.encode serial 160 120 gfxProbeClear commands
            match NativeRender.draw gpu 160 120 encode with
            | None -> None
            | Some image ->
                if NativeRender.isImage image && bufRefs buf = 1 then Some image
                else
                    NativeRender.release image
                    None

let private gfxProbeCreate client =
    createWindow client (int gfxProbeWidth) (int gfxProbeHeight)
        (COMP_F_OPAQUE ||| COMP_F_DECORATED ||| COMP_F_RESIZABLE) 12 28 false

let private gfxProbeConfigure client sid =
    let deadline = deadlineInMs 4000L<ms>
    let events = gpuClientEvents client
    let mutable waiting = true
    let mutable serial = -1
    let mutable states = 0
    while waiting && not (deadlinePassed deadline) do
        let n = syncUntil events deadline
        let m = gpuClientReadEvent client n
        if m <= 0 then waiting <- false
        else
            let p = msgPayloadK m
            if n = COMP_EV_CONFIGURE_SIZE && compMsgOk p COMP_EV_CONFIGURE_HDR = 1 then
                let q = kStruct<CompEvConfigure> p
                if q.Sid = sid then
                    if q.W = int gfxProbeWidth && q.H = int gfxProbeHeight then
                        serial <- q.Serial
                        states <- q.States
                    waiting <- false
            msgRelease m
    struct (serial, states)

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
    let struct (port, server) = wireWindowFactory "" 0 0 true
    let reply = gpuServerResp server
    let request = gpuServerReq server
    let buffers = Array.init 4 (fun _ -> bufAllocTry 64)
    let mutable ok = endpointTrySend reply 3 = 1
    for buf in buffers do
        if buf = 0 then ok <- false
    if ok then
        let client = gpuOpen port
        let events = gpuFrameEvents client
        let post sid i = gpuQueueFrame client sid 1 buffers.[i] 16 1 1 1 1
        let receive sid i damage =
            match WireIpc.receive request (endpointTryRecv request) with
            | None -> false
            | Some frame ->
                let matched =
                    match Graphics.RequestCodec.tryDecode frame with
                    | Some (Graphics.Present q) ->
                        WireIpc.handle q.Image = buffers.[i] && q.Sid = sid &&
                        q.Dx = damage && q.Dy = damage && q.Dw = damage && q.Dh = damage
                    | _ -> false
                WireIpc.discard frame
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

let private gfxProbeKeepWindow client sid =
    let events = gpuClientEvents client
    let mutable serving = true
    while serving do
        let n = syncUntil events deadlineNever
        let m = gpuClientReadEvent client n
        if m <= 0 then serving <- false
        else
            let p = msgPayloadK m
            if n = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then
                let q = kStruct<CompEvClose> p
                if q.Sid = sid then serving <- false
            elif n = COMP_EV_KEY_SIZE && compMsgOk p COMP_EV_KEY_HDR = 1 then
                let q = kStruct<CompEvKey> p
                if q.Sid = sid && q.Code = 30 && q.Value = 1 then putS "[NEST] key delivered\n"
            msgRelease m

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
        Option.iter Render.close renderPort
    else
        // Recreate a window in the same lane; configure records from the
        // discarded generation can still be queued on the event endpoint.
        // Exercise both grants against the real server before the visible
        // window exists. Use the same process for both to catch PID-based checks.
        let a = gfxProbeCreate wrong
        let b = gfxProbeCreate wrong
        let factoryPort = windowFactory wrong
        let popup = factoryPort.Popup(a, 48, 48, COMP_F_OPAQUE, 10, 10)
        let fourth = gfxProbeCreate wrong
        let factory =
            a >= 0 && b >= 0 && a <> b && popup >= 0 && fourth >= 0 &&
            gfxProbeCreate wrong = -1 && gpuDestroyWindow wrong popup &&
            gpuDestroyWindow wrong fourth && gpuDestroyWindow wrong b && gpuDestroyWindow wrong a &&
            factoryPort.Popup(a, 48, 48, COMP_F_OPAQUE, 0, 0) = -1
        let stale = gfxProbeCreate client
        let isolated =
            stale >= 0 && gfxProbeCreate client = -1 &&
            gpuReq client GPU_SURF_CREATE 0 0 40 40 = -1 && not (gpuDestroyWindow wrong stale) &&
            factoryPort.Popup(stale, 48, 48, COMP_F_OPAQUE, 0, 0) = -1 &&
            (windowFactory client).Create(48, 48, COMP_F_OPAQUE, 0, 0) = -1 &&
            displayBrightness client -1 = -1
        gfxProbeReport "window and factory authority" (factory && isolated)
        let sid = if stale >= 0 && gpuDestroyWindow client stale then gfxProbeCreate client else -1
        let struct (serial, states) =
            if sid >= 0 && sid <> stale then gfxProbeConfigure client sid else struct (-1, 0)
        if serial < 0 then
            gfxProbeReport "window create/configure" false
            Option.iter Render.close renderPort
        else
            let first = bufAllocTry (int gfxProbeBytes)
            let second = bufAllocTry (int gfxProbeBytes)
            let drawn = factory && isolated && first <> 0 && second <> 0 && gfxProbeSoftwareFrame client sid serial first false false renderer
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
                    let gpu = Option.map NativeRender.connect renderPort
                    let image =
                        match gpu with
                        | Some context when rejected && released && NativeRender.available context ->
                            gfxProbeVirgl context first
                        | _ -> None
                    gfxProbeReport "VirGL scissor pixels" image.IsSome
                    // The detached grant outlives its rendering context. The
                    // child window needs no access to the device's timeline.
                    Option.iter NativeRender.close gpu
                    let drawn =
                        match image with
                        | None -> false
                        | Some frame ->
                            let sent = NativeRender.present client sid serial frame
                            NativeRender.release frame
                            sent && not (NativeRender.present client sid serial frame) &&
                            gpuFinishFrames client (deadlineInMs 4000L<ms>) && bufRefs second = 1
                    gfxProbeReport "fenced image export and credit reuse" drawn
                    gfxProbeReport "nested VirGL" drawn
                    drawn
                else
                    if rejected && released then
                        NativeWindowHost.runProbe client sid serial states (int gfxProbeWidth) (int gfxProbeHeight) renderer first second
                    else gfxProbeReport "nested software" false
                    false
            if ready then gfxProbeKeepWindow client sid
            gpuDestroyWindow client sid |> ignore
            if first <> 0 then bufRelease first
            if second <> 0 then bufRelease second
    gpuClose wrong
    gpuClose client
    Option.iter boxRelease renderer

let private gfxRenderNested (outer, ports, w, h, themeName) =
    gpuNestedProc outer ports w h themeName

let private gfxSpawnDesktop outer (ports: GpuServerPort[]) w h themeName =
    let id =
        if gpuPortAvailable outer then
            spawnWithEndpointWiring "nested-compositor" 0 (heapSize 16777216L<bytes>) 524288L<bytes>
                (fun owner ->
                    let parent = gpuBindPort outer owner
                    let moved = Array.map (fun port -> gpuMoveServerPort port owner) ports
                    let mutable ok = gpuPortAvailable parent
                    for i = 0 to ports.Length - 1 do
                        if not (gpuServerPortMoved ports.[i] moved.[i]) then ok <- false
                    if ok then Some (parent, moved, w, h, themeName) else None) gfxRenderNested
        else 0L<procidentity>
    if id = 0L<procidentity> then
        gpuClosePort outer
        gpuCloseServerPorts ports
    id

let private gfxChannelNear actual expected tol =
    let d = if actual > expected then actual - expected else expected - actual
    d <= tol

let private gfxRgbNear px er eg eb tol =
    let r = (px >>> 16) &&& 0xFF
    let g = (px >>> 8) &&& 0xFF
    let b = px &&& 0xFF
    px >= 0 && gfxChannelNear r er tol && gfxChannelNear g eg tol && gfxChannelNear b eb tol

let private gfxLogPixel label x y px =
    putS "[VIRGL3D] px "
    putS label; putS " ("; putd x; putc 44; putd y; putS ")="
    putx32 (px &&& 0xFFFFFF); nl ()

// Show a 320x240 readback at twice its size, centered on the scanout.
let private gfxShowScene pixels w h =
    let fb = gpuFbK ()
    let stride = gpuFbStride
    if not (kIsNull fb) && gpuFbWidth >= w * 2 && gpuFbHeight >= h * 2 then
        let ox = (gpuFbWidth - w * 2) / 2
        let oy = (gpuFbHeight - h * 2) / 2
        for y = 0 to gpuFbHeight - 1 do
            let row = kAdd fb (y * stride * 1<bytes>)
            for x = 0 to gpuFbWidth - 1 do
                kWr32 row (x * 4<bytes>) 0x0A0E17
        for y = 0 to h - 1 do
            let r0 = kAdd fb (((oy + y * 2) * stride) * 1<bytes>)
            let r1 = kAdd fb (((oy + y * 2 + 1) * stride) * 1<bytes>)
            for x = 0 to w - 1 do
                let c = VirglProof.pixel pixels ((y * w + x) * 4)
                let dx = (ox + x * 2) * 4<bytes>
                kWr32 r0 dx c
                kWr32 r0 (dx + 4<bytes>) c
                kWr32 r1 dx c
                kWr32 r1 (dx + 4<bytes>) c
        vgpuDoFlush 0 0 gpuFbWidth gpuFbHeight |> ignore

let private gfxCheckScene pixels w =
    let px x y = VirglProof.pixel pixels ((y * w + x) * 4)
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
    gfxRgbNear pClear 20 31 56 4 &&
    gfxRgbNear pCenter 255 128 0 4 &&
    gfxRgbNear pNearTop 255 128 0 4 &&
    gfxRgbNear pFarL 0 128 255 4 &&
    gfxRgbNear pFarR 0 128 255 4

// The render worker compiles the scene's RGIR shaders and draws two depth-tested
// indexed triangles with a uniform tint. This process only submits the frame and
// checks the readback: it builds no GPU commands. The frame presents nothing, so
// its readback has no extent and drawReadback must check the byte length. `scene`
// is that frame, read by the boot process, or empty.
let private gfxRunVirgl3dProbe (render: Render.Port option) (scene: byte[]) =
    bufCapStrict ()
    let w = 320
    let h = 240
    let seamOk = vgpuCheckRenderSeam ()
    gfxProbeReport "render seam" seamOk
    // The worker renders in software without VirGL. That must not pass here.
    let accelerated = vgpuUsesVirgl ()
    if not accelerated then putS "[VIRGL3D] VirGL unavailable FAIL\n"
    if scene.Length = 0 then putS "[VIRGL3D] render scene missing or invalid FAIL\n"
    let pixOk =
        match render with
        | None ->
            putS "[VIRGL3D] no render lane FAIL\n"
            false
        | Some port ->
            let gpu = NativeRender.connect port
            let image =
                if not accelerated || scene.Length = 0 then None
                else
                    putS "[VIRGL3D] submitting bytes="; putd scene.Length; nl ()
                    NativeRender.drawReadback gpu w h (fun _ -> scene)
            let ok =
                match image with
                | None ->
                    if accelerated && scene.Length > 0 then putS "[VIRGL3D] render FAIL\n"
                    false
                | Some frame ->
                    let readable = VirglProof.readable frame w h
                    if not readable then putS "[VIRGL3D] readback shape FAIL\n"
                    let correct = readable && gfxCheckScene (NativeRender.buffer frame) w
                    if readable then gfxShowScene (NativeRender.buffer frame) w h
                    NativeRender.release frame
                    correct
            NativeRender.close gpu
            ok
    putS (if pixOk then "[VIRGL3D] render Z32F indexed uniform readback PASS\n" else "[VIRGL3D] render Z32F indexed uniform readback FAIL\n")
    gfxProbeReport "virgl3d" (seamOk && accelerated && pixOk)

let private gfxDesktopParent outer themeName deep =
    let parent =
        if deep then
            let struct (child, server) = wireWindow "Inner desktop" 60 60 true
            if gpuPortAvailable child && gfxSpawnDesktop outer [| server |] 480 360 themeName <> 0L<procidentity> then child
            else
                if not (gpuPortAvailable child) then gpuClosePort outer
                gpuClosePort child
                gpuNoPort
        else outer
    parent

// Both starters own the render lane until a client process has taken it.
let private gfxStartWindow outer (render: Render.Port option) themeName deep trace =
    let parent = gfxDesktopParent outer themeName deep
    let struct (window, server) = wireWindow "Application" 12 28 true
    let protectedServer = { server with CanPresentCandidates = true }
    if gfxSpawnDesktop parent [| protectedServer |] 416 288 themeName = 0L<procidentity> then
        gpuClosePort window
        Option.iter Render.close render
    else NativeWindowHost.spawn window render 320 200 trace |> ignore

let private gfxRenderProofStart outer (render: Render.Port option) mode renderEnv themeName deep =
    let parent = gfxDesktopParent outer themeName deep
    let struct (client, server) = wireWindow "Depth triangles" 0 0 true
    let struct (wrong, wrongServer) = wireWindowFactory "" 0 0 true
    let servers = [| server; wrongServer |]
    let nested =
        if gpuPortAvailable client && gpuPortAvailable wrong then
            gfxSpawnDesktop parent servers 320 240 themeName
        else
            gpuClosePort parent
            gpuCloseServerPorts servers
            0L<procidentity>
    let app =
        if nested <> 0L<procidentity> then
            // Encoded frames carry shaders and texture pixels in managed arrays.
            spawnWithEndpointWiring "render-probe" 0 (heapSize 8388608L<bytes>) 0L<bytes>
                (fun owner ->
                    let client = gpuBindPort client owner
                    let wrong = gpuBindPort wrong owner
                    let render = Option.bind (Render.move owner false) render
                    if gpuPortAvailable client && gpuPortAvailable wrong &&
                       (mode <> RenderProbeVirgl || Option.isSome render) then
                        let env = Option.map (fun worker -> CapRpc.wireClient worker owner false) renderEnv
                        Some (client, wrong, render, mode, env)
                    else None) gfxRenderProbeClient
        else 0L<procidentity>
    if app = 0L<procidentity> then
        gpuClosePort client
        gpuClosePort wrong
        Option.iter Render.close render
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
        if len <= 0 then None else bufFrozenSliceBytes buf 0 len

let private loadUiFontFace (registry: WebFont.Registry) (buf: FrozenBuf) : Rbt.Renderer.Text.FontData option =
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
                    let h = WebFont.register registry bytes
                    if h >= 3 then WebFont.scalableFace registry h else None
        bufFrozenRelease buf
        face

let private loadUiFonts (regBuf: FrozenBuf) (boldBuf: FrozenBuf) (wm2TitleBuf: FrozenBuf) (menuBuf: FrozenBuf) : DesktopHost.UiFonts option =
    let registry = WebFont.create ()
    let regOpt = loadUiFontFace registry regBuf
    let boldOpt = loadUiFontFace registry boldBuf
    let wm2Opt = loadUiFontFace registry wm2TitleBuf
    let menuOpt = loadUiFontFace registry menuBuf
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

let private gpuMain (root, capture, ports, inputs, consoleOutput, audioPort, firmware, demoA, demoB, presentation, outer, render: Render.Port option, scene: Render.Port option, proof, probeScene: byte[], deep, trace, renderEnv, uiRegFont, uiBoldFont, uiWm2TitleFont, uiMenuFont, desktopArt: FrozenBuf[], themeName, overlayFactory: (struct (int * int * DesktopHost.UiFonts option * string) -> HostedOverlay option) option) =
    gcDisableIdle ()
    let audio = displayAudioState audioPort
    if desktopArt.Length > 0 then DesktopArt.take desktopArt
    Composit.Shell.PrismSurface.setArtProvider DesktopArt.wallpaper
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
            // The display is bound, so the worker can now use the device. It
            // submits from its own process and never waits for gpuProc.
            if proof = RenderProbeVirgl3d then
                gfxRunVirgl3dProbe render probeScene
                syncUntil Never deadlineNever |> ignore
            elif proof = NativeGpuWindow && Option.isNone render then
                // Never pass off a software window as the accelerated one.
                gpuClosePort outer
                gfxProbeReport "native GPU window" false
            elif proof = NativeWindow || proof = NativeGpuWindow then
                gfxStartWindow outer render themeName deep trace
            elif proof <> RenderProbeOff then
                gfxRenderProofStart outer render proof renderEnv themeName deep
            let overlay =
                match overlayFactory with
                | Some mk -> mk (struct (gpuFbWidth, gpuFbHeight, uiFonts, themeName))
                | None -> None
            gpuProcWithOverlay capture ports inputs consoleOutput renderer audio applications uiFonts themeName scene overlay
    else
        gpuYieldOff <- 0
        putS "[GPU-P] no display\n"
        fwClosePort firmware
        gpuCloseServerPorts ports
        Option.iter captureClosePorts capture
        gpuClosePort demoA
        gpuClosePort demoB
        gpuClosePort outer
        Option.iter Render.close render
        Option.iter Render.close scene
        if proof <> RenderProbeOff then gfxProbeReport "no display" false


type GpuBootPorts = { Guest0: GpuPort; Guest1: GpuPort; Linux: GpuPort; Console: GpuPort }

let gpuStartWithOverlay (overlayFactory: (struct (int * int * DesktopHost.UiFonts option * string) -> HostedOverlay option) option) (desktopArt: FrozenBuf[]) (inputs: RecvEndpoint list) (consoleOutput: SendEndpoint) capture (audioPort: DisplayAudioPort) firmware guestGrant guest0 guest1 mixed presentation (startWorker: int -> Render.Port[]) (readScene: unit -> byte[]) renderEnv appFile (extra: GpuServerPort[]) (uiRegFont: FrozenBuf) (uiBoldFont: FrozenBuf) (uiWm2TitleFont: FrozenBuf) (uiMenuFont: FrozenBuf) (themeName: string) =
    let root = gpuDisplayRoot ()
    let proof = gfxRenderProbeMode ()
    let trace =
        if proof = NativeWindow || proof = NativeGpuWindow then
            let key = fwcfgFind "opt/rbt-os/ime-trace"
            if key = 0 then false
            else
                fwcfgSel key
                fwcfgByte () = 49
        else false
    let deep =
        if proof = RenderProbeOff then false
        else
            let key = fwcfgFind "opt/fsc/render-depth"
            if key = 0 then false
            else
                fwcfgSel key
                fwcfgByte () = 50
    // Read here, in the caller's process. The GPU process gets a bounded copy.
    let probeScene : byte[] = if proof = RenderProbeVirgl3d then readScene () else Array.zeroCreate<byte> 0
    let presentation = if proof = RenderProbeOff then presentation else GpuApplicationDesktop
    let demo = presentation = GpuCompositorDemo
    let applications = presentation = GpuApplicationDesktop
    let struct (demoA, demoInA) = wireGraphics Presentation.Grant.Demo "" 0 0 demo
    let struct (demoB, demoInB) = wireGraphics Presentation.Grant.Demo "" 0 0 demo
    let struct (guestA, guestInA) =
        if mixed then wireGraphics guestGrant "ReactOS 1" (-72) (-48) guest0
        else wireGraphics guestGrant (if applications then "Application 1" else "") 0 0 guest0
    let struct (guestB, guestInB) =
        if mixed then wireGraphics guestGrant "ReactOS 2" 984 (-48) guest1
        else wireGraphics guestGrant (if applications then "Application 2" else "") 448 72 guest1
    // Boot firmware alone selects which Windows application halves get a clipboard.
    let struct (pasteA, pasteB) =
        if applications && not mixed && guest0 && guest1
           && guestGrant = Presentation.Grant.Window && proof = RenderProbeOff then
            let key = fwcfgFind "opt/fsc/win-paste"
            if key <> 0 && fwcfgFind "opt/fsc/win-probe" <> 0
               && fwcfgFind "opt/fsc/win-left" <> 0 && fwcfgFind "opt/fsc/win-right" <> 0 then
                // Select last: every fwcfgFind moves the selector. Reads past the end return 0.
                fwcfgSel key
                match fwcfgBE 4 with
                | 0x6C656674 when fwcfgByte () = 0 -> struct (true, false)                         // "left"
                | 0x72696768 when fwcfgByte () = 0x74 && fwcfgByte () = 0 -> struct (false, true)  // "right"
                | 0x626F7468 when fwcfgByte () = 0 -> struct (true, true)                          // "both"
                | _ -> struct (false, false)
            else struct (false, false)
        else struct (false, false)
    // Shadow the pairs, so the move, the result and the cleanup all use the granted ones.
    let struct (guestA, guestInA) =
        if pasteA then gpuGrantPaste guestA guestInA else struct (guestA, guestInA)
    let struct (guestB, guestInB) =
        if pasteB then gpuGrantPaste guestB guestInB else struct (guestB, guestInB)
    let struct (linux, linuxIn) = wireWindow "Linux VM" 560 448 mixed
    let struct (console, consoleIn) = wireGraphics Presentation.Grant.Display "" 0 0 (presentation <> GpuSurfaceProof)
    let nested = proof <> RenderProbeOff && proof <> RenderProbeVirgl3d
    let struct (outer, outerIn) = wireWindow "Nested compositor" 100 100 nested
    let ports =
        if nested then [| demoInA; demoInB; guestInA; guestInB; consoleIn; linuxIn; outerIn |]
        else [| demoInA; demoInB; guestInA; guestInB; consoleIn; linuxIn |]
    // One worker serves both lanes. The 3D probe never reaches gpuProc, so it
    // needs no scene lane. The worker is started here, in the caller's process:
    // only the lanes cross into the GPU process.
    let sceneLanes = if applications && proof <> RenderProbeVirgl3d then 1 else 0
    let probeLanes = if proof = RenderProbeVirgl || proof = NativeGpuWindow || proof = RenderProbeVirgl3d then 1 else 0
    let wanted = sceneLanes + probeLanes
    let lanes : Render.Port[] = if wanted = 0 then [||] else startWorker wanted
    let started = wanted > 0 && lanes.Length = wanted
    // Without a worker the desktop composes on the CPU.
    let scene = if started && sceneLanes = 1 then Some lanes.[0] else None
    let render = if started && probeLanes = 1 then Some lanes.[sceneLanes] else None
    if probeLanes = 1 && not started then gfxProbeReport "render worker lane" false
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
        // The probe lane moves once more, to its client. The scene lane stays.
        let probeLane = Option.bind (Render.move owner true) render
        let sceneLane = Option.bind (Render.move owner false) scene
        // A lost scene lane only means composing on the CPU, so it cannot stop boot.
        if Option.isSome probeLane <> Option.isSome render then wired <- false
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
                let sharedArt = DesktopArt.share desktopArt owner
                Some (root, captured, moved, keys, keyOut, audio, fw, a, b, presentation, outer, probeLane, sceneLane, proof, probeScene, deep, trace, env, uiRegFont, uiBoldFont, uiWm2TitleFont, uiMenuFont, sharedArt, themeName, overlayFactory)
        | _ -> None
    // The process itself detects the display (up to 5K 5120x2880); wallpaper &
    // blurred atlases live off-heap in FrozenBuf so the copying heap stays 32 MiB.
    let gpuCpu = if rtOnlineCpus > 2 then 2 elif rtOnlineCpus > 1 then 1 else 0
    let pid = spawnWithEndpointWiring "gpu" gpuCpu (gpuDesktopHeap themeName 5120 2880) 524288L<bytes> wire gpuMain
    putS "[GPU] pid="
    putd (int (procIdentityPid pid))
    nl ()
    // Closes only what did not move: the tokens of a moved lane are stale here.
    Option.iter Render.close scene
    DesktopArt.releaseAll desktopArt
    if pid = 0L<procidentity> then
        gpuCloseServerPorts ports
        gpuClosePort demoA
        gpuClosePort demoB
        gpuClosePort guestA
        gpuClosePort guestB
        gpuClosePort linux
        gpuClosePort console
        gpuClosePort outer
        Option.iter Render.close render
        kernelPanic "GPU endpoint wiring"
    if appFile <> 0L then AppHost.start appClients (AppHost.readPages appFile) [||]
    { Guest0 = guestA; Guest1 = guestB; Linux = linux; Console = console }

let gpuStart inputs consoleOutput capture audioPort firmware guestGrant guest0 guest1 mixed presentation startWorker readScene renderEnv appFile extra uiRegFont uiBoldFont uiWm2TitleFont uiMenuFont themeName =
    gpuStartWithOverlay None [||] inputs consoleOutput capture audioPort firmware guestGrant guest0 guest1 mixed presentation startWorker readScene renderEnv appFile extra uiRegFont uiBoldFont uiWm2TitleFont uiMenuFont themeName

// Panic path (ap.fs): no closures, no locks; draws were already made to the
// scanout by the panic screen code.  virtio-gpu needs a transfer + flush to
// show them (best effort: the GPU proc may have been mid-command).
let gpuPanicFlush () =
    if gpuReady = 1 && gpuBackend = 1 then
        vgpuPanicPresent ()
