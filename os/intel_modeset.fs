[<AutoOpen>]
module IntelModeset

// ============================================================================
// Modeset (track J2): pipes, transcoders, DDI enable for DP / eDP / HDMI,
// DDB + watermarks, the primary plane, and the disable path, in i915's
// order (hsw_crtc_enable, tgl_ddi_pre_enable_dp, intel_ddi_enable_hdmi,
// skl_write_plane_wm, hsw_crtc_disable).  Transcoder = pipe; pipe A is
// kept for the eDP panel.
// ============================================================================

let mpSlot : int[] = [| -1; -1; -1; -1 |]
let mpW : int[] = Array.zeroCreate 4
let mpH : int[] = Array.zeroCreate 4
let mpClk : int[] = Array.zeroCreate 4
let mutable mdZeroPage = kptrNull
let mdFbGgtt (p: int) = 0x1000000 + p * 0x4000000

let mdActiveMask () =
    let mutable m = 0
    let mutable p = 0
    while p < 4 do
        if mpSlot.[p] >= 0 then m <- m ||| (1 <<< p)
        p <- p + 1
    m

// ----------------------------------------------------------------------------
// Register addresses (transcoder t = pipe p, except Gen9 eDP uses TRANSCODER_EDP).
// ----------------------------------------------------------------------------
let regTr (off: int) (t: int) = off + t * 0x1000
let mdSlotIsEdpTrans (s: int) =
    if mdHas featSklDpll = 1 && s >= 0 && moKind.[s] = 4 then 1 else 0
let mdTrReg (s: int) (p: int) (off: int) =
    IntelScanout.sklTransReg (mdSlotIsEdpTrans s = 1) p off
let mdTransConfReg (s: int) (p: int) =
    IntelScanout.sklTransConfReg (mdSlotIsEdpTrans s = 1) p
let regPipeMisc (p: int) = 0x70030 + p * 0x1000
let regPipeChicken (p: int) = 0x70038 + p * 0x1000
let regPipeArbCtl (p: int) = 0x70028 + p * 0x1000
let regTransClkSel (t: int) = 0x46140 + t * 4
let regWmLinetime (p: int) = 0x45270 + p * 4
let regCsc (p: int) (off: int) = 0x49000 + p * 0x100 + off
let regDipCtl (t: int) = 0x60200 + t * 0x1000
let regCurBufCfg (p: int) = 0x7017C + p * 0x1000
let regCurWm (p: int) (l: int) = 0x70140 + p * 0x1000 + l * 4

// ----------------------------------------------------------------------------
// Mode selection.
// ----------------------------------------------------------------------------
let mdModeClk (s: int) (m: int) = mdModeAt s m mfClock

// VIC of a mode (CEA-861 timings, +-0.5% clock) or 0.
let mdFindVic (s: int) (m: int) =
    let clk = mdModeClk s m
    if clk <= 0 then 0
    else
    let mutable vic = 0
    let mutable i = 0
    while i + 10 < mdVicTable.Length do
        let t = mdVicTable
        let ht = t.[i + 2] + t.[i + 3] + t.[i + 4] + t.[i + 5]
        let vt = t.[i + 6] + t.[i + 7] + t.[i + 8] + t.[i + 9]
        let d = if clk > t.[i + 1] then clk - t.[i + 1] else t.[i + 1] - clk
        if vic = 0 && t.[i + 2] = mdModeAt s m mfHact && t.[i + 6] = mdModeAt s m mfVact
           && ht = mdModeAt s m mfHtot && vt = mdModeAt s m mfVtot && int64 d * 200L <= int64 clk then vic <- t.[i]
        i <- i + 11
    vic

// Max TMDS clock for an HDMI/DVI sink (HF-VSDB, else HDMI 1.4 340 MHz, DVI
// single link 165 MHz), capped at 300 MHz on Gen9 or 594 MHz on Gen10+.
let mdMaxTmds (s: int) =
    IntelScanout.hdmiMaxTmds (mdI ()).DisplayVer mdSinkMaxTmds.[s] moKind.[s]

let mdModeFits (s: int) (m: int) =
    let clk = mdModeClk s m
    let hact = mdModeAt s m mfHact
    let vact = mdModeAt s m mfVact
    if clk <= 0 || clk > 594000 || hact <= 0 || hact > 5120 || vact <= 0 || vact > 4096 then 0
    elif moIsDp s = 1 then mdPickLink s clk (mdSinkMaxRate s) (gpuMin 4 moMaxLanes.[s])
    elif clk > mdMaxTmds s then 0
    elif mdPhyType s = phySnps then snpsHasState 1 clk
    else 1

// Preferred mode if it fits, else the largest (area, then clock) that does.
let mdModeBetter (s: int) (a: int) (b: int) =
    if b < 0 then 1
    else
    let pa = int64 (mdModeAt s a mfHact) * int64 (mdModeAt s a mfVact)
    let pb = int64 (mdModeAt s b mfHact) * int64 (mdModeAt s b mfVact)
    if pa > pb then 1
    elif pa = pb && mdModeClk s a > mdModeClk s b then 1
    else 0

let mdPickLargest (s: int) =
    let mutable best = -1
    let mutable i = 0
    while i < mdModeCount.[s] do
        if mdModeFits s i = 1 && mdModeBetter s i best = 1 then best <- i
        i <- i + 1
    best

let mdPickMode (s: int) =
    if s < 0 || s >= moSlots () then -1
    else
    let pref = mdPreferred s
    let best = if pref >= 0 && mdModeFits s pref = 1 then pref else mdPickLargest s
    if best >= 0 then
        let _ = mdModeFits s best    // leaves moRate/moLanes for DP
        ()
    best

// ----------------------------------------------------------------------------
// DDB (skl_crtc_allocate_ddb) and watermarks.
// ----------------------------------------------------------------------------
// TGL dbuf slice map (tgl_allowed_dbufs): per active-pipe mask, slices of
// pipe p in nibble p.  ADL-P (adlp_allowed_dbufs, MBUS not joined): A and D
// on S1|S2, B and C on S3|S4.
let mdTglSlices : int[] =
    [| 0; 0x3; 0x30; 0x12; 0x300; 0x201; 0x210; 0x211
       0x3000; 0x2001; 0x2010; 0x2011; 0x2100; 0x2201; 0x2210; 0x2211 |]

// DG2 (dg2_allowed_dbufs): A/B share S1|S2 (one each when both run), C/D
// share S3|S4.
let mdDg2Slices : int[] =
    [| 0; 0x3; 0x30; 0x21; 0xC00; 0xC03; 0xC30; 0xC21
       0xC000; 0xC003; 0xC030; 0xC021; 0x8400; 0x8403; 0x8430; 0x8421 |]

let mdSliceTable () = if mdHas featDbufDg2 = 1 then mdDg2Slices else mdTglSlices

let mdPipeSlices (p: int) (mask: int) =
    if p < 0 || p > 3 then 0
    elif mdHas featDdbFixedSlices = 1 then (if p = 0 || p = 3 then 3 else 0xC)
    else ((mdSliceTable ()).[mask &&& 0xF] >>> (4 * p)) &&& 0xF

let mdLowBit (m: int) =
    let mutable i = 0
    while i < 4 && (m >>> i) &&& 1 = 0 do
        i <- i + 1
    i

let mdHighBit (m: int) =
    let mutable i = 3
    while i > 0 && (m >>> i) &&& 1 = 0 do
        i <- i - 1
    i

let mdDdbStart : int[] = Array.zeroCreate 4
let mdDdbEnd : int[] = Array.zeroCreate 4

// Slice range minus the MBUS offset, split among the pipes sharing the
// slices in proportion to their widths.
let mdDdbCalc (p: int) (mask: int) =
    if p >= 0 && p < 4 then
        if mdHas featSklDdb = 1 then
            let struct (ds, de) = IntelScanout.sklDdbPipeRange p (mask &&& 7) mpW.[0] mpW.[1] mpW.[2]
            mdDdbStart.[p] <- ds
            mdDdbEnd.[p] <- de
        else
            let sl = mdPipeSlices p mask
            if sl = 0 || mpW.[p] <= 0 then
                mdDdbStart.[p] <- 0
                mdDdbEnd.[p] <- 0
            else
                let rs = (mdLowBit sl) * 1024
                let re = ((mdHighBit sl) + 1) * 1024
                let mbus = if mdHas featDdbFixedSlices = 1 && (sl &&& 3) = 0 then 2048 else 0
                // mbus_ddb_offset: a range in S3/S4 counts from the start of S3 (DG2 too).
                let mbus = if mbus = 0 && mdHas featDbufDg2 = 1 && (sl &&& 3) = 0 then 2048 else mbus
                let mutable wt = 0L
                let mutable ws = 0L
                let mutable q = 0
                while q < 4 do
                    if (mask >>> q) &&& 1 = 1 && mdPipeSlices q mask = sl && mpW.[q] > 0 then
                        wt <- wt + int64 mpW.[q]
                        if q < p then ws <- ws + int64 mpW.[q]
                    q <- q + 1
                let size = int64 (re - rs)
                if wt <= 0L || size <= 0L then
                    mdDdbStart.[p] <- 0
                    mdDdbEnd.[p] <- 0
                else
                    mdDdbStart.[p] <- rs - mbus + int (size * ws / wt)
                    mdDdbEnd.[p] <- rs - mbus + int (size * (ws + int64 mpW.[p]) / wt)

let mdSlicesNeeded (mask: int) =
    if mdHas featSklDdb = 1 then 1
    else
    let mutable m = 1
    let mutable p = 0
    while p < 4 do
        if (mask >>> p) &&& 1 = 1 then m <- m ||| mdPipeSlices p mask
        p <- p + 1
    m

// Linear XRGB8888: blocks per line = ceil(width * 4 / 512); level 0 = one
// line + 1 block (no memory latency on this part), transition +14 blocks.
let mdWmBlocks (w: int) =
    if w <= 0 then 0
    else int ((int64 w * 4L + 511L) / 512L) + 1

let mdPlaneWm (p: int) =
    if p >= 0 && p < 4 then
        if mdHas featSklDdb = 1 then
            let alloc = gpuMax 0 (mdDdbEnd.[p] - mdDdbStart.[p] - IntelScanout.sklCursorBlocks)
            let b = IntelScanout.sklWmBlocks mpW.[p] mpClk.[p] 0
            let v = IntelScanout.sklWmEncode true 1 b alloc
            intelWr ((regPlaneWm p 0 0) * 1<regoff>) v
            let mutable l = 1
            while l < 8 do
                intelWr ((regPlaneWm p 0 l) * 1<regoff>) 0
                l <- l + 1
            let tv = IntelScanout.sklWmEncode true 1 (b + 14) alloc
            intelWr ((regPlaneWmTrans p 0) * 1<regoff>) tv
        else
        let b = mdWmBlocks mpW.[p]
        let v = (1 <<< 14) ||| b
        intelWr ((regPlaneWm p 0 0) * 1<regoff>) ((1 <<< 31) ||| v)
        let mutable l = 1
        while l < 6 do
            intelWr ((regPlaneWm p 0 l) * 1<regoff>) v
            l <- l + 1
        intelWr ((regPlaneWmTrans p 0) * 1<regoff>) ((1 <<< 31) ||| (b + 14))
        let sv = if mdHas featSagvWmZero = 1 then 0 else v
        intelWr ((regPlaneWmSagv p 0) * 1<regoff>) sv
        intelWr ((regPlaneWmSagv p 0 + 4) * 1<regoff>) sv

let mdBufCfg (s: int) (e: int) =
    if s < 0 || e <= s then 0 else s ||| ((e - 1) <<< 16)

let mdWriteDdb (p: int) =
    if p >= 0 && p < 4 then
        let e = mdDdbEnd.[p]
        if mdHas featSklDdb = 1 then
            let pb = IntelScanout.sklBufCfg mdDdbStart.[p] (e - IntelScanout.sklCursorBlocks)
            let cb = IntelScanout.sklBufCfg (e - IntelScanout.sklCursorBlocks) e
            if pb >= 0 && cb >= 0 then
                intelWr ((regPlaneBufCfg p 0) * 1<regoff>) pb
                intelWr ((regCurBufCfg p) * 1<regoff>) cb
        elif mdDdbStart.[p] >= 0 && e - 8 > mdDdbStart.[p] then
            intelWr ((regPlaneBufCfg p 0) * 1<regoff>) (mdBufCfg mdDdbStart.[p] (e - 8))
            intelWr ((regCurBufCfg p) * 1<regoff>) (mdBufCfg (e - 8) e)

let mdWaitVblank (p: int) =
    if p >= 0 && p < 4 then
        let f0 = intelRd ((regPipeFrmCount p) * 1<regoff>)
        if f0 <> -1 then
            let _ = mdWait (regPipeFrmCount p) (-1) (f0 + 1) 100000
            ()

// Re-split the DDB for the pipes in `mask`.  Running pipes whose share
// changes are re-armed (PLANE_SURF rewrite) and waited for one vblank
// before a new pipe uses the freed blocks.
let mdDdbUpdate (mask: int) (newPipe: int) =
    mdDbufSet (mdSlicesNeeded mask)
    let mutable p = 0
    while p < 4 do
        if (mask >>> p) &&& 1 = 1 then
            let os = mdDdbStart.[p]
            let oe = mdDdbEnd.[p]
            mdDdbCalc p mask
            if p <> newPipe && (os <> mdDdbStart.[p] || oe <> mdDdbEnd.[p]) then
                mdWriteDdb p
                let surf = intelRd ((regPlaneSurf p 0) * 1<regoff>)
                if surf <> -1 then
                    intelWr ((regPlaneSurf p 0) * 1<regoff>) surf
                mdWaitVblank p
        p <- p + 1

// ----------------------------------------------------------------------------
// Primary plane: linear XRGB8888, a black surface (every GGTT page of the
// surface maps one zeroed page) until gpu_intel.fs takes the pipe over.
// ----------------------------------------------------------------------------
let mpGgtt : int[] = Array.zeroCreate 4
let mpGgttPages : int[] = Array.zeroCreate 4
let mpGgttOwn : int[] = Array.zeroCreate 4

let mdBlackPte () =
    if intelIsDgfx = 1 then
        // DG2 scanout must use LMEM. Zero is the allocator's failure sentinel.
        let pg = intelLmemBlack ()
        if pg = 0L then 0L else dmaRaw (dmaOfDevice pg) ||| int64 ggttPteLm ||| 1L
    else
        if kIsNull mdZeroPage then
            mdZeroPage <- pageAllocK ()
            kZero mdZeroPage 4096<bytes>
        dmaRaw (dmaOfKva mdZeroPage) ||| 1L

let mdMapBlack (p: int) (pte: int64) (strideUnits: int) =
    if p >= 0 && p < 4 && strideUnits > 0 && mpH.[p] > 0 then
        let bytes = int64 strideUnits * 64L * int64 mpH.[p]
        let pages64 = if bytes > 0L then (bytes + 4095L) / 4096L else 0L
        if pages64 > 0L && pages64 <= 0x10000L then
            let pages = int pages64
            // Before gpu_intel.fs owns the GGTT: fixed per-pipe ranges.  After its
            // takeover (hotplug): carve from its allocator, so its buffers stay
            // intact; a pipe keeps its range while it is large enough.
            if intelGgttNext > 0 then
                if mpGgttOwn.[p] = 0 || mpGgttPages.[p] < pages then
                    mpGgtt.[p] <- intelGgttNext
                    mpGgttPages.[p] <- pages
                    mpGgttOwn.[p] <- 1
                    intelGgttNext <- intelGgttNext + intelAlignUp (pages * 4096) 0x100000
            else
                mpGgtt.[p] <- mdFbGgtt p
                mpGgttOwn.[p] <- 0
            let g = mpGgtt.[p]
            let mutable i = 0
            while i < pages do
                intelPteWr (g + i * 4096) pte
                i <- i + 1
            intelGgttFlush ()

let private mdReusePrimary (p: int) = p = intelPipe && intelDispOn = 1

let mdPlaneOn (p: int) (pte: int64) =
    if p < 0 || p >= 4 then 0
    else
    // Keep the compositor's canvas and both GGTT buffers across a link
    // retrain or cable swap. A smaller monitor clips the plane, not the
    // pitch/allocation; a larger one uses the pipe's black outside it.
    let primary = mdReusePrimary p
    let w = if primary then gpuMin mpW.[p] intelModeW else mpW.[p]
    let h = if primary then gpuMin mpH.[p] intelModeH else mpH.[p]
    if w <= 0 || h <= 0 then 0
    else
    let stride = if primary then intelFbStride / intelStrideUnit intelTiling else (w * 4 + 63) / 64
    if not primary then mdMapBlack p pte stride
    intelWr ((regPlaneStride p 0) * 1<regoff>) stride
    intelWr ((regPlanePos p 0) * 1<regoff>) 0
    intelWr ((regPlaneSize p 0) * 1<regoff>) (((h - 1) <<< 16) ||| (w - 1))
    intelWr ((regPlaneOffset p 0) * 1<regoff>) 0
    intelWr ((regPlaneColorCtl p 0) * 1<regoff>) (1 <<< 13)          // plane gamma disable
    mdPlaneWm p
    mdWriteDdb p
    let ctl = (1 <<< 31) ||| (planeFmtXrgb8888 <<< 24) ||| (if mdHas featPlaneCtlB28 = 1 then 1 <<< 28 else 0)
    intelWr ((regPlaneCtl p 0) * 1<regoff>) (if primary then intelTakeoverCtl ctl else ctl)
    if primary then
        // A pending buffer was flushed before it was armed and is the
        // latest complete image even if the link dropped before its flip.
        let front = if intelFlipPending >= 0 then intelFlipPending else intelFront
        let st = intelFlipTo front
        intelLogFlip front st
        if st = 0 then 0
        else
            putS "[MODESET] primary scanout restored\n"
            1
    else
        intelWr ((regPlaneSurf p 0) * 1<regoff>) mpGgtt.[p]
        // Let this flip latch before anyone rewrites PLANE_SURF.
        mdWait (regPlaneSurfLive p 0) (~~~0xFFF) mpGgtt.[p] 200000

let mdPlaneOff (p: int) =
    if p >= 0 && p < 4 then
        intelWr ((regPlaneCtl p 0) * 1<regoff>) 0
        intelWr ((regPlaneSurf p 0) * 1<regoff>) 0
        mdWaitVblank p
        intelWr ((regPlaneBufCfg p 0) * 1<regoff>) 0
        intelWr ((regCurBufCfg p) * 1<regoff>) 0
        let wmLevels = if mdHas featSklDdb = 1 then 8 else 6
        let mutable l = 0
        while l < wmLevels do
            intelWr ((regPlaneWm p 0 l) * 1<regoff>) 0
            l <- l + 1
        intelWr ((regPlaneWmTrans p 0) * 1<regoff>) 0

// ----------------------------------------------------------------------------
// Pipe / transcoder.
// ----------------------------------------------------------------------------
let mdTimings (s: int) (p: int) (m: int) =
    if s >= 0 && s < moSlots () && p >= 0 && p < 4 then
        let ha = mdModeAt s m mfHact
        let ht = mdModeAt s m mfHtot
        let va = mdModeAt s m mfVact
        let vt = mdModeAt s m mfVtot
        if mdHas featSetCtxLatency = 1 then intelWr ((regTr 0x6007C p) * 1<regoff>) 0          // TRANS_SET_CONTEXT_LATENCY
        intelWr ((mdTrReg s p 0x60028) * 1<regoff>) 0                           // VSYNCSHIFT
        intelWr ((mdTrReg s p 0x60000) * 1<regoff>) (((ht - 1) <<< 16) ||| (ha - 1))
        intelWr ((mdTrReg s p 0x60004) * 1<regoff>) (((ht - 1) <<< 16) ||| (ha - 1))
        intelWr ((mdTrReg s p 0x60008) * 1<regoff>) (((mdModeAt s m mfHse - 1) <<< 16) ||| (mdModeAt s m mfHss - 1))
        intelWr ((mdTrReg s p 0x6000C) * 1<regoff>) (((vt - 1) <<< 16) ||| (va - 1))
        intelWr ((mdTrReg s p 0x60010) * 1<regoff>) (((vt - 1) <<< 16) ||| (if mdHas featVblankStartZero = 1 then 0 else va - 1))
        intelWr ((mdTrReg s p 0x60014) * 1<regoff>) (((mdModeAt s m mfVse - 1) <<< 16) ||| (mdModeAt s m mfVss - 1))
        if mdSlotIsEdpTrans s = 0 then intelWr ((regTr 0x6002C p) * 1<regoff>) 0 // TRANS_MULT (not on TRANSCODER_EDP)

// Output CSC for limited-range RGB: 219/255 gain (0x0DB0 in 1.3.12 form
// = 0.8555), +16 post offset (0x100 in 0.12), as i915 ilk_csc_limited_range.
let mdCscLimited (p: int) =
    intelWr ((regCsc p 0x68) * 1<regoff>) 0
    intelWr ((regCsc p 0x6C) * 1<regoff>) 0
    intelWr ((regCsc p 0x70) * 1<regoff>) 0
    intelWr ((regCsc p 0x50) * 1<regoff>) (0x0DB0 <<< 16)
    intelWr ((regCsc p 0x54) * 1<regoff>) 0
    intelWr ((regCsc p 0x58) * 1<regoff>) 0x0DB0
    intelWr ((regCsc p 0x5C) * 1<regoff>) 0
    intelWr ((regCsc p 0x60) * 1<regoff>) 0
    intelWr ((regCsc p 0x64) * 1<regoff>) (0x0DB0 <<< 16)
    intelWr ((regCsc p 0x74) * 1<regoff>) 0x100
    intelWr ((regCsc p 0x78) * 1<regoff>) 0x100
    intelWr ((regCsc p 0x7C) * 1<regoff>) 0x100
    intelWr ((regCsc p 0x28) * 1<regoff>) (1 <<< 30)                     // output CSC enable

let mdPipeSetup (s: int) (p: int) (m: int) =
    if p >= 0 && p < 4 then
        if mpW.[p] > 0 && mpH.[p] > 0 then
            intelWr ((regPipeSrc p) * 1<regoff>) (((mpW.[p] - 1) <<< 16) ||| (mpH.[p] - 1))
        intelWr ((regPipeMisc p) * 1<regoff>) (if mdHas featSklDdb = 1 then IntelScanout.sklPipeMisc 8 false else 0x00800100) // HDR precision, rounding trunc, 8 bpc
        mdTimings s p m
        if moLimited.[s] = 1 then mdCscLimited p else intelWr ((regCsc p 0x28) * 1<regoff>) 0
        let htot = mdModeAt s m mfHtot
        let lt =
            if mpClk.[p] > 0 && htot > 0 then
                let v = (int64 htot * 8000L + int64 mpClk.[p] - 1L) / int64 mpClk.[p]
                if v > 0x1FFL then 0x1FF elif v < 0L then 0 else int v
            else 0
        intelWr ((regWmLinetime p) * 1<regoff>) lt
        if IntelScanout.shouldWritePipeChicken (mdI ()).DisplayVer then
            intelWr ((regPipeChicken p) * 1<regoff>) (mdI ()).PipeChicken

let mdSyncBits (s: int) (m: int) =
    let f = mdModeAt s m mfFlags
    ((f &&& 1) <<< 16) ||| (((f >>> 1) &&& 1) <<< 17)

// TRANS_DDI_FUNC_CTL: port select (port+1) << 27, mode 24:26 (HDMI 0,
// DVI 1, DP SST 2), sync polarity, DP lane count, HDMI scrambling bits.
let mdFuncCtl (s: int) (m: int) =
    let ver = (mdI ()).DisplayVer
    if mdHas featSklDpll = 1 then
        let mode = if moIsDp s = 1 then 2 elif moKind.[s] = 3 then 1 else 0
        let pipe = if moPipe.[s] >= 0 then moPipe.[s] else 0
        let lanes = if mode = 2 then moLanes.[s] else 0
        let f = IntelScanout.sklFuncCtl pipe (moPort s) mode lanes (mdModeAt s m mfFlags)
        let scr = IntelScanout.hdmiScrambleBits ver (mode = 0) (moScramble.[s] = 1)
        if f >= 0 then f ||| scr else 0
    else
    let bse = ((moPort s + 1) <<< 27) ||| (mdSyncBits s m)
    if moIsDp s = 1 then bse ||| (2 <<< 24) ||| ((gpuMax 1 moLanes.[s] - 1) <<< 1)
    elif moKind.[s] = 3 then bse ||| (1 <<< 24)
    else bse ||| IntelScanout.hdmiScrambleBits ver true (moScramble.[s] = 1)

let mdTransOn (s: int) (p: int) (m: int) =
    if s >= 0 && s < moSlots () && p >= 0 && p < 4 then
        intelWr ((mdTrReg s p 0x60404) * 1<regoff>) 0                           // FUNC_CTL2
        intelWr ((mdTrReg s p 0x60400) * 1<regoff>) ((1 <<< 31) ||| (mdFuncCtl s m))
        if mdHas featPipeArbCtl = 1 then intelWr ((regPipeArbCtl p) * 1<regoff>) (1 <<< 13)
        let conf = mdTransConfReg s p
        if conf >= 0 then
            intelWr (conf * 1<regoff>) (1 <<< 31)
            let _ = mdWait conf (1 <<< 30) (1 <<< 30) 100000
            ()

// DP M/N (intel_link_compute_m_n): data = pixel * 24 bpp : link * lanes * 8
// with N = 0x8000000 reduced to 24 bits; link = pixel : link with N 0x80000.
let mdDpMn (s: int) (p: int) =
    if s >= 0 && s < moSlots () && p >= 0 && p < 4 then
        let struct (dm, dn, linkM, linkN) = IntelScanout.dpMn24 mpClk.[p] moRate.[s] moLanes.[s]
        intelWr ((mdTrReg s p 0x60030) * 1<regoff>) dm
        intelWr ((mdTrReg s p 0x60034) * 1<regoff>) dn
        intelWr ((mdTrReg s p 0x60040) * 1<regoff>) linkM
        intelWr ((mdTrReg s p 0x60044) * 1<regoff>) linkN
        // MSA MISC: synchronous clock, 8 bpc, CEA limited range flag
        intelWr ((mdTrReg s p 0x60410) * 1<regoff>) (0x21 ||| (if moLimited.[s] = 1 then 8 else 0))

// Read-only check verifying DisplayAudio's cached DP link rate matches the
// trained link rate (moRate.[s]) and yields a valid Maud/Naud pair.
// Returns 1 when matched/valid (or not an active DP audio slot), 0 on mismatch.
let mdDpAudioLinkCheck (audio: DisplayAudio) (s: int) (p: int) =
    if s >= 0 && s < moSlots () && p >= 0 && p < 4 && moIsDp s = 1 && audio.Slots.[p] = s then
        let struct (cachedRate, audioRate, maud, _) = mdAudioDpMaudCheck audio p
        let liveRate = moRate.[s]
        if cachedRate = liveRate && IntelScanout.isValidDpAudioLinkRate liveRate
           && (audioRate <= 0 || maud > 0) then 1
        else 0
    else 1

// ----------------------------------------------------------------------------
// Clocks for a slot: PLL, DPCLKA mux, DDI IO well, TRANS_CLK_SEL.
// ----------------------------------------------------------------------------
// TRANS_CLK_SEL value of the slot's port (device info).
let mdTransClkVal (s: int) =
    if s >= 0 && s < (mdI ()).Ports.Length then (mdPt s).TransClk <<< 28 else 0

// --- Dekel (Type-C) PHY module ---
let mdClocksOnTc (s: int) (p: int) =
    let tc = moTc s
    let l = tcClocksOn tc (moIsDp s) moRate.[s] (if moIsDp s = 1 then moLanes.[s] else 4)
    moPll.[s] <- 10 + tc
    let _ = mdWellOn regPwrDdi (moPort s)
    tcDpMode tc (if moIsDp s = 1 then moLanes.[s] else 4)
    intelWr ((regTransClkSel p) * 1<regoff>) (mdTransClkVal s)
    l

let mdClocksOffTc (s: int) = tcClocksOff (moTc s)
let mdBufBitsTc (s: int) = tcBufBits (moTc s) (moIsDp s) moRate.[s]
let mdPreBufWaTc (s: int) = tcSoftResetWa (moTc s)

// --- Combo PHY module ---
let mdClocksOnComboPhy (s: int) (p: int) =
    let ok = if moIsDp s = 1 then mdCalcDpPll moRate.[s] else mdCalcWrpll moRate.[s]
    let pll = if ok = 1 then mdPllAlloc s else -1
    moPll.[s] <- pll
    if pll < 0 then 0
    else
    let locked = mdPllOn pll
    mdDdiClockOn (moPhy s) pll
    let _ = mdWellOn regPwrDdi (moPort s)
    if mdSlotIsEdpTrans s = 0 then intelWr ((regTransClkSel p) * 1<regoff>) (mdTransClkVal s)
    locked

let mdClocksOffComboPhy (s: int) =
    mdDdiClockOff (moPhy s)
    mdPllRelease s moPll.[s]

// --- SNPS PHY module (DG2): the port's own MPLLB, no DPCLKA mux ---
let mdClocksOnSnps (s: int) (p: int) =
    let phy = moPhy s
    let locked = snpsPllOn phy (if moIsDp s = 1 then 0 else 1) moRate.[s]
    moPll.[s] <- 20 + phy
    let _ = mdWellOn regPwrDdi (moPort s)
    if mdSlotIsEdpTrans s = 0 then intelWr ((regTransClkSel p) * 1<regoff>) (mdTransClkVal s)
    locked

let mdClocksOffSnps (s: int) = snpsPllOff (moPhy s)

// Non-Type-C ports: combo PHY + shared DPLL, or SNPS PHY + its MPLLB.
let mdClocksOnCombo (s: int) (p: int) =
    if mdPhyType s = phySnps then mdClocksOnSnps s p else mdClocksOnComboPhy s p
let mdClocksOffCombo (s: int) =
    if mdPhyType s = phySnps then mdClocksOffSnps s else mdClocksOffComboPhy s

// --- generic ---
// PHY dispatch (one match per operation; new PHY = new case + module).
let mdClocksOn (s: int) (p: int) = if mdPhyType s = phyDkl then mdClocksOnTc s p else mdClocksOnCombo s p
let mdPhyBufBits (s: int) = if mdPhyType s = phyDkl then mdBufBitsTc s else 0
let mdPhyPreBufWa (s: int) = if mdPhyType s = phyDkl then mdPreBufWaTc s

let mdClocksOff (s: int) (p: int) =
    if mdSlotIsEdpTrans s = 0 then intelWr ((regTransClkSel p) * 1<regoff>) 0
    let _ = mdWellOff regPwrDdi (moPort s)
    if mdPhyType s = phyDkl then mdClocksOffTc s else mdClocksOffCombo s
    moPll.[s] <- -1

// CDCLK for all pipes: >= pixel rate / 2 (two pixels per clock), and
// voltage level 2 above a 594 MHz port clock (intel_ddi_min_voltage_level).
let mdNeedCdclk (extraClk: int) =
    let mutable mx = extraClk
    let mutable p = 0
    while p < 4 do
        if mpSlot.[p] >= 0 then mx <- gpuMax mx mpClk.[p]
        p <- p + 1
    mdCalcCdclk ((mx + 1) / 2)

let mdEnsureCdclk (clk: int) (portClk: int) =
    let want = gpuMax mdCdclk (mdNeedCdclk clk)
    let volt = if portClk > 594000 then 2 else 0
    if want <> mdCdclk || volt > mdVoltLevel then mdSetCdclk want volt

let private mdEnsureCdclkAudio (audio: DisplayAudio) (clk: int) (portClk: int) =
    let prev = mdCdclk
    mdEnsureCdclk clk portClk
    if mdCdclk <> prev then adOnCdclkChange audio mdCdclk

// ----------------------------------------------------------------------------
// DP / eDP enable (tgl_ddi_pre_enable_dp + hsw_crtc_enable).
// ----------------------------------------------------------------------------
let mdDdiBufOn (s: int) =
    let port = moPort s
    let buf = mdRegDdiBuf port
    if buf >= 0 then
        let cur = intelRd (buf * 1<regoff>)
        let emp =
            if mdHas featSklBufTrans = 1 && moIsDp s = 1 && cur <> -1 then
                cur &&& IntelScanout.sklDdiBufEmpMask
            else 0
        let tcb = mdPhyBufBits s
        let v = IntelScanout.ddiBufCtrlVal (mdI ()).DisplayVer port (moIsDp s = 1) moLanes.[s] cur emp tcb
        intelWr (buf * 1<regoff>) v
        let _ = mdWait buf (1 <<< 7) 0 600
        ()

let private mdDdiBufOff (s: int) (p: int) =
    let port = moPort s
    let buf = mdRegDdiBuf port
    if buf >= 0 then
        mdRmw buf (1 <<< 31) 0
        if moIsDp s = 1 then
            let tp = mdRegTpCtl port p
            if tp >= 0 then intelWr (tp * 1<regoff>) 0
        // Stop the training generator after the port buffer (pre-TGL per-port
        // 0x64040 + port * 0x100, TGL+ per-transcoder 0x60540 + t * 0x1000),
        // then wait for buffer idle before the next PLL programming.
        let _ = mdWait buf (1 <<< 7) (1 <<< 7) 10000
        ()

let mdDpLinkUp (s: int) (p: int) (m: int) =
    intelWr ((mdTrReg s p 0x60400) * 1<regoff>) (mdFuncCtl s m)
    if mdHas featSklBufTrans = 1 then
        let kind = if moKind.[s] = 4 then 1 else 0
        let _ =
            IntelScanout.sklDdiBufTransPrepareFor
                (mdSklIsKbl = 1) (moPort s) mdSklSku kind 0
                (fun r v -> intelWr (r * 1<regoff>) v)
        ()
    mdApplyLevels s
    mdPowerUpLanes s moLanes.[s]
    mdTpCtl (moPort s) p 0
    mdPhyPreBufWa s
    mdDdiBufOn s
    mdTrainOnce s

let mdDpLinkDown (s: int) (p: int) =
    mdDdiBufOff s p
    intelWr ((mdTrReg s p 0x60400) * 1<regoff>) 0

let private mdDpFallback (s: int) (clk: int) =
    let cur = moRate.[s]
    let lanes = moLanes.[s]
    if moKind.[s] <> 4 then
        mdPickSstLinkAfter s clk (mdSinkMaxRate s) (gpuMin 4 moMaxLanes.[s]) cur lanes
    else
        // Keep the panel's width; eDP starts at its highest advertised rate.
        let mutable i = mdRates.Length - 1
        let mutable found = 0
        while found = 0 && i >= 0 do
            let r = mdRates.[i]
            if r < cur && mdRateOk r = 1 && mdFits clk r lanes = 1 then
                moRate.[s] <- r
                found <- 1
            i <- i - 1
        found

let private mdEnableDp (audio: DisplayAudio) (s: int) (p: int) (m: int) (retrain: bool) =
    let clk = mdModeClk s m
    let startRate = moRate.[s]
    let startLanes = moLanes.[s]
    let retrySst = retrain && moKind.[s] <> 4
    let mutable first = retrySst
    let mutable ok = 0
    let mutable more = 1
    while ok = 0 && more = 1 do
        if mdClocksOn s p = 0 then
            putS "[MODESET] DPLL failed\n"
            mdClocksOff s p
            more <- 0
        else
            ok <- mdDpLinkUp s p m
            if ok = 0 then
                moTrainFails.[s] <- moTrainFails.[s] + 1
                mdDpLinkDown s p
                mdClocksOff s p
                if first then
                    // The previously working tuple may sit above an
                    // untried lower rate. Try the full SST set, once each.
                    first <- false
                    more <- mdPickLink s clk (mdSinkMaxRate s) (gpuMin 4 moMaxLanes.[s])
                else more <- mdDpFallback s clk
                if more = 1 && retrySst && moRate.[s] = startRate && moLanes.[s] = startLanes then
                    more <- mdDpFallback s clk
                // A higher-rate fallback may cross the port voltage boundary.
                if more = 1 then mdEnsureCdclkAudio audio clk moRate.[s]
    ok

// ----------------------------------------------------------------------------
// HDMI: infoframes (GCP + AVI), SCDC above 340 MHz.
// ----------------------------------------------------------------------------
let mdAviByte : int[] = Array.zeroCreate 20

let mdAviBuild (s: int) =
    let vic = moVic.[s]
    let aspect = if vic = 1 then 1 elif vic > 1 then 2 else 0
    let mutable i = 0
    while i < 20 do
        mdAviByte.[i] <- 0
        i <- i + 1
    mdAviByte.[0] <- 0x82
    mdAviByte.[1] <- 2
    mdAviByte.[2] <- 13
    mdAviByte.[5] <- 0x12                           // A0, underscan
    mdAviByte.[6] <- (aspect <<< 4) ||| 8           // picture aspect, AFD same
    mdAviByte.[7] <- if moLimited.[s] = 1 then 0x04 else 0x08
    mdAviByte.[8] <- vic
    let mutable sum = 0
    i <- 0
    while i < 20 do
        sum <- sum + mdAviByte.[i]
        i <- i + 1
    mdAviByte.[4] <- (256 - (sum &&& 0xFF)) &&& 0xFF

let mdWriteAvi (t: int) =
    if t >= 0 && t < 4 then
        let mutable w = 0
        while w < 8 do
            let b = w * 4
            let v =
                if b + 3 < mdAviByte.Length then
                    mdAviByte.[b] ||| (mdAviByte.[b + 1] <<< 8) ||| (mdAviByte.[b + 2] <<< 16) ||| (mdAviByte.[b + 3] <<< 24)
                else 0
            intelWr ((0x60220 + t * 0x1000 + b) * 1<regoff>) v
            w <- w + 1

let mdInfoframes (s: int) (p: int) =
    if s >= 0 && s < moSlots () && p >= 0 && p < 4 then
        if moKind.[s] = 2 then
            intelWr ((0x60210 + p * 0x1000) * 1<regoff>) 0             // GCP data
            intelWr ((regDipCtl p) * 1<regoff>) (1 <<< 16)              // GCP
            mdAviBuild s
            mdWriteAvi p
            intelWr ((regDipCtl p) * 1<regoff>) ((1 <<< 16) ||| (1 <<< 12))
        else
            let dip = mdTrReg s p 0x60200
            if dip >= 0 then intelWr (dip * 1<regoff>) 0

// SCDC TMDS_Config (0x20): scrambling enable + 1/40 bit clock ratio.
let mdScdcWrite (pin: int) (off: int) (v: int) =
    if pin <= 0 || off < 0 || off > 0xFF || v < 0 || v > 0xFF then -1
    else
    intelWr (regGmbus0 * 1<regoff>) pin
    intelWr (regGmbus3 * 1<regoff>) (off ||| (v <<< 8))
    intelWr (regGmbus1 * 1<regoff>) (gmSwRdy ||| gmCycleWait ||| (2 <<< 16) ||| (0x54 <<< 1))
    let w = mdGmbusWaitRdy ()
    let r = if w <> 1 then w else mdGmbusWaitPhase ()
    if r = 1 then mdGmbusStop () else mdGmbusClear ()
    r

let mdEnableHdmi (s: int) (p: int) (m: int) =
    let c = mdClocksOn s p
    if c = 0 then
        putS "[MODESET] DPLL failed\n"
        mdClocksOff s p
        0
    else
    mdInfoframes s p
    mdPipeSetup s p m
    mdTransOn s p m
    mdSetLevels s 1 0 moRate.[s] 4 mdHdmiDefaultLevel
    mdPowerUpLanes s 4
    if moScramble.[s] = 1 then
        let r = mdScdcWrite (moPin s) 0x20 3
        if r <> 1 then putS "[MODESET] SCDC write NAK\n"
    mdDdiBufOn s
    c

// ----------------------------------------------------------------------------
// eDP panel: VDD for AUX, then panel power and backlight (gpu_intel.fs).
// ----------------------------------------------------------------------------
let mdVddOn () =
    if vbtHavePps = 1 then
        intelWr ((regPpOnDelays 0) * 1<regoff>) ((vbtT1T3 <<< 16) ||| vbtT8)
        intelWr ((regPpOffDelays 0) * 1<regoff>) ((vbtT10 <<< 16) ||| vbtT9)
    let ppCtl = intelRd ((regPpControl 0) * 1<regoff>)
    if ppCtl <> -1 && (ppCtl &&& 8) = 0 then
        mdRmw (regPpControl 0) 0 8
        let _ = intelRd ((regPpControl 0) * 1<regoff>)
        let ppStat = intelRd ((regPpStatus 0) * 1<regoff>)
        if ppStat <> -1 && (ppStat &&& (1 <<< 31)) = 0 then delayUs (gpuMax 1000 (vbtT1T3 * 100))

let mdVddOff () =
    mdRmw (regPpControl 0) 8 0
    let _ = intelRd ((regPpControl 0) * 1<regoff>)
    ()

let mdEdpPanelOn () =
    let _ = intelPanelPowerOn ()
    ()

let mdEdpBacklight () =
    intelBlc <- intelResolveBlc ()
    if intelBlc >= 0 then intelBacklightOn ()
    elif IntelScanout.vbtBlcIsAux vbtBlcType vbtBlcMethod then
        let _ = mdEdpAuxBlcOn 0
        ()
    let onReg = intelRd ((regPpOnDelays 0) * 1<regoff>)
    let ticks = onReg &&& 0x1FFF
    delayUs (if onReg = -1 || ticks = 0 then 50000 else ((ticks + 9) / 10) * 1000)
    mdRmw (regPpControl 0) 0 4                         // EDP_BLC_ENABLE
    let _ = intelRd ((regPpControl 0) * 1<regoff>)
    ()

// ----------------------------------------------------------------------------
// Enable / disable an output on a pipe.
// ----------------------------------------------------------------------------
let mdLogEnable (s: int) (p: int) (m: int) (ok: int) =
    putS "[MODESET] "
    mdPutSlot s
    putS " -> pipe "
    putc (65 + p)
    putc 32
    mdLogMode s m
    if moIsDp s = 1 then
        putS " DP "
        putd moRate.[s]
        putS "kHz x"
        putd moLanes.[s]
    else
        putS (if moKind.[s] = 2 then " HDMI" else " DVI")
        if moScramble.[s] = 1 then putS " scrambled" else putS ""
    if moLimited.[s] = 1 then putS " limited-range" else putS ""
    putS " DPLL"
    putd moPll.[s]
    if ok = 1 then putS " ON\n" else putS " FAILED\n"

let mdEnableOn (s: int) (p: int) (m: int) =
    if s >= 0 && s < moSlots () && p >= 0 && p < 4 then
        mpSlot.[p] <- s
        mpW.[p] <- mdModeAt s m mfHact
        mpH.[p] <- mdModeAt s m mfVact
        mpClk.[p] <- mdModeClk s m
        moPipe.[s] <- p
        moMode.[s] <- m
        moVic.[s] <- mdFindVic s m
        moLimited.[s] <- if moKind.[s] <> 3 && moKind.[s] <> 4 && moVic.[s] > 1 then 1 else 0
        if moIsDp s = 0 then moRate.[s] <- mdModeClk s m
        moScramble.[s] <- if moIsDp s = 0 && (mdI ()).DisplayVer >= 10 && moRate.[s] > 340000 then 1 else 0
        let pw = mdPipeWellOn p
        if pw = 0 then putS "[MODESET] pipe power well TIMEOUT\n"
        mdEnsureCdclk mpClk.[p] moRate.[s]
        mdDdbUpdate (mdActiveMask ()) p

let private mdEnableDpAll (audio: DisplayAudio) (s: int) (p: int) (m: int) (retrain: bool) =
    if moKind.[s] = 4 then mdEdpPanelOn ()
    let ok = mdEnableDp audio s p m retrain
    if ok = 1 then
        mdPipeSetup s p m
        mdDpMn s p
        mdTransOn s p m
    ok

// hsw_crtc_disable + post-disable, reverse of the enable.
let mdDisable audio (s: int) =
    if s >= 0 && s < moSlots () then
        let p = moPipe.[s]
        if p >= 0 && p < 4 then
            mdAudioOff audio s
            if moKind.[s] = 4 then intelPanelPowerOff ()
            mdPlaneOff p
            let conf = mdTransConfReg s p
            intelWr (conf * 1<regoff>) 0
            let _ = mdWait conf (1 <<< 30) 0 100000
            intelWr ((mdTrReg s p 0x60400) * 1<regoff>) 0
            intelWr ((mdTrReg s p 0x60200) * 1<regoff>) 0
            mdDdiBufOff s p
            mdClocksOff s p
            mpSlot.[p] <- -1
            moPipe.[s] <- -1
            moMode.[s] <- -1
            if p >= 1 then adMaybeReleaseWell audio
            putS "[MODESET] "
            mdPutSlot s
            putS " disabled (pipe "
            putc (65 + p)
            putS ")\n"

let private mdEnableMode audio (s: int) (p: int) (m: int) (retrain: bool) =
    if s < 0 || s >= moSlots () || p < 0 || p >= 4 then 0
    else
    let primary = mdReusePrimary p
    let pte = if primary then 0L else mdBlackPte ()
    if not primary && pte = 0L then
        putS "[MODESET] FAILED: LMEM black page unavailable\n"
        0
    else
        let prevRate = moRate.[s]
        let prevCdclk = mdCdclk
        mdEnableOn s p m
        if mdCdclk <> prevCdclk then adOnCdclkChange audio mdCdclk
        let link = if moIsDp s = 1 then mdEnableDpAll audio s p m retrain else mdEnableHdmi s p m
        let ok = if link = 1 then mdPlaneOn p pte else 0
        if ok = 1 then
            if moKind.[s] = 4 then mdEdpBacklight ()
            if moIsDp s = 1 && audio.Slots.[p] = s && (retrain || moRate.[s] <> prevRate) then
                let _ = mdAudioSyncDpLink audio s p
                ()
            mdAudioOn audio s p (mdModeClk s m)
            if moIsDp s = 1 && audio.Slots.[p] = s && mdDpAudioLinkCheck audio s p = 0 then
                let struct (cachedRate, _, _, _) = mdAudioDpMaudCheck audio p
                putS "[MODESET] "
                mdPutSlot s
                putS " DP audio link check MISMATCH cached="
                putd cachedRate
                putS " live="
                putd moRate.[s]
                putS " kHz\n"
        mdLogEnable s p m ok
        if ok = 0 then
            if link = 1 then mdDisable audio s
            else
                mpSlot.[p] <- -1
                mpW.[p] <- 0
                mpH.[p] <- 0
                mpClk.[p] <- 0
                mdDdbStart.[p] <- 0
                mdDdbEnd.[p] <- 0
                moPipe.[s] <- -1
                moMode.[s] <- -1
        ok

let mdEnable audio (s: int) (p: int) (m: int) = mdEnableMode audio s p m false
let mdReenableDp audio (s: int) (p: int) (m: int) = mdEnableMode audio s p m true
