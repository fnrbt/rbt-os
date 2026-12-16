[<AutoOpen>]
module GtIntel

// ============================================================================
// Intel GT (render / copy engines) driver, Gen12 Xe-LP (TGL/ADL), track J3.
// ============================================================================
// Sequences follow Linux i915 (drivers/gpu/drm/i915/gt): intel_uncore.c
// (forcewake), intel_reset.c (GDRST), intel_gtt.c (tgl_setup_private_ppat),
// intel_mocs.c (gen12_mocs_table), intel_rc6.c (gen11_rc6_enable),
// intel_gt_irq.c (gen11 GT interrupts), intel_execlists_submission.c
// (enable_execlists, ELSQ, CSB), intel_lrc.c (gen12 context image), gen8
// PPGTT (gen8_ppgtt.c).  Buffer objects and fences: gpu_bo.fs.
//
// Structure: one GT owner proc (gtProc, small heap) holds the engines; client
// procs submit jobs over rings carrying BO handles (gt_client.fs).  Nothing
// here allocates in a GC heap after init except the gtProc's small request
// records; all GPU-visible memory is bufs.

// ---- GT device info (i915 intel_device_info / gt info, as data) ----
// One record per platform; generic code reads it, never "is it ADL-P".
// Engine rows (8 ints): class, instance, mmio base, GDRST bit, TLB-inv reg,
// context pages (LRC image + wa page), GT irq bank, GT irq bit.  Engine
// index 0 is the render/compute engine we use for walkers, 1 the copier.
let GT_RCS = 0
let GT_BCS = 1
let gtEngRow = 8
let gtEngsGen12 : int[] =
    [| 0; 0; 0x2000;  2; 0xCED8; 16; 0; 0       // rcs0
       3; 0; 0x22000; 4; 0xCEE4;  4; 0; 15 |]   // bcs0
// Workarounds as data (reg, value, mask: masked regs use mask<<16); applied
// at init and after resets.  i915 gt/intel_workarounds.c lists for the
// platforms; none of ours is required by the model yet.
let gtWaNone : int[] = [| |]
// Platform record fields.
type GtInfo =
    { Name: string; DevIds: int[]; Engines: int[]; NEngines: int
      Guc: int            // 0 execlists, 1 GuC submission by default
      GucOnly: int        // no execlists fallback (DG2)
      PpgttLevels: int; HasLmem: int; HasLlc: int
      CmdVer: int         // command table / LRC offset table generation (1200 = gen12.0)
      IdleBases: int[]    // every engine present (RC6 RING_MAX_IDLE), driven or not
      Wa: int[] }
let gtIdleGen12 : int[] = [| 0x2000; 0x22000; 0x1C0000; 0x1D0000; 0x1C8000 |]
let gtInfoAdlS = { Name = "ADL-S"; DevIds = [| 0x4680; 0x4682; 0x4688; 0x468A; 0x4690; 0x4692; 0x4693 |]
                   Engines = gtEngsGen12; NEngines = 2; Guc = 0; GucOnly = 0
                   PpgttLevels = 4; HasLmem = 0; HasLlc = 1; CmdVer = 1200; IdleBases = gtIdleGen12; Wa = gtWaNone }
let gtInfoAdlP = { Name = "ADL-P"; DevIds = [| 0x46A6; 0x46A8; 0x46AA; 0x462A; 0x4626; 0x4628; 0x46B0; 0x46B1; 0x46B2; 0x46B3; 0x46C0; 0x46C1; 0x46C2; 0x46C3 |]
                   Engines = gtEngsGen12; NEngines = 2; Guc = 1; GucOnly = 0
                   PpgttLevels = 4; HasLmem = 0; HasLlc = 1; CmdVer = 1200; IdleBases = gtIdleGen12; Wa = gtWaNone }
// DG2 (Xe-HPG, track G6): known, not driven yet (GuC-only, LMEM paging
// structures, Xe-HPG LRC/MOCS/PAT): gtInit refuses it until its record is
// filled in and the GuC backend exists.
let gtInfoDg2 = { Name = "DG2"; DevIds = [| 0x5690; 0x5691; 0x5692; 0x56A0; 0x56A1; 0x56A5; 0x56A6 |]
                  Engines = gtEngsGen12; NEngines = 0; Guc = 1; GucOnly = 1
                  PpgttLevels = 4; HasLmem = 1; HasLlc = 0; CmdVer = 1255; IdleBases = gtIdleGen12; Wa = gtWaNone }
let gtInfos = [| gtInfoAdlS; gtInfoAdlP; gtInfoDg2 |]
let mutable gtInfo = gtInfoAdlS
let mutable gtEngCount = 2

let gtInfoHas (i: GtInfo) (did: int) =
    let mutable r = 0
    let mutable k = 0
    while k < Array.length i.DevIds do
        if i.DevIds.[k] = did then r <- 1
        k <- k + 1
    r

// Select the record for a PCI device id; 0 = unknown / not drivable.
let gtInfoSelect (did: int) =
    let mutable found = -1
    let mutable k = 0
    while k < Array.length gtInfos do
        if found < 0 && gtInfoHas gtInfos.[k] did = 1 then found <- k
        k <- k + 1
    if found < 0 then 0
    else
    gtInfo <- gtInfos.[found]
    gtEngCount <- gtInfo.NEngines
    if gtEngCount > 0 then 1 else 0

let gtEngF (e: int) (f: int) = gtInfo.Engines.[e * gtEngRow + f]
let gtEngClass (e: int) = gtEngF e 0
let gtEngBase (e: int) = gtEngF e 2
let gtEngResetBit (e: int) = gtEngF e 3
let gtEngTlbInvReg (e: int) = gtEngF e 4
let gtEngCtxPages (e: int) = gtEngF e 5
let gtEngClassName (c: int) = if c = 0 then "rcs" elif c = 1 then "vcs" elif c = 2 then "vecs" elif c = 3 then "bcs" else "ccs"
let gtEngName (e: int) = gtEngClassName (gtEngClass e)

// ---- engine registers (intel_engine_regs.h) ----
let rTail = 0x30
let rHead = 0x34
let rStart = 0x38
let rCtl = 0x3C
let rActhd = 0x74
let rHwsPga = 0x80
let rHwstam = 0x98
let rMiMode = 0x9C
let rEir = 0xB0
let rEmr = 0xB4
let rEsr = 0xB8
let rResetCtl = 0xD0
let rIpehr = 0x68
let rModeGen7 = 0x29C
let rCsPtr = 0x3A0
let rExecStatusLo = 0x234
let rExecStatusHi = 0x238
let rElsq = 0x510
let rElCtrl = 0x550
let stopRing = 0x100
let modeIdle = 0x200

// ---- GT registers ----
let regGdrst = 0x941C
let regGtIntrDw0 = 0x190018
let regRenderCopyIntrEnable = 0x190030
let regVcsVecsIntrEnable = 0x190034
let regRcs0IntrMask = 0x190090
let regBcsIntrMask = 0x1900A0
let regVcs01IntrMask = 0x1900A8
let regVcs23IntrMask = 0x1900AC
let regVecs01IntrMask = 0x1900D0
let regPatIndex (i: int) = 0x4800 + i * 4
let regGlobalMocs (i: int) = 0x4000 + i * 4
let regLncfMocs (i: int) = 0xB020 + i * 4
let regRcControl = 0xA090
let regRcState = 0xA094
let regRingFault = 0xCEC4               // GEN12_RING_FAULT_REG
let regFaultData0 = 0xCEB8
let regFaultData1 = 0xCEBC
let regGtRc6Res = 0x138108              // GEN6_GT_GFX_RC6 residency
// interrupt bits (intel_gt_regs.h)
let gtUserIrq = 1
let gtCtxSwitchIrq = 1 <<< 8
let gtSemaphoreIrq = 1 <<< 11
let gtCsErrorIrq = 1 <<< 15

// gen12 MOCS (intel_mocs.c gen12_mocs_table, unused entries = index 2),
// generated from the kernel source by trackJ3/gen/mocs.c.
let gtMocsCtl = [| 0x37; 0x37; 0x37; 0x5; 0x5; 0x37; 0x17; 0x17; 0x27; 0x27; 0x77; 0x77; 0x57; 0x57; 0x67; 0x67; 0x4005; 0x4005; 0x60037; 0x737; 0x337; 0x137; 0x3b7; 0x7b7; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x5; 0x37; 0x5; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x37; 0x5; 0x37; 0x37 |]
let gtMocsL3cc = [| 0x300030; 0x100030; 0x100030; 0x300010; 0x300010; 0x300010; 0x300010; 0x300010; 0x300010; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x300030; 0x100010; 0x300030; 0x300030; 0x300030; 0x300030; 0x300010; 0x100010 |]
let gtMocsUc = 3        // table->uc_index
let gtMocsWb = 2        // unused_entries_index (L3 + LLC WB)

// ---- state ----
let mutable gtUp = 0
let mutable gtDev = 1            // gpuBo device id of the Intel GT
let mutable gtGuc = 0            // 1 = GuC submission
let mutable gtFwHeld = 0
let mutable gtParked = 1
let mutable gtResets = 0
let mutable gtFaults = 0
let mutable gtSubmits = 0
let mutable gtCsbEvents = 0
let mutable gtRetired = 0
let mutable gtIrqs = 0
let mutable gtLogN = 0

let gtRd (off: int) = intelRd off
let gtWr (off: int) (v: int) = intelWr off v
let gtERd (e: int) (off: int) = intelRd (gtEngBase e + off)
let gtEWr (e: int) (off: int) (v: int) = intelWr (gtEngBase e + off) v
let gtMasked (bits: int) = (bits <<< 16) ||| bits
let gtMaskedOff (bits: int) = bits <<< 16

let gtHex (label: string) (v: int) =
    putS label
    putx v

let gtNow () = cpuRdtsc ()
let gtUs (us: int) = if tscPerUs > 0 then us * tscPerUs else us * 2000

// Poll a register until (v & mask) = want; 1 = ok, 0 = timeout.
let gtWaitReg (off: int) (mask: int) (want: int) (us: int) =
    let t0 = gtNow ()
    let lim = gtUs us
    let mutable ok = 0
    let mutable go = 1
    while go = 1 do
        if ((gtRd off) &&& mask) = want then
            ok <- 1
            go <- 0
        elif gtNow () - t0 > lim then go <- 0
        else cpuPause ()
    ok

// ============================================================================
// Forcewake (intel_uncore.c fw_domains_get_with_fallback): masked write of
// FORCEWAKE_KERNEL to each domain's request register, wait for its ack.
// ============================================================================
let gtFwReq = [| 0xA188; 0xA278; 0xA540; 0xA548; 0xA560 |]   // GT, render, vdbox0, vdbox2, vebox0
let gtFwAck = [| 0x130044; 0x0D84; 0x0D50; 0x0D58; 0x0D70 |]
let mutable gtFwTimeouts = 0

let gtFwDomain (i: int) (on: int) =
    if on = 1 then
        // wait_ack_clear first (a previous release must have completed)
        let _ = gtWaitReg gtFwAck.[i] 1 0 50000
        gtWr gtFwReq.[i] (gtMasked 1)
        let ok = gtWaitReg gtFwAck.[i] 1 1 50000
        if ok = 0 then gtFwTimeouts <- gtFwTimeouts + 1
    else
        gtWr gtFwReq.[i] (gtMaskedOff 1)

let gtForcewake (on: int) =
    if on <> gtFwHeld then
        let mutable i = 0
        while i < 5 do
            gtFwDomain i on
            i <- i + 1
        gtFwHeld <- on

// ============================================================================
// GGTT window for GT objects: the top 256 MiB of the GGTT (J reserves it:
// intelGgttTopReserve).  4 KiB first-fit bitmap.
// ============================================================================
let gtGgttWinBytes = 256 * 1048576
let gtGgttPages = gtGgttWinBytes / 4096
let mutable gtGgttBase = 0
let mutable gtGgttBitmap = 0       // 1 bit per page (bytes)
let mutable gtGgttUsed = 0

let gtGgttBit (p: int) = ((ptrRead8 (gtGgttBitmap + (p >>> 3))) >>> (p &&& 7)) &&& 1
let gtGgttSetBit (p: int) (v: int) =
    let a = gtGgttBitmap + (p >>> 3)
    let b = ptrRead8 a
    let m = 1 <<< (p &&& 7)
    ptrWrite8 a (if v = 1 then b ||| m else b &&& ~~~m)

let gtGgttInit () =
    let space = if intelGgttSpace > 0 then intelGgttSpace else 1 <<< 32
    gtGgttBase <- space - gtGgttWinBytes
    let h = bufAlloc (gtGgttPages / 8)
    if h <> 0 then
        gtGgttBitmap <- bufAddr h
        memzero gtGgttBitmap (gtGgttPages / 8)

// First fit of `pages` free pages; returns the GGTT address or 0.
let gtGgttFind (pages: int) =
    let mutable p = 0
    let mutable run = 0
    let mutable found = -1
    while found < 0 && p < gtGgttPages do
        if gtGgttBit p = 0 then
            run <- run + 1
            if run = pages then found <- p - pages + 1
        else run <- 0
        p <- p + 1
    if found < 0 then 0 else gtGgttBase + found * 4096

let gtGgttMark (gfx: int) (pages: int) (v: int) =
    let p0 = (gfx - gtGgttBase) / 4096
    let mutable i = 0
    while i < pages do
        gtGgttSetBit (p0 + i) v
        i <- i + 1

// Map `pages` physically contiguous pages; returns the GGTT address or 0.
let gtGgttMapPhys (phys: int) (pages: int) =
    let gfx = gtGgttFind pages
    if gfx <> 0 then
        gtGgttMark gfx pages 1
        gtGgttUsed <- gtGgttUsed + pages
        intelGgttMap gfx (gpuDmaMap gtDev phys) pages
        intelGgttFlush ()
    gfx

let gtGgttUnmap (gfx: int) (pages: int) =
    let mutable i = 0
    while i < pages do
        ptrWrite64 (intelBar0 + ggttPteAddr (gfx + i * 4096)) 0
        i <- i + 1
    intelGgttFlush ()
    gtGgttMark gfx pages 0
    gtGgttUsed <- gtGgttUsed - pages

// A GT-private buffer: buf + GGTT mapping (rings, status pages, contexts).
let gtAllocGgtt (bytes: int) (hOut: int[]) =
    let h = bufAlloc bytes
    if h = 0 then 0
    else
    bufFill h 0 (bufCap h) 0
    let g = gtGgttMapPhys (bufAddr h) (bufCap h / 4096)
    if g = 0 then
        bufRelease h
        0
    else
    hOut.[0] <- h
    g

// ============================================================================
// PPGTT (gen8 4-level, 48-bit): one per client plus the kernel's.
// Entries: bit0 present, bit1 RW, PAT index bits 3/4/7 (gen12_pte_encode).
// ============================================================================
let gtVmMax = 16
let gtVmPml4 : int[] = Array.zeroCreate 16       // buf handle of the PML4 page
let gtVmPts : int[] = Array.zeroCreate 16        // buf: list of table buf handles
let gtVmPtN : int[] = Array.zeroCreate 16
let gtVmVaNext : int[] = Array.zeroCreate 16
let gtVmUsed : int[] = Array.zeroCreate 16
let gtVmMapped : int[] = Array.zeroCreate 16     // pages mapped
let gtVmPtMax = 1024
let mutable gtVmTlbDirty = 0

let gtPteBits (cache: int) =
    3 ||| ((cache &&& 1) <<< 3) ||| (((cache >>> 1) &&& 1) <<< 4) ||| (((cache >>> 2) &&& 1) <<< 7)

let gtVmNew () =
    let mutable vm = 1
    while vm < gtVmMax && gtVmUsed.[vm] = 1 do vm <- vm + 1
    if vm >= gtVmMax then 0
    else
    let pml4 = bufAlloc 4096
    let pts = bufAlloc (gtVmPtMax * 4)
    if pml4 = 0 || pts = 0 then 0
    else
    bufFill pml4 0 4096 0
    gtVmPml4.[vm] <- pml4
    gtVmPts.[vm] <- pts
    gtVmPtN.[vm] <- 0
    gtVmVaNext.[vm] <- 1 <<< 32          // client VAs start at 4 GiB
    gtVmMapped.[vm] <- 0
    gtVmUsed.[vm] <- 1
    vm

let gtVmPml4Addr (vm: int) = gpuDmaMap gtDev (bufAddr gtVmPml4.[vm])

// Next-level table under entry `ent` (allocated on demand); 0 = no memory.
let gtVmTable (vm: int) (ent: int) =
    let cur = ptrRead64 ent
    if (cur &&& 1) <> 0 then cur &&& ((1 <<< 48) - 4096)
    elif gtVmPtN.[vm] >= gtVmPtMax then 0
    else
    let h = bufAlloc 4096
    if h = 0 then 0
    else
    bufFill h 0 4096 0
    ptrWrite32 (bufAddr gtVmPts.[vm] + gtVmPtN.[vm] * 4) h
    gtVmPtN.[vm] <- gtVmPtN.[vm] + 1
    let pa = gpuDmaMap gtDev (bufAddr h)
    ptrWrite64 ent (pa ||| 3)
    pa

// Address of the PTE for `va` (tables allocated on demand), or 0.
let gtVmPte (vm: int) (va: int) =
    let l4 = bufAddr gtVmPml4.[vm]
    let pdp = gtVmTable vm (l4 + ((va >>> 39) &&& 511) * 8)
    if pdp = 0 then 0
    else
    let pd = gtVmTable vm (pdp + ((va >>> 30) &&& 511) * 8)
    if pd = 0 then 0
    else
    let pt = gtVmTable vm (pd + ((va >>> 21) &&& 511) * 8)
    if pt = 0 then 0 else pt + ((va >>> 12) &&& 511) * 8

// `phys` is a device address (boDmaAddr / gpuDmaMap).  An LMEM address
// (gpuAddrLm) gets the Gen12 PPGTT LM bit (11) instead (discrete parts).
let gtPteLm = 1 <<< 11
let gtVmMapPhys (vm: int) (va: int) (dphys: int) (pages: int) (cache: int) =
    let lm = if (int64 dphys &&& gpuAddrLm) <> 0L then gtPteLm else 0
    let phys = int (int64 dphys &&& (gpuAddrLm - 1L))
    let bits = (gtPteBits cache) ||| lm
    let mutable ok = 1
    let mutable i = 0
    while ok = 1 && i < pages do
        let pte = gtVmPte vm (va + i * 4096)
        if pte = 0 then ok <- 0
        else
            ptrWrite64 pte ((phys + i * 4096) ||| bits)
            i <- i + 1
    gtVmMapped.[vm] <- gtVmMapped.[vm] + i
    ok

let gtVmUnmapRange (vm: int) (va: int) (pages: int) =
    let mutable i = 0
    while i < pages do
        let pte = gtVmPte vm (va + i * 4096)
        if pte <> 0 then ptrWrite64 pte 0
        i <- i + 1
    gtVmMapped.[vm] <- gtVmMapped.[vm] - pages
    gtVmTlbDirty <- 1

// VA allocator: bump, 64 KiB aligned (frees are not reused yet: 48-bit space).
let gtVmAllocVa (vm: int) (bytes: int) =
    let va = gtVmVaNext.[vm]
    gtVmVaNext.[vm] <- va + ((bytes + 0xFFFF) &&& ~~~0xFFFF)
    va

let gtVmFree (vm: int) =
    if vm > 0 && vm < gtVmMax && gtVmUsed.[vm] = 1 then
        let mutable i = 0
        while i < gtVmPtN.[vm] do
            bufRelease (ptrRead32 (bufAddr gtVmPts.[vm] + i * 4))
            i <- i + 1
        bufRelease gtVmPts.[vm]
        bufRelease gtVmPml4.[vm]
        gtVmUsed.[vm] <- 0

// GEN12 TLB invalidation of every engine (intel_engine_init_tlb_invalidation:
// GFX / BLT are plain registers): write BIT(0), wait for it to clear.
let mutable gtTlbTimeouts = 0
let gtTlbInvalidate () =
    let mutable e = 0
    while e < gtEngCount do
        gtWr (gtEngTlbInvReg e) 1
        e <- e + 1
    e <- 0
    while e < gtEngCount do
        if gtWaitReg (gtEngTlbInvReg e) 1 0 4000 = 0 then gtTlbTimeouts <- gtTlbTimeouts + 1
        e <- e + 1
    gtVmTlbDirty <- 0

// ============================================================================
// Bring-up: GT reset, PAT, MOCS, RC6, interrupts (i915 order:
// intel_gt_init_hw -> setup_private_pat, intel_mocs_init, engines resume).
// ============================================================================
let gtFullReset () =
    gtWr regGdrst 1                                  // GEN11_GRDOM_FULL
    let ok = gtWaitReg regGdrst 1 0 500000
    gtResets <- gtResets + 1
    ok

let gtSetupPat () =
    gtWr (regPatIndex 0) 3                           // GEN8_PPAT_WB
    gtWr (regPatIndex 1) 1                           // WC
    gtWr (regPatIndex 2) 2                           // WT
    gtWr (regPatIndex 3) 0                           // UC
    gtWr (regPatIndex 4) 3
    gtWr (regPatIndex 5) 3
    gtWr (regPatIndex 6) 3
    gtWr (regPatIndex 7) 3

let gtSetupMocs () =
    let mutable i = 0
    while i < 64 do
        gtWr (regGlobalMocs i) gtMocsCtl.[i]
        i <- i + 1
    i <- 0
    while i < 32 do
        gtWr (regLncfMocs i) gtMocsL3cc.[i]
        i <- i + 1

// gen11_rc6_enable (execlists, no GuC RC): thresholds, coarse power gating,
// then RC_CONTROL is written on unpark (HW timers) / park (direct RC6).
let gtRc6Ctl = (1 <<< 31) ||| (1 <<< 18) ||| (1 <<< 27)   // HW_ENABLE | RC6_ENABLE | EI_MODE(1)
let gtRc6Enable () =
    gtWr 0xA09C ((54 <<< 16) ||| 85)                 // GEN6_RC6_WAKE_RATE_LIMIT
    gtWr 0xA0A0 150                                  // GEN10_MEDIA_WAKE_RATE_LIMIT
    gtWr 0xA0A8 125000                               // GEN6_RC_EVALUATION_INTERVAL
    gtWr 0xA0AC 25                                   // GEN6_RC_IDLE_HYSTERSIS
    let mutable k = 0
    while k < Array.length gtInfo.IdleBases do
        gtWr (gtInfo.IdleBases.[k] + 0x54) 10        // RING_MAX_IDLE per engine
        k <- k + 1
    gtWr 0xC3E4 10                                   // GUC_MAX_IDLE_COUNT
    gtWr 0xA0B0 0                                    // GEN6_RC_SLEEP
    gtWr 0xA0B8 50000                                // GEN6_RC6_THRESHOLD
    gtWr 0xA0C4 60                                   // GEN9_MEDIA_PG_IDLE_HYSTERESIS
    gtWr 0xA0C8 60                                   // GEN9_RENDER_PG_IDLE_HYSTERESIS
    // GEN9_PG_ENABLE: render | media | media sampler | VDN HCP/MFX for vcs0, vcs2
    gtWr 0xA210 (7 ||| (1 <<< 3) ||| (1 <<< 4) ||| (1 <<< 7) ||| (1 <<< 8))

// GT unpark: forcewake held while busy, RC6 HW timers on (intel_rc6_unpark).
let gtUnpark () =
    if gtParked = 1 then
        gtForcewake 1
        gtWr regRcControl gtRc6Ctl
        gtParked <- 0

// GT park (intel_rc6_park): direct RC6 entry, forcewake released.
let gtPark () =
    if gtParked = 0 then
        gtWr regRcControl (1 <<< 18)
        gtWr regRcState (4 <<< 16)
        gtForcewake 0
        gtParked <- 1

// gen11_gt_irq_reset + postinstall (execlists: user, ctx switch, semaphore,
// CS error).  The enables are only written once an ISR is installed
// (gtIrqArm); until then the GT is polled and the engine interrupts stay
// disabled so they cannot re-trigger the shared MSI.
let gtIrqBits = gtUserIrq ||| gtCtxSwitchIrq ||| gtSemaphoreIrq ||| gtCsErrorIrq
let gtIrqReset () =
    gtWr regRenderCopyIntrEnable 0
    gtWr regVcsVecsIntrEnable 0
    let all = (1 <<< 32) - 1
    gtWr regRcs0IntrMask all
    gtWr regBcsIntrMask all
    gtWr regVcs01IntrMask all
    gtWr regVcs23IntrMask all
    gtWr regVecs01IntrMask all

let mutable gtIrqOn = 0
let gtIrqArm () =
    let irqs = if gtGuc = 1 then gtUserIrq else gtIrqBits
    let dmask = (irqs <<< 16) ||| irqs
    let smask = irqs <<< 16
    let all = (1 <<< 32) - 1
    gtWr regRenderCopyIntrEnable dmask
    gtWr regVcsVecsIntrEnable dmask
    gtWr regRcs0IntrMask (all ^^^ smask)
    gtWr regBcsIntrMask (all ^^^ smask)
    gtWr regVcs01IntrMask (all ^^^ dmask)
    gtWr regVcs23IntrMask (all ^^^ dmask)
    gtWr regVecs01IntrMask (all ^^^ dmask)
    gtIrqOn <- 1

// ============================================================================
// Engines: status page (HWSP, GGTT), execlists mode (enable_execlists).
// CSB: 12 entries at HWSP dword 0x10, write pointer at HWSP dword 0x2F.
// ============================================================================
let gtCsbEntries = 12
let gtEngHwsp : int[] = Array.zeroCreate 2        // CPU address
let gtEngHwspGgtt : int[] = Array.zeroCreate 2
let gtEngCsbRead : int[] = Array.zeroCreate 2
let gtEngInflight : int[] = Array.zeroCreate 2    // ctx index + 1 on the engine (0 = idle)
let gtEngPending : int[] = Array.zeroCreate 2     // ctx index + 1 submitted, ack (promote) not seen
let gtEngRr : int[] = Array.zeroCreate 2          // round-robin cursor
let gtEngBusySince : int[] = Array.zeroCreate 2   // TSC of the last progress
let gtEngLastSeq : int[] = Array.zeroCreate 2     // breadcrumb seen at last progress
let gtEngResets : int[] = Array.zeroCreate 2
let gtEngLast : int[] = Array.zeroCreate 2        // ctx index + 1 that ran last (fault attribution)
let gtTmpH : int[] = Array.zeroCreate 1

let gtEngHwspDw (e: int) (i: int) = ptrRead32 (gtEngHwsp.[e] + i * 4)

let gtEnableExeclists (e: int) =
    gtEWr e rHwstam ((1 <<< 32) - 1)                        // HWSTAM: all masked
    gtEWr e rModeGen7 (gtMasked 8)                          // GEN11_GFX_DISABLE_LEGACY_MODE
    gtEWr e rMiMode (gtMaskedOff stopRing)
    gtEWr e rHwsPga gtEngHwspGgtt.[e]
    let _ = gtERd e rHwsPga                                 // posting read
    // enable_error_interrupt
    gtEWr e rEmr ((1 <<< 32) - 1)
    gtEWr e rEir ((1 <<< 32) - 1)
    let _ = gtERd e rEsr
    gtEWr e rEmr (((1 <<< 32) - 1) ^^^ 1)                  // ~I915_ERROR_INSTRUCTION

// reset_csb_pointers: read pointer = write pointer = last entry.
let gtResetCsb (e: int) =
    gtEngCsbRead.[e] <- gtCsbEntries - 1
    ptrWrite32 (gtEngHwsp.[e] + 0x2F * 4) (gtCsbEntries - 1)
    gtEngInflight.[e] <- 0
    gtEngPending.[e] <- 0

let gtEngInit (e: int) =
    let g = gtAllocGgtt 4096 gtTmpH
    if g = 0 then 0
    else
    gtEngHwspGgtt.[e] <- g
    gtEngHwsp.[e] <- bufAddr gtTmpH.[0]
    gtResetCsb e
    gtEnableExeclists e
    1

// ============================================================================
// Contexts: logical ring context image (gen12, intel_lrc.c).  Page 0 =
// PPHWSP, page 1 = register state written exactly like i915's set_offsets()
// with gen12_rcs_offsets / gen12_xcs_offsets (so a real GPU saves into the
// same slots), restore inhibited (no default state), plus the wa_bb page.
// ============================================================================
let gtCtxMax = 32
let gtCtxEng : int[] = Array.zeroCreate 32
let gtCtxUsed : int[] = Array.zeroCreate 32
let gtCtxLrcH : int[] = Array.zeroCreate 32
let gtCtxLrc : int[] = Array.zeroCreate 32       // CPU address of the image
let gtCtxLrcGgtt : int[] = Array.zeroCreate 32
let gtCtxLrcPages : int[] = Array.zeroCreate 32
let gtCtxRingH : int[] = Array.zeroCreate 32
let gtCtxRing : int[] = Array.zeroCreate 32
let gtCtxRingGgtt : int[] = Array.zeroCreate 32
let gtCtxTail : int[] = Array.zeroCreate 32      // bytes, CPU side
let gtCtxSubTail : int[] = Array.zeroCreate 32   // tail the hardware was last given
let gtCtxVm : int[] = Array.zeroCreate 32
let gtCtxTl : int[] = Array.zeroCreate 32
let gtCtxForce : int[] = Array.zeroCreate 32     // next ELSP needs FORCE_RESTORE
let gtCtxBanned : int[] = Array.zeroCreate 32
let gtCtxOwner : int[] = Array.zeroCreate 32     // client id (0 = kernel)
let gtRingBytes = 16384

// Breadcrumb page: one 64-byte slot per context (GGTT-mapped, shared).
let mutable gtBcPage = 0
let mutable gtBcGgtt = 0
let gtCtxBc (c: int) = gtBcPage + c * 64
let gtCtxBcGgtt (c: int) = gtBcGgtt + c * 64

// i915 encoding of the offset tables (NOP(x) = 0x80|x, LRI(n, POSTED) =
// 0x40|n, REG(x) = x>>2, REG16(x) = 0x80|(x>>9), (x>>2)&0x7f, END = 0).
let gtXcsOffsets = [| 0x81; 0x4D; 0x81; 0x11; 0x0D; 0x0C; 0x0E; 0x0F; 0x5A; 0x50; 0x44; 0x70; 0x71; 0x72; 0x60; 0x81; 0x2D; 0x85; 0x49; 0x81; 0x6A; 0x81; 0x23; 0x81; 0x22; 0x81; 0x21; 0x81; 0x20; 0x81; 0x1F; 0x81; 0x1E; 0x81; 0x1D; 0x81; 0x1C; 0x00 |]
let gtRcsOffsets = [| 0x81; 0x4D; 0x81; 0x11; 0x0D; 0x0C; 0x0E; 0x0F; 0x5A; 0x50; 0x44; 0x70; 0x71; 0x72; 0x60; 0x81; 0x2D; 0x85; 0x49; 0x81; 0x6A; 0x81; 0x23; 0x81; 0x22; 0x81; 0x21; 0x81; 0x20; 0x81; 0x1F; 0x81; 0x1E; 0x81; 0x1D; 0x81; 0x1C; 0x43; 0x6C; 0x82; 0x6A; 0x82; 0x6B; 0x86; 0x01; 0x32; 0x8D; 0x73; 0x82; 0x62; 0x82; 0x62; 0x82; 0x62; 0x82; 0x62; 0x82; 0x62; 0x82; 0x62; 0x0A; 0x27; 0x30; 0x5E; 0x5F; 0x81; 0x56; 0x5C; 0x54; 0x55; 0x56; 0x82; 0x07; 0x83; 0x00; 0x83; 0x01; 0x83; 0x02; 0x83; 0x03; 0x83; 0x04; 0x83; 0x05; 0x83; 0x06; 0x83; 0x07; 0x83; 0x08; 0x83; 0x09; 0x83; 0x0A; 0x83; 0x0B; 0x83; 0x0C; 0x83; 0x0D; 0x83; 0x0E; 0x83; 0x0F; 0x83; 0x10; 0x83; 0x11; 0x83; 0x12; 0x83; 0x13; 0x83; 0x14; 0x83; 0x15; 0x83; 0x16; 0x83; 0x17; 0x83; 0x18; 0x83; 0x19; 0x83; 0x1A; 0x83; 0x1B; 0x83; 0x1C; 0x83; 0x1D; 0x83; 0x1E; 0x83; 0x1F; 0x1A; 0x21; 0x81; 0x00 |]

let gtMiLri = 0x22 <<< 23
let gtLriPosted = 1 <<< 12
let gtLriCsMmio = 1 <<< 19

// set_offsets(regs, data, engine, close = inhibit)
let gtSetOffsets (regs: int) (data: int[]) (eBase: int) =
    let mutable r = 0
    let mutable i = 0
    while data.[i] <> 0 do
        let d = data.[i]
        if (d &&& 0x80) <> 0 then
            r <- r + (d &&& 0x7F)
            i <- i + 1
        else
            let count = d &&& 0x3F
            let posted = (d >>> 6) &&& 1
            ptrWrite32 (regs + r * 4) (gtMiLri ||| (2 * count - 1) ||| (if posted = 1 then gtLriPosted else 0) ||| gtLriCsMmio)
            r <- r + 1
            i <- i + 1
            let mutable k = 0
            while k < count do
                let mutable off = 0
                let mutable more = 1
                while more = 1 do
                    let v = data.[i]
                    i <- i + 1
                    off <- (off <<< 7) ||| (v &&& 0x7F)
                    more <- (v >>> 7) &&& 1
                ptrWrite32 (regs + r * 4) (eBase + (off <<< 2))
                r <- r + 2
                k <- k + 1
    ptrWrite32 (regs + r * 4) ((0x0A <<< 23) ||| 1)          // close: MI_BATCH_BUFFER_END | BIT(0)

// CTX_* slots (intel_lrc_reg.h): value dword index in the state page.
let ctxContextControl = 3
let ctxRingHead = 5
let ctxRingTail = 7
let ctxRingStart = 9
let ctxRingCtl = 11
let ctxBbState = 17
let ctxTimestamp = 35
let ctxPdp0Udw = 49
let ctxPdp0Ldw = 51
let ctxRcsMiMode = 0                     // located by scan (REG(0x09c))

let gtCtxRegs (c: int) = gtCtxLrc.[c] + 4096

// Value slot of register `off` (engine-relative) in the state page, or -1.
let gtCtxSlot (c: int) (off: int) =
    let regs = gtCtxRegs c
    let want = gtEngBase gtCtxEng.[c] + off
    let mutable i = 1
    let mutable found = -1
    while found < 0 && i < 1023 do
        if ptrRead32 (regs + i * 4) = want then found <- i + 1
        i <- i + 1
    found

let gtCtxInitRegs (c: int) =
    let e = gtCtxEng.[c]
    let regs = gtCtxRegs c
    memzero regs 4096
    gtSetOffsets regs (if gtEngClass e = 0 then gtRcsOffsets else gtXcsOffsets) (gtEngBase e)
    // init_common_regs (inhibit): INHIBIT_SYN_CTX_SWITCH on, RESTORE_INHIBIT on
    ptrWrite32 (regs + ctxContextControl * 4) (gtMasked 8 ||| gtMasked 1)
    ptrWrite32 (regs + ctxTimestamp * 4) 0
    ptrWrite32 (regs + ctxBbState * 4) 0
    // init_ppgtt_regs (4-level): PML4 in PDP0
    let pml4 = gtVmPml4Addr gtCtxVm.[c]
    ptrWrite32 (regs + ctxPdp0Udw * 4) (pml4 >>> 32)
    ptrWrite32 (regs + ctxPdp0Ldw * 4) (pml4 &&& gpuM32)
    // __reset_stop_ring (rcs: MI_MODE in the image)
    let mm = gtCtxSlot c rMiMode
    if mm > 0 then ptrWrite32 (regs + mm * 4) (stopRing <<< 16)
    // lrc_update_regs
    ptrWrite32 (regs + ctxRingStart * 4) gtCtxRingGgtt.[c]
    ptrWrite32 (regs + ctxRingHead * 4) 0
    ptrWrite32 (regs + ctxRingTail * 4) 0
    ptrWrite32 (regs + ctxRingCtl * 4) (((gtRingBytes - 4096) &&& 0x1FF000) ||| 1)
    gtCtxTail.[c] <- 0
    gtCtxSubTail.[c] <- 0
    gtCtxForce.[c] <- 1

// New context on engine `e` in address space `vm`; returns index or -1.
let gtCtxNew (e: int) (vm: int) (owner: int) =
    let mutable c = 0
    while c < gtCtxMax && gtCtxUsed.[c] = 1 do c <- c + 1
    if c >= gtCtxMax then -1
    else
    // context_size: rcs 14 pages (GEN11_LR_CONTEXT_RENDER_SIZE), xcs 2, +1 wa_bb page
    let pages = gtEngCtxPages e
    let lg = gtAllocGgtt (pages * 4096) gtTmpH
    if lg = 0 then -1
    else
    gtCtxLrcH.[c] <- gtTmpH.[0]
    gtCtxLrc.[c] <- bufAddr gtTmpH.[0]
    gtCtxLrcGgtt.[c] <- lg
    gtCtxLrcPages.[c] <- pages
    let rg = gtAllocGgtt gtRingBytes gtTmpH
    if rg = 0 then -1
    else
    gtCtxRingH.[c] <- gtTmpH.[0]
    gtCtxRing.[c] <- bufAddr gtTmpH.[0]
    gtCtxRingGgtt.[c] <- rg
    gtCtxEng.[c] <- e
    gtCtxVm.[c] <- vm
    gtCtxOwner.[c] <- owner
    gtCtxBanned.[c] <- 0
    gtCtxUsed.[c] <- 1
    gtCtxTl.[c] <- fenceTimelineNew gtDev (kptrOf (int64 (gtCtxBc c)))
    gtCtxInitRegs c
    c

// lrc_descriptor: LRCA | legacy 64-bit (4-level PPGTT) | valid | privilege,
// SW context id in 47:37 (never 0x7FF = idle).
let gtCtxDesc (c: int) =
    let force = if gtCtxForce.[c] = 1 then 4 else 0
    gtCtxLrcGgtt.[c] ||| (3 <<< 3) ||| 1 ||| (1 <<< 8) ||| force ||| ((c + 1) <<< 37)

// ============================================================================
// Ring emission
// ============================================================================
let gtEmit (c: int) (v: int) =
    ptrWrite32 (gtCtxRing.[c] + gtCtxTail.[c]) v
    gtCtxTail.[c] <- (gtCtxTail.[c] + 4) &&& (gtRingBytes - 1)

// Free ring space (bytes) using the HEAD the hardware saved in the image.
let gtRingSpace (c: int) =
    let head = ptrRead32 (gtCtxRegs c + ctxRingHead * 4) &&& (gtRingBytes - 4)
    let used = (gtCtxTail.[c] - head) &&& (gtRingBytes - 1)
    gtRingBytes - used - 64

let MI_NOOP = 0
let MI_USER_INTERRUPT = 0x02 <<< 23
let MI_ARB_CHECK = 0x05 <<< 23
let MI_BB_END = 0x0A <<< 23
let MI_STORE_DWORD_IMM_GGTT = (0x20 <<< 23) ||| (1 <<< 22) ||| 2
let MI_STORE_DWORD_IMM = (0x20 <<< 23) ||| 2
let MI_FLUSH_DW = 0x26 <<< 23
let MI_BB_START_PPGTT = (0x31 <<< 23) ||| (1 <<< 8) ||| 1
let PIPE_CONTROL6 = (3 <<< 29) ||| (3 <<< 27) ||| (2 <<< 24) ||| 4

// Breadcrumb: flush, post-sync store of the seqno to the context's GGTT slot,
// user interrupt (emit_fini_breadcrumb).
let gtEmitBreadcrumb (c: int) (seq: int) =
    if gtEngClass gtCtxEng.[c] = 0 then
        // PIPE_CONTROL: CS stall | RT flush | DC flush | tile cache flush |
        // post-sync write imm (14) to GGTT (24) | notify (8)
        gtEmit c PIPE_CONTROL6
        gtEmit c ((1 <<< 20) ||| (1 <<< 12) ||| (1 <<< 5) ||| (1 <<< 28) ||| (1 <<< 14) ||| (1 <<< 24))
        gtEmit c (gtCtxBcGgtt c)
        gtEmit c 0
        gtEmit c seq
        gtEmit c 0
    else
        // MI_FLUSH_DW | OP_STOREDW (14), address in GGTT (dw1 bit 2)
        gtEmit c (MI_FLUSH_DW ||| (1 <<< 14) ||| 2)
        gtEmit c (gtCtxBcGgtt c ||| 4)
        gtEmit c 0
        gtEmit c seq
    gtEmit c MI_USER_INTERRUPT
    gtEmit c MI_ARB_CHECK

let gtEmitPad (c: int) =
    if (gtCtxTail.[c] &&& 7) <> 0 then gtEmit c MI_NOOP

// ============================================================================
// Jobs: what the GPU holds until a fence signals.
// ============================================================================
let gtJobMax = 128
let gtJobBos = 32                                 // compositor batches name many BOs
let gtJobUsed : int[] = Array.zeroCreate 128
let gtJobCtx : int[] = Array.zeroCreate 128
let gtJobFence : int[] = Array.zeroCreate 128
let gtJobStart : int[] = Array.zeroCreate 128
let gtJobBoN : int[] = Array.zeroCreate 128
let gtJobBo : int[] = Array.zeroCreate 4096      // gtJobMax * gtJobBos
let gtJobKva : int[] = Array.zeroCreate 4096     // kernel-VM mapping to undo at retire (va), 0 = none
let gtJobKpages : int[] = Array.zeroCreate 4096
let gtJobErr : int[] = Array.zeroCreate 128
let mutable gtJobsLive = 0
let mutable gtJobErrors = 0

let gtJobNew (c: int) =
    let mutable j = 0
    while j < gtJobMax && gtJobUsed.[j] = 1 do j <- j + 1
    if j >= gtJobMax then -1
    else
    gtJobUsed.[j] <- 1
    gtJobCtx.[j] <- c
    gtJobFence.[j] <- 0
    gtJobBoN.[j] <- 0
    gtJobErr.[j] <- 0
    gtJobStart.[j] <- gtNow ()
    gtJobsLive <- gtJobsLive + 1
    j

// The job takes a reference on `bo` until it retires.
let gtJobHolds (j: int) (bo: int) =
    let mutable r = 0
    let mutable k = 0
    while k < gtJobBoN.[j] do
        if gtJobBo.[j * gtJobBos + k] = bo && gtJobKva.[j * gtJobBos + k] = 0 then r <- 1
        k <- k + 1
    r

let gtJobHold (j: int) (bo: int) (kva: int) (kpages: int) =
    let n = gtJobBoN.[j]
    if n < gtJobBos && (kva <> 0 || gtJobHolds j bo = 0) then
        boRetain bo
        gtJobBo.[j * gtJobBos + n] <- bo
        gtJobKva.[j * gtJobBos + n] <- kva
        gtJobKpages.[j * gtJobBos + n] <- kpages
        gtJobBoN.[j] <- n + 1

let gtJobOldest (c: int) =
    let mutable best = -1
    let mutable j = 0
    while j < gtJobMax do
        if gtJobUsed.[j] = 1 && gtJobCtx.[j] = c then
            if best < 0 then best <- j
            elif fenceSeqGe (fenceSeq gtJobFence.[best]) (fenceSeq gtJobFence.[j]) = 1 then best <- j
        j <- j + 1
    best

// ============================================================================
// Kernel VM: identity (VA = DMA address) mappings made on demand for jobs the
// GT proc builds itself (blits for the compositor, staging copies).
// ============================================================================
let mutable gtKvm = 0

let gtKmap (phys: int) (bytes: int) (cache: int) =
    let a = phys &&& ~~~4095
    let pages = ((phys + bytes + 4095) &&& ~~~4095) / 4096 - a / 4096
    let _ = gtVmMapPhys gtKvm (gpuDmaMap gtDev a) a pages cache
    pages

// ============================================================================
// Submission (execlists, one port per engine, lite restore on new tail)
// ============================================================================
let gtLog (msg: string) =
    if gtLogN < 400 then
        gtLogN <- gtLogN + 1
        putS "[GT] "
        putS msg

let gtElspWrite (e: int) (c: int) =
    let d = gtCtxDesc c
    gtCtxForce.[c] <- 0
    gtCtxSubTail.[c] <- gtCtxTail.[c]
    // the new tail goes in the image; lite restore samples it from there
    ptrWrite32 (gtCtxRegs c + ctxRingTail * 4) gtCtxTail.[c]
    cpuSfence ()
    gtEWr e rElsq (d &&& gpuM32)
    gtEWr e (rElsq + 4) (d >>> 32)
    gtEWr e (rElsq + 8) 0
    gtEWr e (rElsq + 12) 0
    gtEWr e rElCtrl 1                                       // EL_CTRL_LOAD
    gtEngPending.[e] <- c + 1
    gtSubmits <- gtSubmits + 1

let gtCtxHasWork (c: int) = if gtCtxUsed.[c] = 1 && gtCtxBanned.[c] = 0 && gtCtxTail.[c] <> gtCtxSubTail.[c] then 1 else 0

// Under GuC submission (gt_guc.fs) the GT proc's service pass (gtSvc)
// hands new work to the GuC; nothing to do here.
let gtEngKick (e: int) =
    if gtGuc = 1 then ()
    elif gtEngPending.[e] = 0 then
        let cur = gtEngInflight.[e] - 1
        if cur >= 0 then
            if gtCtxHasWork cur = 1 then gtElspWrite e cur        // lite restore
        else
            let mutable k = 0
            let mutable pick = -1
            while pick < 0 && k < gtCtxMax do
                let c = (gtEngRr.[e] + k) % gtCtxMax
                if gtCtxEng.[c] = e && gtCtxHasWork c = 1 then pick <- c
                k <- k + 1
            if pick >= 0 then
                gtEngRr.[e] <- pick + 1
                gtEngBusySince.[e] <- gtNow ()
                gtElspWrite e pick

// Process new CSB entries of engine e.
let gtCsbProcess (e: int) =
    let wp = (gtEngHwspDw e 0x2F) &&& 0xF
    let mutable guard = 0
    while gtEngCsbRead.[e] <> wp && guard < 16 do
        let i = (gtEngCsbRead.[e] + 1) % gtCsbEntries
        gtEngCsbRead.[e] <- i
        let lo = gtEngHwspDw e (0x10 + 2 * i)
        let toId = (lo >>> 15) &&& 0x7FF
        gtCsbEvents <- gtCsbEvents + 1
        if (lo &&& 1) <> 0 then
            // promotion of the submitted queue: ack
            gtEngPending.[e] <- 0
            gtEngInflight.[e] <- (if toId = 0x7FF then 0 else toId)
        elif toId = 0x7FF then gtEngInflight.[e] <- 0
        else gtEngInflight.[e] <- toId
        if toId <> 0x7FF then gtEngLast.[e] <- toId
        guard <- guard + 1

// ============================================================================
// Retire, faults, hangs, engine reset
// ============================================================================
let mutable gtHangUs = 200000            // no breadcrumb progress for this long = hang
let mutable gtFaultVa = 0
let mutable gtFaultEng = -1
let mutable gtFaultType = 0

let gtJobRelease (j: int) =
    let n = gtJobBoN.[j]
    let mutable k = 0
    while k < n do
        boRelease gtJobBo.[j * gtJobBos + k]
        k <- k + 1
    gtJobBoN.[j] <- 0
    gtJobUsed.[j] <- 0
    gtJobsLive <- gtJobsLive - 1
    gtRetired <- gtRetired + 1

let gtRetire () =
    let mutable j = 0
    while j < gtJobMax do
        if gtJobUsed.[j] = 1 && gpuFenceDone gtJobFence.[j] = 1 then
            if gpuFenceError gtJobFence.[j] = 1 then gtJobErrors <- gtJobErrors + 1
            gtJobRelease j
        j <- j + 1

// Ban a context: its unretired jobs (and any later submission) signal with an
// error; the timeline keeps counting (monotonic across resets).
let gtCtxBan (c: int) (why: string) =
    if gtCtxBanned.[c] = 0 then
        gtCtxBanned.[c] <- 1
        let j = gtJobOldest c
        let from = if j >= 0 then fenceSeq gtJobFence.[j] else (fenceTlLast gtCtxTl.[c] + 1) &&& 0xFFFFFF
        fenceTimelineBan gtCtxTl.[c] from
        putS "[GT] ctx "
        putd c
        putS " banned ("
        putS why
        putS "), fences from seqno "
        putd from
        putS " signalled with error\n"

// Engine reset (intel_reset.c gen8_engine_reset_prepare / gen11 GDRST /
// cancel), then execlists re-init.  The guilty context is banned; innocent
// queued contexts are resubmitted from their saved images.
let gtEngReset (e: int) (why: string) =
    let guilty = if gtEngInflight.[e] > 0 then gtEngInflight.[e] - 1 else gtEngPending.[e] - 1
    putS "[GT] "
    putS (gtEngName e)
    putS " reset: "
    putS why
    gtHex " ACTHD=" (gtERd e rActhd)
    gtHex " IPEHR=" (gtERd e rIpehr)
    gtHex " EIR=" (gtERd e rEir)
    nl ()
    gtEWr e rResetCtl (gtMasked 1)                           // RESET_CTL_REQUEST_RESET
    let ready = gtWaitReg (gtEngBase e + rResetCtl) 2 2 700
    gtWr regGdrst (gtEngResetBit e)
    let fin = gtWaitReg regGdrst (gtEngResetBit e) 0 500000
    gtEWr e rResetCtl (gtMaskedOff 1)
    gtResetCsb e
    gtEnableExeclists e
    gtEngResets.[e] <- gtEngResets.[e] + 1
    gtResets <- gtResets + 1
    if ready = 0 || fin = 0 then
        putS "[GT] reset handshake timeout ready="
        putd ready
        putS " done="
        putd fin
        nl ()
    if guilty >= 0 then gtCtxBan guilty why
    // innocent contexts that were queued: resubmit with a full restore
    let mutable c = 0
    while c < gtCtxMax do
        if gtCtxUsed.[c] = 1 && gtCtxEng.[c] = e then
            gtCtxForce.[c] <- 1
            if gtCtxBanned.[c] = 0 then gtCtxSubTail.[c] <- -1
        c <- c + 1
    gtEngBusySince.[e] <- gtNow ()

// GEN12_RING_FAULT_REG (gen8_check_faults): a PPGTT fault fails the job of
// the context that was running on the faulting engine.
let gtEngOfFaultId (id: int) =
    let mutable r = -1
    let mutable e = 0
    while e < gtEngCount do
        if ((gtEngClass e) <<< 3) ||| gtEngF e 1 = id then r <- e
        e <- e + 1
    r

// Under GuC: the context the engine is executing (EXECLIST_STATUS carries
// its descriptor, SW id = ctx + 1), else the oldest unretired job's context
// on that engine.
let gtFaultCtxGuc (e: int) =
    let id = ((gtERd e rExecStatusHi) >>> 5) &&& 0x7FF
    if id > 0 && id <= gtCtxMax then id - 1
    else
        let mutable best = -1
        let mutable bt = 0
        let mutable j = 0
        while j < gtJobMax do
            if gtJobUsed.[j] = 1 && gtCtxEng.[gtJobCtx.[j]] = e && (best < 0 || gtJobStart.[j] < bt) then
                best <- gtJobCtx.[j]
                bt <- gtJobStart.[j]
            j <- j + 1
        best

let gtCheckFaults () =
    let v = gtRd regRingFault
    if (v &&& 1) <> 0 then
        let d0 = gtRd regFaultData0
        let d1 = gtRd regFaultData1
        gtFaultVa <- (d0 <<< 12) ||| ((d1 &&& 0xF) <<< 44)
        gtFaultType <- (v >>> 1) &&& 3
        let e = gtEngOfFaultId ((v >>> 12) &&& 0x1F)
        gtFaultEng <- e
        gtFaults <- gtFaults + 1
        gtWr regRingFault (v &&& ~~~1)
        putS "[GT] page fault: engine="
        putS (if e >= 0 then gtEngName e else "?")
        gtHex " va=" gtFaultVa
        putS " type="
        putd gtFaultType
        if (d1 &&& 16) <> 0 then putS " (GGTT)"
        nl ()
        if e >= 0 && gtGuc = 1 then
            let c = gtFaultCtxGuc e
            if c >= 0 then gtCtxBan c "page fault"
        elif e >= 0 then
            let c = if gtEngInflight.[e] > 0 then gtEngInflight.[e] - 1 else gtEngLast.[e] - 1
            if c >= 0 then
                gtCtxBan c "page fault"
                // still executing past the bad access: stop it
                if gtEngInflight.[e] - 1 = c then gtEngReset e "faulting context"

// Hangcheck: an engine with a context that has unretired work and whose
// breadcrumb has not moved for gtHangUs.
let gtHangCheck (e: int) =
    let c = gtEngInflight.[e] - 1
    if c >= 0 then
        let seq = fenceTlCurrent gtCtxTl.[c]
        if seq <> gtEngLastSeq.[e] then
            gtEngLastSeq.[e] <- seq
            gtEngBusySince.[e] <- gtNow ()
        elif gtJobOldest c >= 0 && gtNow () - gtEngBusySince.[e] > gtUs gtHangUs then
            gtEngReset e "hang (no progress)"
    else
        gtEngBusySince.[e] <- gtNow ()
        // CS error (invalid instruction) halts the engine: RING_EIR
        ()

let gtCheckEir (e: int) =
    let eir = gtERd e rEir
    if eir <> 0 && gtEngInflight.[e] > 0 then gtEngReset e "CS error"

let gtAnyBusy () =
    if gtGuc = 1 then (if gtJobsLive > 0 then 1 else 0)
    elif gtJobsLive > 0 || gtEngInflight.[0] > 0 || gtEngInflight.[1] > 0 || gtEngPending.[0] > 0 || gtEngPending.[1] > 0 then 1 else 0

// One service pass: CSBs, faults (before retire, so a faulting job is failed),
// retire, hangcheck, new submissions, park when idle.
let gtServiceEl () =
    let mutable e = 0
    while e < gtEngCount do
        gtCsbProcess e
        e <- e + 1
    // registers only while unparked (forcewake held)
    if gtParked = 0 then
        gtCheckFaults ()
        e <- 0
        while e < gtEngCount do
            gtCheckEir e
            e <- e + 1
    gtRetire ()
    gpuBoReap ()
    e <- 0
    while e < gtEngCount do
        gtHangCheck e
        gtEngKick e
        e <- e + 1

// Under GuC: faults and retire here; G2H, hangcheck and new submissions in
// gt_guc.fs gucService (gtSvc).  The GuC owns ELSP/CSB and engine resets.
let gtServiceGuc () =
    if gtParked = 0 then gtCheckFaults ()
    gtRetire ()
    gpuBoReap ()

let gtService () =
    if gtUp = 1 then
        if gtGuc = 1 then gtServiceGuc () else gtServiceEl ()
        if gtAnyBusy () = 0 then gtPark ()

// ============================================================================
// Job submission (GT proc side)
// ============================================================================
// Finish a job: breadcrumb, pad, give the context to the scheduler.
let gtJobClose (j: int) (c: int) =
    let f = fenceNext gtCtxTl.[c]
    gtJobFence.[j] <- f
    gtEmitBreadcrumb c (fenceSeq f)
    gtEmitPad c
    gtUnpark ()
    gtEngKick gtCtxEng.[c]
    f

// A job on a banned context completes at once with an error fence.
let gtBannedFence (c: int) =
    let f = fenceNext gtCtxTl.[c]
    fenceTimelineBan gtCtxTl.[c] (fenceSeq f)
    f

// Run a batch buffer (in the context's PPGTT at `va`) holding `bos`.
let gtSubmitBatch (c: int) (va: int) (bos: int[]) (nbos: int) =
    gtUnpark ()
    if gtCtxBanned.[c] = 1 then gtBannedFence c
    elif gtRingSpace c < 256 then -1
    else
    let j = gtJobNew c
    if j < 0 then -1
    else
    let mutable k = 0
    while k < nbos do
        gtJobHold j bos.[k] 0 0
        k <- k + 1
    gtEmit c MI_ARB_CHECK
    gtEmit c MI_BB_START_PPGTT
    gtEmit c (va &&& gpuM32)
    gtEmit c (va >>> 32)
    gtJobClose j c

// Blitter commands straight into a kernel ring (addresses in the kernel VM).
// XY_FAST_COLOR_BLT (gen120.xml): 32 bpp, linear, MOCS index << 1 in 27:21.
let gtEmitFastColor (c: int) (dst: int) (pitch: int) (x: int) (y: int) (w: int) (h: int) (argb: int) (mocs: int) =
    gtEmit c ((2 <<< 29) ||| (0x44 <<< 22) ||| (2 <<< 19) ||| 9)
    gtEmit c ((pitch - 1) ||| ((mocs <<< 1) <<< 21))
    gtEmit c ((y <<< 16) ||| x)
    gtEmit c (((y + h) <<< 16) ||| (x + w))
    gtEmit c (dst &&& gpuM32)
    gtEmit c (dst >>> 32)
    gtEmit c 0
    gtEmit c (argb &&& gpuM32)
    gtEmit c 0
    gtEmit c 0
    gtEmit c 0

// XY_FAST_COPY_BLT (i915 GEN9_XY_FAST_COPY_BLT_CMD): 32 bpp, linear.
let gtEmitFastCopy (c: int) (src: int) (spitch: int) (sx: int) (sy: int)
                   (dst: int) (dpitch: int) (dx: int) (dy: int) (w: int) (h: int) =
    gtEmit c ((2 <<< 29) ||| (0x42 <<< 22) ||| 8)
    gtEmit c ((3 <<< 24) ||| dpitch)
    gtEmit c ((dy <<< 16) ||| dx)
    gtEmit c (((dy + h) <<< 16) ||| (dx + w))
    gtEmit c (dst &&& gpuM32)
    gtEmit c (dst >>> 32)
    gtEmit c ((sy <<< 16) ||| sx)
    gtEmit c spitch
    gtEmit c (src &&& gpuM32)
    gtEmit c (src >>> 32)

let mutable gtKbcs = -1          // kernel blitter context

// Fill a rectangle of a 32 bpp linear surface at DMA address `dst` (the
// surface is `bytes` long).  `bo` (optional, 0 = none) is held until done.
let gtBlitFill (dst: int) (bytes: int) (pitch: int) (x: int) (y: int) (w: int) (h: int) (argb: int) (cache: int) (bo: int) =
    let c = gtKbcs
    gtUnpark ()
    if c < 0 || gtRingSpace c < 256 then -1
    else
    let j = gtJobNew c
    if j < 0 then -1
    else
    if bo <> 0 then gtJobHold j bo 0 0
    let _ = gtKmap dst bytes cache
    if gtVmTlbDirty = 1 then gtTlbInvalidate ()
    gtEmit c MI_ARB_CHECK
    gtEmitFastColor c dst pitch x y w h argb (if cache = BO_CACHE_UC then gtMocsUc else gtMocsWb)
    gtJobClose j c

let gtBlitCopy (src: int) (sbytes: int) (spitch: int) (sx: int) (sy: int)
               (dst: int) (dbytes: int) (dpitch: int) (dx: int) (dy: int) (w: int) (h: int) (sbo: int) (dbo: int) =
    let c = gtKbcs
    gtUnpark ()
    if c < 0 || gtRingSpace c < 256 then -1
    else
    let j = gtJobNew c
    if j < 0 then -1
    else
    if sbo <> 0 then gtJobHold j sbo 0 0
    if dbo <> 0 then gtJobHold j dbo 0 0
    let _ = gtKmap src sbytes BO_CACHE_WB
    let _ = gtKmap dst dbytes BO_CACHE_WB
    if gtVmTlbDirty = 1 then gtTlbInvalidate ()
    gtEmit c MI_ARB_CHECK
    gtEmitFastCopy c src spitch sx sy dst dpitch dx dy w h
    gtJobClose j c

// Copy-engine hooks of the generic BO layer (gpu_bo.fs) for every device whose
// copies the Intel GT blitter does (the iGPU itself and the test LMEM
// carve-out): linear byte ranges as 1024-pixel-wide 32 bpp surfaces.
let gtLinH (bytes: int) = (bytes + 4095) / 4096
let gtDevCopy (d: int) (src: int) (dst: int) (bytes: int) =
    if (gdCopyKind d) <> 1 || (bytes &&& 4095) <> 0 then -1
    else gtBlitCopy src bytes 4096 0 0 dst bytes 4096 0 0 1024 (gtLinH bytes) 0 0
let gtDevClear (d: int) (dst: int) (bytes: int) (v: int) =
    if (gdCopyKind d) <> 1 || (bytes &&& 4095) <> 0 then -1
    else gtBlitFill dst bytes 4096 0 0 1024 (gtLinH bytes) v BO_CACHE_WB 0

// ============================================================================
// GT interrupt (i915 gen11_gt_irq_handler), emitted into J's MSI stub through
// intelIsrEmitExtra.  Runs with master off, rax/rcx/rdx saved, rcx = BAR0:
//   dw = GT_INTR_DW0; for each set bit: IIR_SELECTOR0 = bit, poll
//   INTR_IDENTITY0 valid (bit 31, bounded), write it back (W1C); then
//   GT_INTR_DW0 = dw (W1C).  Then the WaitFlag protocol on gtIrqFlagPage:
//   [+0] = 1, count at [+8], waiter state at [+4]: SLEEPING(3) -> READY(1)
//   with lock cmpxchg (as net.fs).  No proc code runs in the ISR.
let mutable gtIrqFlagPage = 0
let gtEmitIsrGt () =
    intelEBytes [| 0x53; 0x56; 0x57 |]                     // push rbx, rsi, rdi
    intelEBytes [| 0x8B; 0xB9 |]                           // mov edi, [rcx+DW0]
    intelEN 0x190018 4
    intelEBytes [| 0x89; 0xF8; 0x85; 0xC0 |]               // mov eax, edi; test eax, eax
    intelEBytes [| 0x0F; 0x84 |]                           // jz done (rel32 = 94)
    intelEN 94 4
    // loop:
    intelEBytes [| 0x89; 0xC2; 0xF7; 0xDA; 0x21; 0xC2 |]   // edx = eax & -eax
    intelEBytes [| 0x89; 0x91 |]                           // mov [rcx+SELECTOR0], edx
    intelEN 0x190070 4
    intelEBytes [| 0xBB |]                                 // mov ebx, 2000
    intelEN 2000 4
    // spin:
    intelEBytes [| 0x8B; 0xB1 |]                           // mov esi, [rcx+IDENTITY0]
    intelEN 0x190060 4
    intelEBytes [| 0x85; 0xF6; 0x78; 0x06 |]               // test esi, esi; js got
    intelEBytes [| 0xF3; 0x90; 0xFF; 0xCB; 0x75; 0xF0 |]   // pause; dec ebx; jnz spin
    // got:
    intelEBytes [| 0x85; 0xF6; 0x79; 0x06 |]               // test esi, esi; jns skip
    intelEBytes [| 0x89; 0xB1 |]                           // mov [rcx+IDENTITY0], esi
    intelEN 0x190060 4
    // skip:
    intelEBytes [| 0x31; 0xD0; 0x75; 0xD1 |]               // xor eax, edx; jnz loop
    intelEBytes [| 0x89; 0xB9 |]                           // mov [rcx+DW0], edi (W1C)
    intelEN 0x190018 4
    intelEBytes [| 0x48; 0xBA |]                           // movabs rdx, flag page
    intelEN gtIrqFlagPage 8
    intelEBytes [| 0xC7; 0x02; 0x01; 0x00; 0x00; 0x00 |]   // mov dword [rdx], 1
    intelEBytes [| 0xF0; 0xFF; 0x42; 0x08 |]               // lock inc dword [rdx+8]
    intelEBytes [| 0x8B; 0x72; 0x04; 0x85; 0xF6; 0x74; 0x0E |]  // mov esi,[rdx+4]; test; jz done
    intelEBytes [| 0xB8; 0x03; 0x00; 0x00; 0x00 |]         // mov eax, 3 (SLEEPING)
    intelEBytes [| 0xBB; 0x01; 0x00; 0x00; 0x00 |]         // mov ebx, 1 (READY)
    intelEBytes [| 0xF0; 0x0F; 0xB1; 0x1E |]               // lock cmpxchg [rsi], ebx
    // done:
    intelEBytes [| 0x5F; 0x5E; 0x5B |]                     // pop rdi, rsi, rbx

// ============================================================================
// Bring-up entry (run once, from the GT proc)
// ============================================================================
let gtLogInit () =
    putS "[GT] init: "
    putS gtInfo.Name
    putS (if gtGuc = 1 then " GuC" else " execlists")
    putS ", GGTT window "
    putx gtGgttBase
    putS "+256MiB fw_timeouts="
    putd gtFwTimeouts
    putS " rc6=on pat=tgl mocs=gen12(64/32)"
    nl ()

// Workarounds from the platform record: (reg, value, mask) triples; a mask
// with bits above 15 marks a masked register (written as mask<<16 | value).
let gtApplyWa () =
    let w = gtInfo.Wa
    let mutable k = 0
    while k + 2 < Array.length w do
        let reg = w.[k]
        let v = w.[k + 1]
        let m = w.[k + 2]
        if m > 0xFFFF then gtWr reg ((m &&& 0xFFFF0000) ||| (v &&& 0xFFFF))
        else gtWr reg (((gtRd reg) &&& (gpuM32 ^^^ m)) ||| (v &&& m))
        k <- k + 3

let gtInitHw () =
    gtForcewake 1
    gtParked <- 0
    let rok = gtFullReset ()
    gtIrqReset ()
    gtSetupPat ()
    gtSetupMocs ()
    gtApplyWa ()
    gtRc6Enable ()
    gtGgttInit ()
    let bc = gtAllocGgtt 4096 gtTmpH
    gtBcPage <- bufAddr gtTmpH.[0]
    gtBcGgtt <- bc
    let ok0 = gtEngInit GT_RCS
    let ok1 = gtEngInit GT_BCS
    gtKvm <- gtVmNew ()
    if rok = 0 || ok0 = 0 || ok1 = 0 || bc = 0 || gtKvm = 0 then
        putS "[GT] init FAILED (reset="
        putd rok
        putS ")\n"
    else
    gtKbcs <- gtCtxNew GT_BCS gtKvm 0
    gtUp <- 1
    gtLogInit ()
    gtPark ()

let gtInit () =
    if gtUp = 0 && intelBar0 <> 0 then
        gpuBoInit ()
        let did = pciRead16 gpuPciBus gpuPciDev gpuPciFunc 2
        if gtInfoSelect did = 0 then
            putS "[GT] init FAILED: no GT record for device "
            putx did
            nl ()
        elif gtInfo.GucOnly = 1 then
            putS "[GT] init FAILED: "
            putS gtInfo.Name
            putS " needs GuC submission (not implemented yet)\n"
        else
            gtGuc <- 0
            gtInitHw ()
