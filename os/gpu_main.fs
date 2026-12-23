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
    while endpointTryRecv stop = NOT_READY do
        let t0 = int64 (cycles ())
        yield_ ()
        let delta = int64 (cycles ()) - t0
        if delta > maxDelay then maxDelay <- delta
        rounds <- rounds + 1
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
    let mutable reaped = gpuReq c GPU_DEMO_REAPED 0 0 0 0
    while reaped = 0 && not (deadlinePassed timeout) do
        syncUntil Never (deadlineInMs 20L<ms>) |> ignore
        reaped <- gpuReq c GPU_DEMO_REAPED 0 0 0 0
    gfxCompLog "B reaped by the GPU proc" reaped
    gfxCompLog "A move to 160,180" (gpuReq c GPU_SURF_MOVE a 160 180 0)
    let mutable completed = 0
    for worker in workers do
        while worker <> 0L<procidentity> && not (rtProcRetired worker) && not (deadlinePassed timeout) do yield_ ()
        if rtProcRetired worker then completed <- completed + 1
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
        if gen = 12 then mdBind audio else intelBindScanout gen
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
            while int64 rogue <> 0L && not (rtProcRetired rogue) do yield_ ()
            let outside = gttCountNot shadow pitch expectedX expectedY 31 4 bg
            let inside = gttCountDiff source 128 2 3 shadow pitch (expectedX + 6) (expectedY + 4) 13 11
            let first = gpuComposeFlush port expectedX expectedY 31 19
            let front1 = intelLiveSurf ()
            let firstBad =
                gpuIntelTestScanout expectedX expectedY 31 4 bg +
                gpuIntelTestScanout (expectedX + 6) (expectedY + 4) 13 11 fg
            // The next accepted command stalls before copying. Its error
            // response must wait for quiescence, with no scanout change.
            let stopped = gtcSurfaceCopy gt src 128<bytes> 2 3 expectedX expectedY 13 11
            let unchanged = intelLiveSurf () = front1 && gttCountNot shadow pitch expectedX expectedY 31 4 bg = 0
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

let private gfxRenderProbeMode () =
    let key = fwcfgFind "opt/fsc/render-probe"
    if key = 0 then RenderProbeOff
    else
        fwcfgSel key
        match fwcfgByte () with
        | 115 -> RenderProbeSoftware // software
        | 118 -> RenderProbeVirgl    // virgl
        | _ ->
            putS "[RENDER-PROBE] expected software or virgl FAIL\n"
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
            let rejected = drawn && gfxProbeRejections client wrong stale sid serial first second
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

let private gfxRenderNested (outer, ports) =
    gpuNestedProc outer ports 320 240

let private gfxRenderProofStart outer render mode renderEnv =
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
                        Some (parent, [| child; reject |])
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
    | None -> None
    | Some regFace ->
        let boldFace = boldOpt |> Option.defaultValue regFace
        putS "[GPU-P] UI fonts loaded (Fonts/1) lucida="; putd (if wm2Opt.IsSome then 1 else 0); nl ()
        Some { DesktopHost.Regular = regFace; DesktopHost.Bold = boldFace; DesktopHost.Wm2Title = wm2Opt; DesktopHost.Menu = menuOpt }

let private gpuMain (root, capture, ports, inputs, consoleOutput, audioPort, firmware, demoA, demoB, presentation, outer, render, proof, renderEnv, uiRegFont, uiBoldFont, uiWm2TitleFont, uiMenuFont, themeName) =
    let audio = displayAudioState audioPort
    let uiFonts = loadUiFonts uiRegFont uiBoldFont uiWm2TitleFont uiMenuFont
    putS "[GPU-P] detect + bind in the GPU proc\n"
    gpuYieldOff <- 1
    gpuDetectAndBind root audio
    if gpuReady = 1 then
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
            gpuYieldOff <- 0
            gpuSliceT0 <- int64 (cycles ())
            if proof <> RenderProbeOff then gfxRenderProofStart outer render proof renderEnv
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

// Enumerate once at composition, before APs and the display process start.
let private gpuDisplayRoot () =
    let gi = bootGopInfo ()
    let gop =
        if kIsNull gi then None
        else Some { Base = paddrOf (kRd64 gi 0<bytes>); Width = kRd32 gi 16<bytes>
                    Height = kRd32 gi 20<bytes>; Pitch = kRd32 gi 24<bytes> * 4<bytes> }
    let mutable shared = []
    let mutable displays = []
    let mutable aperture = false
    for i in 0 .. pciCount () - 1 do
        let vendor = pciVendorOf i
        let device = pciDeviceOf i
        if vendor = 0x1AF4 && device = 0x1110 then shared <- pciEntBdf i :: shared
        if (pciClassOf i >>> 16) = 3 then
            let bdf = pciEntBdf i
            if vendor = 0x8086 && not aperture && IntelScanout.generation device <> 0 then
                intelAperInit bdf
                aperture <- true
            if vendor = 0x1002 then amdAperInit bdf device
            displays <- { Bdf = bdf; Vendor = vendor; Device = device; Revision = pciRevOf i } :: displays
    { Gop = gop; Shared = List.rev shared; Displays = List.rev displays }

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
    let struct (outer, outerIn) = gpuWirePort true false false "Nested compositor" 100 100 (proof <> RenderProbeOff)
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
        let _ = vgpuDoFlush 0 0 gpuFbWidth gpuFbHeight
        ()
