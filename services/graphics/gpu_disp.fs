[<AutoOpen>]
module GpuDisp

// ============================================================================
// Backend dispatch (track J): direct calls on the bound backend, no closures.
// Placed after every backend file.  Everything that draws (gfx.fs, the
// compositor) calls these; only the GPU proc does, after it has bound.
// ============================================================================

// Both boot compositions enumerate on the BSP, before APs copy IA32_PAT.
let private gpuMapGop () =
    let gi = bootGopInfo ()
    if kIsNull gi then None
    else
        let addr = kRd64 gi 0<bytes>
        let w = kRd32 gi 16<bytes>
        let h = kRd32 gi 20<bytes>
        let stride = kRd32 gi 24<bytes>
        let size = int64 stride * int64 h * 4L
        if addr <= 0L || w <= 0 || h <= 0 || stride < w || stride > 536870911 ||
           size > 2147483647L || size > kRd64 gi 8<bytes> || addr > 0x800000000000L - size then
            putS "[GPU] invalid GOP framebuffer range\n"
            None
        else
            let p = paddrOf addr
            let fb = kvaOfPaddr p
            let bytes = size * 1L<bytes>
            let mapped =
                if intelIsAper fb = 1 && kDiff fb intelAper + bytes <= intelAperBytes * 1L<bytes> then true
                elif pageMapWcEarly p bytes <> kptrNull then true
                else
                    putS "[GPU] GOP WC unavailable; checking identity fallback\n"
                    pageMapIdentityRangeP p (int size) = 1 && pageIdentityPat fb bytes <> -1
            if mapped then Some { Base = p; Width = w; Height = h; Pitch = stride * 4<bytes> }
            else
                putS "[GPU] GOP has no writable identity mapping\n"
                None

let gpuDisplayRoot () =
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
    { Gop = gpuMapGop (); Shared = List.rev shared; Displays = List.rev displays }

let private gpuPatName kind =
    match kind with
    | 0 -> "UC"
    | 1 -> "WC"
    | 4 -> "WT"
    | 5 -> "WP"
    | 6 -> "WB"
    | 7 -> "UC-"
    | -2 -> "mixed"
    | _ -> "unknown"

let mutable private boundDisplay = -1
let mutable private scanoutKind = 0
let displayPci () = boundDisplay
let displayDriver () =
    match scanoutKind with
    | 1 -> "Intel takeover"
    | 2 -> "virtio"
    | 3 -> "FSGP"
    | 4 -> "Intel aperture"
    | 5 -> "AMD primary"
    | 6 -> "GOP"
    | 7 -> "BGA"
    | _ -> "not initialized"

// Report the bound route, not the PCI candidate. In particular Gen12 and
// AMD can leave the firmware plane live without changing gpuBackend.
let gpuReportScanout (gop: GopScanout option) =
    let fb = gpuFbK ()
    let bytes = int64 gpuFbStride * int64 gpuFbHeight * 1L<bytes>
    let firmware = match gop with Some info -> fb = kvaOfPaddr info.Base | None -> false
    scanoutKind <-
        if intelDispOn = 1 then 1
        elif vgpuBound = 1 then 2
        elif fakeGpuActive () = 1 then 3
        elif gpuBackend = 6 then 4
        elif gpuBackend = 3 then 5
        elif firmware then 6
        else 7
    if scanoutKind <> 6 then boundDisplay <- int (bdfOf gpuPciBus gpuPciDev gpuPciFunc)
    let draw = pageIdentityPat fb bytes
    putS "[GPU] bound="
    putS (displayDriver ())
    putS " mode="; putd gpuFbWidth; putc 120; putd gpuFbHeight
    putS " pitch="; putd gpuFbStride
    putS " draw-PAT="; putS (gpuPatName draw)
    if intelDispOn = 1 then
        putS " scanout-PAT="
        putS (gpuPatName (pageIdentityPat intelFbCpu0 (int64 intelFbBytes * 1L<bytes>)))
        putc 47
        putS (gpuPatName (pageIdentityPat intelFbCpu1 (int64 intelFbBytes * 1L<bytes>)))
    nl ()

let mutable private gpuAsync = false
let mutable private gpuGtReady = false
let mutable private gpuGtBack = -1
let mutable private gpuGtDue = deadlineNever
let mutable private gpuGtReply = NOT_READY
let mutable private gpuGtStart = 0L<us>
let mutable private gpuGtMax = 0L<us>
let mutable private gpuGtCompleted = 0
let mutable private gpuGtScene = false
let mutable private gpuGtRecovering = false
let mutable private gpuGtSources = 0
let mutable private gpuGtComposes = 0
let mutable private gpuGtVerify = false
let mutable private gpuGtCheckBack = -1
let mutable private gpuGtCheckSources = 0

// The scene compositor owns the persistent linear snapshot between fences.
// Keep the submitted damage separate from Intel's next-flip repair set.
let private gpuSubmitted () = kAdd gpuDirtyRegions (3 * gpuRegionBytes)
let gpuBcsReady () = gpuGtReady && intelDirectSlot < 0
let gpuRcsReady () = gpuBcsReady () && gtIsGen9Device gpuPciDid
let gpuBcsIdle () = gpuGtBack < 0 && intelFlipPending < 0
let gpuBcsVerify () = gpuGtVerify

let gpuUploadStats () = struct (gpuGtReady, gpuGtCompleted, int64 gpuGtMax)

let gpuPresentStart (port: GtSurfacePort option) =
    if intelDispOn = 1 then
        gpuAsync <- true
        gpuGtVerify <- fwcfgFind "opt/fsc/gtcompose" <> 0
        putS (if port.IsSome then "[GPU] async flip; CPU until BCS ready\n" else "[GPU] async flip; CPU upload\n")
    elif vgpuBound = 1 then
        vgpuPresentStart ()
        gpuAsync <- true

let gpuPresentEvent port =
    let flip =
        if intelMsiOn = 1 then
            // A synchronous link restore may consume a shared IRQ while
            // another port's pulse is latched. Keep that level observable.
            if gpuBackend = 2 && mdCoreUp = 1 then
                let hpd () = mdHpdOn = 1 && mdHpdStarted = 1 && (kRd64 intelIrqFlag 16<bytes> <> 0L || kRd64 intelIrqFlag 24<bytes> <> 0L)
                Choose(WaitIrq intelFlipWake, Signaled hpd)
            else WaitIrq intelFlipWake
        elif vgpuBound = 1 then vgpuPresentEvent ()
        else Never
    match port with
    | None -> flip
    | Some gt ->
        let completed =
            Wrap(gtcPresentEvent gt, fun reply ->
                gpuGtReply <- reply
                reply)
        Choose(completed, flip)

let gpuHotplugService audio =
    match audio with
    | Some device when gpuBackend = 2 && mdCoreUp = 1 -> mdHpdService device
    | _ -> ()

let gpuAudioEvent (audio: DisplayAudio option) =
    match audio with
    | Some a when gpuBackend = 2 && mdCoreUp = 1 && int64 a.Wire.Receive <> 0L ->
        endpointRecvEvent a.Wire.Receive
    | _ -> Never

let gpuPresentDeadline due =
    if vgpuBound = 1 then deadlineEarliest due (vgpuPresentDeadline ())
    else deadlineEarliest (deadlineEarliest due intelScanoutDue) (deadlineEarliest gpuGtDue intelFlipDue)

// The optional differential check runs only once the flip IRQ confirms the
// submitted plane is live. Compare the CPU reference with real scanout memory.
let private gpuCheckScene () =
    let slot = gpuGtCheckBack
    gpuGtCheckBack <- -1
    let fb = intelBufCpuK slot
    let mutable bad = if intelLiveSurf () = intelBufGgtt slot then 0 else 1
    let mutable pixels = 0
    for i = 0 to gpuRegionCount (gpuSubmitted ()) - 1 do
        let struct (x0, y0, x1, y1) = gpuRegionBox (gpuSubmitted ()) i
        for y = y0 to y1 - 1 do
            let row =
                if intelTiling = planeTileX then intelTileRowBaseX fb y
                elif intelTiling = planeTileY then intelTileRowBaseY fb y
                else kAdd fb (y * intelFbStride * 1<bytes>)
            let refRow = kAdd intelShadow (y * intelShadowStride * 1<bytes>)
            for x = x0 to x1 - 1 do
                let b = x * 4
                let off =
                    if intelTiling = planeTileX then (b / 512) * 4096 + b % 512
                    elif intelTiling = planeTileY then (b / 128) * 4096 + ((b % 128) / 16) * 512 + b % 16
                    else b
                if kRd32 row (off * 1<bytes>) <> kRd32 refRow (b * 1<bytes>) then bad <- bad + 1
            pixels <- pixels + x1 - x0
    putS "[GPU-BCS-T] shared="; putd gpuGtCheckSources
    putS " pixels="; putd pixels; putS " bad="; putd bad
    putS (if bad = 0 && pixels > 0 then " PASS\n" else " FAIL\n")

let private gpuGtFinish gt reply =
    let back = gpuGtBack
    let elapsed = nowUs () - gpuGtStart
    gpuGtBack <- -1
    gpuGtDue <- deadlineNever
    let status = gtcSurfaceComplete gt reply
    if status = 1 then
        gpuGtMax <- max gpuGtMax elapsed
        gpuGtRecovering <- false
        gpuGtCompleted <- gpuGtCompleted + 1
        if gpuGtScene then
            if intelSecMask <> 0 then
                for i = 0 to gpuRegionCount (gpuSubmitted ()) - 1 do
                    let struct (x0, y0, x1, y1) = gpuRegionBox (gpuSubmitted ()) i
                    intelMirrorBox (gtcFramePixels gt) intelShadowStride x0 y0 x1 y1
            if gpuGtSources <> 0 then
                gpuGtComposes <- gpuGtComposes + 1
                if gpuGtComposes = 1 || gpuGtComposes % 256 = 0 then
                    putS (if gpuRcsReady () then "[GPU] RCS compositions=" else "[GPU] BCS compositions=")
                    putd gpuGtComposes
                    putS " shared="; putd gpuGtSources; nl ()
                if gpuGtVerify then
                    gpuGtCheckBack <- back
                    gpuGtCheckSources <- gpuGtSources
        intelPresentArm back
        if gpuGtCompleted = 1 || gpuGtCompleted % 256 = 0 then
            putS "[GPU] GT uploads="; putd gpuGtCompleted
            putS " max-us="; putd (int gpuGtMax)
            putS " flip-timeouts="; putd intelFlipTimeouts; nl ()
    else
        // A negative reply includes a lost grant, timeout or endpoint death.
        // No further access to the snapshot, request or DMA destination.
        // Only a returned grant permits CPU reuse of the back buffer.
        gpuGtReady <- status = 2 && gpuGtScene && not gpuGtRecovering
        gpuGtRecovering <- gpuGtReady
        if status < 0 then
            intelDirectSlot <- intelFront
            putS "[GPU] GT DMA quarantined; CPU front updates"
        elif gpuGtReady then putS "[GPU] GT reset; rebuilding scene"
        else putS "[GPU] GT rejected/cancelled; CPU uploads"
        putS " status="; putd status; putS " us="; putd (int elapsed); nl ()
        gpuMarkDirty 0 0 intelModeW intelModeH

let gpuPresentService port wake =
    if deadlinePassed intelScanoutDue then intelScanoutService ()
    if gpuAsync && vgpuBound = 1 then vgpuPresentService wake
    elif gpuAsync then
        if wake || deadlinePassed intelFlipDue then intelServiceFlip ()
        if gpuGtCheckBack >= 0 && intelFlipPending < 0 then gpuCheckScene ()
        match port with
        | Some gt ->
            let reply = gpuGtReply
            gpuGtReply <- NOT_READY
            if gpuGtBack >= 0 then
                if reply <> NOT_READY then gpuGtFinish gt reply
                elif deadlinePassed gpuGtDue then
                    // The compositor may have selected input over a ready reply.
                    gpuGtFinish gt (trySync (gtcPresentEvent gt))
            elif reply = 3 then
                gpuGtReady <- true
                putS "[GPU] BCS ready for async upload\n"
                gpuMarkDirty 0 0 intelModeW intelModeH
            elif reply <> NOT_READY then
                gpuGtReady <- false
                putS "[GPU] BCS unavailable; CPU uploads\n"
        | None -> ()

// The frame builder writes only newly damaged pixels; the persistent GT
// shadow also supplies repairs for the previous front. The final BCS
// fence covers any preceding RCS work and all disjoint scanout blits.
let gpuBcsSubmit gt back request =
    for i = 0 to gpuDirtyCount () - 1 do
        let struct (x0, y0, x1, y1) = gpuDirtyBox i
        gtcFramePresent request back x0 y0 (x1 - x0) (y1 - y0)
    // Do not count the local cursor/chrome atlas as a shared client.
    let sources = gtcFrameSources request - (if gtcFrameHasAtlas request then 1 else 0)
    gpuGtStart <- nowUs ()
    if gtcFrameSend gt = 1 then
        gpuGtScene <- true
        gpuGtSources <- sources
        gpuGtBack <- back
        gpuGtDue <- gtcFrameDeadline gt
        if intelSecMask <> 0 || gpuGtVerify then gpuRegionCopy (gpuSubmitted ()) gpuDirtyRegions
        gpuDirtyClear ()
        true
    else
        gpuGtReady <- false
        putS "[GPU] BCS frame rejected; CPU composition\n"
        false

let private gpuIntelPresent (port: GtSurfacePort option) =
    if gpuDirtyAny = 0 || gpuGtBack >= 0 then 0
    else
        let back = intelPresentPrepare ()
        if back < 0 then 0
        else
            let x = gpuDirtyX0
            let y = gpuDirtyY0
            let w = gpuDirtyX1 - x
            let h = gpuDirtyY1 - y
            if not gpuAsync then
                match port with
                | Some gt when gpuDirtyCount () = 1 ->
                    if gtcSurfacePresent gt back x y w h = 1 then intelPresentFinish back 1 else 0
                | _ -> intelPresentFinish back 0
            else
                match port with
                | Some gt when gpuGtReady && intelDirectSlot < 0 && gpuDirtyCount () = 1 ->
                    gpuGtStart <- nowUs ()
                    if gtcQueuePresent gt back x y w h = 1 then
                        gpuGtScene <- false
                        gpuGtBack <- back
                        // Allow time for the 200ms engine reset before
                        // quarantining an unreturned grant.
                        gpuGtDue <- gtcFrameDeadline gt
                        // Snapshot and mirror are complete. Subsequent draws
                        // use a fresh damage box on a disjoint CPU shadow.
                        intelPresentUpload back 1
                    else
                        gpuGtReady <- false
                        putS "[GPU] GT send failed; CPU uploads\n"
                        intelPresentUpload back 0
                        intelPresentArm back
                | _ ->
                    intelPresentUpload back 0
                    if intelDirectSlot < 0 then intelPresentArm back
                1

let gpuComposeFlushDirty port =
    if gpuDirtyAny = 0 then 0
    elif intelDispOn = 1 then gpuIntelPresent port
    else
        let mutable rc = 1
        if vgpuBound = 1 && gpuAsync then rc <- vgpuQueueDirty ()
        elif vgpuBound = 1 || fakeGpuActive () = 1 then
            for i = 0 to gpuDirtyCount () - 1 do
                let struct (x, y, x1, y1) = gpuDirtyBox i
                let result =
                    if vgpuBound = 1 then vgpuDoFlush x y (x1 - x) (y1 - y)
                    else fakeGpuActiveFlush x y (x1 - x) (y1 - y)
                if result <> 1 then rc <- 0
        else cpuSfence ()
        if rc = 1 then gpuDirtyClear ()
        rc

let gpuComposeFlush port (x: int) (y: int) (w: int) (h: int) =
    gpuMarkDirty x y w h
    gpuComposeFlushDirty port

let gpuFlush x y w h = gpuComposeFlush None x y w h

let gpuSetMode (w: int) (h: int) (bpp: int) =
    if gpuBackend = 6 then intelScanoutService ()
    if intelDispOn = 1 then intelDoSetMode w h bpp
    elif vgpuBound = 1 then vgpuDoSetMode w h bpp
    elif fakeGpuActive () = 1 then fakeGpuActiveSetMode w h bpp
    else 0

// Panel backlight, percent 0..100 (laptops); 0 when there is none.
let gpuSetBrightness (percent: int) =
    if gpuBackend = 6 then intelScanoutService ()
    if intelDispOn = 1 || gpuBackend = 6 then intelSetBrightness (gpuClamp percent 0 100) else 0

type private PhysicalDisplay() =
    interface GraphicsCaps.IDisplay with
        member _.ResizeHint() = if vgpuBound = 1 then vgpuDisplayResize () else struct (0, 0)
        member _.SetMode(w, h) = gpuSetMode w h 32 = 1
        member _.Brightness percent = if percent < 0 then gpuBrightnessPct else gpuSetBrightness percent

let physicalDisplay () = PhysicalDisplay() :> GraphicsCaps.IDisplay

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
