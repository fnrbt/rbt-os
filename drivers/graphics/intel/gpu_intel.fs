[<AutoOpen>]
module GpuIntel

// ============================================================================
// Intel Gen12 display backend: "takeover" driver. Earlier generations
// use intelBindScanout (intel_hpd.fs), with a separate SKL pipe-start path.
//
// The firmware (UEFI GOP) leaves pipe/transcoder/PLL/DDI running.  We do NOT
// modeset.  We only:
//   1. read GGC / DSM (GGTT size, stolen memory),
//   2. find the active pipe + primary plane and log its mode,
//   3. take over the GGTT: map our own framebuffers at fresh GGTT addresses
//      and point PLANE_SURF/PLANE_STRIDE at them,
//   4. double buffer: flip by writing PLANE_SURF, poll DE_PIPE_IIR flip-done
//      (or PLANE_SURFLIVE) for completion,
//   5. bind into gpu_drv.fs (gpuFbAddr = back buffer, gpu_disp.fs flip/flush =
//      present).
// With no enabled pipe we fall back to the old stub behaviour (fake FSGP ABI
// or the GOP framebuffer).  On the fake device (FSGP magic in BAR0) the GGTT /
// plane programming of step 3-4 is still exercised against pipe A, so the
// backend trace can verify the register writes (intelDbgExercise).
//
// Register definitions: models/gpu/regs/intel_regs.fs (module IntelRegs).
// ============================================================================

// --- Registers missing from intel_regs.fs (defined locally) ---
// GFX_FLSH_CNTL_GEN6 (i915_reg.h): write 1 after GGTT PTE updates to flush
// the GGTT TLB / write-combining buffers (gen8_ggtt_invalidate).
let regGfxFlshCntl = 0x101008
// Gen9 eDP transcoder TRANSCONF: TRANSCODER_EDP_OFFSET 0x6F000 + 0x10008 - 0x60000
// = 0x7F008 (pre-Gen11 only; Gen12 has no eDP transcoder).
let regTransConfEdp = 0x7F008
// Mask of PLANE_CTL fields we rewrite: rotate[1:0], tiling[12:10],
// format[27:23] (incl. the ICL+ format LSB at bit 23).
let planeCtlTakeoverMask = 0x0F801C03

// --- Device state ---
// GTTMMADR (BAR0): registers + GGTT at +8 MiB.
let mutable intelMmio : MmioBase = mmioOf 0L
let intelBar0Bytes = 0x1000000     // GTTMMADR: 16 MiB (regs + GGTT at +8 MiB)
let intelSetBar0P (p: PAddr) =
    intelMmio <- mmioOf (int64 p)
let intelAt (reg: int) : MmioBase = regSub intelMmio (reg * 1<regoff>)
let mutable intelGen = 12
let mutable intelGgc = 0
let mutable intelGgttBytes = 0     // PTE table size (bytes)
let intelGgttSpace () : int64<bytes> =
    int64 (intelGgttBytes / ggttPteSize) * int64 ggttPageSize * 1L<bytes>
let mutable intelStolenBytes = 0
let mutable intelDsmBase = 0L     // DSM physical base (int64: may sit above 4 GiB)

// --- Active scanout found at boot ---
let mutable intelPipe = -1
let mutable intelPlane = 0         // 0 = PLANE_1 (primary)
let mutable intelOrigCtl = 0
let mutable intelOrigSurf = 0
let mutable intelOrigStrideBytes = 0
let mutable intelModeW = 0
let mutable intelModeH = 0
let mutable intelOrigTiling = 0    // planeTile* of the firmware surface
let mutable intelOrigFmt = 0
let mutable intelOrigOffset = 0

// --- Our double-buffered framebuffers ---
let mutable intelFbPhys0 = 0L     // phys (stolen/RAM) or LMEM offset (dGfx)
let mutable intelFbPhys1 = 0L
let mutable intelFbCpu0 : KPtr = kptrNull   // CPU address: BAR2 aperture + GGTT (stolen) or the RAM itself
let mutable intelFbCpu1 : KPtr = kptrNull
let mutable intelAper : KPtr = kptrNull     // GMADR (BAR2) base, identity mapped; null = none
let mutable intelAperBytes = 0L    // BAR2 size (int64: resizable BARs exceed 2 GiB)
let mutable intelFbGgtt0 = 0
let mutable intelFbGgtt1 = 0
let mutable intelFbStride = 0
let mutable intelFbBytes = 0
let mutable intelFbPages = 0
let mutable intelFront = 0         // buffer index currently scanned out
let mutable intelFlipPending = -1  // a timed-out flip can still latch
let mutable intelTiling = 0        // our buffers' tiling: the firmware's if supported
let mutable intelTileRows = 1      // rows per tile row: 1 linear, 8 X, 32 Y
let mutable intelFbRows = 0        // intelModeH rounded up to whole tile rows
let mutable intelShadow : KPtr = kptrNull   // canonical linear draw buffer (gpuFbK ())
let mutable intelShadowBuf = 0            // IPC handle when the shadow can be shared with GT
let mutable intelShadowStride = 0
let mutable intelGgttNext = 0      // next free GGTT address in our range
let mutable intelFlips = 0
let mutable intelFlipTimeouts = 0

// Frame polling and timeouts, in calibrated microseconds.
let mutable intelPollDelay = 33L<us>
let mutable intelFlipTimeoutUs = 67000L<us>
let mutable intelFrameUs = 0L<us>

// Debug: exercise GGTT + PLANE_SURF/STRIDE programming with no enabled pipe.
// -1 = auto (only when BAR0 carries the fake device's FSGP magic), 0 = off, 1 = on.
// 2 = fake device only: first imitate a GOP handoff from the guest side
//     (enable pipe A + plane 1 at the FSGP mode), then run the real takeover.
let mutable intelDbgExercise = -1

// ----------------------------------------------------------------------------
// Small helpers
// ----------------------------------------------------------------------------
let intelRd (off: int<regoff>) = regRd32 intelMmio off
let intelWr (off: int<regoff>) (v: int) = regWr32 intelMmio off v

let intelPutHex (label: string) (v: int) =
    putS label
    putx32 v

let intelCopyBytes (dst: KPtr) (src: KPtr) (count: int) = kCopy dst src (count * 1<bytes>)

let intelStrideUnit (tiling: int) =
    if tiling = planeTileX then planeStrideUnitX
    elif tiling = planeTileLinear then planeStrideUnitLinear
    else planeStrideUnitY

let intelPutPipe (pipe: int) =
    putS "pipe "
    putc (65 + pipe)

let intelAlignUp (v: int) (a: int) = ((v + a - 1) / a) * a
let intelAlignUpL (v: int64) (a: int64) = ((v + a - 1L) / a) * a
let intelMaxL (a: int64) (b: int64) = if a > b then a else b
let intelMinL (a: int64) (b: int64) = if a < b then a else b
// 64-bit hex, same format as putx (0x + 16 digits).
let intelPutxL (v: int64) =
    putc 48
    putc 120
    let mutable i = 60
    while i >= 0 do
        let n = int ((v >>> i) &&& 0xFL)
        putc (if n < 10 then 48 + n else 87 + n)   // no per-call digit table: PID 0 never collects
        i <- i - 4

let intelTsc () : int64 = int64 (cycles ())

let intelDelay (duration: int64<us>) = spinUs duration

// Display version 13 (XE_LPD): ADL-P / ADL-N / RPL-P / RPL-U device IDs
// (i915 INTEL_ADLP_IDS, INTEL_ADLN_IDS, INTEL_RPLP_IDS, INTEL_RPLU_IDS).
// Everything else on Gen12 is display 12 (TGL/RKL/ADL-S/RPL-S).
let intelIsDisplay13Id (did: int) =
    let hi = (did >>> 8) &&& 0xFF
    let lo = did &&& 0xFF
    if hi = 0x46 then
        if lo >= 0xA0 && lo <= 0xA3 then 1
        elif lo = 0xA6 || lo = 0xA8 || lo = 0xAA || lo = 0x26 || lo = 0x28 || lo = 0x2A then 1
        elif lo >= 0xB0 && lo <= 0xB3 then 1
        elif lo >= 0xC0 && lo <= 0xC3 then 1
        elif lo >= 0xD0 && lo <= 0xD4 then 1
        else 0
    elif hi = 0xA7 then
        if lo = 0x20 || lo = 0x21 || lo = 0xA0 || lo = 0xA1 then 1
        elif lo >= 0xA8 && lo <= 0xAD then 1
        else 0
    else 0

let mutable intelDisplayVer = 12
let mutable intelPchIsCnp = 0

// Discrete Intel (DG2 / Arc, 8086:56xx): local memory (LMEM) behind BAR2,
// no GGC / stolen system memory, no GMADR aperture.  GGTT PTEs for LMEM pages
// carry the LM bit and hold the LMEM offset, which the CPU reaches through
// BAR2 (the CPU-visible part of LMEM).
let mutable intelIsDgfx = 0
let intelIsDgfxId (did: int) = if (did >>> 8) &&& 0xFF = 0x56 then 1 else 0
let ggttPteLm = 2

// Display-owned LMEM (until J3's LMEM allocator adopts it as a SCANOUT BO):
// plain ints, read by J3's allocator at init to reserve both ranges.
// LMEM offsets are int64 (LMEM can exceed 2 GiB).
let mutable intelLmemFwBase = 0L   // firmware fb pages, from the live GGTT PTEs
let mutable intelLmemFwEnd = 0L
let mutable intelLmemDispBase = 0L // our two scanout buffers
let mutable intelLmemDispEnd = 0L
let intelLmemDispMax = 128 * 0x100000   // cap; actual use is intelLmemDispEnd
let mutable intelLmemReady = 0     // display range allocator set up
let mutable intelLmemBlackPg = 0L  // zeroed LMEM block for black planes (LMEM offset)

let intelHasFakeMagic () =
    if regRd32 intelMmio (fakeGpuRegMagic * 1<regoff>) = fakeGpuMagic then 1 else 0

let intelDbgEnabled () =
    if intelDbgExercise >= 0 then intelDbgExercise
    else intelHasFakeMagic ()

// ----------------------------------------------------------------------------
// Step 1: GGC / stolen memory / GGTT size
// ----------------------------------------------------------------------------
let intelGgttMiB (ggms: int) = if ggms = 0 then 0 else 1 <<< ggms

let intelStolenMiB (gms: int) =
    if gms < 0xF0 then gms * 32 else (gms - 0xEF) * 4

let intelLogGgc (ggms: int) (gms: int) =
    putS "[GPU-INTEL] GGC(cfg 0x50)="
    putx16 intelGgc
    putS " GGMS="
    putd ggms
    putS " GGTT="
    putd (intelGgttBytes / 0x100000)
    putS "MiB space="
    putd (int (intelGgttSpace () / 0x100000L<bytes>))
    putS "MiB GMS="
    putx8 gms
    putS " stolen="
    putd (intelStolenBytes / 0x100000)
    putS "MiB\n"

let intelReadGgc () =
    let ggc = pciRead16 gpuPciBus gpuPciDev gpuPciFunc cfgGgc
    intelGgc <- ggc
    let ggms = (ggc >>> 6) &&& 3
    let gms = (ggc >>> 8) &&& 0xFF
    intelGgttBytes <- (intelGgttMiB ggms) * 0x100000
    intelStolenBytes <- (intelStolenMiB gms) * 0x100000
    intelLogGgc ggms gms

let intelReadDsmCfg () =
    if intelGen >= 11 then
        let lo = pciRead32 gpuPciBus gpuPciDev gpuPciFunc cfgBsmLoGen11
        let hi = pciRead32 gpuPciBus gpuPciDev gpuPciFunc cfgBsmHiGen11
        (int64 lo &&& 0xFFF00000L) ||| (int64 hi <<< 32)
    else
        int64 (pciRead32 gpuPciBus gpuPciDev gpuPciFunc cfgBsmGen9) &&& 0xFFF00000L

let intelReadDsm () =
    intelDsmBase <- intelReadDsmCfg ()
    let mutable dsm = mmioStruct<DsmBase> (intelAt regDsmBase)
    let mmioLo = dsm.baseLo
    let mmioHi = dsm.baseHi
    putS "[GPU-INTEL] gen="
    putd intelGen
    putS " DSM(cfg)="
    intelPutxL intelDsmBase
    putS " DSMBASE(mmio)="
    intelPutxL (int64 mmioLo * 0x100000L + (int64 mmioHi <<< 32))
    putS " GGC(mmio)="
    putx32 (intelRd (regGgc * 1<regoff>))
    nl ()

// Stolen memory (DSM) belongs to the GPU: the firmware framebuffer lives
// there, and it must never be handed out as RAM.  Report how the UEFI memory
// map types it (it should be reserved), then remove it from the page
// allocator whatever the map says.
let intelUefiMemType (phys: PAddr) =
    let n = bootMemDescCount ()
    let mutable typ = -1
    let mutable di = 0
    while di < n do
        let b = int64 (bootMemDescPhys di)
        if int64 phys >= b && int64 phys < b + bootMemDescPages di * 4096L then typ <- bootMemDescType di
        di <- di + 1
    typ

let intelReserveStolen () =
    if intelStolenBytes > 0 && intelDsmBase <> 0L then
        let typ = intelUefiMemType (paddrOf intelDsmBase)
        let s = pageIdxClamp intelDsmBase
        let e = pageIdxClamp (pageAlignUp (intelDsmBase + int64 intelStolenBytes))
        let withdrawn = pageReserveIdxRange s e
        putS "[GPU-INTEL] stolen "
        intelPutxL intelDsmBase
        putS " +"
        putd (intelStolenBytes / 0x100000)
        putS "MiB: UEFI memory type "
        putd typ
        if typ = 7 then putS " (conventional!)" else putS ""
        putS ", "
        putd withdrawn
        putS " free pages withdrawn from the page allocator\n"

// ----------------------------------------------------------------------------
// Step 2: find the active pipe / primary plane, log the current mode
// ----------------------------------------------------------------------------
let intelTransEnabled (pipe: int) =
    let mutable tc = mmioStruct<TransConf> (intelAt (regTransConf pipe))
    tc.enable

let intelEdpEnabled () =
    if intelGen >= 11 then 0
    else
    let mutable tc = mmioStruct<TransConf> (intelAt regTransConfEdp)
    tc.enable

let intelPlaneEnabled (pipe: int) =
    let mutable pc = mmioStruct<PlaneCtl> (intelAt (regPlaneCtl pipe 0))
    pc.enable

let intelPipeActive (pipe: int) =
    let pl = intelPlaneEnabled pipe
    let tr = intelTransEnabled pipe
    let ed = intelEdpEnabled ()
    if pl = 1 && (tr = 1 || ed = 1) then 1 else 0

let intelLogPipe (pipe: int) =
    putS "[GPU-INTEL] "
    intelPutPipe pipe
    intelPutHex " TRANSCONF=" (intelRd ((regTransConf pipe) * 1<regoff>))
    intelPutHex " PLANE_CTL=" (intelRd ((regPlaneCtl pipe 0) * 1<regoff>))
    intelPutHex " PLANE_SURF=" (intelRd ((regPlaneSurf pipe 0) * 1<regoff>))
    nl ()

let intelPipeCount () = if intelGen >= 12 then 4 else 3

// Pipe B/C/D registers live in power wells PW_3/4/5 (PWR_WELL_CTL_DRIVER
// state bit 2*(pipe+1)); pipe A is always on.  Hardware drops writes to a
// powered-down well, so we never touch those registers.
// Display 13 (xelpd_power_wells_main): pipes A..D are in PW_A..PW_D
// (idx 5..8, fuse power gates PG6..PG9), pipe A included.
let intelPipeWellIdx (pipe: int) = if intelDisplayVer >= 13 then 5 + pipe else pipe + 1

let intelPipePowered (pipe: int) =
    if pipe = 0 && intelDisplayVer < 13 then 1
    else ((intelRd (regPwrWellCtlDriver * 1<regoff>)) >>> (pwrWellStateBit (intelPipeWellIdx pipe))) &&& 1

// TRANS_DDI_FUNC_CTL port select (TGL+: port+1; 1 = DDI A, normally eDP).
let intelDdiPort (pipe: int) =
    let mutable f = mmioStruct<TransDdiFuncCtl> (intelAt (regTransDdiFuncCtl pipe))
    f.port

let mutable intelActiveMask = 0    // bit p = pipe p active at boot
let mutable intelFwEnd = 0         // end of the highest firmware surface (GGTT)

let intelPipeActiveAt (mask: int) (p: int) = (mask >>> p) &&& 1

// Plane 1 of an active pipe: where its surface ends in the GGTT (every
// firmware surface stays mapped until we have flipped away from it).
let intelPlaneEnd (pipe: int) =
    let mutable pc = mmioStruct<PlaneCtl> (intelAt (regPlaneCtl pipe 0))
    let mutable st = mmioStruct<PlaneStride> (intelAt (regPlaneStride pipe 0))
    let mutable sz = mmioStruct<PlaneSize> (intelAt (regPlaneSize pipe 0))
    let surf = (intelRd ((regPlaneSurf pipe 0) * 1<regoff>)) &&& ~~~0xFFF
    let stride = st.stride * (intelStrideUnit pc.tiled)
    surf + stride * (intelAlignUp (sz.heightM1 + 1) 32)

let intelScanPipe (p: int) =
    if intelPipePowered p = 0 then
        putS "[GPU-INTEL] "
        intelPutPipe p
        putS " power well off\n"
    else
        intelLogPipe p
        if intelPipeActive p = 1 then
            intelActiveMask <- intelActiveMask ||| (1 <<< p)
            intelFwEnd <- gpuMax intelFwEnd (intelPlaneEnd p)

// Lowest active pipe, preferring one driving DDI A (eDP) on Gen12.
let intelPickPrimary () =
    let mutable best = -1
    let mutable p = intelPipeCount () - 1
    while p >= 0 do
        if intelPipeActiveAt intelActiveMask p = 1 && intelGen >= 12 && intelDdiPort p = 1 then best <- p
        p <- p - 1
    p <- intelPipeCount () - 1
    while p >= 0 && best < 0 do
        if intelPipeActiveAt intelActiveMask p = 1 then best <- p
        p <- p - 1
    best

let intelFindPipe () =
    intelActiveMask <- 0
    intelFwEnd <- 0
    let n = intelPipeCount ()
    let mutable p = 0
    while p < n do
        intelScanPipe p
        p <- p + 1
    intelPipe <- intelPickPrimary ()
    intelPipe


let intelModeFromRegs (pipe: int) =
    let mutable src = mmioStruct<PipeSrc> (intelAt (regPipeSrc pipe))
    let mutable sz = mmioStruct<PlaneSize> (intelAt (regPlaneSize pipe intelPlane))
    let srcW = src.widthM1 + 1
    let srcH = src.heightM1 + 1
    let szW = sz.widthM1 + 1
    let szH = sz.heightM1 + 1
    intelModeW <- if srcW > 1 then srcW else szW
    intelModeH <- if srcH > 1 then srcH else szH

let intelLogTimings (pipe: int) =
    let mutable ht = mmioStruct<TransTotal> (intelAt (regTransHtotal pipe))
    let mutable vt = mmioStruct<TransTotal> (intelAt (regTransVtotal pipe))
    putS "[GPU-INTEL] timings h="
    putd (ht.activeM1 + 1)
    putc 47
    putd (ht.totalM1 + 1)
    putS " v="
    putd (vt.activeM1 + 1)
    putc 47
    putd (vt.totalM1 + 1)
    nl ()

let intelLogMode (pipe: int) (tiling: int) (fmt: int) =
    putS "[GPU-INTEL] "
    intelPutPipe pipe
    putS " plane 1 mode="
    putd intelModeW
    putc 120
    putd intelModeH
    putS " fmt="
    putd fmt
    putS " tiling="
    putd tiling
    intelPutHex " surf=" intelOrigSurf
    putS " stride="
    putd intelOrigStrideBytes
    intelPutHex " PLANE_SIZE=" (intelRd ((regPlaneSize pipe intelPlane) * 1<regoff>))
    intelPutHex " PIPESRC=" (intelRd ((regPipeSrc pipe) * 1<regoff>))
    nl ()

let intelReadMode (pipe: int) =
    let mutable pc = mmioStruct<PlaneCtl> (intelAt (regPlaneCtl pipe intelPlane))
    let mutable st = mmioStruct<PlaneStride> (intelAt (regPlaneStride pipe intelPlane))
    let tiling = pc.tiled
    let fmt = pc.format
    intelOrigCtl <- intelRd ((regPlaneCtl pipe intelPlane) * 1<regoff>)
    intelOrigSurf <- (intelRd ((regPlaneSurf pipe intelPlane) * 1<regoff>)) &&& ~~~0xFFF
    intelOrigStrideBytes <- st.stride * (intelStrideUnit tiling)
    intelOrigTiling <- tiling
    intelOrigFmt <- fmt
    intelOrigOffset <- intelRd ((regPlaneOffset pipe intelPlane) * 1<regoff>)
    intelModeFromRegs pipe
    intelLogMode pipe tiling fmt
    intelLogTimings pipe

// ----------------------------------------------------------------------------
// Step 3: framebuffers + GGTT
// ----------------------------------------------------------------------------
let intelBufPhys (idx: int) = if idx = 0 then intelFbPhys0 else intelFbPhys1
let intelBufCpuK (idx: int) : KPtr = if idx = 0 then intelFbCpu0 else intelFbCpu1
// int32-port: raw form kept only for ap.fs's panic painter (RB7); goes when ap.fs ports.
let intelBufCpu (idx: int) = int (int64 (intelBufCpuK idx))
let intelBufGgtt (idx: int) = if idx = 0 then intelFbGgtt0 else intelFbGgtt1

// GGTT top reserve: the top 256 MiB belong to the GT driver (J3, BOs); our
// scanout allocations stay below.
let intelGgttTopReserve = 0x10000000L<bytes>
let intelGgttLimit () =
    let space = intelGgttSpace ()
    (if space > 0L<bytes> then space else 0x100000000L<bytes>) - intelGgttTopReserve

// First free GGTT address: above whatever the firmware is scanning out
// (never below 16 MiB), 1 MiB aligned, so the GOP mapping stays intact
// until our first flip completes.
let intelPickGgttBase () =
    let origEnd = gpuMax intelFwEnd (intelOrigSurf + intelOrigStrideBytes * (intelAlignUp intelModeH 32))
    let lo = if origEnd > 0x1000000 then origEnd else 0x1000000
    intelAlignUp lo 0x100000

let intelTileRowsOf (t: int) =
    if t = planeTileX then 8
    elif t = planeTileY then 32
    else 1

// Tilings we draw into (through the linear shadow): linear, X, legacy Y.
// Yf / Tile-4 are converted to linear.
let intelTilingSupported (t: int) =
    if t = planeTileLinear || t = planeTileX || t = planeTileY then 1 else 0

// Keep the firmware's tiling and stride where possible, so the takeover only
// changes PLANE_SURF; otherwise linear with the minimal 64-byte stride.
let intelChooseLayout () =
    let keep = intelTilingSupported intelOrigTiling
    intelTiling <- if keep = 1 then intelOrigTiling else planeTileLinear
    intelTileRows <- intelTileRowsOf intelTiling
    let unit = intelStrideUnit intelTiling
    let minStride = intelAlignUp (intelModeW * 4) unit
    let fw = intelOrigStrideBytes
    let fwOk = if keep = 1 && fw >= minStride && (fw / unit) * unit = fw then 1 else 0
    intelFbStride <- if fwOk = 1 then fw else minStride
    intelFbRows <- intelAlignUp intelModeH intelTileRows

// Scanout buffers live in the unused part of stolen memory, above every
// firmware image (as i915 does: its initial-plane takeover only accepts a
// plane whose pages are in stolen, so a later Linux can inherit our screen).
// The top 1 MiB of DSM stays reserved.  The page allocator never sees
// stolen; when it is too small we fall back to ordinary RAM.
// GGTT PTEs are 64-bit: phys (or LMEM offset) bits 45:12 | flags | present.
let intelPtePhysMask = 0x3FFFFFFFF000L
let intelPteOffset (g: int) : int<regoff> =
    (0x800000 + int (((int64 g &&& 0xFFFFFFFFL) / 4096L) * 8L)) * 1<regoff>
let intelPteRd (g: int) : int64 = regRd64 intelMmio (intelPteOffset g)
let intelPteWr (g: int) (pte: int64) = regWr64 intelMmio (intelPteOffset g) pte
let intelPtePhys (pte: int64) : int64 = pte &&& intelPtePhysMask
// Allocator cursor: physical (stolen) on iGPU, LMEM offset on dGfx.
let mutable intelStolenNext = 0L
let mutable intelStolenEnd = 0L

let intelInStolen (phys: int64) =
    if phys >= intelDsmBase && phys < intelDsmBase + int64 intelStolenBytes then 1 else 0

// Highest stolen address any firmware GGTT mapping (below intelFwEnd) uses.
let intelFwStolenTop () =
    let mutable hi = intelDsmBase
    let mutable g = 0
    while g < intelFwEnd do
        let pte = intelPteRd g
        let phys = intelPtePhys pte
        if pte &&& 1L = 1L && intelInStolen phys = 1 then hi <- intelMaxL hi (phys + 4096L)
        g <- g + 4096
    hi

let intelStolenInit () =
    intelStolenNext <- 0L
    intelStolenEnd <- 0L
    if intelStolenBytes > 0x100000 && intelDsmBase <> 0L then
        intelStolenNext <- intelAlignUpL (intelFwStolenTop ()) 0x10000L
        intelStolenEnd <- intelDsmBase + int64 intelStolenBytes - 0x100000L

let intelMapRange (phys: int64) (pages: int) =
    let _ = pageMapIdentityRangeP (paddrOf phys) (pages * 4096)
    ()

let intelStolenAlloc (pages: int) =
    let bytes = int64 (pages * 4096)
    if intelStolenNext = 0L || intelStolenNext + bytes > intelStolenEnd then 0L
    else
    let phys = intelStolenNext
    intelStolenNext <- intelAlignUpL (phys + bytes) 0x10000L
    intelMapRange phys pages
    phys

// LMEM span the firmware's GGTT mappings (LM bit) use, below intelFwEnd.
let intelLmemFwScan () =
    let mutable lo = -1L
    let mutable hi = 0L
    let mutable g = 0
    while g < intelFwEnd do
        let pte = intelPteRd g
        if pte &&& 3L = 3L then
            let off = intelPtePhys pte
            if lo < 0L || off < lo then lo <- off
            if off + 4096L > hi then hi <- off + 4096L
        g <- g + 4096
    intelLmemFwBase <- if lo < 0L then 0L else lo
    intelLmemFwEnd <- hi

// Our buffers sit right above the firmware image (never at offset 0, so 0
// stays "no buffer"), 64 KiB aligned (DG2 scanout alignment), inside the
// CPU-visible window (BAR2), capped at intelLmemDispMax.
let intelLmemInit () =
    intelLmemFwScan ()
    intelLmemDispBase <- intelAlignUpL (intelMaxL intelLmemFwEnd 0x10000L) 0x10000L
    intelLmemDispEnd <- intelLmemDispBase
    intelStolenNext <- intelLmemDispBase
    intelStolenEnd <- intelMinL intelAperBytes (intelLmemDispBase + int64 intelLmemDispMax)
    intelLmemReady <- 1

let intelLmemAlloc (pages: int) =
    let bytes = int64 (intelAlignUp (pages * 4096) 0x10000)
    if intelStolenNext + bytes > intelStolenEnd then 0L
    else
    let off = intelStolenNext
    intelStolenNext <- off + bytes
    intelLmemDispEnd <- intelStolenNext
    off

let intelScanoutAlloc (pages: int) =
    if intelIsDgfx = 1 then intelLmemAlloc pages
    else
    let st = intelStolenAlloc pages
    if st <> 0L then st else int64 (pageAllocContiguousP pages)

// CPU access to stolen goes through the GMADR aperture (BAR2): offset X is
// GGTT address X.  Gen12 iGPUs block direct CPU access to DSM.  The aperture
// is mapped write-combining (PAT entry 4 = WC, PTE PAT bit), so the CPU
// never caches it and no clflush is needed; an sfence drains it.
let intelHasAper () = if int64 intelAper <> 0L then 1 else 0

let intelIsAper (addr: KPtr) =
    if intelHasAper () = 1 && kDiff addr intelAper >= 0L<bytes> && kDiff addr intelAper < intelAperBytes * 1L<bytes> then 1 else 0

// CPU address of a buffer: LMEM offset or GGTT address inside the aperture,
// else the (identity-mapped) RAM itself.
let intelCpuOf (phys: int64) (ggtt: int) (bytes: int) : KPtr =
    if intelIsDgfx = 1 then kAddL intelAper (phys * 1L<bytes>)
    elif intelInStolen phys = 1 && intelHasAper () = 1 && int64 (ggtt + bytes) <= intelAperBytes then kAdd intelAper (ggtt * 1<bytes>)
    else kvaOfPaddr (paddrOf phys)

// Called synchronously on the BSP before APs start and before GPU spawn.
let intelAperInit (bdf: Bdf) =
    let resource = pciBarOf bdf 2
    let bar = barPhys resource
    let size = if int64 bar = 0L then 0L<bytes> else barBytes resource
    intelAper <- if int64 size > 0L then pageMapWcEarly bar size else kptrNull
    intelAperBytes <- if int64 intelAper <> 0L then int64 size else 0L
    putS "[GPU-INTEL] aperture (GMADR, BAR2) "
    intelPutxL (int64 bar)
    putS " +"
    putd (int (int64 size / 0x100000L))
    if int64 intelAper = 0L then putS "MiB: unusable, stolen accessed directly\n"
    else putS "MiB: mapped WC\n"

// Scalar PCH panel state (no process-heap pointers in module mutables).
let mutable private intelPanelValid = 0
let mutable private intelPanelLayout = 0
let mutable private intelPanelPipe = -1
let mutable private intelPanelDdi = 0
let mutable private intelPanelPower = 0
let mutable private intelPanelPwmCtl = 0
let mutable private intelPanelIncrement = 0
let mutable private intelPanelPeriod = 0
let mutable private intelPanelGated = false
let mutable private intelHpdStable = -1
let mutable private intelHpdSample = -1
let mutable intelScanoutDue = deadlineNever

let intelResetScanout () =
    intelPanelValid <- 0
    intelPanelLayout <- 0
    intelPanelPipe <- -1
    intelPanelDdi <- 0
    intelPanelPower <- 0
    intelPanelPwmCtl <- 0
    intelPanelIncrement <- 0
    intelPanelPeriod <- 0
    intelPanelGated <- false
    gpuBrightnessPct <- -1
    intelHpdStable <- -1
    intelHpdSample <- -1
    intelScanoutDue <- deadlineNever

let intelLogExternalRoute pipe read =
    match IntelScanout.externalRoute pipe read with
    | Some (struct (port, mode)) ->
        putS "[GPU-INTEL] external pipe "
        putc (65 + pipe)
        putS " DDI "
        putc (65 + port)
        putS (if mode = 2 then " DP SST\n" elif mode = 1 then " DVI\n" else " HDMI\n")
    | None -> ()

// regular: the regular transcoders are powered and may be read.
let intelAdoptDdi layout pipe regular read =
    let struct (ok, ddi, power, ctl, increment, period, pct) =
        IntelScanout.readPchPanelFields layout pipe read
    if ok then
        intelPanelValid <- 1
        intelPanelLayout <- layout
        intelPanelPipe <- pipe
        intelPanelDdi <- ddi
        intelPanelPower <- power
        intelPanelPwmCtl <- ctl
        intelPanelIncrement <- increment
        intelPanelPeriod <- period
        intelPanelGated <- false
        gpuBrightnessPct <- pct
        putS "[GPU-INTEL] eDP PCH brightness "
        putd pct
        putS "% (kept)\n"
    elif regular then
        intelLogExternalRoute pipe read
    intelHpdStable <- IntelScanout.externalHpd read
    intelHpdSample <- intelHpdStable
    if intelHpdStable >= 0 then
        putS "[GPU-INTEL] HPD B/C/D mask="
        putd intelHpdStable
        nl ()

// The aperture-only backend does not own firmware HPD interrupts. Sample
// on display requests and schedule one confirmation only for changed levels.
let intelScanoutService () =
    if gpuBackend = 6 && intelHpdStable >= 0 && (deadlineIsNever intelScanoutDue || deadlinePassed intelScanoutDue) then
        let sample = IntelScanout.externalHpd (fun reg -> regRd32 (mmioOf (int64 gpuPciBar0P)) (reg * 1<regoff>))
        let struct (newStable, newPending, changed) =
            IntelScanout.debounceHpd intelHpdStable intelHpdSample sample
        intelHpdStable <- newStable
        intelHpdSample <- newPending
        intelScanoutDue <- if newPending >= 0 && newPending <> newStable then deadlineInMs 20L<ms> else deadlineNever
        if changed <> 0 then
            for bit = 0 to 2 do
                if changed &&& (1 <<< bit) <> 0 then
                    putS "[GPU-INTEL] HPD DDI "
                    putc (66 + bit)
                    putS (if newStable &&& (1 <<< bit) = 0 then " low\n" else " high\n")

let intelLmemBlack () =
    if intelLmemBlackPg = 0L then
        let pg = if intelLmemReady = 1 then intelLmemAlloc 16 else 0x10000L
        if pg <> 0L && intelHasAper () = 1 && pg + 0x10000L <= intelAperBytes then
            kZero (kAddL intelAper (pg * 1L<bytes>)) 0x10000<bytes>
            cpuSfence ()
            intelLmemBlackPg <- pg
    intelLmemBlackPg

let intelLogWhere (phys: int64) =
    intelPutxL phys
    if intelIsDgfx = 1 then putS " (lmem)"
    elif intelInStolen phys = 1 then putS " (stolen)" else putS " (RAM)"

let intelLogLmem () =
    putS "[GPU-INTEL] lmem: firmware fb "
    intelPutxL intelLmemFwBase
    putS ".."
    intelPutxL intelLmemFwEnd
    putS ", display "
    intelPutxL intelLmemDispBase
    putS ".."
    intelPutxL intelLmemDispEnd
    putS " (BAR2 window "
    putd (int (intelAperBytes / 0x100000L))
    putS "MiB)\n"

let intelLogFbs () =
    putS "[GPU-INTEL] scanout buffers: fb0="
    intelLogWhere intelFbPhys0
    putS " fb1="
    intelLogWhere intelFbPhys1
    putS ", "
    putd (int ((intelMaxL 0L (intelStolenEnd - intelStolenNext)) / 0x100000L))
    putS " MiB of stolen left\n"

// Drawing goes to a linear RAM shadow; at present the dirty box is copied
// (tiled if needed) into the back buffer -- through the aperture when the
// buffers are in stolen.
let intelAllocShadow () =
    intelShadowStride <- intelAlignUp (intelModeW * 4) 64
    let pages = (intelShadowStride * intelModeH + 4095) / 4096
    let h = if (intelGen = 9 || intelGen = 12) && intelIsDgfx = 0 then bufAlloc (pages * 4096) else 0
    if h <> 0 && bufIsContig h = 1 then
        intelShadowBuf <- h
        intelShadow <- bufAddrPtr h
    else
        if h <> 0 then bufRelease h
        intelShadow <- pageAllocContiguousK pages
    if int64 intelShadow = 0L then 0
    else
    kZero intelShadow ((pages * 4096) * 1<bytes>)
    1

let intelAllocFbs () =
    intelChooseLayout ()
    intelFbBytes <- intelFbStride * intelFbRows
    intelFbPages <- (intelFbBytes + 4095) / 4096
    if intelIsDgfx = 1 then intelLmemInit () else intelStolenInit ()
    intelFbPhys0 <- intelScanoutAlloc intelFbPages
    intelFbPhys1 <- intelScanoutAlloc intelFbPages
    if intelFbPhys0 = 0L || intelFbPhys1 = 0L then 0
    else
    if intelIsDgfx = 1 then intelLogLmem ()
    intelLogFbs ()
    intelFbGgtt0 <- intelPickGgttBase ()
    intelFbGgtt1 <- intelFbGgtt0 + intelAlignUp (intelFbPages * 4096) 0x100000
    intelFbCpu0 <- intelCpuOf intelFbPhys0 intelFbGgtt0 (intelFbPages * 4096)
    intelFbCpu1 <- intelCpuOf intelFbPhys1 intelFbGgtt1 (intelFbPages * 4096)
    if intelIsAper intelFbCpu0 = 0 then kZero intelFbCpu0 ((intelFbPages * 4096) * 1<bytes>)
    if intelIsAper intelFbCpu1 = 0 then kZero intelFbCpu1 ((intelFbPages * 4096) * 1<bytes>)
    intelGgttNext <- intelFbGgtt1 + intelAlignUp (intelFbPages * 4096) 0x100000
    if (int64 intelFbGgtt1 + int64 intelFbPages * 4096L) * 1L<bytes> > intelGgttLimit () then 0 else intelAllocShadow ()

// One 64-bit PTE per 4 KiB page: phys | flags | present.  flags: LM (bit 1)
// for LMEM pages on dGfx (phys is then the LMEM offset); PAT 0.
let intelGgttMapF (gfx: int) (phys: DmaAddr) (pages: int) (flags: int) =
    let mutable i = 0
    while i < pages do
        intelPteWr (gfx + i * 4096) ((dmaRaw phys + int64 i * 4096L) ||| int64 flags ||| 1L)
        i <- i + 1

let intelGgttMap (gfx: int) (phys: DmaAddr) (pages: int) = intelGgttMapF gfx phys pages 0
let intelFbPteFlags () = if intelIsDgfx = 1 then ggttPteLm else 0

let intelGgttFlush () =
    cpuMfence ()
    intelWr (regGfxFlshCntl * 1<regoff>) 1
    let _ = intelRd (regGfxFlshCntl * 1<regoff>)
    ()

let intelLogFb (idx: int) =
    putS "[GPU-INTEL] fb"
    putd idx
    intelPutHex " phys=" (int (intelBufPhys idx))     // low 32 bits, as before
    intelPutHex " ggtt=" (intelBufGgtt idx)
    putS " cpu="
    intelPutxL (int64 (intelBufCpuK idx))
    if intelIsAper (intelBufCpuK idx) = 1 then putS " (aperture)" else putS ""
    putS " pages="
    putd intelFbPages
    intelPutHex " pte@bar0+" (ggttPteAddr (intelBufGgtt idx))
    nl ()

let intelSetupGgtt () =
    let fbDma phys = if intelIsDgfx = 1 then dmaOfDevice phys else dmaOfPaddr (paddrOf phys)
    intelGgttMapF intelFbGgtt0 (fbDma intelFbPhys0) intelFbPages (intelFbPteFlags ())
    intelGgttMapF intelFbGgtt1 (fbDma intelFbPhys1) intelFbPages (intelFbPteFlags ())
    intelGgttFlush ()
    intelLogFb 0
    intelLogFb 1

// XRGB8888 in our tiling, no rotation; keep enable and every other bit.
// Equal to the firmware's value when it already scans out XRGB8888 in a
// tiling we support.
let intelTakeoverCtl (cur: int) =
    (cur &&& ~~~planeCtlTakeoverMask) ||| (planeFmtXrgb8888 <<< 24) ||| (intelTiling <<< 10)

let intelLogKept (changed: int) =
    if changed = 1 then putS " (changed)" else putS " (kept)"

// PLANE_CTL/STRIDE/OFFSET are double-buffered and latch on the PLANE_SURF
// write, so program them first and arm with the flip.  Registers that already
// hold the right value are not rewritten.
let intelProgramPlane () =
    let p = intelPipe
    let ctl = intelRd ((regPlaneCtl p intelPlane) * 1<regoff>)
    let newCtl = intelTakeoverCtl ctl
    let unit = intelStrideUnit intelTiling
    let units = intelFbStride / unit
    let oldUnits = (intelRd ((regPlaneStride p intelPlane) * 1<regoff>)) &&& 0xFFF
    let ctlChg = if newCtl <> ctl then 1 else 0
    let strideChg = if units <> oldUnits then 1 else 0
    if ctlChg = 1 then intelWr ((regPlaneCtl p intelPlane) * 1<regoff>) newCtl
    if intelOrigOffset <> 0 then intelWr ((regPlaneOffset p intelPlane) * 1<regoff>) 0
    if strideChg = 1 then intelWr ((regPlaneStride p intelPlane) * 1<regoff>) units
    putS "[GPU-INTEL] plane programmed"
    intelPutHex " PLANE_CTL=" newCtl
    intelLogKept ctlChg
    putS " tiling="
    putd intelTiling
    putS " PLANE_STRIDE="
    putd units
    putc 120
    putd unit
    putc 66
    intelLogKept strideChg
    if strideChg = 1 then intelPutHex " was=" oldUnits
    nl ()

let intelFlipBit () = 1 <<< (dePipePlaneFlipDoneBit intelPlane)

// ----------------------------------------------------------------------------
// Step 4a: CPU -> display coherency hook
// ----------------------------------------------------------------------------
// The display engine reads memory without snooping the CPU caches, so every
// byte drawn since the last flip is written back before PLANE_SURF points at
// it: CLFLUSHOPT per 64-byte line (CLFLUSH if CPUID.(7,0):EBX[23] is clear),
// then SFENCE (CLFLUSHOPT is only ordered by fences).
let mutable intelFlushCalls = 0
let mutable intelFlushBytes = 0
let mutable intelFlushLines = 0
let mutable intelFlushCycles = 0L  // last call
let mutable intelFlushCyclesTotal = 0L
let intelFlushSpan (addr: KPtr) (len: int) =
    if len > 0 && intelIsAper addr = 0 then
        kFlushRange addr (len * 1<bytes>)
        intelFlushBytes <- intelFlushBytes + len
        intelFlushLines <- intelFlushLines + int (((int64 addr &&& 63L) + int64 len + 63L) / 64L)

let gpuIntelFlushRange (addr: KPtr) (len: int) =
    let t0 = intelTsc ()
    intelFlushSpan addr len
    cpuSfence ()
    intelFlushCycles <- intelTsc () - t0
    intelFlushCyclesTotal <- intelFlushCyclesTotal + intelFlushCycles
    intelFlushCalls <- intelFlushCalls + 1

// ----------------------------------------------------------------------------
// Step 4a': tiled scanout (shadow <-> tiled copies) and firmware image
// ----------------------------------------------------------------------------
// Byte offset of pixel (x, y) in our buffer (layouts as in i915 and the
// model's FrameDump): X = 512 B x 8 rows, row-major per 4 KiB tile; legacy
// Y = 16 B wide columns of 32 rows, 8 columns per 4 KiB tile.
// One pixel per iteration, tile math inline, one loop per direction.
// The per-pixel loops cover only the unaligned head and tail.
let intelTileRowBaseX (buf: KPtr) (y: int) : KPtr =
    kAdd buf (((y / 8) * (intelFbStride / 512) * 4096 + (y % 8) * 512) * 1<bytes>)

let intelTileRowBaseY (buf: KPtr) (y: int) : KPtr =
    kAdd buf (((y / 32) * (intelFbStride / 128) * 4096 + (y % 32) * 16) * 1<bytes>)

// RC-HOT
let intelTileRowXTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        kWr32 rowBase (((xb / 512) * 4096 + (xb % 512)) * 1<bytes>) (kRd32 lin (xb * 1<bytes>))
        xb <- xb + 4

// RC-HOT
let intelTileRowXFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        kWr32 lin (xb * 1<bytes>) (kRd32 rowBase (((xb / 512) * 4096 + (xb % 512)) * 1<bytes>))
        xb <- xb + 4

// RC-HOT
let intelTileRowYTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        kWr32 rowBase (((xb / 128) * 4096 + ((xb % 128) / 16) * 512 + (xb % 16)) * 1<bytes>) (kRd32 lin (xb * 1<bytes>))
        xb <- xb + 4

// RC-HOT
let intelTileRowYFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        kWr32 lin (xb * 1<bytes>) (kRd32 rowBase (((xb / 128) * 4096 + ((xb % 128) / 16) * 512 + (xb % 16)) * 1<bytes>))
        xb <- xb + 4

// X body: whole runs inside each 512-byte tile column (contiguous on both
// sides) as qword copies; one division per run.  b0/b1 are 16-byte aligned.
let intelTileRunsXTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        let n = gpuMin (512 - (xb % 512)) (b1 - xb)
        intelCopyBytes (kAdd rowBase (((xb / 512) * 4096 + (xb % 512)) * 1<bytes>)) (kAdd lin (xb * 1<bytes>)) n
        xb <- xb + n

let intelTileRunsXFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        let n = gpuMin (512 - (xb % 512)) (b1 - xb)
        intelCopyBytes (kAdd lin (xb * 1<bytes>)) (kAdd rowBase (((xb / 512) * 4096 + (xb % 512)) * 1<bytes>)) n
        xb <- xb + n

// Y body: a 16-byte aligned chunk xb of row y lands at rowBase + xb*32
// (16-byte columns of 32 rows, 8 columns per tile), so walk both sides with
// pointers: +16 in the shadow, +512 in the tile.
// RC-HOT
let intelTileRunsYTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    kCopyRows (kAdd rowBase ((b0 * 32) * 1<bytes>)) 512<bytes> (kAdd lin (b0 * 1<bytes>)) 16<bytes> 16<bytes> ((b1 - b0) / 16)

// RC-HOT
let intelTileRunsYFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    kCopyRows (kAdd lin (b0 * 1<bytes>)) 16<bytes> (kAdd rowBase ((b0 * 32) * 1<bytes>)) 512<bytes> 16<bytes> ((b1 - b0) / 16)

// Byte range [b0, b1) of one row: per-pixel head/tail, 16-byte body.
let intelTileBytesX (rb: KPtr) (lin: KPtr) (b0: int) (b1: int) (toTiled: int) =
    if toTiled = 1 then intelTileRowXTo rb lin b0 b1 else intelTileRowXFrom rb lin b0 b1

let intelTileBytesY (rb: KPtr) (lin: KPtr) (b0: int) (b1: int) (toTiled: int) =
    if toTiled = 1 then intelTileRowYTo rb lin b0 b1 else intelTileRowYFrom rb lin b0 b1

let intelTileBodyX (rb: KPtr) (lin: KPtr) (a0: int) (a1: int) (toTiled: int) =
    if toTiled = 1 then intelTileRunsXTo rb lin a0 a1 else intelTileRunsXFrom rb lin a0 a1

let intelTileBodyY (rb: KPtr) (lin: KPtr) (a0: int) (a1: int) (toTiled: int) =
    if toTiled = 1 then intelTileRunsYTo rb lin a0 a1 else intelTileRunsYFrom rb lin a0 a1

let intelTileBody (rb: KPtr) (lin: KPtr) (a0: int) (a1: int) (toTiled: int) =
    if intelTiling = planeTileX then intelTileBodyX rb lin a0 a1 toTiled
    else intelTileBodyY rb lin a0 a1 toTiled

let intelTileEdge (rb: KPtr) (lin: KPtr) (b0: int) (b1: int) (toTiled: int) =
    if b1 > b0 && intelTiling = planeTileX then intelTileBytesX rb lin b0 b1 toTiled
    elif b1 > b0 then intelTileBytesY rb lin b0 b1 toTiled

// toTiled = 1: shadow -> buf;  0: buf -> shadow.  Pixels [x0, x1) of row y:
// per-pixel head/tail, whole runs for the 16-byte aligned body.
let intelTileSpanTiled (buf: KPtr) (x0: int) (x1: int) (y: int) (toTiled: int) =
    let rb = if intelTiling = planeTileX then intelTileRowBaseX buf y else intelTileRowBaseY buf y
    let lin = kAdd intelShadow ((y * intelShadowStride) * 1<bytes>)
    let b0 = x0 * 4
    let b1 = x1 * 4
    let a0 = gpuMin b1 (intelAlignUp b0 16)
    let a1 = gpuMax a0 ((b1 / 16) * 16)
    intelTileEdge rb lin b0 a0 toTiled
    if a1 > a0 then intelTileBody rb lin a0 a1 toTiled
    intelTileEdge rb lin a1 b1 toTiled

let intelTileSpanLinear (buf: KPtr) (x0: int) (x1: int) (y: int) (toTiled: int) =
    let fb = kAdd buf ((y * intelFbStride + x0 * 4) * 1<bytes>)
    let lin = kAdd intelShadow ((y * intelShadowStride + x0 * 4) * 1<bytes>)
    if toTiled = 1 then intelCopyBytes fb lin ((x1 - x0) * 4)
    else intelCopyBytes lin fb ((x1 - x0) * 4)

let intelTileSpan (buf: KPtr) (x0: int) (x1: int) (y: int) (toTiled: int) =
    if intelTiling = planeTileLinear then intelTileSpanLinear buf x0 x1 y toTiled
    else intelTileSpanTiled buf x0 x1 y toTiled

// Box flush: only cache lines holding pixels of [x0,x1) x [y0,y1).
let intelFlushBoxLinear (buf: KPtr) (stride: int) (x0: int) (y0: int) (x1: int) (y1: int) =
    let mutable y = y0
    while y < y1 do
        intelFlushSpan (kAdd buf ((y * stride + x0 * 4) * 1<bytes>)) ((x1 - x0) * 4)
        gpuYieldPoint ()
        y <- y + 1

// X tiles: a row's span is contiguous within each 512-byte tile column.
let intelFlushRowX (rb: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        let n = gpuMin (512 - (xb % 512)) (b1 - xb)
        intelFlushSpan (kAdd rb (((xb / 512) * 4096 + (xb % 512)) * 1<bytes>)) n
        xb <- xb + n

let intelFlushBoxX (buf: KPtr) (x0: int) (y0: int) (x1: int) (y1: int) =
    let mutable y = y0
    while y < y1 do
        intelFlushRowX (intelTileRowBaseX buf y) (x0 * 4) (x1 * 4)
        gpuYieldPoint ()
        y <- y + 1

// Y tiles: one 16-byte column of a 32-row band is 512 contiguous bytes, so
// the box's rows within a column are a single range.
let intelFlushBandY (tileRow: KPtr) (ya: int) (yb: int) (b0: int) (b1: int) =
    let mutable xb = (b0 / 16) * 16
    while xb < b1 do
        intelFlushSpan (kAdd tileRow (((xb / 128) * 4096 + ((xb % 128) / 16) * 512 + ya * 16) * 1<bytes>)) ((yb - ya) * 16)
        xb <- xb + 16

let intelFlushBoxY (buf: KPtr) (x0: int) (y0: int) (x1: int) (y1: int) =
    let mutable y = y0
    while y < y1 do
        gpuYieldPoint ()
        let band = y / 32
        let yb = gpuMin y1 ((band + 1) * 32)
        let tileRow = kAdd buf ((band * (intelFbStride / 128) * 4096) * 1<bytes>)
        intelFlushBandY tileRow (y - band * 32) (yb - band * 32) (x0 * 4) (x1 * 4)
        y <- yb

let intelFlushBox (buf: KPtr) (x0: int) (y0: int) (x1: int) (y1: int) =
    if intelTiling = planeTileX then intelFlushBoxX buf x0 y0 x1 y1
    elif intelTiling = planeTileY then intelFlushBoxY buf x0 y0 x1 y1
    else intelFlushBoxLinear buf intelFbStride x0 y0 x1 y1

let intelTileBox (buf: KPtr) (x0: int) (y0: int) (x1: int) (y1: int) (toTiled: int) =
    let mutable y = y0
    while y < y1 do
        intelTileSpan buf x0 x1 y toTiled
        gpuYieldPoint ()
        y <- y + 1

// Tiled only: bring buf up to date with the shadow's dirty regions.
let intelTileDirty (buf: KPtr) =
    if int64 intelShadow <> 0L then
        for i = 0 to gpuDirtyCount () - 1 do
            let struct (x0, y0, x1, y1) = gpuDirtyBox i
            intelTileBox buf x0 y0 x1 y1 1

// Firmware image: before the first flip, copy what GOP is scanning out into
// our buffers by walking the old GGTT PTEs to their physical pages.  Our
// layout equals the firmware's (same tiling/stride/format), so this is a
// page-for-page copy; a tiled image is then de-tiled into the shadow.
let mutable intelKeptPages = 0
let mutable intelKeptMissing = 0
let mutable intelKeptFirstPhys = 0L
let mutable intelKeptSumSrc = 0L

let intelOldPagePhys (k: int) =
    let pte = intelPteRd (intelOrigSurf + k * 4096)
    if pte &&& 1L = 0L then 0L else intelPtePhys pte

// RC-HOT
let intelSum (addr: KPtr) (bytes: int) =
    let mutable off = 0
    let mutable s = 0L
    while off < bytes do
        s <- s + kRd64 addr (off * 1<bytes>)
        off <- off + 8
    s

let intelMapOldPages () =
    let mutable k = if intelIsDgfx = 1 then intelFbPages else 0
    while k < intelFbPages do
        let phys = intelOldPagePhys k
        if phys <> 0L then
            let _ = pageMapIdentity4kP (paddrOf phys)
            ()
        k <- k + 1
    pageTlbFlushAll ()

// The firmware image is read through the aperture at its old GGTT address
// when that is inside BAR2, else from its pages directly.
let intelOldPageCpu (k: int) (phys: int64) : KPtr =
    if intelIsDgfx = 1 then kAddL intelAper (phys * 1L<bytes>)
    elif intelHasAper () = 1 && int64 (intelOrigSurf + (k + 1) * 4096) <= intelAperBytes then kAdd intelAper ((intelOrigSurf + k * 4096) * 1<bytes>)
    else kvaOfPaddr (paddrOf phys)

let mutable intelKeptLastK = 0

let intelCopyOldPage (k: int) =
    let phys = intelOldPagePhys k
    // dGfx: only LMEM pages (LM bit) inside the CPU-visible window are readable.
    let lm = intelPteRd (intelOrigSurf + k * 4096) &&& int64 ggttPteLm
    let phys = if intelIsDgfx = 1 && (lm = 0L || phys + 4096L > intelAperBytes) then 0L else phys
    if phys = 0L then intelKeptMissing <- intelKeptMissing + 1
    else
        if intelKeptPages = 0 then intelKeptFirstPhys <- phys
        let src = intelOldPageCpu k phys
        intelKeptSumSrc <- intelKeptSumSrc + intelSum src 4096
        kCopy (kAdd intelFbCpu0 ((k * 4096) * 1<bytes>)) src 4096<bytes>
        intelKeptLastK <- k
        intelKeptPages <- intelKeptPages + 1


let intelSameLayout () =
    if intelTiling = intelOrigTiling && intelFbStride = intelOrigStrideBytes && intelOrigOffset = 0 && intelOrigFmt = planeFmtXrgb8888 then 1
    else 0

let mutable intelPreserveCopyCyc = 0L
let mutable intelPreserveVerifyCyc = 0L
let mutable intelPreserveFillCyc = 0L

let intelLogKeptImage (dstSum: int64) =
    putS "[GPU-INTEL] firmware image kept: "
    putd intelKeptPages
    putS " pages via old GGTT PTEs (ggtt "
    putx intelOrigSurf
    putS " -> phys "
    intelPutxL intelKeptFirstPhys
    putS "..), "
    putd intelKeptMissing
    putS " unmapped, sum src="
    intelPutxL intelKeptSumSrc
    putS " dst="
    intelPutxL dstSum
    if dstSum = intelKeptSumSrc then putS " OK" else putS " MISMATCH"
    putS " (copy="
    putd (int (intelPreserveCopyCyc / 1000L))
    putS "kcyc verify="
    putd (int (intelPreserveVerifyCyc / 1000L))
    putS "kcyc shadow+fb1="
    putd (int (intelPreserveFillCyc / 1000L))
    putS "kcyc)\n"

// Full read-back: our copy of every page the firmware had mapped.
let intelKeptDstSum () =
    let mutable s = 0L
    let mutable k = 0
    while k < intelFbPages do
        if intelOldPagePhys k <> 0L then s <- s + intelSum (kAdd intelFbCpu0 ((k * 4096) * 1<bytes>)) 4096
        k <- k + 1
    s

let intelPreserveFirmware () =
    if intelSameLayout () = 0 then
        putS "[GPU-INTEL] firmware image not kept: our layout differs from the firmware's\n"
        intelTileBox intelFbCpu0 0 0 intelModeW intelModeH 1
        intelTileBox intelFbCpu1 0 0 intelModeW intelModeH 1
    else
    intelMapOldPages ()
    let t0 = intelTsc ()
    let mutable k = 0
    while k < intelFbPages do
        intelCopyOldPage k
        k <- k + 1
    let t1 = intelTsc ()
    let dstSum = intelKeptDstSum ()
    let t2 = intelTsc ()
    intelTileBox intelFbCpu0 0 0 intelModeW intelModeH 0
    intelTileBox intelFbCpu1 0 0 intelModeW intelModeH 1
    intelPreserveCopyCyc <- t1 - t0
    intelPreserveVerifyCyc <- t2 - t1
    intelPreserveFillCyc <- intelTsc () - t2
    intelLogKeptImage dstSum

// ----------------------------------------------------------------------------
// Step 4b: flip-done interrupt (MSI) with polling fallback
// ----------------------------------------------------------------------------
// ISR stub (vector intelMsiVector): GEN11 sequence -- master off, read the
// pipe IIR and write it back (W1C), OR the bits into intelIrqFlag[+0], bump
// the count at [+8], master on, then the scheduler's counted wake and EOI.
let intelMsiVector = 53<vector>
let mutable intelMsiOn = 0
let mutable intelMsiCap = 0
let mutable private intelLegacyIrq = false
let mutable intelIrqFlag : KPtr = kptrNull
let mutable intelIrqStub : CodePtr = codeOf 0L
let mutable intelFlipWake = 0<irqwait>

// Build the GEN11 display ISR plus the GT fragment. RCX remains BAR0 throughout
// the fragment; it runs with RAX, RCX and RDX saved and the master IRQ masked.
let intelInstallIsr (extra: KPtr) (extraBytes: int<bytes>) =
    let n = int extraBytes
    if n < 0 || n > 3800 then 0
    else
        // Headless cold starts still need HPD but cannot access a pipe IIR.
        // Gen9 combines GT and display in GEN8_MASTER_IRQ. It has neither
        // the Gen11 graphics master nor the TC/TBT hotplug registers.
        let master = if intelGen = 9 then regDisplayIntCtl else regGfxMstrIrq
        let hpdBytes = if intelGen = 9 then 0 else 44
        let buf : byte[] = Array.zeroCreate ((if intelPipe >= 0 then 66 else 56) + hpdBytes + n)
        let mutable at = 0
        let emit v =
            buf.[at] <- byte (v &&& 255)
            at <- at + 1
        let imm32 v =
            let mutable i = 0
            while i < 4 do
                emit (v >>> (i * 8))
                i <- i + 1
        let imm64 (v: int64) =
            let mutable i = 0
            while i < 8 do
                emit (int ((v >>> (i * 8)) &&& 255L))
                i <- i + 1
        emit 0x50; emit 0x51; emit 0x52; emit 0x48; emit 0xB9
        imm64 (int64 intelMmio)
        emit 0xC7; emit 0x81; imm32 master; imm32 0
        if intelPipe >= 0 then
            emit 0x8B; emit 0x81; imm32 (regDePipeIir intelPipe)
            emit 0x89; emit 0x81; imm32 (regDePipeIir intelPipe)
        else
            emit 0x31; emit 0xC0
        emit 0x48; emit 0xBA; imm64 (int64 intelIrqFlag)
        emit 0xF0; emit 0x09; emit 0x02
        emit 0xF0; emit 0x48; emit 0xFF; emit 0x42; emit 0x08
        // Capture only enabled HPD sources. W1C before restoring the
        // master; sticky long/short pulse status is decoded by the actor.
        // Each mask has its own aligned word for atomic exchange.
        let capture iir ier off =
            emit 0x8B; emit 0x81; imm32 iir             // mov eax,[rcx+iir]
            emit 0x23; emit 0x81; imm32 ier             // and eax,[rcx+ier]
            emit 0x89; emit 0x81; imm32 iir             // mov [rcx+iir],eax
            emit 0xF0; emit 0x09; emit 0x42; emit off   // lock or [rdx+off],eax
        if intelGen <> 9 then
            capture 0xC4008 0xC400C 16
            capture regDeHpdIir regDeHpdIer 24
        let mutable i = 0
        while i < n do
            emit (kRd8 extra (i * 1<bytes>))
            i <- i + 1
        emit 0xC7; emit 0x81; imm32 master; imm32 (1 <<< 31)
        emit 0x5A; emit 0x59; emit 0x58
        let code = gpuIrqCode intelLegacyIrq buf (rtIrqCounter intelFlipWake)
        gpuIrqInstall intelLegacyIrq intelMsiVector code
        intelIrqStub <- code
        1

// GT supplies persistent kernel memory, copied before returning. Existing
// stubs are not freed: a different CPU may still be returning from one.
let intelRebuildIsr (extra: KPtr) (extraBytes: int<bytes>) =
    if int64 intelIrqStub = 0L then 0
    else
        let wasEnabled = irqSaveDisable ()
        let result = intelInstallIsr extra extraBytes
        irqRestore wasEnabled
        result

// Start with only plane flip-done. The display actor later arms HPD.
let intelIrqQuiesceUnit (iirReg: int) (ierReg: int) =
    intelWr (ierReg * 1<regoff>) 0
    let v = intelRd (iirReg * 1<regoff>)
    if v <> 0 then intelWr (iirReg * 1<regoff>) v

let intelIrqQuiesce () =
    let mutable p = 0
    while p < intelPipeCount () do
        if p <> intelPipe && intelPipePowered p = 1 then intelIrqQuiesceUnit (regDePipeIir p) (regDePipeIer p)
        p <- p + 1
    intelIrqQuiesceUnit regDePortIir regDePortIer
    intelIrqQuiesceUnit regDeMiscIir regDeMiscIer
    // Keep any pulse latched between the initial sink probe and arming
    // the compositor. The ISR clears the enabled bits on first delivery.
    intelWr (regDeHpdIer * 1<regoff>) 0
    intelIrqQuiesceUnit regGuMiscIir regGuMiscIer
    intelWr 0xC400C<regoff> 0

let intelIrqEnableDevice () =
    if intelGen = 9 then
        intelWr (regDisplayIntCtl * 1<regoff>) 0
        intelIrqQuiesceUnit regDePortIir regDePortIer
        intelIrqQuiesceUnit regDeMiscIir regDeMiscIer
        intelWr 0xC400C<regoff> 0
        // Do not propagate firmware engine interrupts before GT installs
        // its own IIR acknowledgement fragment and arms the engines.
        for i = 0 to 3 do intelWr ((0x4430C + 16 * i) * 1<regoff>) 0
    else intelIrqQuiesce ()
    if intelPipe >= 0 then intelWr ((regDePipeIer intelPipe) * 1<regoff>) (intelFlipBit ())
    intelWr (regDisplayIntCtl * 1<regoff>) (1 <<< 31)
    if intelGen <> 9 then intelWr (regGfxMstrIrq * 1<regoff>) (1 <<< 31)

let intelIrqTryEnable () =
    if intelMsiCap = 0 then
        let bdf = bdfOf gpuPciBus gpuPciDev gpuPciFunc
        let cap = pciCapFind bdf 0x05
        let route = if int cap = 0 then pciIntxRoute None bdf else -1
        if int cap <> 0 || msixCount bdf > 0 || route >= 0 then
            let page = pageAllocK ()
            if int64 page <> 0L then
                kZero page 4096<bytes>
                intelIrqFlag <- page
                intelFlipWake <- irqWaitAlloc ()
                pciIntxDisable bdf
                let msix = int cap = 0 && msixCount bdf > 0 && msixOn bdf
                intelLegacyIrq <- int cap = 0 && not msix
                let _ = intelInstallIsr kptrNull 0<bytes>
                let enabled =
                    if int cap <> 0 then msiProgram bdf intelMsiVector (rtLapicId ())
                    elif msix then
                        msixSetVector bdf 0 intelMsiVector (rtLapicId ())
                        true
                    elif route >= 0 && gpuIntxStart route then
                        pciWr16 bdf 4<regoff> (pciRd16 bdf 4<regoff> &&& ~~~0x400)
                        true
                    else false
                if enabled then
                    intelMsiCap <- if int cap <> 0 then int cap else -1
                    intelIrqEnableDevice ()
                    intelMsiOn <- 1
                    if intelLegacyIrq then putS "[GPU-INTEL] shared INTx enabled\n"
                    elif msix then putS "[GPU-INTEL] MSI-X enabled\n"
                    else putS "[GPU-INTEL] MSI enabled\n"
                else
                    intelIrqStub <- codeOf 0L
                    irqWaitFree intelFlipWake true |> ignore
                    intelFlipWake <- 0<irqwait>
                    putS "[GPU-INTEL] no interrupt route\n"

// ----------------------------------------------------------------------------
// Step 4c: flips
// ----------------------------------------------------------------------------
// Unmask plane flip-done in IMR so it latches in IIR.  IER (interrupt
// propagation) is only set once the MSI path is up (intelIrqEnableDevice).
let intelArmIrq () =
    let imr = regDePipeImr intelPipe
    intelWr (imr * 1<regoff>) ((intelRd (imr * 1<regoff>)) &&& ~~~(intelFlipBit ()))

// IIR is write-1-to-clear: clear only our flip-done bit.
let intelIirAck () =
    let iir = regDePipeIir intelPipe
    let v = (intelRd (iir * 1<regoff>)) &&& (intelFlipBit ())
    if v <> 0 then intelWr (iir * 1<regoff>) v

let intelIrqFlagClear () =
    if intelMsiOn = 1 then kWr32 intelIrqFlag 0<bytes> 0

// 4 = MSI handler saw flip-done, 1 = IIR flip-done (polled; e.g. interrupts
// off), 2 = PLANE_SURFLIVE shows the new surface, 0 = pending.
let intelLiveSurf () =
    intelRd ((regPlaneSurfLive intelPipe intelPlane) * 1<regoff>) &&& ~~~0xFFF

let intelFlipStatusRegs (gfx: int) =
    if intelLiveSurf () <> gfx then 0
    elif (intelRd ((regDePipeIir intelPipe) * 1<regoff>) &&& intelFlipBit ()) <> 0 then 1
    else 2

let intelFlipStatus (gfx: int) =
    if intelMsiOn = 1 && (kRd32 intelIrqFlag 0<bytes>) &&& (intelFlipBit ()) <> 0 && intelLiveSurf () = gfx then 4
    else intelFlipStatusRegs gfx

let mutable intelLastWaitUs = 0L<us>
let mutable intelLastWaitFrames = 0
let mutable private intelFlipStart = 0L<us>
let mutable private intelFlipFrame = 0
let mutable intelFlipDue = deadlineNever
// A non-negative slot is the only writable scanout after an unacknowledged
// GT upload. The other slot, request and snapshot stay quarantined.
let mutable intelDirectSlot = -1

let intelFrameCount () = intelRd ((regPipeFrmCount intelPipe) * 1<regoff>)

let intelWaitFlip (gfx: int) (t0: int64<us>) =
    // Only takeover, explicit link training and hardware proofs need to
    // block for a latch. A missed MSI must never hide an already live plane.
    let limit = lyrDeadlineAt t0 intelFlipTimeoutUs
    let mutable st = intelFlipStatus gfx
    while st = 0 && not (deadlinePassed limit) do
        if intelMsiOn = 1 && getMyPid () <> 0 then
            syncUntil (WaitIrq intelFlipWake) limit |> ignore
        else cpuPause ()
        st <- intelFlipStatus gfx
    intelLastWaitUs <- nowUs () - t0
    if st = 0 then intelFlipStatusRegs gfx else st

// Frame period from PIPE_FRMCOUNT (increments at every vblank start): sync
// to one edge, time the next. Flip deadlines then derive from it.
let intelWaitFrameEdge () =
    let f0 = intelFrameCount ()
    let t0 = nowUs ()
    while intelFrameCount () = f0 && nowUs () - t0 < intelFlipTimeoutUs do
        gpuYieldPoint ()
        cpuPause ()
    nowUs ()

let intelMeasureFrame () =
    let _ = intelWaitFrameEdge ()
    let t0 = nowUs ()
    let t1 = intelWaitFrameEdge ()
    let c = t1 - t0
    if c > 0L<us> && c < intelFlipTimeoutUs / 2L then
        intelFrameUs <- c
        intelFlipTimeoutUs <- max 20000L<us> (3L * c)
        intelPollDelay <- c / 64L
    putS "[GPU-INTEL] vblank period (PIPE_FRMCOUNT): "
    putd (int (c / 1000L<us>))
    putS "ms"
    if intelFrameUs = 0L<us> then putS " (not measurable; default timeouts)"
    nl ()

let mutable intelFlipsMsi = 0
let mutable intelFlipsPoll = 0

let intelCountFlip (st: int) =
    if st = 4 then intelFlipsMsi <- intelFlipsMsi + 1
    if st = 1 || st = 2 then intelFlipsPoll <- intelFlipsPoll + 1
    if st = 0 then intelFlipTimeouts <- intelFlipTimeouts + 1

let intelLogFlipHow (st: int) =
    if st = 4 then putS " done (MSI flip-done)"
    elif st = 1 then putS " done (IIR flip-done, polled)"
    elif st = 2 then putS " done (SURFLIVE)"
    else putS " TIMEOUT"

// (Interrupts are on kernel-wide; with IF=0 the ISR cannot run and the wait
// falls back to polling IIR after the grace period.)
let intelLogIrqState () =
    putS " isr_count="
    putd (int (kRd64 intelIrqFlag 8<bytes>))

// Wait as a share of one refresh, and vblanks (frame counter) it spanned.
let intelLogWaitFrames () =
    putS " ="
    putd (int ((intelLastWaitUs * 100L) / intelFrameUs))
    putS "% frame, vblanks="
    putd intelLastWaitFrames

let intelLogFlip (idx: int) (st: int) =
    putS "[GPU-INTEL] flip -> fb"
    putd idx
    intelPutHex " PLANE_SURF=" (intelBufGgtt idx)
    intelLogFlipHow st
    putS " wait="
    putd (int (intelLastWaitUs / 1000L<us>))
    putS "ms"
    if intelFrameUs > 0L<us> then intelLogWaitFrames ()
    if intelMsiOn = 1 then intelLogIrqState ()
    nl ()

// One outstanding flip. SURFLIVE, not the requested SURF value or an
// interrupt for an older frame, transfers ownership of the old front.
let intelQueueFlip (idx: int) =
    let gfx = intelBufGgtt idx
    if intelMsiOn = 1 && not intelLegacyIrq && not (idtHasEntry intelMsiVector intelIrqStub) then Stubs.idtSetEntry intelMsiVector intelIrqStub
    intelIirAck ()
    intelIrqFlagClear ()
    cpuMfence ()
    intelFlipFrame <- intelFrameCount ()
    intelFlipStart <- nowUs ()
    intelWr ((regPlaneSurf intelPipe intelPlane) * 1<regoff>) gfx
    intelFlipPending <- idx
    // Routed flips have just one hard ownership timeout. Without a route
    // allow one expected latch at the measured vblank boundary.
    intelFlipDue <- lyrDeadlineAt intelFlipStart (if intelMsiOn = 1 then intelFlipTimeoutUs elif intelFrameUs > 0L<us> then intelFrameUs else min intelFlipTimeoutUs 16667L<us>)
    intelFlips <- intelFlips + 1

let private intelCompleteFlip st =
    intelLastWaitUs <- nowUs () - intelFlipStart
    intelLastWaitFrames <- intelFrameCount () - intelFlipFrame
    intelIirAck ()
    if st <> 0 then
        intelFront <- intelFlipPending
        intelFlipPending <- -1
    intelFlipDue <- deadlineNever
    intelCountFlip st

let intelFlipTo (idx: int) =
    intelQueueFlip idx
    let st = intelWaitFlip (intelBufGgtt idx) intelFlipStart
    intelCompleteFlip st
    st

let intelServiceFlip () =
    if intelFlipPending >= 0 &&
       (deadlineIsNever intelFlipDue || deadlinePassed intelFlipDue ||
        (intelMsiOn = 1 && kRd32 intelIrqFlag 0<bytes> &&& intelFlipBit () <> 0)) then
        let idx = intelFlipPending
        let st = intelFlipStatus (intelBufGgtt idx)
        if st <> 0 then
            intelCompleteFlip st
            if intelFlips <= 8 || intelFlips % 256 = 0 then intelLogFlip idx st
        elif nowUs () - intelFlipStart >= intelFlipTimeoutUs then
            // Reassert the last known front instead of waiting forever for
            // the queued slot. Until a later modeset confirms ownership, do
            // not write the abandoned buffer, even if the late flip latches.
            intelCompleteFlip 0
            intelLogFlip idx 0
            intelFlipPending <- -1
            intelDirectSlot <- intelFront
            intelWr ((regPlaneSurf intelPipe intelPlane) * 1<regoff>) (intelBufGgtt intelFront)
            gpuMarkDirty 0 0 intelModeW intelModeH
            putS "[GPU-INTEL] flip timeout; CPU front updates\n"
        else
            // Leave newly arriving flags latched until the next submission.
            intelFlipDue <- lyrDeadlineAt intelFlipStart intelFlipTimeoutUs

// ----------------------------------------------------------------------------
// Step 4d: present = flush + flip + dirty-rect resync of the new back buffer
// ----------------------------------------------------------------------------
// Drawing always goes to the shadow. Each present uploads current damage and
// the stale regions left in the back buffer by the preceding flip.
let mutable intelTileCycles = 0L
let mutable intelMirrorCycles = 0L

let mutable intelFlushLinesLast = 0

let intelFlushDirtyCached (buf: KPtr) =
    if gpuDirtyAny = 1 then
        let t0 = intelTsc ()
        let l0 = intelFlushLines
        for i = 0 to gpuDirtyCount () - 1 do
            let struct (x0, y0, x1, y1) = gpuDirtyBox i
            intelFlushBox buf x0 y0 x1 y1
        cpuSfence ()
        intelFlushCycles <- intelTsc () - t0
        intelFlushLinesLast <- intelFlushLines - l0

// Aperture (WC) buffers need no clflush, only the sfence that drains the
// write-combining buffers before the flip.
let intelFlushDirty (buf: KPtr) =
    if intelIsAper buf = 1 then
        cpuSfence ()
        intelFlushCycles <- 0L
        intelFlushLinesLast <- 0
    else intelFlushDirtyCached buf

let intelLogPresent () =
    putS "[GPU-INTEL] present dirty="
    putd gpuDirtyX0
    putc 44
    putd gpuDirtyY0
    putc 32
    putd (gpuDirtyX1 - gpuDirtyX0)
    putc 120
    putd (gpuDirtyY1 - gpuDirtyY0)
    putS " flush="
    putd intelFlushLinesLast
    putS " lines/"
    putd (int (intelFlushCycles / 1000L))
    putS "kcyc tile="
    putd (int (intelTileCycles / 1000L))
    putS "kcyc mirror="
    putd (int (intelMirrorCycles / 1000L))
    putS "kcyc\n"

let intelDrawBuf () = intelShadow
let intelDrawStride () = intelShadowStride

// ----------------------------------------------------------------------------
// Other active pipes (e.g. an external DP next to eDP): clone mode.  Each
// gets its own linear framebuffer at its own plane size, mapped in our GGTT
// range; it shows the primary's image (top-left aligned, black beyond), is
// single-buffered and updated in place with the dirty box at every present.
// No firmware surface stays on screen once we own the GGTT.
// ----------------------------------------------------------------------------
let intelSecFb : int64[] = Array.zeroCreate 4
let intelSecCpu : int64[] = Array.zeroCreate 4      // raw KPtr values; read through intelSecCpuK
let intelSecGgtt : int[] = Array.zeroCreate 4
let intelSecStride : int[] = Array.zeroCreate 4
let intelSecW : int[] = Array.zeroCreate 4
let intelSecH : int[] = Array.zeroCreate 4
let mutable intelSecMask = 0

let intelSecCpuK (p: int) : KPtr = kptrOf intelSecCpu.[p]

let intelPlaneW (p: int) =
    let mutable sz = mmioStruct<PlaneSize> (intelAt (regPlaneSize p 0))
    sz.widthM1 + 1

let intelPlaneH (p: int) =
    let mutable sz = mmioStruct<PlaneSize> (intelAt (regPlaneSize p 0))
    sz.heightM1 + 1

// Copy the box (clipped to the secondary) from the primary's linear drawing
// and write it back; the caller fences.
let intelSecCopyBox (p: int) (src: KPtr) (srcStride: int) (x0: int) (y0: int) (x1: int) (y1: int) =
    let cx1 = gpuMin x1 intelSecW.[p]
    let cy1 = gpuMin y1 intelSecH.[p]
    let fb = intelSecCpuK p
    let st = intelSecStride.[p]
    let mutable y = y0
    while y < cy1 && x0 < cx1 do
        intelCopyBytes (kAdd fb ((y * st + x0 * 4) * 1<bytes>)) (kAdd src ((y * srcStride + x0 * 4) * 1<bytes>)) ((cx1 - x0) * 4)
        intelFlushSpan (kAdd fb ((y * st + x0 * 4) * 1<bytes>)) ((cx1 - x0) * 4)
        gpuYieldPoint ()
        y <- y + 1

let intelMirrorBox (src: KPtr) (srcStride: int) (x0: int) (y0: int) (x1: int) (y1: int) =
    let mutable p = 0
    while p < 4 do
        if intelPipeActiveAt intelSecMask p = 1 then intelSecCopyBox p src srcStride x0 y0 x1 y1
        p <- p + 1
    if intelSecMask <> 0 then cpuSfence ()

let intelMirrorDirty () =
    if gpuDirtyAny = 1 && intelSecMask <> 0 then
        for i = 0 to gpuDirtyCount () - 1 do
            let struct (x0, y0, x1, y1) = gpuDirtyBox i
            intelMirrorBox (intelDrawBuf ()) (intelDrawStride ()) x0 y0 x1 y1

let intelSecAlloc (p: int) =
    let w = intelPlaneW p
    let h = intelPlaneH p
    let stride = intelAlignUp (w * 4) 64
    let pages = (stride * h + 4095) / 4096
    let finish = (int64 intelGgttNext + int64 pages * 4096L) * 1L<bytes>
    let fb = if finish <= intelGgttLimit () then intelScanoutAlloc pages else 0L
    if fb = 0L then 0
    else
    intelSecFb.[p] <- fb
    intelSecW.[p] <- w
    intelSecH.[p] <- h
    intelSecStride.[p] <- stride
    intelSecGgtt.[p] <- intelGgttNext
    intelGgttNext <- intelGgttNext + intelAlignUp (pages * 4096) 0x100000
    let fbDma = if intelIsDgfx = 1 then dmaOfDevice fb else dmaOfPaddr (paddrOf fb)
    intelGgttMapF intelSecGgtt.[p] fbDma pages (intelFbPteFlags ())
    intelGgttFlush ()
    intelSecCpu.[p] <- int64 (intelCpuOf fb intelSecGgtt.[p] (pages * 4096))
    kZero (intelSecCpuK p) ((pages * 4096) * 1<bytes>)
    cpuSfence ()
    1

// Linear XRGB8888 at our stride; registers already right are not rewritten.
let intelSecProgram (p: int) =
    let ctl = intelRd ((regPlaneCtl p 0) * 1<regoff>)
    let newCtl = (ctl &&& ~~~planeCtlTakeoverMask) ||| (planeFmtXrgb8888 <<< 24)
    let units = intelSecStride.[p] / planeStrideUnitLinear
    if newCtl <> ctl then intelWr ((regPlaneCtl p 0) * 1<regoff>) newCtl
    if intelRd ((regPlaneOffset p 0) * 1<regoff>) <> 0 then intelWr ((regPlaneOffset p 0) * 1<regoff>) 0
    if ((intelRd ((regPlaneStride p 0) * 1<regoff>)) &&& 0xFFF) <> units then intelWr ((regPlaneStride p 0) * 1<regoff>) units
    cpuMfence ()
    intelWr ((regPlaneSurf p 0) * 1<regoff>) intelSecGgtt.[p]

// The new surface is live once PLANE_SURFLIVE reports it (next vblank).
let intelSecWaitLive (p: int) =
    let t0 = nowUs ()
    // Secondary planes have no flip vector. Allow the next vblank, then
    // the hard link-training timeout, without a recurring sampling timer.
    let live () = ((intelRd ((regPlaneSurfLive p 0) * 1<regoff>)) &&& ~~~0xFFF) = intelSecGgtt.[p]
    if not (live ()) then
        let limit = lyrDeadlineAt t0 intelFlipTimeoutUs
        if getMyPid () <> 0 then
            let frame = if intelFrameUs > 0L<us> then intelFrameUs else 16667L<us>
            syncUntil Never (deadlineEarliest limit (lyrDeadlineAt t0 frame)) |> ignore
            if not (live ()) then syncUntil Never limit |> ignore
        else
            while not (live ()) && not (deadlinePassed limit) do cpuPause ()
    intelLastWaitUs <- nowUs () - t0
    if ((intelRd ((regPlaneSurfLive p 0) * 1<regoff>)) &&& ~~~0xFFF) = intelSecGgtt.[p] then 1 else 0

let intelLogSec (p: int) (st: int) =
    putS "[GPU-INTEL] "
    intelPutPipe p
    putS " cloned: "
    putd intelSecW.[p]
    putc 120
    putd intelSecH.[p]
    putS " stride="
    putd intelSecStride.[p]
    intelPutHex " ggtt=" intelSecGgtt.[p]
    putS " phys="
    intelLogWhere intelSecFb.[p]
    if intelIsAper (intelSecCpuK p) = 1 then putS " via aperture" else putS ""
    intelPutHex " PLANE_CTL=" (intelRd ((regPlaneCtl p 0) * 1<regoff>))
    if st = 1 then putS " live" else putS " TIMEOUT"
    putS " wait="
    putd (int (intelLastWaitUs / 1000L<us>))
    putS "ms\n"

// ----------------------------------------------------------------------------
// Display 13 (ADL-P class laptops): power wells, DBUF slices, the eDP panel
// power sequencer and the PCH backlight PWM.  Firmware normally leaves the
// panel on with the backlight lit (the takeover case): nothing is
// re-sequenced then.  PSR is never enabled.
// ----------------------------------------------------------------------------
let intelPollCap = 1340000L<us>       // bound for power sequencing

let intelWaitBits (reg: int) (mask: int) (want: int) =
    let t0 = nowUs ()
    while ((intelRd (reg * 1<regoff>)) &&& mask) <> want && nowUs () - t0 < intelPollCap do
        intelDelay intelPollDelay
    if ((intelRd (reg * 1<regoff>)) &&& mask) = want then 1 else 0

// SKL_FUSE_STATUS: power gate n distributed = bit 27 - n.  PW_A..PW_D
// (idx 5..8) are PG6..PG9.
let intelFusePgBit (idx: int) = 1 <<< (27 - (idx + 1))

let intelLogWell (pipe: int) (what: string) =
    putS "[GPU-INTEL] "
    intelPutPipe pipe
    putS " power well idx "
    putd (intelPipeWellIdx pipe)
    putS what

// Power the pipe's well before touching its registers (request, wait for
// state; display 13 also waits for the PG fuse distribution).
let intelEnsurePipeWell (pipe: int) =
    if intelPipePowered pipe = 1 then 1
    else
    let idx = intelPipeWellIdx pipe
    intelWr (regPwrWellCtlDriver * 1<regoff>) ((intelRd (regPwrWellCtlDriver * 1<regoff>)) ||| (1 <<< (pwrWellReqBit idx)))
    let st = intelWaitBits regPwrWellCtlDriver (1 <<< (pwrWellStateBit idx)) (1 <<< (pwrWellStateBit idx))
    let fuse = if intelDisplayVer >= 13 then intelWaitBits regFuseStatus (intelFusePgBit idx) (intelFusePgBit idx) else 1
    if st = 1 && fuse = 1 then intelLogWell pipe " enabled\n" else intelLogWell pipe " enable TIMEOUT\n"
    st &&& fuse

let intelLogWells13 () =
    let ctl = intelRd (regPwrWellCtlDriver * 1<regoff>)
    let fuse = intelRd (regFuseStatus * 1<regoff>)
    putS "[GPU-INTEL] display 13: PW_A..PW_D state="
    let mutable p = 0
    while p < 4 do
        putd ((ctl >>> (pwrWellStateBit (5 + p))) &&& 1)
        p <- p + 1
    putS " fuse PG6..PG9="
    p <- 0
    while p < 4 do
        if fuse &&& (intelFusePgBit (5 + p)) <> 0 then putd 1 else putd 0
        p <- p + 1
    nl ()

// DBUF slices: display 13 has four (S0..S3), all enabled as i915 does for
// multi-pipe DDB allocation.
let intelDbufReg (i: int) =
    if i = 0 then regDbufCtlS0 elif i = 1 then regDbufCtlS1 elif i = 2 then regDbufCtlS2 else regDbufCtlS3

let intelDbufEnable (i: int) =
    let r = intelDbufReg i
    if (intelRd (r * 1<regoff>)) &&& (1 <<< 30) <> 0 then 0
    else
    intelWr (r * 1<regoff>) ((intelRd (r * 1<regoff>)) ||| (1 <<< 31))
    let _ = intelWaitBits r (1 <<< 30) (1 <<< 30)
    1

let intelDbufAll () =
    let mutable n = 0
    let mutable on = 0
    let mutable i = 0
    while i < 4 do
        n <- n + intelDbufEnable i
        if (intelRd ((intelDbufReg i) * 1<regoff>)) &&& (1 <<< 30) <> 0 then on <- on + 1
        i <- i + 1
    putS "[GPU-INTEL] DBUF slices on: "
    putd on
    putS "/4 ("
    putd n
    putS " enabled now)\n"

// eDP panel power sequencer (PPS 0) and the backlight PWM (BXT_BLC_PWM_*).
let regBlcCtl (c: int) = 0xC8250 + c * 0x100
let regBlcFreq (c: int) = 0xC8254 + c * 0x100
let regBlcDuty (c: int) = 0xC8258 + c * 0x100
let blcPwmEnable = 1 <<< 31
let blcPolarity = 1 <<< 29
let ppOnIdleMask = (1 <<< 31) ||| 0xF
let ppOnIdle = (1 <<< 31) ||| ppSeqStateOnIdle
let regPsrCtlA = 0x60800                 // TRANS_PSR_CTL(A), bit 31 enable

let mutable intelBlc = -1                // backlight controller (-1 = none)
let mutable intelBlcFreq = 0
let mutable intelBlcPct = 0
let mutable intelAuxBlcReady = 0         // 1 when eDP AUX/DPCD backlight probed & supported
let mutable intelAuxBlcLsb = 0           // 1 when 16-bit (MSB+LSB), 0 when 8-bit (MSB only)
let mutable intelAuxBlcEn = 0            // 1 when DP_EDP_BACKLIGHT_AUX_ENABLE_CAP is set
let mutable intelAuxBlcPort = 0          // eDP AUX channel / port index (port A = 0)
let mutable intelAuxBlcMax = 0           // 0xFF (8-bit) or 0xFFFF (16-bit)
let mutable intelAuxBlcFreqAuxCap = 0    // 1 when DP_EDP_BACKLIGHT_FREQ_AUX_SET_CAP (0x702[5])
let mutable intelAuxBlcDynCap = 0        // 1 when DP_EDP_DYNAMIC_BACKLIGHT_CAP (0x702[6])
let mutable intelAuxBlcVblankCap = 0     // 1 when DP_VBLANK_BACKLIGHT_UPDATE_CAP (0x702[7])
let mutable intelAuxBlcHybrid = 0        // 1 when PWM-pin brightness + AUX enable panel
let mutable intelAuxBlcFreqSet = 0       // programmed DP_EDP_BACKLIGHT_FREQ_SET (0x728), 0 if unset
let mutable intelAuxBlcPwmPn = 0         // programmed DP_EDP_PWMGEN_BIT_COUNT (0x724)

let intelPanelIsOn () = if ((intelRd ((regPpStatus 0) * 1<regoff>)) &&& ppOnIdleMask) = ppOnIdle then 1 else 0

let intelWaitFrames (n: int) =
    let f0 = intelRd ((regPipeFrmCount intelPipe) * 1<regoff>)
    let t0 = nowUs ()
    while ((intelRd ((regPipeFrmCount intelPipe) * 1<regoff>)) - f0) &&& 0xFFFFFFFF < n && nowUs () - t0 < intelPollCap do
        intelDelay intelPollDelay

// VBT delays (100 us units) into PP_ON/OFF_DELAYS; power-cycle delay
// (T11+T12) in PP_CONTROL 8:4 (100 ms units); POWER_ON | RESET; wait for
// PP_STATUS on + idle.
let intelPanelPowerOn () =
    if vbtHavePps = 1 then
        intelWr ((regPpOnDelays 0) * 1<regoff>) ((vbtT1T3 <<< 16) ||| vbtT8)
        intelWr ((regPpOffDelays 0) * 1<regoff>) ((vbtT10 <<< 16) ||| vbtT9)
    let cycle = gpuMin 31 ((vbtT11T12 + 999) / 1000)
    let ctl = ((intelRd ((regPpControl 0) * 1<regoff>)) &&& ~~~0x1F0) ||| (cycle <<< 4) ||| 3
    let t0 = intelTsc ()
    intelWr ((regPpControl 0) * 1<regoff>) ctl
    let ok = intelWaitBits (regPpStatus 0) ppOnIdleMask ppOnIdle
    intelPutHex "[GPU-INTEL] eDP panel power-up: PP_CONTROL=" ctl
    intelPutHex " PP_STATUS=" (intelRd ((regPpStatus 0) * 1<regoff>))
    if ok = 1 then putS " on" else putS " TIMEOUT"
    putS " after "
    putd (int ((intelTsc () - t0) / 1000L))
    putS "kcyc\n"
    ok

// Backlight gate off + T9, then PWM off, then panel power off (intel_pps.c).
let intelPanelPowerOff () =
    let ctl0 = intelRd ((regPpControl 0) * 1<regoff>)
    if ctl0 <> -1 && ctl0 &&& 4 <> 0 then
        intelWr ((regPpControl 0) * 1<regoff>) (ctl0 &&& ~~~4)
        let _ = intelRd ((regPpControl 0) * 1<regoff>)
        let offReg = intelRd ((regPpOffDelays 0) * 1<regoff>)
        let ticks = offReg &&& 0x1FFF
        delayUs (if offReg = -1 || ticks = 0 then 50000 else ((ticks + 9) / 10) * 1000)
    if intelBlc >= 0 && (IntelScanout.backlightLayoutOf gpuPciDid intelDisplayVer (intelPchIsCnp = 1) = IntelScanout.blcLayoutBxt || intelBlc = 0) then
        let blc0 = intelRd ((regBlcCtl intelBlc) * 1<regoff>)
        if blc0 <> -1 then intelWr ((regBlcCtl intelBlc) * 1<regoff>) (blc0 &&& ~~~blcPwmEnable)
    if (intelAuxBlcReady = 1 || intelAuxBlcHybrid = 1) && intelAuxBlcEn = 1 then
        let read reg = intelRd (reg * 1<regoff>)
        let write reg value = intelWr (reg * 1<regoff>) value
        let struct (ok, c720, _, _, _) =
            IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdDisplayControl 1 read write delayUs
        if ok then
            let nextCtl = IntelScanout.edpAuxBlcDisplayCtlVal c720 false
            if nextCtl >= 0 && nextCtl <> (c720 &&& 0xFF) then
                let _ = IntelScanout.edpAuxDpcdWrite2 intelAuxBlcPort IntelScanout.edpDpcdDisplayControl nextCtl 0 1 read write delayUs
                ()
    intelWr ((regPpControl 0) * 1<regoff>) ((intelRd ((regPpControl 0) * 1<regoff>)) &&& ~~~5)
    let _ = intelRd ((regPpControl 0) * 1<regoff>)
    let _ = intelWaitBits (regPpStatus 0) (1 <<< 31) 0
    intelPutHex "[GPU-INTEL] eDP panel power-down: PP_STATUS=" (intelRd ((regPpStatus 0) * 1<regoff>))
    nl ()

let intelBacklightLayout () =
    IntelScanout.backlightLayoutOf gpuPciDid intelDisplayVer (intelPchIsCnp = 1)

let intelResolveBlc () =
    if IntelScanout.vbtBlcUsesPchPwm vbtBlcType vbtBlcMethod then
        IntelScanout.normalizeBacklightController gpuPciDid intelDisplayVer (intelPchIsCnp = 1) vbtBlcController
    else -1

let intelLogBacklight (what: string) =
    let duty =
        if intelBacklightLayout () = IntelScanout.blcLayoutSptPch then
            IntelScanout.sptBacklightCtl2Duty (intelRd ((regBlcFreq 0) * 1<regoff>))
        else intelRd ((regBlcDuty intelBlc) * 1<regoff>)
    putS "[GPU-INTEL] backlight controller="
    putd intelBlc
    putS what
    putS " freq="
    putd intelBlcFreq
    putS " duty="
    putd duty
    putS " ("
    putd intelBlcPct
    putS "%)\n"

let intelDetectPchCnp () =
    let lpc = bdfOf 0 31 0
    if intelDisplayVer < 10 && gpuPciBus = 0 && gpuPciDev = 2 && gpuPciFunc = 0 &&
       pciRd16 lpc 0<regoff> = 0x8086 && pciRd16 lpc 10<regoff> = 0x0601 &&
       IntelScanout.pchIsCnp (pciRd16 lpc 2<regoff>) then 1
    else 0

let intelBacklightRawclkHz () =
    let isCnp = intelPchIsCnp = 1
    let dg1 = intelIsDgfx = 1
    let sfuse = if dg1 || (intelDisplayVer < 10 && not isCnp) then 0 else intelRd (0xC2014 * 1<regoff>)
    let is24 = IntelScanout.rawclkIs24FromStrap intelDisplayVer isCnp dg1 sfuse
    IntelScanout.rawclkHzPch intelDisplayVer isCnp dg1 is24

// PWM period from the VBT frequency on the detected PCH reference clock
// (24 MHz on SPT/KBP/CMP-V; 19.2 vs 24 MHz via SFUSE_STRAP on CNP/CMP & ICP+;
// 38.4 MHz on DG1/DG2), duty = full, then enable.  Only with the panel on.
// SPT/KBP uses packed SBLC_PWM_PCH_CTL1/CTL2 (controller 0 only, no 0xC8258);
// CNP+/BXT/GLK/Gen11+ uses BXT_BLC_PWM_CTL/FREQ/DUTY.
let intelBacklightOn () =
    let c = intelBlc
    if intelBacklightLayout () = IntelScanout.blcLayoutSptPch then
        if c = 0 then
            let chicken1 = intelRd (0xC2000 * 1<regoff>)
            let ctl0 = intelRd ((regBlcCtl 0) * 1<regoff>)
            if chicken1 <> -1 && ctl0 <> -1 then
                let inc = IntelScanout.sptBacklightIncrement chicken1
                let freq = IntelScanout.sptBacklightPwmPeriod (intelBacklightRawclkHz ()) vbtBlcHz inc
                intelBlcFreq <- freq
                intelWr ((regBlcFreq 0) * 1<regoff>) (IntelScanout.sptBacklightCtl2Val freq freq)
                intelBlcPct <- 100
                let activeLow = IntelScanout.resolveBacklightActiveLow vbtBlcType vbtBlcActiveLow ctl0
                intelWr ((regBlcCtl 0) * 1<regoff>) (IntelScanout.backlightCtlVal activeLow false)
                intelWr ((regBlcCtl 0) * 1<regoff>) (IntelScanout.backlightCtlVal activeLow true)
                intelLogBacklight " enabled (SPT)"
    else
        let ctl0 = intelRd ((regBlcCtl c) * 1<regoff>)
        if ctl0 <> -1 then
            intelBlcFreq <- IntelScanout.backlightPwmPeriod (intelBacklightRawclkHz ()) vbtBlcHz
            intelWr ((regBlcFreq c) * 1<regoff>) intelBlcFreq
            intelWr ((regBlcDuty c) * 1<regoff>) intelBlcFreq
            intelBlcPct <- 100
            let activeLow = IntelScanout.resolveBacklightActiveLow vbtBlcType vbtBlcActiveLow ctl0
            intelWr ((regBlcCtl c) * 1<regoff>) (IntelScanout.backlightCtlVal activeLow false)
            intelWr ((regBlcCtl c) * 1<regoff>) (IntelScanout.backlightCtlVal activeLow true)
            intelLogBacklight " enabled"

let intelBacklightInit () =
    let c = intelBlc
    if intelBacklightLayout () = IntelScanout.blcLayoutSptPch then
        if c = 0 then
            let ctl = intelRd ((regBlcCtl 0) * 1<regoff>)
            let ctl2 = intelRd ((regBlcFreq 0) * 1<regoff>)
            if ctl <> -1 && ctl2 <> -1 then
                let freq = IntelScanout.sptBacklightCtl2Freq ctl2
                let duty = IntelScanout.sptBacklightCtl2Duty ctl2
                if ctl &&& blcPwmEnable <> 0 && freq > 0 && duty <= freq then
                    intelBlcFreq <- freq
                    intelBlcPct <- duty * 100 / freq
                    intelLogBacklight " on (kept, SPT)"
                else intelBacklightOn ()
    else
        let freq = intelRd ((regBlcFreq c) * 1<regoff>)
        let duty = intelRd ((regBlcDuty c) * 1<regoff>)
        if (intelRd ((regBlcCtl c) * 1<regoff>)) &&& blcPwmEnable <> 0 && freq > 0 && duty <= freq then
            intelBlcFreq <- freq
            intelBlcPct <- duty * 100 / freq
            intelLogBacklight " on (kept)"
        else intelBacklightOn ()

let intelPsrCheck () =
    let v = intelRd (regPsrCtlA * 1<regoff>)
    if v &&& (1 <<< 31) <> 0 then
        intelWr (regPsrCtlA * 1<regoff>) (v &&& ~~~(1 <<< 31))
        putS "[GPU-INTEL] PSR was on: disabled\n"
    else putS "[GPU-INTEL] PSR off\n"

let intelAuxBlcSetPct (pct: int) =
    if intelAuxBlcReady = 0 then 0
    else
        let p = gpuClamp pct 0 100
        let lsb = intelAuxBlcLsb = 1
        let level = IntelScanout.edpAuxBlcLevelFromPct p lsb
        let struct (msb, lo, nBytes) = IntelScanout.edpAuxBlcEncodeBrightness level lsb
        let read reg = intelRd (reg * 1<regoff>)
        let write reg value = intelWr (reg * 1<regoff>) value
        if IntelScanout.edpAuxDpcdWrite2 intelAuxBlcPort IntelScanout.edpDpcdBacklightBrightnessMsb msb lo nBytes read write delayUs then
            intelBlcPct <- p
            gpuBrightnessPct <- p
            putS "[GPU-INTEL] eDP AUX brightness "
            putd p
            putS "% level="
            putd level
            putc 47
            putd intelAuxBlcMax
            nl ()
            1
        else
            putS "[GPU-INTEL] eDP AUX brightness write FAILED\n"
            0

let intelAuxBlcReadPct () =
    if intelAuxBlcReady = 0 then -1
    else
        let lsb = intelAuxBlcLsb = 1
        let nBytes = if lsb then 2 else 1
        let read reg = intelRd (reg * 1<regoff>)
        let write reg value = intelWr (reg * 1<regoff>) value
        let struct (ok, msb, lo, _, _) =
            IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdBacklightBrightnessMsb nBytes read write delayUs
        if not ok then -1
        else
            let level = IntelScanout.edpAuxBlcDecodeBrightness msb lo lsb
            IntelScanout.edpAuxBlcPctFromLevel level lsb

let intelAuxBlcProbe (port: int) =
    intelAuxBlcReady <- 0
    intelAuxBlcLsb <- 0
    intelAuxBlcEn <- 0
    intelAuxBlcMax <- 0
    intelAuxBlcFreqAuxCap <- 0
    intelAuxBlcDynCap <- 0
    intelAuxBlcVblankCap <- 0
    intelAuxBlcHybrid <- 0
    intelAuxBlcFreqSet <- 0
    intelAuxBlcPwmPn <- 0
    if not (IntelScanout.vbtBlcIsAux vbtBlcType vbtBlcMethod) then 0
    else
        let read reg = intelRd (reg * 1<regoff>)
        let write reg value = intelWr (reg * 1<regoff>) value
        let struct (ok, c701, c702, c703, c704) =
            IntelScanout.edpAuxDpcdRead4 port IntelScanout.edpDpcdGeneralCap1 4 read write delayUs
        if not ok then
            putS "[GPU-INTEL] eDP AUX backlight cap read FAILED\n"
            0
        else
            let struct (auxSet, auxEn, lsb, maxLvl) = IntelScanout.edpAuxBlcDecodeCaps c701 c702 c703 c704
            let struct (freqAuxCap, dynCap, vblankCap, hybridPwmAux, _, _) =
                IntelScanout.edpAuxBlcDecodeFlags c701 c702
            intelAuxBlcFreqAuxCap <- if freqAuxCap then 1 else 0
            intelAuxBlcDynCap <- if dynCap then 1 else 0
            intelAuxBlcVblankCap <- if vblankCap then 1 else 0
            intelAuxBlcHybrid <- if hybridPwmAux then 1 else 0
            if not auxSet then
                if hybridPwmAux then
                    intelAuxBlcPort <- port
                    intelAuxBlcEn <- if auxEn then 1 else 0
                    putS "[GPU-INTEL] eDP hybrid PWM-pin + AUX-enable panel\n"
                else
                    putS "[GPU-INTEL] eDP AUX backlight unsupported by DPCD caps\n"
                0
            else
                intelAuxBlcPort <- port
                intelAuxBlcLsb <- if lsb then 1 else 0
                intelAuxBlcEn <- if auxEn then 1 else 0
                intelAuxBlcMax <- maxLvl
                intelAuxBlcReady <- 1
                putS "[GPU-INTEL] eDP AUX backlight ready: "
                putd (if lsb then 16 else 8)
                putS "-bit aux-en="
                putd intelAuxBlcEn
                putS " freq-aux="
                putd intelAuxBlcFreqAuxCap
                putS " dyn="
                putd intelAuxBlcDynCap
                putS " vblank="
                putd intelAuxBlcVblankCap
                if hybridPwmAux then putS " hybrid=1"
                nl ()
                1

let private intelAuxBlcRead1 (port: int) (addr: int) =
    let read reg = intelRd (reg * 1<regoff>)
    let write reg value = intelWr (reg * 1<regoff>) value
    let struct (ok, b0, _, _, _) =
        IntelScanout.edpAuxDpcdRead4 port addr 1 read write delayUs
    if ok then b0 else -1

let private intelAuxBlcWrite1 (port: int) (addr: int) (value: int) =
    let read reg = intelRd (reg * 1<regoff>)
    let write reg value = intelWr (reg * 1<regoff>) value
    IntelScanout.edpAuxDpcdWrite2 port addr value 0 1 read write delayUs

let intelAuxBlcSetFreq (targetHz: int) =
    if intelAuxBlcReady = 0 || intelAuxBlcFreqAuxCap = 0 || targetHz <= 0 then 0
    else
        let read reg = intelRd (reg * 1<regoff>)
        let write reg value = intelWr (reg * 1<regoff>) value
        let struct (okPn, rMin, rMax, _, _) =
            IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdPwmgenBitCountCapMin 2 read write delayUs
        let struct (pnOk, pnMin, pnMax) =
            if okPn then IntelScanout.edpAuxBlcDecodePwmgenRange rMin rMax else struct (false, 0, 0)
        if not pnOk then
            putS "[GPU-INTEL] eDP AUX freq PWMGEN range read FAILED\n"
            0
        else
            let struct (okLo, l0, l1, l2, _) =
                IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdBacklightFreqCapMinMsb 3 read write delayUs
            let struct (okHi, h0, h1, h2, _) =
                IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdBacklightFreqCapMaxMsb 3 read write delayUs
            let capMin = if okLo then IntelScanout.edpAuxBlcDecodeFreqCap l0 l1 l2 else -1
            let capMax = if okHi then IntelScanout.edpAuxBlcDecodeFreqCap h0 h1 h2 else -1
            if capMin < 0 || capMax < 0 then
                putS "[GPU-INTEL] eDP AUX freq cap read FAILED\n"
                0
            else
                let struct (fitOk, pn, f) =
                    IntelScanout.edpAuxBlcCalcFreqPreDivider targetHz pnMin pnMax capMin capMax
                let encF = if fitOk then IntelScanout.edpAuxBlcEncodeFreqSet f else -1
                if encF < 0 then
                    putS "[GPU-INTEL] eDP AUX freq no divider for target Hz\n"
                    0
                else
                    let err =
                        IntelScanout.edpAuxBlcProgramFreq
                            intelAuxBlcPort pn f intelAuxBlcRead1 intelAuxBlcWrite1
                    if err <> 0 then
                        intelAuxBlcFreqSet <- 0
                        intelAuxBlcPwmPn <- 0
                        if err = 1 then putS "[GPU-INTEL] eDP AUX freq pre-read FAILED\n"
                        elif err = 2 then putS "[GPU-INTEL] eDP AUX freq PWMGEN write FAILED\n"
                        elif err = 3 then putS "[GPU-INTEL] eDP AUX freq PWMGEN readback mismatch\n"
                        elif err = 4 then putS "[GPU-INTEL] eDP AUX freq write FAILED\n"
                        elif err = 5 then putS "[GPU-INTEL] eDP AUX freq mode read/write FAILED\n"
                        0
                    else
                        intelAuxBlcFreqSet <- encF
                        intelAuxBlcPwmPn <- pn
                        putS "[GPU-INTEL] eDP AUX freq set: pn="
                        putd pn
                        putS " f="
                        putd encF
                        putS " ("
                        putd (IntelScanout.edpAuxBlcFreqHzFromPreDivider encF pn)
                        putS " Hz)\n"
                        1

let intelAuxBlcEnable (enable: bool) =
    if intelAuxBlcReady = 0 then 0
    else
        let read reg = intelRd (reg * 1<regoff>)
        let write reg value = intelWr (reg * 1<regoff>) value
        let modeOk =
            if not enable then true
            else
                let struct (okM, c721, _, _, _) =
                    IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdBacklightModeSet 1 read write delayUs
                if not okM then false
                else
                    let nextMode = IntelScanout.edpAuxBlcModeVal c721 true
                    if nextMode < 0 then false
                    elif nextMode = (c721 &&& 0xFF) then true
                    else IntelScanout.edpAuxDpcdWrite2 intelAuxBlcPort IntelScanout.edpDpcdBacklightModeSet nextMode 0 1 read write delayUs
        if not modeOk then 0
        elif intelAuxBlcEn = 0 then 1
        else
            let struct (okC, c720, _, _, _) =
                IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdDisplayControl 1 read write delayUs
            if not okC then 0
            else
                let nextCtl = IntelScanout.edpAuxBlcDisplayCtlVal c720 enable
                if nextCtl < 0 then 0
                elif nextCtl = (c720 &&& 0xFF) then 1
                elif IntelScanout.edpAuxDpcdWrite2 intelAuxBlcPort IntelScanout.edpDpcdDisplayControl nextCtl 0 1 read write delayUs then 1
                else 0

// Preserve BIOS-programmed DP_EDP_BACKLIGHT_FREQ_SET (0x728) when
// DP_EDP_BACKLIGHT_FREQ_AUX_SET_ENABLE (0x721[3]) is already set.
// Mirrors intel_dp.fs mdEdpAuxBlcPreserveBiosFreq via edpAuxBlcBiosFreqAction.
let intelAuxBlcPreserveBiosFreq (c721: int) =
    if c721 < 0 || (c721 &&& IntelScanout.edpBlcFreqAuxSetEn) = 0 then false
    else
        let read reg = intelRd (reg * 1<regoff>)
        let write reg value = intelWr (reg * 1<regoff>) value
        let struct (okF, rawF, _, _, _) =
            IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdBacklightFreqSet 1 read write delayUs
        let raw = if okF then rawF else -1
        let act = IntelScanout.edpAuxBlcBiosFreqAction c721 raw
        if act = 2 then
            intelAuxBlcFreqSet <- IntelScanout.edpAuxBlcDecodeFreqSet raw
            let struct (okPn, rawPn, _, _, _) =
                IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdPwmgenBitCount 1 read write delayUs
            if okPn && rawPn >= 0 then
                let pn = rawPn &&& IntelScanout.edpPwmgenBitCountMask
                if pn <= 16 then intelAuxBlcPwmPn <- pn
            true
        elif act = 1 then true
        else false

// Resolve eDP AUX backlight PWM frequency setting for bring-up: apply
// vbtBlcHz when requested, otherwise preserve BIOS 0x721[3]/0x728 when
// curMode is readable.  Mirrors intel_dp.fs mdEdpAuxBlcResolveFreq.
let intelAuxBlcResolveFreq (curMode: int) =
    if intelAuxBlcFreqAuxCap = 1 && vbtBlcHz > 0 then
        intelAuxBlcSetFreq vbtBlcHz = 1
    elif intelAuxBlcFreqAuxCap = 1 && curMode >= 0 then
        intelAuxBlcPreserveBiosFreq curMode
    else false

let intelAuxBlcEnableEx (enable: bool) (freqAuxEn: bool) (vblankSync: bool) =
    if intelAuxBlcReady = 0 then 0
    else
        let read reg = intelRd (reg * 1<regoff>)
        let write reg value = intelWr (reg * 1<regoff>) value
        let wantFreq = freqAuxEn && intelAuxBlcFreqAuxCap = 1
        let wantVblank = vblankSync && intelAuxBlcVblankCap = 1
        let modeOk =
            if not enable then true
            else
                let struct (okM, c721, _, _, _) =
                    IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdBacklightModeSet 1 read write delayUs
                if not okM then false
                else
                    let nextMode = IntelScanout.edpAuxBlcModeValEx c721 true wantFreq false
                    if nextMode < 0 then false
                    elif nextMode = (c721 &&& 0xFF) then true
                    else IntelScanout.edpAuxDpcdWrite2 intelAuxBlcPort IntelScanout.edpDpcdBacklightModeSet nextMode 0 1 read write delayUs
        if not modeOk then 0
        elif intelAuxBlcEn = 0 then 1
        else
            let struct (okC, c720, _, _, _) =
                IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdDisplayControl 1 read write delayUs
            if not okC then 0
            else
                let nextCtl = IntelScanout.edpAuxBlcDisplayCtlValEx c720 enable wantVblank
                if nextCtl < 0 then 0
                elif nextCtl = (c720 &&& 0xFF) then 1
                elif IntelScanout.edpAuxDpcdWrite2 intelAuxBlcPort IntelScanout.edpDpcdDisplayControl nextCtl 0 1 read write delayUs then 1
                else 0

// Initialize eDP AUX backlight.  Opt-in vblankSync (gated by 0x702[7]) is
// applied on bring-up and on alreadyDpcd && alreadyOn when brightness readback
// fails (pct < 0); a readable already-on backlight keeps firmware state with
// zero DPCD writes.  Mirrors intel_dp.fs mdEdpAuxBlcOnEx.
let intelAuxBlcInitEx (port: int) (vblankSync: bool) =
    if intelAuxBlcProbe port = 1 then
        let read reg = intelRd (reg * 1<regoff>)
        let write reg value = intelWr (reg * 1<regoff>) value
        let struct (okM, c721, _, _, _) =
            IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdBacklightModeSet 1 read write delayUs
        let curMode = if okM then c721 else -1
        let struct (okC, c720, _, _, _) =
            if intelAuxBlcEn = 1 then
                IntelScanout.edpAuxDpcdRead4 intelAuxBlcPort IntelScanout.edpDpcdDisplayControl 1 read write delayUs
            else struct (true, IntelScanout.edpBlcEnable, 0, 0, 0)
        let alreadyDpcd = okM && (c721 &&& IntelScanout.edpBlcModeMask) = IntelScanout.edpBlcModeDpcd
        let alreadyOn = okC && (intelAuxBlcEn = 0 || (c720 &&& IntelScanout.edpBlcEnable) <> 0)
        let wantVblank = vblankSync && intelAuxBlcVblankCap = 1
        // If already on with readable brightness, keep firmware state (zero DPCD writes).
        // If brightness readback fails (pct < 0), fall through to full restore so
        // vbtBlcHz > 0 is re-applied or BIOS 0x721[3]/0x728 is preserved consistently.
        let pct = if alreadyDpcd && alreadyOn then intelAuxBlcReadPct () else -1
        if alreadyDpcd && alreadyOn && pct >= 0 then
            if intelAuxBlcFreqAuxCap = 1 && vbtBlcHz = 0 then
                let _ = intelAuxBlcPreserveBiosFreq c721
                ()
            intelBlcPct <- pct
            gpuBrightnessPct <- pct
            putS "[GPU-INTEL] eDP AUX backlight on (kept) "
            putd pct
            putS "%\n"
            1
        else
            let freqOk = intelAuxBlcResolveFreq curMode
            if intelAuxBlcSetPct 100 = 1 then
                intelAuxBlcEnableEx true freqOk wantVblank
            else 0
    else 0

let intelAuxBlcInit () =
    let _ = intelAuxBlcInitEx 0 false
    ()

let intelPanelInit () =
    intelBlc <- intelResolveBlc ()
    if intelPanelIsOn () = 1 then
        intelPutHex "[GPU-INTEL] eDP panel on (kept): PP_STATUS=" (intelRd ((regPpStatus 0) * 1<regoff>))
        nl ()
    else
        let _ = intelPanelPowerOn ()
        intelWaitFrames ((vbtT8 + 166) / 167 + 1)
    if intelBlc >= 0 && intelPanelIsOn () = 1 then intelBacklightInit ()
    elif IntelScanout.vbtBlcIsAux vbtBlcType vbtBlcMethod && intelPanelIsOn () = 1 then intelAuxBlcInit ()
    intelPsrCheck ()

// HSW/BDW/SKL gate the backlight at 0%; Gen12 uses the duty register.
let intelSetBrightness (pct: int) =
    if gpuBackend = 6 then
        if intelPanelValid = 0 then 0
        else
            let regs = mmioOf (int64 gpuPciBar0P)
            let read reg = regRd32 regs (reg * 1<regoff>)
            let write reg value = regWr32 regs (reg * 1<regoff>) value
            let struct (ok, gated) =
                IntelScanout.setPchPanelState intelPanelLayout intelPanelPipe intelPanelDdi
                                              intelPanelPower intelPanelPwmCtl intelPanelIncrement
                                              intelPanelPeriod intelPanelGated pct read write delayUs
            if ok then
                intelPanelGated <- gated
                gpuBrightnessPct <- pct
                1
            else 0
    elif intelAuxBlcReady = 1 then
        intelAuxBlcSetPct pct
    elif intelBlc < 0 || intelBlcFreq = 0 then 0
    elif intelBacklightLayout () = IntelScanout.blcLayoutSptPch && intelBlc <> 0 then 0
    else
    let p = gpuClamp pct 0 100
    let duty = intelBlcFreq * p / 100
    if intelBacklightLayout () = IntelScanout.blcLayoutSptPch then
        intelWr ((regBlcFreq 0) * 1<regoff>) (IntelScanout.sptBacklightCtl2Val intelBlcFreq duty)
    else
        intelWr ((regBlcDuty intelBlc) * 1<regoff>) duty
    intelBlcPct <- p
    gpuBrightnessPct <- p
    putS "[GPU-INTEL] brightness "
    putd p
    putS "% duty="
    putd duty
    putc 47
    putd intelBlcFreq
    nl ()
    1

// Type-C ports on display 13 (TC1..TC4 = enum port D..G, TRANS_DDI_FUNC_CTL
// select 4..7).  The takeover never touches the TCSS (FIA / Dekel PHY); it
// only adopts a firmware-lit TC pipe when the port is in a state Linux would
// keep: a live sink, PHY ownership matching the mode (DP-alt / legacy owned
// by display, TBT not), and the port's AUX power well held by our driver
// request, which keeps the TCSS out of TC-cold while we drive the pipe
// (i915 blocks TC-cold through the port's AUX power domain).
let regPwrWellCtlAux = 0x45444            // PWR_WELL_CTL_AUX driver request
let regTcssDdiStatus (tc: int) = 0x161500 + 4 * tc   // bit0 DP-alt live, bit1 TBT live, bit2 ready
let regDdiBufCtlTc (tc: int) = 0x64300 + 0x100 * tc
let regSdeIsr = 0xC4000                   // SDE_TC_HOTPLUG_ICP(tc) = bit 24 + tc (legacy)
let ddiBufTcPhyOwned = 1 <<< 6

let intelTcOf (pipe: int) =
    let s = intelDdiPort pipe
    if intelDisplayVer >= 13 && s >= 4 && s <= 7 then s - 4 else -1

// 0 none, 1 DP-alt, 2 legacy, 3 TBT
let intelTcMode (tc: int) =
    let st = intelRd ((regTcssDdiStatus tc) * 1<regoff>)
    let legacy = ((intelRd (regSdeIsr * 1<regoff>)) >>> (24 + tc)) &&& 1
    if st &&& 2 <> 0 then 3
    elif st &&& 1 <> 0 then 1
    elif legacy = 1 then 2
    else 0

let intelPutTcMode (m: int) =
    if m = 1 then putS "DP-alt"
    elif m = 2 then putS "legacy"
    elif m = 3 then putS "TBT"
    else putS "disconnected"

// AUX USBCn (idx 3 + tc) for DP-alt / legacy, AUX TBTn (idx 9 + tc) for TBT.
let intelTcHold (tc: int) (mode: int) =
    let idx = if mode = 3 then 9 + tc else 3 + tc
    let req = 1 <<< (pwrWellReqBit idx)
    let st = 1 <<< (pwrWellStateBit idx)
    let v = intelRd (regPwrWellCtlAux * 1<regoff>)
    if v &&& req = 0 then intelWr (regPwrWellCtlAux * 1<regoff>) (v ||| req)
    intelWaitBits regPwrWellCtlAux st st

// (Separate helper: three `putS (if ..)` in a row at the end of
// intelTcCheck lost the last two in the kernel build -- reported to K.)
let intelTcLogTail (owned: int) (held: int) (ok: int) =
    if owned = 1 then putS " PHY=display" else putS " PHY=not-owned"
    if held = 1 then putS " AUX well held" else putS " AUX well not held"
    if ok = 1 then putS " -> adopt\n" else putS " -> left as is\n"

// 1 = the pipe's TC port may be adopted as is (always 1 for non-TC pipes).
let intelTcCheck (pipe: int) =
    let tc = intelTcOf pipe
    if tc < 0 then 1
    else
    let mode = intelTcMode tc
    let held = if mode <> 0 then intelTcHold tc mode else 0
    let owned = if (intelRd ((regDdiBufCtlTc tc) * 1<regoff>)) &&& ddiBufTcPhyOwned <> 0 then 1 else 0
    let want = if mode = 3 then 0 else 1
    let ok = if mode <> 0 && held = 1 && owned = want then 1 else 0
    putS "[GPU-INTEL] "
    intelPutPipe pipe
    putS " on TC"
    putd (tc + 1)
    putS ": "
    intelPutTcMode mode
    intelTcLogTail owned held ok
    ok

// Laptop bring-up before the takeover touches pipe registers.
let intelDisplay13Init () =
    intelLogWells13 ()
    let _ = intelEnsurePipeWell intelPipe
    intelDbufAll ()
    let _ = vbtInit gpuPciBus gpuPciDev gpuPciFunc
    if intelIsDgfx = 0 then
        if intelDdiPort intelPipe = 1 then intelPanelInit ()
        let _ = intelTcCheck intelPipe
        ()

let intelSecTakeover (p: int) =
    let well = intelEnsurePipeWell p
    if well = 1 && intelTcCheck p = 0 then ()
    else
    let ok = if well = 1 then intelSecAlloc p else 0
    if ok = 0 then
        putS "[GPU-INTEL] "
        intelPutPipe p
        putS ": framebuffer alloc failed, left as is\n"
    else
    intelSecCopyBox p (intelDrawBuf ()) (intelDrawStride ()) 0 0 intelModeW intelModeH
    cpuSfence ()
    intelSecProgram p
    let st = intelSecWaitLive p
    if st = 0 then intelFlipTimeouts <- intelFlipTimeouts + 1
    intelSecMask <- intelSecMask ||| (1 <<< p)
    intelLogSec p st

let intelSecTakeoverAll () =
    let mutable p = 0
    while p < intelPipeCount () do
        if p <> intelPipe && intelPipeActiveAt intelActiveMask p = 1 then intelSecTakeover p
        p <- p + 1

// Only this frame's new damage becomes stale on the old front. Snapshot
// it before including the previous flip's repair; do not feed the repair
// back into the next frame, even if new drawing overlaps an async upload.
let private intelPendingRegions () = kAdd gpuDirtyRegions gpuRegionBytes
let private intelDrawnRegions () = kAdd gpuDirtyRegions (2 * gpuRegionBytes)
let mutable private intelRepairAll = false

let intelShadowPrepare () =
    if kIsNull gpuDirtyRegions then gpuDirtyUnion 0 0 intelModeW intelModeH
    else
        gpuRegionCopy (intelDrawnRegions ()) gpuDirtyRegions
        if intelRepairAll then gpuDirtyUnion 0 0 intelModeW intelModeH
        else
            let pending = intelPendingRegions ()
            for i = 0 to gpuRegionCount pending - 1 do
                let struct (x0, y0, x1, y1) = gpuRegionBox pending i
                gpuDirtyUnion x0 y0 x1 y1

let intelShadowPend () =
    intelRepairAll <- kIsNull gpuDirtyRegions
    if not intelRepairAll then gpuRegionCopy (intelPendingRegions ()) (intelDrawnRegions ())

// Damage drawn during a pending upload or flip stays on the canonical
// shadow; it is not merged into the in-flight frame's repair snapshot.
let intelPresentPrepare () =
    if intelFlipPending >= 0 then -1
    elif intelDirectSlot >= 0 then intelDirectSlot
    elif intelLiveSurf () <> intelBufGgtt intelFront then -1
    else
        intelShadowPrepare ()
        1 - intelFront

let intelPresentUpload (back: int) (uploaded: int) =
    if uploaded = 0 then
        let bb = intelBufCpuK back
        let t0 = intelTsc ()
        intelTileDirty bb
        intelTileCycles <- intelTsc () - t0
        intelFlushDirty bb
    else
        intelTileCycles <- 0L
        intelFlushCycles <- 0L
        intelFlushLinesLast <- 0
    let t1 = intelTsc ()
    intelMirrorDirty ()
    intelMirrorCycles <- intelTsc () - t1
    if intelFlips <= 8 then intelLogPresent ()
    gpuDirtyClear ()

let intelPresentArm back =
    intelShadowPend ()
    intelQueueFlip back

let intelPresentFinish (back: int) (uploaded: int) =
    intelPresentUpload back uploaded
    if intelDirectSlot >= 0 then 1
    else
        intelShadowPend ()
        let st = intelFlipTo back
        if intelFlips <= 8 then intelLogFlip back st
        if st = 0 then 0 else 1
let intelDoSetMode (w: int) (h: int) (bpp: int) = 0   // no modeset (takeover only)

// ----------------------------------------------------------------------------
// Step 5: bind
// ----------------------------------------------------------------------------
let mutable intelDispOn = 0
let intelPublish () =
    gpuSetFb (intelDrawBuf ())
    gpuFbWidth <- intelModeW
    gpuFbHeight <- intelModeH
    gpuFbStride <- intelDrawStride ()
    gpuFbBpp <- 32
    intelDispOn <- 1          // gpu_disp.fs dispatches to intelDo* (no closures)
    gpuBrightnessPct <- if (intelBlc >= 0 && intelBlcFreq > 0) || intelAuxBlcReady = 1 then intelBlcPct else -1
    gpuDirtyClear ()
    if not (kIsNull gpuDirtyRegions) then gpuRegionClear (intelPendingRegions ())
    gpuReady <- 1
    putS "[GPU-INTEL] takeover OK: "
    putd intelModeW
    putc 120
    putd intelModeH
    putS " stride="
    putd intelFbStride
    intelPutHex " draw fb=" (int (int64 (gpuFbK ())))   // low 32 bits, as before
    nl ()

// Only after readPlane matched the live, linear firmware plane. Preserve
// the link, timings, stride, panel controls and original aperture mapping.
let intelAdoptGen9 pipe surface =
    let bdf = bdfOf gpuPciBus gpuPciDev gpuPciFunc
    if barBytes (pciBarOf bdf 0) >= int64 intelBar0Bytes * 1L<bytes> &&
       pageMapIdentityRangeP gpuPciBar0P intelBar0Bytes = 1 then
        intelGen <- 9
        intelDisplayVer <- 9
        intelSetBar0P gpuPciBar0P
        intelReadGgc ()
        intelPipe <- pipe
        intelPlane <- 0
        intelModeW <- gpuFbWidth
        intelModeH <- gpuFbHeight
        intelOrigSurf <- surface
        intelOrigStrideBytes <- gpuFbStride
        intelFbStride <- gpuFbStride
        intelFbRows <- gpuFbHeight
        intelFbBytes <- gpuFbStride * gpuFbHeight
        intelFbPages <- (intelFbBytes + 4095) / 4096
        // Never overwrite another firmware allocation, even a disabled
        // plane. Only claim invalid PTEs below the GT reservation.
        let span = intelFbPages * 4096
        let limit = min 0x7FFFF000L (int64 (intelGgttLimit ()))
        let mutable baseAddr = intelPickGgttBase ()
        let mutable free = 0
        while intelGgttBytes > 0 && free < 2 * intelFbPages &&
              int64 baseAddr + 2L * int64 span <= limit do
            if intelPteRd (baseAddr + free * 4096) &&& 1L = 0L then free <- free + 1
            else
                baseAddr <- baseAddr + (free + 1) * 4096
                free <- 0
        if free = 2 * intelFbPages then
            intelIrqTryEnable ()
            if intelMsiOn = 1 then
                let a = pageAllocContiguousK intelFbPages
                let b = pageAllocContiguousK intelFbPages
                if kIsNull a || kIsNull b || intelAllocShadow () = 0 then
                    if not (kIsNull a) then pageFreeContiguousK a (intelFbPages * 1<pages>)
                    if not (kIsNull b) then pageFreeContiguousK b (intelFbPages * 1<pages>)
                else
                    pciEnableMemoryBusMaster gpuPciBus gpuPciDev gpuPciFunc
                    intelFbGgtt0 <- baseAddr
                    intelFbGgtt1 <- baseAddr + span
                    intelFbCpu0 <- a
                    intelFbCpu1 <- b
                    intelFbPhys0 <- int64 (paddrOfKva a)
                    intelFbPhys1 <- int64 (paddrOfKva b)
                    kCopyRows intelShadow (intelShadowStride * 1<bytes>) (gpuFbK ()) (gpuFbStride * 1<bytes>) (gpuFbWidth * 4 * 1<bytes>) gpuFbHeight
                    for slot = 0 to 1 do
                        let fb = intelBufCpuK slot
                        intelTileBox fb 0 0 intelModeW intelModeH 1
                        gpuIntelFlushRange fb intelFbBytes
                    intelSetupGgtt ()
                    intelArmIrq ()
                    let st = intelFlipTo 0
                    if st <> 0 then
                        let brightness = gpuBrightnessPct
                        intelPublish ()
                        gpuBrightnessPct <- brightness
                    else
                        // A late flip may still latch: keep the DMA pages
                        // pinned and re-arm the original surface.
                        intelWr ((regPlaneSurf pipe 0) * 1<regoff>) surface
                        intelFlipPending <- -1
        if intelDispOn = 0 then
            putS "[GPU-INTEL] Gen9 retained firmware scanout\n"
            if intelMsiOn = 0 then intelMmio <- mmioOf 0L

let intelTakeover () =
    if intelDisplayVer >= 13 then intelDisplay13Init ()
    intelReadMode intelPipe
    let ok = intelAllocFbs ()
    if ok = 0 then
        putS "[GPU-INTEL] framebuffer alloc / GGTT placement failed\n"
        0
    else
    intelSetupGgtt ()
    intelPreserveFirmware ()
    gpuIntelFlushRange intelFbCpu0 intelFbBytes
    gpuIntelFlushRange intelFbCpu1 intelFbBytes
    intelArmIrq ()
    intelIrqTryEnable ()
    intelMeasureFrame ()
    intelProgramPlane ()
    let st = intelFlipTo 0
    intelLogFlip 0 st
    if st = 0 then 0
    else
        intelSecTakeoverAll ()
        intelPublish ()
        1

// Old stub behaviour: fake FSGP ABI, else the GOP framebuffer.
let intelFallback () =
    let fake = fakeGpuTryBindP "Intel" (paddrOf (int64 intelMmio))
    if fake = 0 && int64 (gpuFbK ()) <> 0L then
        putS "[GPU-INTEL] Using GOP framebuffer\n"
        gpuReady <- 1

// No pipe enabled: on the fake device, still drive GGTT + plane programming
// against pipe A so the backend trace can check the writes.  Flips cannot
// complete (no active pipe), so use a short poll budget.
let intelDbgModeDefaults () =
    if intelModeW < 16 || intelModeH < 16 then
        intelModeW <- mmioRd32 intelMmio fakeGpuRegWidth
        intelModeH <- mmioRd32 intelMmio fakeGpuRegHeight

let intelDbgRun () =
    putS "[GPU-INTEL] debug: exercising GGTT/PLANE_SURF on pipe A (no pipe enabled)\n"
    intelPipe <- 0
    intelPollDelay <- 667L<us>
    intelFlipTimeoutUs <- 6667L<us>
    intelReadMode 0
    intelDbgModeDefaults ()
    let ok = intelAllocFbs ()
    if ok = 0 then
        putS "[GPU-INTEL] debug: alloc failed\n"
    else
    intelSetupGgtt ()
    intelArmIrq ()
    intelProgramPlane ()
    let st0 = intelFlipTo 0
    intelLogFlip 0 st0
    let st1 = intelFlipTo 1
    intelLogFlip 1 st1
    putS "[GPU-INTEL] debug: done\n"

let intelNoPipe () =
    putS "[GPU-INTEL] no pipe enabled (no firmware handoff); using fallback\n"
    if intelDbgEnabled () = 1 then intelDbgRun ()
    intelPipe <- -1
    intelFallback ()

// Debug mode 2: what GOP would leave behind (no PLLs/DDI, the fake ignores them).
let intelDbgSeedHandoff () =
    let w = mmioRd32 intelMmio fakeGpuRegWidth
    let h = mmioRd32 intelMmio fakeGpuRegHeight
    putS "[GPU-INTEL] debug: seeding a GOP-like handoff on pipe A\n"
    intelWr ((regPipeSrc 0) * 1<regoff>) (((w - 1) <<< 16) ||| (h - 1))
    intelWr ((regPlaneSize 0 0) * 1<regoff>) (((h - 1) <<< 16) ||| (w - 1))
    intelWr ((regPlaneStride 0 0) * 1<regoff>) ((w * 4) / planeStrideUnitLinear)
    let mutable pc = mmioStruct<PlaneCtl> (intelAt (regPlaneCtl 0 0))
    pc.format <- planeFmtXrgb8888
    pc.enable <- 1
    let mutable tc = mmioStruct<TransConf> (intelAt (regTransConf 0))
    tc.enable <- 1

// GGTT / stolen.  dGfx: no GGC or DSM in config space, and no stolen system
// memory to withdraw; 8 MiB of GGTT PTEs at BAR0 + 8 MiB (4 GiB of space).
let intelProbeMem () =
    if intelIsDgfx = 1 then
        intelGgttBytes <- 8 * 0x100000
        intelStolenBytes <- 0
        intelDsmBase <- 0L
        putS "[GPU-INTEL] discrete: LMEM via BAR2, no stolen/GMADR, GGTT "
        putd (int (intelGgttSpace () / 0x100000L<bytes>))
        putS "MiB\n"
    else
        intelReadGgc ()
        intelReadDsm ()
        intelReserveStolen ()

let intelProbe () =
    intelGen <- IntelScanout.generation gpuPciDid
    intelDisplayVer <- if intelGen < 12 then intelGen elif intelIsDisplay13Id gpuPciDid = 1 || intelIsDgfx = 1 then 13 else 12
    intelPchIsCnp <- intelDetectPchCnp ()
    putS "[GPU-INTEL] display version "
    putd intelDisplayVer
    if intelDisplayVer >= 13 then putS " (ADL-P class: PW_A..PW_D, 4 DBUF slices, PCH backlight)\n" else nl ()
    intelProbeMem ()
    if intelDbgExercise = 2 && intelHasFakeMagic () = 1 then intelDbgSeedHandoff ()
    let pipe = intelFindPipe ()
    if pipe < 0 then intelNoPipe ()
    else
    putS "[GPU-INTEL] active "
    intelPutPipe pipe
    nl ()
    let ok = intelTakeover ()
    if ok = 0 then intelFallback ()

let mutable intelBound = 0

let intelGpuBind () =
    if intelBound = 1 then ()
    else
    intelBound <- 1
    intelSetBar0P gpuPciBar0P
    pciEnableMemoryBusMaster gpuPciBus gpuPciDev gpuPciFunc
    putS "[GPU-INTEL] Bound bar0="
    putxL (int64 intelMmio)
    putS " did="
    putx16 gpuPciDid
    nl ()
    let mapped = if int64 gpuPciBar0P = 0L then 0 else pageMapIdentityRangeP gpuPciBar0P intelBar0Bytes
    if mapped = 0 then
        putS "[GPU-INTEL] BAR0 map failed\n"
        intelFallback ()
    else intelProbe ()