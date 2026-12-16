[<AutoOpen>]
module GpuIntel

// ============================================================================
// Intel Gen9/Gen12 display backend: "takeover" driver.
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
// Register definitions: fakegpu/regs/intel_regs.fs (module IntelRegs).
// Code style: small helpers only (fsc codegen is fragile with big bodies).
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
// GTTMMADR (BAR0): registers + GGTT at +8 MiB.  intelMmio is the typed base
// (os/addr.fs) every register access goes through; intelBar0 is the same
// value as a raw int, kept only for readers not yet ported to int32
// (gt_intel.fs, gt_proc.fs, gt_test.fs, the ISR stub emitter, page mapping).
let mutable intelMmio : MmioBase = mmioOf 0L
let mutable intelBar0 = 0
let intelBar0Bytes = 0x1000000     // GTTMMADR: 16 MiB (regs + GGTT at +8 MiB)
let intelSetBar0 (raw: int) =
    intelBar0 <- raw
    intelMmio <- mmioOf (int64 raw)
let intelSetBar0P (p: PAddr) =
    intelMmio <- mmioOf (int64 p)
    intelBar0 <- int (int64 p)     // raw mirror for gt_* (J3) until they move to intelMmio
// Register `reg` of BAR0 as a typed base (for mmioStruct overlays).
let intelAt (reg: int) : MmioBase = mmioOf (int64 intelMmio + int64 reg)
let mutable intelGen = 12
let mutable intelGgc = 0
let mutable intelGgttBytes = 0     // PTE table size (bytes)
let mutable intelGgttSpace = 0     // GGTT address space (bytes)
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
let mutable intelTiling = 0        // our buffers' tiling: the firmware's if supported
let mutable intelTileRows = 1      // rows per tile row: 1 linear, 8 X, 32 Y
let mutable intelFbRows = 0        // intelModeH rounded up to whole tile rows
let mutable intelShadow : KPtr = kptrNull   // tiled only: linear draw buffer (gpuFbK ())
let mutable intelShadowStride = 0
let mutable intelGgttNext = 0      // next free GGTT address in our range
let mutable intelFlips = 0
let mutable intelFlipTimeouts = 0

// --- Flip polling (TSC cycles).  Defaults until the frame period has been
// measured from PIPE_FRMCOUNT (intelMeasureFrame), then derived from it.
// TSC quantities are int64 (cycle counts exceed 2^31 within a second).
let mutable intelPollDelay = 100000L
let mutable intelFlipTimeoutCycles = 200000000L
let mutable intelFrameCycles = 0L  // TSC cycles per refresh (0 = unknown)

// Debug: exercise GGTT + PLANE_SURF/STRIDE programming with no enabled pipe.
// -1 = auto (only when BAR0 carries the fake device's FSGP magic), 0 = off, 1 = on.
// 2 = fake device only: first imitate a GOP handoff from the guest side
//     (enable pipe A + plane 1 at the FSGP mode), then run the real takeover.
let mutable intelDbgExercise = -1

// ----------------------------------------------------------------------------
// Small helpers
// ----------------------------------------------------------------------------
let intelRd (off: int) = mmioRd32 intelMmio off
let intelWr (off: int) (v: int) = mmioWr32 intelMmio off v

let intelPutHex (label: string) (v: int) =
    putS label
    putx32 v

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

let intelTsc () : int64 = int64 (cpuRdtsc ())

let intelDelay (cycles: int64) =
    let t0 = intelTsc ()
    while intelTsc () - t0 < cycles do
        cpuPause ()

// Gen9 (SKL/KBL/CFL/CML/GLK) by device-id high byte; everything else Gen12.
let intelGuessGen (did: int) =
    let hi = (did >>> 8) &&& 0xFF
    if hi = 0x19 || hi = 0x59 || hi = 0x3E || hi = 0x9B || hi = 0x87 || hi = 0x31 then 9
    else 12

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
    if mmioRd32 intelMmio fakeGpuRegMagic = fakeGpuMagic then 1 else 0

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
    putd (intelGgttSpace / 0x100000)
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
    intelGgttSpace <- (intelGgttBytes / ggttPteSize) * ggttPageSize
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
    let mutable dsm = mmioStruct<DsmBase> (intelAt (regDsmBase))
    let mmioLo = dsm.baseLo
    let mmioHi = dsm.baseHi
    putS "[GPU-INTEL] gen="
    putd intelGen
    putS " DSM(cfg)="
    intelPutxL intelDsmBase
    putS " DSMBASE(mmio)="
    intelPutxL (int64 mmioLo * 0x100000L + (int64 mmioHi <<< 32))
    putS " GGC(mmio)="
    putx32 (intelRd regGgc)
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
        let before = freePages
        let s = int (intelMaxL 0L ((intelDsmBase - 0x100000L) / 4096L))
        let e = int ((intelDsmBase + int64 intelStolenBytes - 0x100000L + 4095L) / 4096L)
        pageReserveIdxRange s e
        putS "[GPU-INTEL] stolen "
        intelPutxL intelDsmBase
        putS " +"
        putd (intelStolenBytes / 0x100000)
        putS "MiB: UEFI memory type "
        putd typ
        if typ = 7 then putS " (conventional!)" else putS ""
        putS ", "
        putd (before - freePages)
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
    let mutable tc = mmioStruct<TransConf> (intelAt (regTransConfEdp))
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
    intelPutHex " TRANSCONF=" (intelRd (regTransConf pipe))
    intelPutHex " PLANE_CTL=" (intelRd (regPlaneCtl pipe 0))
    intelPutHex " PLANE_SURF=" (intelRd (regPlaneSurf pipe 0))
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
    else ((intelRd regPwrWellCtlDriver) >>> (pwrWellStateBit (intelPipeWellIdx pipe))) &&& 1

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
    let surf = (intelRd (regPlaneSurf pipe 0)) &&& ~~~0xFFF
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
    intelPutHex " PLANE_SIZE=" (intelRd (regPlaneSize pipe intelPlane))
    intelPutHex " PIPESRC=" (intelRd (regPipeSrc pipe))
    nl ()

let intelReadMode (pipe: int) =
    let mutable pc = mmioStruct<PlaneCtl> (intelAt (regPlaneCtl pipe intelPlane))
    let mutable st = mmioStruct<PlaneStride> (intelAt (regPlaneStride pipe intelPlane))
    let tiling = pc.tiled
    let fmt = pc.format
    intelOrigCtl <- intelRd (regPlaneCtl pipe intelPlane)
    intelOrigSurf <- (intelRd (regPlaneSurf pipe intelPlane)) &&& ~~~0xFFF
    intelOrigStrideBytes <- st.stride * (intelStrideUnit tiling)
    intelOrigTiling <- tiling
    intelOrigFmt <- fmt
    intelOrigOffset <- intelRd (regPlaneOffset pipe intelPlane)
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
let intelGgttTopReserve = 256 * 0x100000
let intelGgttLimit () =
    let space = if intelGgttSpace > 0 then intelGgttSpace else 0x10000 * 0x10000
    space - intelGgttTopReserve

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
let intelPteRd (g: int) : int64 = mmioRd64 intelMmio (ggttPteAddr g)
let intelPteWr (g: int) (pte: int64) = mmioWr64 intelMmio (ggttPteAddr g) pte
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
    let mutable k = 0
    while k < pages do
        let _ = pageMapIdentity4k (int (phys + int64 (k * 4096)))   // page.fs: int address
        k <- k + 1
    cpuWriteCr3 (cpuReadCr3 ())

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
    if st <> 0L then st else int64 (pageAllocContiguous pages)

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

// BAR size by the usual all-ones probe (memory decode off meanwhile);
// 64-bit BARs use both dwords.
let intelBarSize (off: int) =
    let b = gpuPciBus
    let d = gpuPciDev
    let f = gpuPciFunc
    let cmd = pciRead32 b d f 4
    pciWrite32 b d f 4 (cmd &&& 0xFFFD)
    let lo = pciRead32 b d f off
    let hi = pciRead32 b d f (off + 4)
    let is64 = if lo &&& 6 = 4 then 1 else 0
    pciWrite32 b d f off 0xFFFFFFFF
    if is64 = 1 then pciWrite32 b d f (off + 4) 0xFFFFFFFF
    let mlo = int64 (pciRead32 b d f off) &&& 0xFFFFFFF0L
    let mhi = if is64 = 1 then int64 (pciRead32 b d f (off + 4)) &&& 0xFFFFFFFFL else 0xFFFFFFFFL
    pciWrite32 b d f off lo
    if is64 = 1 then pciWrite32 b d f (off + 4) hi
    pciWrite32 b d f 4 (cmd &&& 0xFFFF)
    if mlo = 0L then 0L else (~~~(mlo ||| (mhi <<< 32))) + 1L

// IA32_PAT entry 4 (PTE PAT=1, PCD=0, PWT=0) -> WC.  Reset value has WB
// there and nothing in the kernel uses PAT=1.
let intelPatWc () =
    let pat = cpuRdmsr 0x277
    let nw = (pat &&& ~~~(0xFF <<< 32)) ||| (1 <<< 32)
    if nw <> pat then cpuWrmsr 0x277 nw

// The aperture is mapped with 2 MiB identity entries, PAT=1 (bit 12) ->
// entry 4 = WC.  A firmware 1 GiB page around it (OVMF maps the 64-bit MMIO
// window that way) is first split into 2 MiB pages with its own attributes.
let mutable intelAperWcPages = 0
let mutable intelAperSplits = 0

let intelSplit1G (pdptEnt: int) =
    let e = ptrRead64 pdptEnt
    let pd = pageAlloc ()
    if pd = 0 then 0
    else
    let b = e &&& ((1 <<< 52) - 1) &&& ~~~0x3FFFFFFF
    let flags = (e &&& 0x1FFF) ||| (e &&& (1 <<< 63))
    let mutable i = 0
    while i < 512 do
        ptrWrite64 (pd + i * 8) ((b + i * 0x200000) ||| flags)
        i <- i + 1
    ptrWrite64 pdptEnt (pd ||| (e &&& 0x7))
    intelAperSplits <- intelAperSplits + 1
    1

let intelMapWc2M (phys: int) =
    let pml4 = cpuReadCr3 () &&& ~~~0xFFF
    let pdpt = pageTableEnsure (pml4 + ((phys / pagePdptSpan) &&& 0x1FF) * 8)
    if pdpt = 0 then 0
    else
    let pdptEnt = pdpt + ((phys / pagePdSpan) &&& 0x1FF) * 8
    let split = if (ptrRead64 pdptEnt) &&& 0x81 = 0x81 then intelSplit1G pdptEnt else 1
    if split = 0 then 0
    else
    let pd = pageTableEnsure pdptEnt
    if pd = 0 then 0
    else
    ptrWrite64 (pd + ((phys / pagePtSpan) &&& 0x1FF) * 8) (phys ||| 0x1083)
    1

let mutable intelAperMapOk = 0

let intelMapAperEntries () =
    let mutable k = 0
    intelAperMapOk <- 1
    while int64 k < intelAperBytes / 0x200000L && intelAperMapOk = 1 do
        intelAperMapOk <- intelMapWc2M (int (int64 (kAddL intelAper ((int64 k * 0x200000L) * 1L<bytes>))))   // int32-port: page tables (P3)
        if intelAperMapOk = 1 then intelAperWcPages <- intelAperWcPages + 1
        k <- k + 1

// UEFI keeps its page tables read-only (CR0.WP): rewrite them under
// page.fs's withWpCleared.
let intelMapAper () =
    intelPatWc ()
    withWpCleared intelMapAperEntries
    cpuWriteCr3 (cpuReadCr3 ())
    intelAperMapOk

let intelAperInit () =
    let bar = gpuReadBarP gpuPciBus gpuPciDev gpuPciFunc 2
    let size = if int64 bar = 0L then 0L else intelBarSize 0x18
    intelAper <- kvaOfPaddr bar          // identity mapped
    intelAperBytes <- size
    let ok = if int64 bar <> 0L && size > 0L then intelMapAper () else 0
    if ok = 0 then
        intelAper <- kptrNull
        intelAperBytes <- 0L
    putS "[GPU-INTEL] aperture (GMADR, BAR2) "
    intelPutxL (int64 bar)
    putS " +"
    putd (int (size / 0x100000L))
    putS "MiB: "
    if ok = 0 then putS "unusable, stolen accessed directly\n"
    else
        putd intelAperWcPages
        putS " x 2MiB mapped WC (PAT 4), "
        putd intelAperSplits
        putS " firmware 1GiB page(s) split\n"

let intelLmemBlack () =
    if intelLmemBlackPg = 0L then
        if intelHasAper () = 0 then intelAperInit ()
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
    if intelFbGgtt1 + intelFbPages * 4096 > intelGgttLimit () then 0 else intelAllocShadow ()

// One 64-bit PTE per 4 KiB page: phys | flags | present.  flags: LM (bit 1)
// for LMEM pages on dGfx (phys is then the LMEM offset); PAT 0.
let intelGgttMapF (gfx: int) (phys: int64) (pages: int) (flags: int) =
    let mutable i = 0
    while i < pages do
        intelPteWr (gfx + i * 4096) ((phys + int64 (i * 4096)) ||| int64 flags ||| 1L)
        i <- i + 1

let intelGgttMap (gfx: int) (phys: int64) (pages: int) = intelGgttMapF gfx phys pages 0
let intelFbPteFlags () = if intelIsDgfx = 1 then ggttPteLm else 0

let intelGgttFlush () =
    cpuMfence ()
    intelWr regGfxFlshCntl 1
    let _ = intelRd regGfxFlshCntl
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
    intelGgttMapF intelFbGgtt0 intelFbPhys0 intelFbPages (intelFbPteFlags ())
    intelGgttMapF intelFbGgtt1 intelFbPhys1 intelFbPages (intelFbPteFlags ())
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
    let ctl = intelRd (regPlaneCtl p intelPlane)
    let newCtl = intelTakeoverCtl ctl
    let unit = intelStrideUnit intelTiling
    let units = intelFbStride / unit
    let oldUnits = (intelRd (regPlaneStride p intelPlane)) &&& 0xFFF
    let ctlChg = if newCtl <> ctl then 1 else 0
    let strideChg = if units <> oldUnits then 1 else 0
    if ctlChg = 1 then intelWr (regPlaneCtl p intelPlane) newCtl
    if intelOrigOffset <> 0 then intelWr (regPlaneOffset p intelPlane) 0
    if strideChg = 1 then intelWr (regPlaneStride p intelPlane) units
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
let mutable intelClflushopt = -1   // -1 = not probed yet, 0 = clflush, 1 = clflushopt
let mutable intelFlushCalls = 0
let mutable intelFlushBytes = 0
let mutable intelFlushLines = 0
let mutable intelFlushCycles = 0L  // last call
let mutable intelFlushCyclesTotal = 0L
let mutable intelEmitP = 0

let intelE8 (b: int) =
    ptrWrite8 intelEmitP (b &&& 0xFF)
    intelEmitP <- intelEmitP + 1

let intelEN (v: int) (n: int) =
    let mutable i = 0
    while i < n do
        intelE8 (v >>> (8 * i))
        i <- i + 1

// 64-bit immediate (movabs operands: BAR0, kernel addresses).
let intelEN64 (v: int64) =
    let mutable i = 0
    while i < 8 do
        intelE8 (int ((v >>> (8 * i)) &&& 0xFFL))
        i <- i + 1

let intelEBytes (a: int[]) =
    let mutable i = 0
    while i < Array.length a do
        intelE8 a.[i]
        i <- i + 1

// Byte sequences of the raw CPUID / ISR stubs (module-level: a per-call array
// literal would leak on every stub build in PID 0, which never collects).
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let intelStubB0 : int[] = [| 0x53; 0x31; 0xC0; 0x31; 0xC9; 0x0F; 0xA2; 0x5B; 0xC3 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let intelStubB1 : int[] = [| 0x53; 0xB8; 0x07; 0x00; 0x00; 0x00; 0x31; 0xC9; 0x0F; 0xA2; 0x89; 0xD8; 0x5B; 0xC3 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let intelStubB2 : int[] = [| 0x50; 0x51; 0x52; 0x48; 0xB9 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let intelStubB3 : int[] = [| 0xC7; 0x81 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let intelStubB4 : int[] = [| 0x8B; 0x81 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let intelStubB5 : int[] = [| 0x89; 0x81 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let intelStubB6 : int[] = [| 0x48; 0xBA |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let intelStubB7 : int[] = [| 0xF0; 0x09; 0x02 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let intelStubB8 : int[] = [| 0xF0; 0x48; 0xFF; 0x42; 0x08 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let intelStubB9 : int[] = [| 0x00; 0x00; 0x00; 0x80; 0x48; 0xB9 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let intelStubB10 : int[] = [| 0x31; 0xC0; 0x89; 0x01; 0x5A; 0x59; 0x58; 0x48; 0xCF |]

// Raw CPUID stubs (cpuCpuid only returns ECX), called with callRaw0 through
// fake closures [0][code]:  page+0 -> CPUID.0 EAX (max basic leaf),
// page+64 -> CPUID.(7,0) EBX.
let intelBuildCpuidStubs (page: int) =
    intelEmitP <- page + 16
    // push rbx; xor eax,eax; xor ecx,ecx; cpuid; pop rbx; ret
    intelEBytes intelStubB0
    intelEmitP <- page + 80
    // push rbx; mov eax,7; xor ecx,ecx; cpuid; mov eax,ebx; pop rbx; ret
    intelEBytes intelStubB1
    ptrWrite64 (page + 8) (page + 16)
    ptrWrite64 (page + 72) (page + 80)

let intelDetectClflushopt (page: int) =
    memzero page 4096
    intelBuildCpuidStubs page
    if callRaw0 page >= 7 then intelClflushopt <- ((callRaw0 (page + 64)) >>> 23) &&& 1

let intelFlushInit () =
    if intelClflushopt < 0 then
        intelClflushopt <- 0
        let page = pageAlloc ()
        if page <> 0 then intelDetectClflushopt page
        putS "[GPU-INTEL] cache flush: "
        if intelClflushopt = 1 then putS "clflushopt+sfence\n" else putS "clflush+sfence (no clflushopt)\n"

// RC-HOT (RC.md hot-loop rule): KPtr in, raw words only inside the function.
let intelFlushLinesOpt (a: KPtr) (e: KPtr) =
    let c64 = rawWord 64L
    let pe = kRaw e
    let mutable p = kRaw a
    while p < pe do
        cpuClflushopt p
        p <- p + c64

// RC-HOT
let intelFlushLinesLegacy (a: KPtr) (e: KPtr) =
    let c64 = rawWord 64L
    let pe = kRaw e
    let mutable p = kRaw a
    while p < pe do
        cpuClflush p
        p <- p + c64

// Write back the lines of [addr, addr+len); no fence (callers fence once).
let intelFlushSpan (addr: KPtr) (len: int) =
    if len > 0 && intelIsAper addr = 0 then
        let a = kptrOf (int64 addr &&& ~~~63L)
        let e = kAdd addr (len * 1<bytes>)
        if intelClflushopt = 1 then intelFlushLinesOpt a e else intelFlushLinesLegacy a e
        intelFlushBytes <- intelFlushBytes + len
        intelFlushLines <- intelFlushLines + int ((kDiff e a + 63L<bytes>) / 64L<bytes>)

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
// One pixel per iteration, tile math inline, one loop per direction (an
// if/else inside the loop body made fsc's loop ~6x slower).
// The per-pixel loops are RC-HOT: KPtr parameters, converted once with kRaw;
// cursors, offsets and steps are raw words (rawWord constants, made once per
// call) so they type-check under both preludes.  Raw words never leave the
// function.
let intelTileRowBaseX (buf: KPtr) (y: int) : KPtr =
    kAdd buf (((y / 8) * (intelFbStride / 512) * 4096 + (y % 8) * 512) * 1<bytes>)

let intelTileRowBaseY (buf: KPtr) (y: int) : KPtr =
    kAdd buf (((y / 32) * (intelFbStride / 128) * 4096 + (y % 32) * 16) * 1<bytes>)

// RC-HOT
let intelTileRowXTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let rb = kRaw rowBase
    let ln = kRaw lin
    let c4 = rawWord 4L
    let c512 = rawWord 512L
    let c4096 = rawWord 4096L
    let e = rawWord (int64 b1)
    let mutable xb = rawWord (int64 b0)
    while xb < e do
        ptrWrite32 (rb + (xb / c512) * c4096 + (xb % c512)) (ptrRead32 (ln + xb))
        xb <- xb + c4

// RC-HOT
let intelTileRowXFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let rb = kRaw rowBase
    let ln = kRaw lin
    let c4 = rawWord 4L
    let c512 = rawWord 512L
    let c4096 = rawWord 4096L
    let e = rawWord (int64 b1)
    let mutable xb = rawWord (int64 b0)
    while xb < e do
        ptrWrite32 (ln + xb) (ptrRead32 (rb + (xb / c512) * c4096 + (xb % c512)))
        xb <- xb + c4

// RC-HOT
let intelTileRowYTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let rb = kRaw rowBase
    let ln = kRaw lin
    let c4 = rawWord 4L
    let c16 = rawWord 16L
    let c128 = rawWord 128L
    let c512 = rawWord 512L
    let c4096 = rawWord 4096L
    let e = rawWord (int64 b1)
    let mutable xb = rawWord (int64 b0)
    while xb < e do
        ptrWrite32 (rb + (xb / c128) * c4096 + ((xb % c128) / c16) * c512 + (xb % c16)) (ptrRead32 (ln + xb))
        xb <- xb + c4

// RC-HOT
let intelTileRowYFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let rb = kRaw rowBase
    let ln = kRaw lin
    let c4 = rawWord 4L
    let c16 = rawWord 16L
    let c128 = rawWord 128L
    let c512 = rawWord 512L
    let c4096 = rawWord 4096L
    let e = rawWord (int64 b1)
    let mutable xb = rawWord (int64 b0)
    while xb < e do
        ptrWrite32 (ln + xb) (ptrRead32 (rb + (xb / c128) * c4096 + ((xb % c128) / c16) * c512 + (xb % c16)))
        xb <- xb + c4

// X body: whole runs inside each 512-byte tile column (contiguous on both
// sides) as qword copies; one division per run.  b0/b1 are 16-byte aligned.
let intelTileRunsXTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        let n = gpuMin (512 - (xb % 512)) (b1 - xb)
        gpuCopySpan64K (kAdd rowBase (((xb / 512) * 4096 + (xb % 512)) * 1<bytes>)) (kAdd lin (xb * 1<bytes>)) n
        xb <- xb + n

let intelTileRunsXFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let mutable xb = b0
    while xb < b1 do
        let n = gpuMin (512 - (xb % 512)) (b1 - xb)
        gpuCopySpan64K (kAdd lin (xb * 1<bytes>)) (kAdd rowBase (((xb / 512) * 4096 + (xb % 512)) * 1<bytes>)) n
        xb <- xb + n

// Y body: a 16-byte aligned chunk xb of row y lands at rowBase + xb*32
// (16-byte columns of 32 rows, 8 columns per tile), so walk both sides with
// pointers: +16 in the shadow, +512 in the tile.
// RC-HOT
let intelTileRunsYTo (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let c8 = rawWord 8L
    let c16 = rawWord 16L
    let c512 = rawWord 512L
    let mutable s = kRaw (kAdd lin (b0 * 1<bytes>))
    let mutable d = kRaw (kAdd rowBase ((b0 * 32) * 1<bytes>))
    let e = kRaw (kAdd lin (b1 * 1<bytes>))
    while s < e do
        ptrWrite64 d (ptrRead64 s)
        ptrWrite64 (d + c8) (ptrRead64 (s + c8))
        s <- s + c16
        d <- d + c512

// RC-HOT
let intelTileRunsYFrom (rowBase: KPtr) (lin: KPtr) (b0: int) (b1: int) =
    let c8 = rawWord 8L
    let c16 = rawWord 16L
    let c512 = rawWord 512L
    let mutable s = kRaw (kAdd lin (b0 * 1<bytes>))
    let mutable d = kRaw (kAdd rowBase ((b0 * 32) * 1<bytes>))
    let e = kRaw (kAdd lin (b1 * 1<bytes>))
    while s < e do
        ptrWrite64 s (ptrRead64 d)
        ptrWrite64 (s + c8) (ptrRead64 (d + c8))
        s <- s + c16
        d <- d + c512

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
    if toTiled = 1 then gpuCopySpan64K fb lin ((x1 - x0) * 4)
    else gpuCopySpan64K lin fb ((x1 - x0) * 4)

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

// Tiled only: bring buf up to date with the shadow's dirty box.
let intelTileDirty (buf: KPtr) =
    if int64 intelShadow <> 0L && gpuDirtyAny = 1 then
        intelTileBox buf gpuDirtyX0 gpuDirtyY0 gpuDirtyX1 gpuDirtyY1 1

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
    let c8 = rawWord 8L
    let e = kRaw (kAdd addr (bytes * 1<bytes>))
    let mutable p = kRaw addr
    let mutable s = 0L
    while p < e do
        s <- s + int64 (ptrRead64 p)
        p <- p + c8
    s

let intelMapOldPages () =
    let mutable k = if intelIsDgfx = 1 then intelFbPages else 0
    while k < intelFbPages do
        let phys = intelOldPagePhys k
        if phys <> 0L then
            let _ = pageMapIdentity4k (int phys)   // page.fs: int address
            ()
        k <- k + 1
    cpuWriteCr3 (cpuReadCr3 ())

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
        // Sum, then copy: a fused read/write/sum loop is ~30x slower in fsc.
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
// the count at [+8], master on, LAPIC EOI.  Waiters spin on the flag word.
let intelMsiVector = 53
let mutable intelMsiOn = 0
let mutable intelMsiCap = 0
let mutable intelIrqFlag = 0      // page: +0 IIR bits (dword), +8 irq count
let mutable intelIrqStub = 0

let intelEmitIsrBody () =
    let iir = regDePipeIir intelPipe
    intelEBytes intelStubB2        // push rax,rcx,rdx; movabs rcx,
    intelEN64 (int64 intelMmio)
    intelEBytes intelStubB3                           // mov dword [rcx+MSTR], 0
    intelEN regGfxMstrIrq 4
    intelEN 0 4
    intelEBytes intelStubB4                           // mov eax, [rcx+IIR]
    intelEN iir 4
    intelEBytes intelStubB5                           // mov [rcx+IIR], eax  (W1C)
    intelEN iir 4
    intelEBytes intelStubB6                           // movabs rdx, flag
    intelEN64 (int64 intelIrqFlag)
    intelEBytes intelStubB7                     // lock or [rdx], eax
    intelEBytes intelStubB8         // lock inc qword [rdx+8]

let intelEmitIsrTail () =
    intelEBytes intelStubB3                           // mov dword [rcx+MSTR], 1<<31
    intelEN regGfxMstrIrq 4
    intelEBytes intelStubB9  // ...; movabs rcx, EOI
    intelEN64 (int64 lapicBase + 0xB0L)
    intelEBytes intelStubB10  // EOI; pop; iretq

// Extra ISR code (J3's GT interrupt handshake), copied between the display
// body and the tail: intelIsrExtraLen position-independent bytes at
// intelIsrExtraAddr (data, not a closure: the stub is built by whichever proc
// binds).  The code runs with rax/rcx/rdx saved and rcx = BAR0, and must
// preserve every other register.  Set both, then call intelRebuildIsr.
// Too big for the stub page: skipped, intelIsrExtraSkipped = 1.
let mutable intelIsrExtraAddr = 0
let mutable intelIsrExtraLen = 0
let mutable intelIsrExtraSkipped = 0
// Deprecated (closure form, J set A): until extra bytes exist, intelRebuildIsr
// runs it, in the proc that set it, into a scratch page and keeps the bytes as
// the data above.  Once bytes exist it is never called again, and the stub
// builder never calls it (a closure in a global dangles after its proc's next
// collection).
let mutable intelIsrEmitExtra : unit -> unit = fun () -> ()
let mutable intelIsrScratch = 0

let intelIsrCaptureExtra () =
    if intelIsrExtraLen = 0 && intelIsrScratch = 0 then intelIsrScratch <- pageAlloc ()
    if intelIsrExtraLen = 0 && intelIsrScratch <> 0 then
        let save = intelEmitP
        intelEmitP <- intelIsrScratch
        intelIsrEmitExtra ()
        let n = intelEmitP - intelIsrScratch
        intelEmitP <- save
        if n > 0 && n <= 2048 then
            intelIsrExtraAddr <- intelIsrScratch
            intelIsrExtraLen <- n

let intelIsrCopyExtra () =
    let n = intelIsrExtraLen
    if intelIsrExtraAddr <> 0 && n > 0 then
        if intelEmitP + n + 64 <= intelIrqFlag + 4096 then
            let mutable i = 0
            while i < n do
                ptrWrite8 (intelEmitP + i) (ptrRead8 (intelIsrExtraAddr + i))
                i <- i + 1
            intelEmitP <- intelEmitP + n
            intelIsrExtraSkipped <- 0
        else intelIsrExtraSkipped <- 1

let intelBuildIsr () =
    intelEmitP <- intelIrqStub
    intelEmitIsrBody ()
    intelIsrCopyExtra ()
    intelEmitIsrTail ()

// (Re)install the IDT gate if something (a later idtInit) replaced it.
let intelIdtCheck () =
    let e = idtPage + intelMsiVector * 16
    let lo = ptrRead16 e
    let hi = ptrRead16 (e + 6)
    if lo <> (intelIrqStub &&& 0xFFFF) || hi <> ((intelIrqStub >>> 16) &&& 0xFFFF) then
        idtSetEntry intelMsiVector intelIrqStub

// Rebuild the stub with the current extra code (interrupts off meanwhile).
// 0 when we have no MSI stub (no lit pipe): the caller sets up its own.
let intelRebuildIsr () =
    if intelIrqStub = 0 then 0
    else
        intelIsrCaptureExtra ()
        cpuCli ()
        intelBuildIsr ()
        intelIdtCheck ()
        cpuSti ()
        1

// MSI capability: address = LAPIC of this CPU, data = vector.
let intelMsiProgram (cap: int) =
    let b = gpuPciBus
    let d = gpuPciDev
    let f = gpuPciFunc
    let ctl = pciRead16 b d f (cap + 2)
    let apicId = ((ptrRead32 (lapicBase + 0x20)) >>> 24) &&& 0xFF
    pciWrite32 b d f (cap + 4) (lapicBase ||| (apicId <<< 12))
    let is64 = (ctl >>> 7) &&& 1
    if is64 = 1 then pciWrite32 b d f (cap + 8) 0
    let dataOff = if is64 = 1 then cap + 12 else cap + 8
    pciWrite16 b d f dataOff intelMsiVector
    pciWrite16 b d f (cap + 2) ((ctl &&& ~~~0x70) ||| 1)
    let cmd = pciRead16 b d f 0x04
    pciWrite16 b d f 0x04 (cmd ||| (1 <<< 10))             // INTx disable

// We own the display now: only plane flip-done on our pipe may interrupt.
let intelIrqQuiesceUnit (iirReg: int) (ierReg: int) =
    intelWr ierReg 0
    let v = intelRd iirReg
    if v <> 0 then intelWr iirReg v

let intelIrqQuiesce () =
    let mutable p = 0
    while p < intelPipeCount () do
        if p <> intelPipe && intelPipePowered p = 1 then intelIrqQuiesceUnit (regDePipeIir p) (regDePipeIer p)
        p <- p + 1
    intelIrqQuiesceUnit regDePortIir regDePortIer
    intelIrqQuiesceUnit regDeMiscIir regDeMiscIer
    intelIrqQuiesceUnit regDeHpdIir regDeHpdIer
    intelIrqQuiesceUnit regGuMiscIir regGuMiscIer
    intelIrqQuiesceUnit 0xC4008 0xC400C                    // SDE (PCH) IIR/IER

let intelIrqEnableDevice () =
    intelIrqQuiesce ()
    intelWr (regDePipeIer intelPipe) (intelFlipBit ())
    let mutable dc = mmioStruct<DisplayIntCtl> (intelAt (regDisplayIntCtl))
    dc.enable <- 1
    let mutable m = mmioStruct<GfxMstrIrq> (intelAt (regGfxMstrIrq))
    m.master <- 1

let intelLogMsi () =
    putS "[GPU-INTEL] MSI on: cap=0x"
    putx8 intelMsiCap
    putS " vector="
    putd intelMsiVector
    intelPutHex " isr=" intelIrqStub
    nl ()

let intelIrqSetup (page: int) =
    memzero page 4096
    intelIrqFlag <- page
    intelIrqStub <- page + 64
    intelBuildIsr ()
    idtSetEntry intelMsiVector intelIrqStub
    intelMsiProgram intelMsiCap
    intelIrqEnableDevice ()
    intelMsiOn <- 1
    intelLogMsi ()

// Needs the IDT (idtInit) and an MSI capability; otherwise we keep polling.
// Tried at bind and again before each present until it succeeds.
let intelIrqTryEnable () =
    if intelMsiOn = 0 && idtPage <> 0 && intelPipe >= 0 then
        let cap = pciFindCap gpuPciBus gpuPciDev gpuPciFunc 0x05
        let page = if cap = 0 then 0 else pageAlloc ()
        if page <> 0 then
            intelMsiCap <- cap
            intelIrqSetup page

// ----------------------------------------------------------------------------
// Step 4c: flips
// ----------------------------------------------------------------------------
// Unmask plane flip-done in IMR so it latches in IIR.  IER (interrupt
// propagation) is only set once the MSI path is up (intelIrqEnableDevice).
let intelArmIrq () =
    let imr = regDePipeImr intelPipe
    intelWr imr ((intelRd imr) &&& ~~~(intelFlipBit ()))

// IIR is write-1-to-clear: clear only our flip-done bit.
let intelIirAck () =
    let iir = regDePipeIir intelPipe
    let v = (intelRd iir) &&& (intelFlipBit ())
    if v <> 0 then intelWr iir v

let intelIrqFlagClear () =
    if intelMsiOn = 1 then ptrWrite32 intelIrqFlag 0

// 4 = MSI handler saw flip-done, 1 = IIR flip-done (polled; e.g. interrupts
// off), 2 = PLANE_SURFLIVE shows the new surface, 0 = pending.
let intelFlipStatusRegs (gfx: int) =
    let iir = intelRd (regDePipeIir intelPipe)
    if iir &&& (intelFlipBit ()) <> 0 then 1
    else
    let live = (intelRd (regPlaneSurfLive intelPipe intelPlane)) &&& ~~~0xFFF
    if live = gfx then 2 else 0

// regs = 0: only the ISR's flag (MSI path, within the grace period).
let intelFlipStatus (gfx: int) (regs: int) =
    if intelMsiOn = 1 && (ptrRead32 intelIrqFlag) &&& (intelFlipBit ()) <> 0 then 4
    elif regs = 1 then intelFlipStatusRegs gfx
    else 0

let mutable intelLastWaitCycles = 0L
let mutable intelLastWaitFrames = 0
// With MSI on, registers are only polled after this long (fallback if the
// interrupt is lost): 2 frames once measured; ~2 frames at 60 Hz on a ~3 GHz
// TSC before that.
let mutable intelMsiGraceCycles = 100000000L

let intelFrameCount () = intelRd (regPipeFrmCount intelPipe)

let intelWaitFlip (gfx: int) (t0: int64) =
    let grace = if intelMsiOn = 1 then intelMsiGraceCycles else 0L
    let mutable st = 0
    while st = 0 && intelTsc () - t0 < intelFlipTimeoutCycles do
        gpuYieldPoint ()
        st <- intelFlipStatus gfx (if intelTsc () - t0 >= grace then 1 else 0)
        if st = 0 then intelDelay intelPollDelay
    intelLastWaitCycles <- intelTsc () - t0
    st

// Frame period from PIPE_FRMCOUNT (increments at every vblank start): sync
// to one edge, time the next.  Flip timeouts / MSI grace then derive from it.
let intelWaitFrameEdge () =
    let f0 = intelFrameCount ()
    let t0 = intelTsc ()
    while intelFrameCount () = f0 && intelTsc () - t0 < intelFlipTimeoutCycles do
        gpuYieldPoint ()
        cpuPause ()
    intelTsc ()

let intelMeasureFrame () =
    let _ = intelWaitFrameEdge ()
    let t0 = intelTsc ()
    let t1 = intelWaitFrameEdge ()
    let c = t1 - t0
    if c > 0L && c < intelFlipTimeoutCycles / 2L then
        intelFrameCycles <- c
        intelMsiGraceCycles <- 2L * c
        intelFlipTimeoutCycles <- 6L * c
        intelPollDelay <- c / 64L
    putS "[GPU-INTEL] vblank period (PIPE_FRMCOUNT): "
    putd (int (c / 1000L))
    putS "kcyc"
    if intelFrameCycles = 0L then putS " (not measurable; default timeouts)"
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
    putd (ptrRead64 (intelIrqFlag + 8))

// Wait as a share of one refresh, and vblanks (frame counter) it spanned.
let intelLogWaitFrames () =
    putS " ="
    putd (int ((intelLastWaitCycles * 100L) / intelFrameCycles))
    putS "% frame, vblanks="
    putd intelLastWaitFrames

let intelLogFlip (idx: int) (st: int) =
    putS "[GPU-INTEL] flip -> fb"
    putd idx
    intelPutHex " PLANE_SURF=" (intelBufGgtt idx)
    intelLogFlipHow st
    putS " wait="
    putd (int (intelLastWaitCycles / 1000L))
    putS "kcyc"
    if intelFrameCycles > 0L then intelLogWaitFrames ()
    if intelMsiOn = 1 then intelLogIrqState ()
    nl ()

// Write PLANE_SURF (arms the flip, latched at the next vblank) and wait.
let intelFlipTo (idx: int) =
    let gfx = intelBufGgtt idx
    if intelMsiOn = 1 then intelIdtCheck ()
    intelIirAck ()
    intelIrqFlagClear ()
    cpuMfence ()
    let f0 = intelFrameCount ()
    let t0 = intelTsc ()
    intelWr (regPlaneSurf intelPipe intelPlane) gfx
    let st = intelWaitFlip gfx t0
    intelLastWaitFrames <- intelFrameCount () - f0
    intelIirAck ()
    intelFront <- idx
    intelFlips <- intelFlips + 1
    intelCountFlip st
    st

// ----------------------------------------------------------------------------
// Step 4d: present = flush + flip + dirty-rect resync of the new back buffer
// ----------------------------------------------------------------------------
// Invariant: after a present both buffers hold the same image.  Drawing goes
// to the back buffer and grows gpu_drv's dirty box; after the flip only that
// box is copied from the new front into the new back buffer.
let mutable intelCopiedBytes = 0
let mutable intelTileCycles = 0L
let mutable intelSyncCycles = 0L
let mutable intelMirrorCycles = 0L

let mutable intelFlushLinesLast = 0

let intelFlushDirtyCached (buf: KPtr) =
    if gpuDirtyAny = 1 then
        let t0 = intelTsc ()
        let l0 = intelFlushLines
        intelFlushBox buf gpuDirtyX0 gpuDirtyY0 gpuDirtyX1 gpuDirtyY1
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

let intelSyncDirty (dst: KPtr) (src: KPtr) =
    let x0 = gpuDirtyX0
    let n = gpuDirtyX1 - gpuDirtyX0
    let mutable y = gpuDirtyY0
    while y < gpuDirtyY1 && gpuDirtyAny = 1 do
        let off = y * intelFbStride + x0 * 4
        gpuCopySpanK (kAdd dst (off * 1<bytes>)) (kAdd src (off * 1<bytes>)) n
        gpuYieldPoint ()
        y <- y + 1
    intelCopiedBytes <- n * 4 * (gpuDirtyY1 - gpuDirtyY0)

let intelLogPresent () =
    putS "[GPU-INTEL] present dirty="
    putd gpuDirtyX0
    putc 44
    putd gpuDirtyY0
    putc 32
    putd (gpuDirtyX1 - gpuDirtyX0)
    putc 120
    putd (gpuDirtyY1 - gpuDirtyY0)
    putS " copied="
    putd intelCopiedBytes
    putS "B flush="
    putd intelFlushLinesLast
    putS " lines/"
    putd (int (intelFlushCycles / 1000L))
    putS "kcyc tile="
    putd (int (intelTileCycles / 1000L))
    putS "kcyc resync="
    putd (int (intelSyncCycles / 1000L))
    putS "kcyc mirror="
    putd (int (intelMirrorCycles / 1000L))
    putS "kcyc\n"

// Linear: drawing went straight into the back buffer.
let intelDrawBuf () : KPtr = if int64 intelShadow <> 0L then intelShadow else intelBufCpuK (1 - intelFront)
let intelDrawStride () = if int64 intelShadow <> 0L then intelShadowStride else intelFbStride
// GGTT address of the draw buffer, or 0 when it is the CPU-only shadow
// (tiled modes: the present path tiles on the CPU).
let intelDrawGgtt () = if int64 intelShadow <> 0L then 0 else intelBufGgtt (1 - intelFront)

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
        gpuCopySpan64K (kAdd fb ((y * st + x0 * 4) * 1<bytes>)) (kAdd src ((y * srcStride + x0 * 4) * 1<bytes>)) ((cx1 - x0) * 4)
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
        intelMirrorBox (intelDrawBuf ()) (intelDrawStride ()) gpuDirtyX0 gpuDirtyY0 gpuDirtyX1 gpuDirtyY1

let intelSecAlloc (p: int) =
    let w = intelPlaneW p
    let h = intelPlaneH p
    let stride = intelAlignUp (w * 4) 64
    let pages = (stride * h + 4095) / 4096
    let fb = if intelGgttNext + pages * 4096 <= intelGgttLimit () then intelScanoutAlloc pages else 0L
    if fb = 0L then 0
    else
    intelSecFb.[p] <- fb
    intelSecW.[p] <- w
    intelSecH.[p] <- h
    intelSecStride.[p] <- stride
    intelSecGgtt.[p] <- intelGgttNext
    intelGgttNext <- intelGgttNext + intelAlignUp (pages * 4096) 0x100000
    intelGgttMapF intelSecGgtt.[p] fb pages (intelFbPteFlags ())
    intelGgttFlush ()
    intelSecCpu.[p] <- int64 (intelCpuOf fb intelSecGgtt.[p] (pages * 4096))
    kZero (intelSecCpuK p) ((pages * 4096) * 1<bytes>)
    cpuSfence ()
    1

// Linear XRGB8888 at our stride; registers already right are not rewritten.
let intelSecProgram (p: int) =
    let ctl = intelRd (regPlaneCtl p 0)
    let newCtl = (ctl &&& ~~~planeCtlTakeoverMask) ||| (planeFmtXrgb8888 <<< 24)
    let units = intelSecStride.[p] / planeStrideUnitLinear
    if newCtl <> ctl then intelWr (regPlaneCtl p 0) newCtl
    if intelRd (regPlaneOffset p 0) <> 0 then intelWr (regPlaneOffset p 0) 0
    if ((intelRd (regPlaneStride p 0)) &&& 0xFFF) <> units then intelWr (regPlaneStride p 0) units
    cpuMfence ()
    intelWr (regPlaneSurf p 0) intelSecGgtt.[p]

// The new surface is live once PLANE_SURFLIVE reports it (next vblank).
let intelSecWaitLive (p: int) =
    let t0 = intelTsc ()
    while ((intelRd (regPlaneSurfLive p 0)) &&& ~~~0xFFF) <> intelSecGgtt.[p] && intelTsc () - t0 < intelFlipTimeoutCycles do
        gpuYieldPoint ()
        intelDelay intelPollDelay
    intelLastWaitCycles <- intelTsc () - t0
    if ((intelRd (regPlaneSurfLive p 0)) &&& ~~~0xFFF) = intelSecGgtt.[p] then 1 else 0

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
    intelPutHex " PLANE_CTL=" (intelRd (regPlaneCtl p 0))
    if st = 1 then putS " live" else putS " TIMEOUT"
    putS " wait="
    putd (int (intelLastWaitCycles / 1000L))
    putS "kcyc\n"

// ----------------------------------------------------------------------------
// Display 13 (ADL-P class laptops): power wells, DBUF slices, the eDP panel
// power sequencer and the PCH backlight PWM.  Firmware normally leaves the
// panel on with the backlight lit (the takeover case): nothing is
// re-sequenced then.  PSR is never enabled.
// ----------------------------------------------------------------------------
let intelPollCap = 4000000000L        // TSC cycles: bound for ms-scale sequences

let intelWaitBits (reg: int) (mask: int) (want: int) =
    let t0 = intelTsc ()
    while ((intelRd reg) &&& mask) <> want && intelTsc () - t0 < intelPollCap do
        intelDelay intelPollDelay
    if ((intelRd reg) &&& mask) = want then 1 else 0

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
    intelWr regPwrWellCtlDriver ((intelRd regPwrWellCtlDriver) ||| (1 <<< (pwrWellReqBit idx)))
    let st = intelWaitBits regPwrWellCtlDriver (1 <<< (pwrWellStateBit idx)) (1 <<< (pwrWellStateBit idx))
    let fuse = if intelDisplayVer >= 13 then intelWaitBits regFuseStatus (intelFusePgBit idx) (intelFusePgBit idx) else 1
    if st = 1 && fuse = 1 then intelLogWell pipe " enabled\n" else intelLogWell pipe " enable TIMEOUT\n"
    st &&& fuse

let intelLogWells13 () =
    let ctl = intelRd regPwrWellCtlDriver
    let fuse = intelRd regFuseStatus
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
    if (intelRd r) &&& (1 <<< 30) <> 0 then 0
    else
    intelWr r ((intelRd r) ||| (1 <<< 31))
    let _ = intelWaitBits r (1 <<< 30) (1 <<< 30)
    1

let intelDbufAll () =
    let mutable n = 0
    let mutable on = 0
    let mutable i = 0
    while i < 4 do
        n <- n + intelDbufEnable i
        if (intelRd (intelDbufReg i)) &&& (1 <<< 30) <> 0 then on <- on + 1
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

let intelPanelIsOn () = if ((intelRd (regPpStatus 0)) &&& ppOnIdleMask) = ppOnIdle then 1 else 0

let intelWaitFrames (n: int) =
    let f0 = intelRd (regPipeFrmCount intelPipe)
    let t0 = intelTsc ()
    while ((intelRd (regPipeFrmCount intelPipe)) - f0) &&& 0xFFFFFFFF < n && intelTsc () - t0 < intelPollCap do
        intelDelay intelPollDelay

// VBT delays (100 us units) into PP_ON/OFF_DELAYS; power-cycle delay
// (T11+T12) in PP_CONTROL 8:4 (100 ms units); POWER_ON | RESET; wait for
// PP_STATUS on + idle.
let intelPanelPowerOn () =
    if vbtHavePps = 1 then
        intelWr (regPpOnDelays 0) ((vbtT1T3 <<< 16) ||| vbtT8)
        intelWr (regPpOffDelays 0) ((vbtT10 <<< 16) ||| vbtT9)
    let cycle = gpuMin 31 ((vbtT11T12 + 999) / 1000)
    let ctl = ((intelRd (regPpControl 0)) &&& ~~~0x1F0) ||| (cycle <<< 4) ||| 3
    let t0 = intelTsc ()
    intelWr (regPpControl 0) ctl
    let ok = intelWaitBits (regPpStatus 0) ppOnIdleMask ppOnIdle
    intelPutHex "[GPU-INTEL] eDP panel power-up: PP_CONTROL=" ctl
    intelPutHex " PP_STATUS=" (intelRd (regPpStatus 0))
    if ok = 1 then putS " on" else putS " TIMEOUT"
    putS " after "
    putd (int ((intelTsc () - t0) / 1000L))
    putS "kcyc\n"
    ok

// Backlight off (before any panel power-down), then panel off.
let intelPanelPowerOff () =
    if intelBlc >= 0 then intelWr (regBlcCtl intelBlc) ((intelRd (regBlcCtl intelBlc)) &&& ~~~blcPwmEnable)
    intelWr (regPpControl 0) ((intelRd (regPpControl 0)) &&& ~~~1)
    let _ = intelWaitBits (regPpStatus 0) (1 <<< 31) 0
    intelPutHex "[GPU-INTEL] eDP panel power-down: PP_STATUS=" (intelRd (regPpStatus 0))
    nl ()

let intelLogBacklight (what: string) =
    putS "[GPU-INTEL] backlight controller="
    putd intelBlc
    putS what
    putS " freq="
    putd intelBlcFreq
    putS " duty="
    putd (intelRd (regBlcDuty intelBlc))
    putS " ("
    putd intelBlcPct
    putS "%)\n"

// PWM period from the VBT frequency on the 19.2 MHz PCH reference clock
// (CNP+), duty = full, then enable.  Only with the panel on.
let intelBacklightOn () =
    let c = intelBlc
    intelBlcFreq <- 19200000 / (if vbtBlcHz > 0 then vbtBlcHz else 200)
    intelWr (regBlcFreq c) intelBlcFreq
    intelWr (regBlcDuty c) intelBlcFreq
    intelBlcPct <- 100
    let pol = if vbtBlcActiveLow = 1 then blcPolarity else 0
    intelWr (regBlcCtl c) pol
    intelWr (regBlcCtl c) (pol ||| blcPwmEnable)
    intelLogBacklight " enabled"

let intelBacklightInit () =
    let c = intelBlc
    let freq = intelRd (regBlcFreq c)
    let duty = intelRd (regBlcDuty c)
    if (intelRd (regBlcCtl c)) &&& blcPwmEnable <> 0 && freq > 0 && duty <= freq then
        intelBlcFreq <- freq
        intelBlcPct <- duty * 100 / freq
        intelLogBacklight " on (kept)"
    else intelBacklightOn ()

let intelPsrCheck () =
    let v = intelRd regPsrCtlA
    if v &&& (1 <<< 31) <> 0 then
        intelWr regPsrCtlA (v &&& ~~~(1 <<< 31))
        putS "[GPU-INTEL] PSR was on: disabled\n"
    else putS "[GPU-INTEL] PSR off\n"

let intelPanelInit () =
    intelBlc <- if vbtBlcType = 2 || vbtBlcType < 0 then vbtBlcController else -1
    if intelPanelIsOn () = 1 then
        intelPutHex "[GPU-INTEL] eDP panel on (kept): PP_STATUS=" (intelRd (regPpStatus 0))
        nl ()
    else
        let _ = intelPanelPowerOn ()
        intelWaitFrames ((vbtT8 + 166) / 167 + 1)
    if intelBlc >= 0 && intelPanelIsOn () = 1 then intelBacklightInit ()
    intelPsrCheck ()

// gpuSetBrightness backend: duty = period * percent / 100.
let intelSetBrightness (pct: int) =
    if intelBlc < 0 || intelBlcFreq = 0 then 0
    else
    let p = gpuClamp pct 0 100
    let duty = intelBlcFreq * p / 100
    intelWr (regBlcDuty intelBlc) duty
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
    let st = intelRd (regTcssDdiStatus tc)
    let legacy = ((intelRd regSdeIsr) >>> (24 + tc)) &&& 1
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
    let v = intelRd regPwrWellCtlAux
    if v &&& req = 0 then intelWr regPwrWellCtlAux (v ||| req)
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
    let owned = if (intelRd (regDdiBufCtlTc tc)) &&& ddiBufTcPhyOwned <> 0 then 1 else 0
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

// Tiled (shadow) mode: the shadow always holds the whole image, so the new
// back buffer is not re-tiled after the flip.  Its stale box (this frame's
// dirty box) is remembered and tiled in together with the next frame's box
// at the next present -- once per frame instead of twice, and the box is
// written only once when consecutive frames touch the same area.
let mutable intelPendAny = 0
let mutable intelPendX0 = 0
let mutable intelPendY0 = 0
let mutable intelPendX1 = 0
let mutable intelPendY1 = 0
let mutable intelDrawnAny = 0
let mutable intelDrawnX0 = 0
let mutable intelDrawnY0 = 0
let mutable intelDrawnX1 = 0
let mutable intelDrawnY1 = 0

// Before tiling: remember what was drawn, widen the dirty box by the stale box.
let intelShadowPrepare () =
    intelDrawnAny <- gpuDirtyAny
    intelDrawnX0 <- gpuDirtyX0
    intelDrawnY0 <- gpuDirtyY0
    intelDrawnX1 <- gpuDirtyX1
    intelDrawnY1 <- gpuDirtyY1
    if int64 intelShadow <> 0L && intelPendAny = 1 then gpuDirtyUnion intelPendX0 intelPendY0 intelPendX1 intelPendY1

let intelShadowPend () =
    intelPendAny <- intelDrawnAny
    intelPendX0 <- intelDrawnX0
    intelPendY0 <- intelDrawnY0
    intelPendX1 <- intelDrawnX1
    intelPendY1 <- intelDrawnY1
    intelCopiedBytes <- 0

// After the flip the new back buffer catches up on the dirty box: deferred
// (tiled), or copied from the new front buffer (linear).
let intelResync (newBack: KPtr) (newFront: KPtr) =
    if int64 intelShadow <> 0L then intelShadowPend ()
    else intelSyncDirty newBack newFront

let intelPresent () =
    intelIrqTryEnable ()
    let back = 1 - intelFront
    let bb = intelBufCpuK back
    intelShadowPrepare ()
    let t0 = intelTsc ()
    intelTileDirty bb
    intelTileCycles <- intelTsc () - t0
    intelFlushDirty bb
    let t1 = intelTsc ()
    intelMirrorDirty ()
    intelMirrorCycles <- intelTsc () - t1
    let st = intelFlipTo back
    if intelFlips <= 8 then intelLogFlip back st
    let t2 = intelTsc ()
    intelResync (intelBufCpuK (1 - back)) bb
    intelSyncCycles <- intelTsc () - t2
    if intelFlips <= 8 then intelLogPresent ()
    gpuSetFb (intelDrawBuf ())
    gpuDirtyClear ()
    if st = 0 then 0 else 1

let intelDoFlip (buf: int) = intelPresent ()
let intelDoFlush (x: int) (y: int) (w: int) (h: int) =
    gpuMarkDirty x y w h
    intelPresent ()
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
    gpuBrightnessPct <- if intelBlc >= 0 && intelBlcFreq > 0 then intelBlcPct else -1
    gpuDirtyClear ()
    gpuReady <- 1
    putS "[GPU-INTEL] takeover OK: "
    putd intelModeW
    putc 120
    putd intelModeH
    putS " stride="
    putd intelFbStride
    intelPutHex " draw fb=" (int (int64 (gpuFbK ())))   // low 32 bits, as before
    nl ()

let intelTakeover () =
    if intelDisplayVer >= 13 then intelDisplay13Init ()
    intelReadMode intelPipe
    if intelHasAper () = 0 then intelAperInit ()
    let ok = intelAllocFbs ()
    if ok = 0 then
        putS "[GPU-INTEL] framebuffer alloc / GGTT placement failed\n"
        0
    else
    intelSetupGgtt ()
    intelFlushInit ()
    intelPreserveFirmware ()
    gpuIntelFlushRange intelFbCpu0 intelFbBytes
    gpuIntelFlushRange intelFbCpu1 intelFbBytes
    intelArmIrq ()
    intelIrqTryEnable ()
    intelMeasureFrame ()
    intelProgramPlane ()
    let st = intelFlipTo 0
    intelLogFlip 0 st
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
    intelPollDelay <- 2000000L
    intelFlipTimeoutCycles <- 20000000L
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
    intelWr (regPipeSrc 0) (((w - 1) <<< 16) ||| (h - 1))
    intelWr (regPlaneSize 0 0) (((h - 1) <<< 16) ||| (w - 1))
    intelWr (regPlaneStride 0 0) ((w * 4) / planeStrideUnitLinear)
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
        intelGgttSpace <- (intelGgttBytes / ggttPteSize) * ggttPageSize
        intelStolenBytes <- 0
        intelDsmBase <- 0L
        putS "[GPU-INTEL] discrete: LMEM via BAR2, no stolen/GMADR, GGTT "
        putd (intelGgttSpace / 0x100000)
        putS "MiB\n"
    else
        intelReadGgc ()
        intelReadDsm ()
        intelReserveStolen ()

let intelProbe () =
    intelGen <- intelGuessGen gpuPciDid
    intelIsDgfx <- intelIsDgfxId gpuPciDid
    intelDisplayVer <- if intelGen < 12 then intelGen elif intelIsDisplay13Id gpuPciDid = 1 || intelIsDgfx = 1 then 13 else 12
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
    putx intelBar0
    putS " did="
    putx16 gpuPciDid
    nl ()
    let mapped = if int64 intelMmio = 0L then 0 else pageMapIdentityRange (int (int64 intelMmio)) intelBar0Bytes   // page.fs: int address
    if mapped = 0 then
        putS "[GPU-INTEL] BAR0 map failed\n"
        intelFallback ()
    else intelProbe ()

