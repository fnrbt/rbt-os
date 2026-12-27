[<AutoOpen>]
module GtIntel

// ============================================================================
// Intel GT (render / copy / video engines) driver, Gen12 Xe-LP (TGL/ADL), track J3.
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
// indices are the GT_EXEC ABI, not hardware classes or IRQ indices.
let GT_RCS = 0
let GT_BCS = 1
let GT_VCS = 2
let gtEngMax = 3
let gtEngRow = 8
let gtEngsGen12 : int[] =
    [| 0; 0; 0x2000;    2; 0xCED8; 16; 0;  0     // rcs0
       3; 0; 0x22000;   4; 0xCEE4;  4; 0; 15     // bcs0
       1; 0; 0x1C0000; 32; 0xCEDC;  4; 1;  0 |] // vcs0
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
                   Engines = gtEngsGen12; NEngines = 3; Guc = 0; GucOnly = 0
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

let private gtInfoIndex (did: int) =
    let mutable k = 0
    while k < gtInfos.Length && gtInfoHas gtInfos.[k] did = 0 do k <- k + 1
    k

let gtSupportsSurfaceCommands did =
    let i = gtInfoIndex did
    i < gtInfos.Length && gtInfos.[i].NEngines > GT_BCS && gtInfos.[i].GucOnly = 0

let gtWantsGuCFirmware did =
    let i = gtInfoIndex did
    i < gtInfos.Length && gtInfos.[i].Guc = 1

// Select the record for a PCI device id; 0 = unknown / not drivable.
let gtInfoSelect (did: int) =
    let found = gtInfoIndex did
    if found = gtInfos.Length then 0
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
let regMediaDisable = 0x9140           // GEN11_GT_VEBOX_VDBOX_DISABLE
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

let gtVcsAvailable () = if gtUp = 1 && gtEngCount > GT_VCS then 1 else 0

let gtRd (off: int) = intelRd (off * 1<regoff>)
let gtWr (off: int) (v: int) = intelWr (off * 1<regoff>) v
let gtERd (e: int) (off: int) = intelRd ((gtEngBase e + off) * 1<regoff>)
let gtEWr (e: int) (off: int) (v: int) = intelWr ((gtEngBase e + off) * 1<regoff>) v
let gtMasked (bits: int) = (bits <<< 16) ||| bits
let gtMaskedOff (bits: int) = bits <<< 16

let gtHex (label: string) (v: int) =
    putS label
    putx v

let gtNow () = nowUs ()
let gtUs (us: int) = int64 us * 1L<us>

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
        else
            let elapsed = gtNow () - t0
            if elapsed >= lim then go <- 0
            elif elapsed < 50L<us> then cpuPause ()
            else delayUs (int (min 250L<us> (lim - elapsed)))
    ok

// ============================================================================
// Forcewake (intel_uncore.c fw_domains_get_with_fallback): masked write of
// FORCEWAKE_KERNEL to each domain's request register, wait for its ack.
// ============================================================================
let gtFwReq = [| 0xA188; 0xA278; 0xA540; 0xA548; 0xA560 |]   // GT, render, vdbox0, vdbox2, vebox0
let gtFwAck = [| 0x130044; 0x0D84; 0x0D50; 0x0D58; 0x0D70 |]
let gtFwDisable = [| 0; 0; 1; 1 <<< 2; 1 <<< 16 |]
let mutable gtMediaDisable = -1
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
        while i < Array.length gtFwReq do
            if (gtMediaDisable &&& gtFwDisable.[i]) = 0 then gtFwDomain i on
            // The fuse register itself needs GT forcewake. Gen12.0 bits are
            // set for disabled engines, which cannot acknowledge forcewake.
            if i = 0 && gtMediaDisable = -1 then gtMediaDisable <- gtRd regMediaDisable
            i <- i + 1
        gtFwHeld <- on

// ============================================================================
// GGTT window for GT objects: the display driver's top reserve.
// 4 KiB first-fit bitmap; addresses in GT registers are 32-bit GGTT offsets.
// ============================================================================
let gtGgttPages = int (intelGgttTopReserve / 4096L<bytes>)
let mutable gtGgttBase = 0
let mutable gtGgttBitmap = kptrNull // 1 bit per page (bytes)
let mutable gtGgttUsed = 0

let gtGgttBit (p: int) = (kRd8 gtGgttBitmap ((p >>> 3) * 1<bytes>) >>> (p &&& 7)) &&& 1
let gtGgttSetBit (p: int) (v: int) =
    let off = (p >>> 3) * 1<bytes>
    let b = kRd8 gtGgttBitmap off
    let m = 1 <<< (p &&& 7)
    kWr8 gtGgttBitmap off (if v = 1 then b ||| m else b &&& ~~~m)

let gtGgttInit () =
    gtGgttBase <- int (intelGgttLimit ())
    let h = bufAlloc (gtGgttPages / 8)
    if h <> 0 then
        gtGgttBitmap <- bufAddrPtr h
        kZero gtGgttBitmap ((gtGgttPages / 8) * 1<bytes>)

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
let gtGgttMapPhys (phys: DmaAddr) (pages: int) =
    let gfx = gtGgttFind pages
    if gfx <> 0 then
        gtGgttMark gfx pages 1
        gtGgttUsed <- gtGgttUsed + pages
        intelGgttMap gfx phys pages
        intelGgttFlush ()
    gfx

let gtGgttUnmap (gfx: int) (pages: int) =
    let mutable i = 0
    while i < pages do
        intelPteWr (gfx + i * 4096) 0L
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
    let g = gtGgttMapPhys (gpuDmaMap gtDev (bufAddrPtr h)) (bufCap h / 4096)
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
let gtVmVaNext : GpuVa[] = Array.zeroCreate 16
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
    if pml4 = 0 then 0
    else
    let pts = bufAlloc (gtVmPtMax * 4)
    if pts = 0 then
        bufRelease pml4
        0
    else
    bufFill pml4 0 4096 0
    gtVmPml4.[vm] <- pml4
    gtVmPts.[vm] <- pts
    gtVmPtN.[vm] <- 0
    gtVmVaNext.[vm] <- gpuVaOf 4294967296L  // client VAs start at 4 GiB
    gtVmMapped.[vm] <- 0
    gtVmUsed.[vm] <- 1
    vm

let gtVmPml4Addr (vm: int) = dmaOfKva (bufAddrPtr gtVmPml4.[vm])

// Next-level table under entry `ent` (allocated on demand); null = no memory.
let gtVmTable (vm: int) (ent: KPtr) =
    let cur = kRd64 ent 0<bytes>
    if (cur &&& 1L) <> 0L then kvaOfPaddr (paddrOf (cur &&& 281474976706560L))
    elif gtVmPtN.[vm] >= gtVmPtMax then kptrNull
    else
    let h = bufAlloc 4096
    if h = 0 then kptrNull
    else
    bufFill h 0 4096 0
    kWr32 (bufAddrPtr gtVmPts.[vm]) ((gtVmPtN.[vm] * 4) * 1<bytes>) h
    gtVmPtN.[vm] <- gtVmPtN.[vm] + 1
    let table = bufAddrPtr h
    kWr64 ent 0<bytes> (dmaRaw (dmaOfKva table) ||| 3L)
    table

// Address of the PTE for `va` (tables allocated on demand), or null.
let gtVmPte (vm: int) (va: GpuVa) =
    let a = int64 va
    let l4 = bufAddrPtr gtVmPml4.[vm]
    let pdp = gtVmTable vm (kAdd l4 (int ((a >>> 39) &&& 511L) * 8<bytes>))
    if kIsNull pdp then kptrNull
    else
    let pd = gtVmTable vm (kAdd pdp (int ((a >>> 30) &&& 511L) * 8<bytes>))
    if kIsNull pd then kptrNull
    else
    let pt = gtVmTable vm (kAdd pd (int ((a >>> 21) &&& 511L) * 8<bytes>))
    if kIsNull pt then kptrNull else kAdd pt (int ((a >>> 12) &&& 511L) * 8<bytes>)

// `phys` is a device address (boDmaAddr / gpuDmaMap).  An LMEM address
// (gpuAddrLm) gets the Gen12 PPGTT LM bit (11) instead (discrete parts).
let gtPteLm = 1 <<< 11
let private gtVmMapPages (vm: int) (va: GpuVa) (dphys: DmaAddr) (pages: int) (cache: int) (readOnly: bool) =
    let raw = dmaRaw dphys
    let lm = if (raw &&& gpuAddrLm) <> 0L then gtPteLm else 0
    let phys = raw &&& (gpuAddrLm - 1L)
    let bits = int64 ((gtPteBits cache) ||| lm) &&& (if readOnly then ~~~2L else -1L)
    let mutable ok = 1
    let mutable i = 0
    while ok = 1 && i < pages do
        let pte = gtVmPte vm (gpuVaAdd va ((i * 4096) * 1<bytes>))
        if kIsNull pte then ok <- 0
        else
            kWr64 pte 0<bytes> ((phys + int64 i * 4096L) ||| bits)
            i <- i + 1
    gtVmMapped.[vm] <- gtVmMapped.[vm] + i
    ok

let gtVmMapPhys vm va phys pages cache = gtVmMapPages vm va phys pages cache false
let gtVmMapReadOnly vm va phys pages = gtVmMapPages vm va phys pages BO_CACHE_WB true

let gtVmClearRange (vm: int) (va: GpuVa) (pages: int) =
    let mutable i = 0
    while i < pages do
        let pte = gtVmPte vm (gpuVaAdd va ((i * 4096) * 1<bytes>))
        if not (kIsNull pte) then kWr64 pte 0<bytes> 0L
        i <- i + 1
    gtVmMapped.[vm] <- gtVmMapped.[vm] - pages

let gtVmUnmapRange vm va pages =
    gtVmClearRange vm va pages
    gtVmTlbDirty <- 1

// VA allocator: bump, 64 KiB aligned (frees are not reused yet: 48-bit space).
let gtVmAllocVa (vm: int) (bytes: int) =
    let va = gtVmVaNext.[vm]
    gtVmVaNext.[vm] <- gpuVaAdd va (((bytes + 0xFFFF) &&& ~~~0xFFFF) * 1<bytes>)
    va

let gtVmFree (vm: int) =
    if vm > 0 && vm < gtVmMax && gtVmUsed.[vm] = 1 then
        let mutable i = 0
        while i < gtVmPtN.[vm] do
            bufRelease (kRd32 (bufAddrPtr gtVmPts.[vm]) ((i * 4) * 1<bytes>))
            i <- i + 1
        bufRelease gtVmPts.[vm]
        bufRelease gtVmPml4.[vm]
        gtVmUsed.[vm] <- 0

// GEN12 TLB invalidation (intel_engine_init_tlb_invalidation): GFX/BLT
// registers are plain; the VD register uses masked instance bits.
let mutable gtTlbTimeouts = 0
let gtEngTlbBit (e: int) = 1 <<< gtEngF e 1

// A surface VM is only ever used on one engine. Do not invalidate the
// translations of unrelated workloads to publish that VM's PTEs.
let gtInvalidateEngineTlb (e: int) =
    let bit = gtEngTlbBit e
    dmaWmb ()
    gtWr (gtEngTlbInvReg e) (if gtEngClass e = 1 then gtMasked bit else bit)
    let ok = gtWaitReg (gtEngTlbInvReg e) bit 0 4000
    if ok = 0 then gtTlbTimeouts <- gtTlbTimeouts + 1
    ok = 1

let gtTlbInvalidate () =
    let mutable e = 0
    while e < gtEngCount do
        let bit = gtEngTlbBit e
        gtWr (gtEngTlbInvReg e) (if gtEngClass e = 1 then gtMasked bit else bit)
        e <- e + 1
    e <- 0
    while e < gtEngCount do
        if gtWaitReg (gtEngTlbInvReg e) (gtEngTlbBit e) 0 4000 = 0 then gtTlbTimeouts <- gtTlbTimeouts + 1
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
    gpuFenceChanged ()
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
        // IdleBases and forcewake domains both enumerate GT/RC, VD0/2, VE0.
        if (gtMediaDisable &&& gtFwDisable.[k]) = 0 then
            gtWr (gtInfo.IdleBases.[k] + 0x54) 10    // RING_MAX_IDLE per engine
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
// (gtIrqArm); until then engine interrupts stay disabled so they cannot
// re-trigger the shared MSI.
let gtIrqBits = gtUserIrq ||| gtCtxSwitchIrq ||| gtSemaphoreIrq ||| gtCsErrorIrq
let gtIrqReset () =
    gtWr regRenderCopyIntrEnable 0
    gtWr regVcsVecsIntrEnable 0
    gtWr regRcs0IntrMask ones32
    gtWr regBcsIntrMask ones32
    gtWr regVcs01IntrMask ones32
    gtWr regVcs23IntrMask ones32
    gtWr regVecs01IntrMask ones32

let mutable gtIrqOn = 0
let gtIrqArm () =
    let irqs = if gtGuc = 1 then gtUserIrq else gtIrqBits
    let dmask = (irqs <<< 16) ||| irqs
    let smask = irqs <<< 16
    gtWr regRenderCopyIntrEnable dmask
    gtWr regRcs0IntrMask (~~~smask)
    gtWr regBcsIntrMask (~~~smask)
    if gtVcsAvailable () = 1 then
        gtWr regVcsVecsIntrEnable smask                  // VCS class enable
        gtWr regVcs01IntrMask (~~~smask)                 // VCS0 in the upper half
    gtIrqOn <- 1

// ============================================================================
// Engines: status page (HWSP, GGTT), execlists mode (enable_execlists).
// CSB: 12 entries at HWSP dword 0x10, write pointer at HWSP dword 0x2F.
// ============================================================================
let gtCsbEntries = 12
let gtEngHwsp : KPtr[] = Array.zeroCreate gtEngMax
let gtEngHwspGgtt : int[] = Array.zeroCreate gtEngMax
let gtEngCsbRead : int[] = Array.zeroCreate gtEngMax
let gtEngInflight : int[] = Array.zeroCreate gtEngMax // ctx index + 1 on the engine (0 = idle)
let gtEngPending : int[] = Array.zeroCreate gtEngMax  // ctx index + 1 submitted, ack (promote) not seen
let gtEngRr : int[] = Array.zeroCreate gtEngMax      // round-robin cursor
let gtEngBusySince : int64<us>[] = Array.zeroCreate gtEngMax
let gtEngLastSeq : int[] = Array.zeroCreate gtEngMax
let gtEngResets : int[] = Array.zeroCreate gtEngMax
let gtEngQuarantined : int[] = Array.zeroCreate gtEngMax  // reset did not prove DMA stopped
let gtEngLast : int[] = Array.zeroCreate gtEngMax     // ctx index + 1 that ran last (fault attribution)
let gtTmpH : int[] = Array.zeroCreate 1

let gtCsbOff (i: int) = (64 + 8 * i) * 1<bytes>
let gtCsbWriteOff = 188<bytes>

let gtEnableExeclists (e: int) =
    gtEWr e rHwstam gpuM32                                  // HWSTAM: all masked
    gtEWr e rModeGen7 (gtMasked 8)                          // GEN11_GFX_DISABLE_LEGACY_MODE
    gtEWr e rMiMode (gtMaskedOff stopRing)
    gtEWr e rHwsPga gtEngHwspGgtt.[e]
    let _ = gtERd e rHwsPga                                 // posting read
    // enable_error_interrupt
    gtEWr e rEmr gpuM32
    gtEWr e rEir gpuM32
    let _ = gtERd e rEsr
    gtEWr e rEmr (gpuM32 ^^^ 1)                             // ~I915_ERROR_INSTRUCTION

// reset_csb_pointers: read pointer = write pointer = last entry.
let gtResetCsb (e: int) =
    let last = gtCsbEntries - 1
    let hwsp = gtEngHwsp.[e]
    let mutable i = 0
    while i < gtCsbEntries do
        kWr64 hwsp (gtCsbOff i) -1L
        i <- i + 1
    kWr32 hwsp gtCsbWriteOff last
    cpuSfence ()
    gtEWr e rCsPtr (gtMaskedOff 0xFFFF ||| (last <<< 8) ||| last)
    let _ = gtERd e rCsPtr
    gtEngCsbRead.[e] <- last
    gtEngInflight.[e] <- 0
    gtEngPending.[e] <- 0
    gtEngLast.[e] <- 0

let gtEngInit (e: int) =
    let g = gtAllocGgtt 4096 gtTmpH
    if g = 0 then 0
    else
    gtEngHwspGgtt.[e] <- g
    gtEngHwsp.[e] <- bufAddrPtr gtTmpH.[0]
    gtEnableExeclists e
    gtResetCsb e
    1

// ============================================================================
// Contexts: logical ring context image (gen12, intel_lrc.c).  Page 0 =
// PPHWSP, page 1 = register state written exactly like i915's set_offsets()
// with gen12_rcs_offsets / gen12_xcs_offsets (so a real GPU saves into the
// same slots), restore inhibited (no default state), plus the wa_bb page.
// ============================================================================
let gtCtxMax = gtVmMax * gtEngMax
let gtCtxEng : int[] = Array.zeroCreate gtCtxMax
let gtCtxUsed : int[] = Array.zeroCreate gtCtxMax
let gtCtxLrcH : int[] = Array.zeroCreate gtCtxMax
let gtCtxLrc : KPtr[] = Array.zeroCreate gtCtxMax
let gtCtxLrcGgtt : int[] = Array.zeroCreate gtCtxMax
let gtCtxLrcPages : int[] = Array.zeroCreate gtCtxMax
let gtCtxRingH : int[] = Array.zeroCreate gtCtxMax
let gtCtxRing : KPtr[] = Array.zeroCreate gtCtxMax
let gtCtxRingGgtt : int[] = Array.zeroCreate gtCtxMax
let gtCtxTail : int[] = Array.zeroCreate gtCtxMax      // bytes, CPU side
let gtCtxSubTail : int[] = Array.zeroCreate gtCtxMax   // tail the hardware was last given
let gtCtxVm : int[] = Array.zeroCreate gtCtxMax
let gtCtxTl : int[] = Array.zeroCreate gtCtxMax
let gtCtxForce : int[] = Array.zeroCreate gtCtxMax     // next ELSP needs FORCE_RESTORE
let gtCtxBanned : int[] = Array.zeroCreate gtCtxMax
// The GuC owns these contexts until DEREGISTER_DONE. Banned work must keep
// its BO references pinned until that acknowledgement, not merely its fence.
let gtCtxRetireHold : int[] = Array.zeroCreate gtCtxMax
let gtCtxBanFrom : int[] = Array.zeroCreate gtCtxMax
let gtCtxOwner : int[] = Array.zeroCreate gtCtxMax     // client id (0 = kernel)
let gtRingBytes = 16384

// Breadcrumb page: one 64-byte slot per context (GGTT-mapped, shared).
// The GPU writes bytes 0..7. The GT proc owns the published fence at byte 8
// and the sample at byte 12.
let mutable gtBcPage = kptrNull
let mutable gtBcGgtt = 0
let gtCtxBc (c: int) = kAdd gtBcPage ((c * 64) * 1<bytes>)
let gtCtxBcGgtt (c: int) = gtBcGgtt + c * 64

// i915 encoding of the offset tables (NOP(x) = 0x80|x, LRI(n, POSTED) =
// 0x40|n, REG(x) = x>>2, REG16(x) = 0x80|(x>>9), (x>>2)&0x7f, END = 0).
let gtXcsOffsets = [| 0x81; 0x4D; 0x81; 0x11; 0x0D; 0x0C; 0x0E; 0x0F; 0x5A; 0x50; 0x44; 0x70; 0x71; 0x72; 0x60; 0x81; 0x2D; 0x85; 0x49; 0x81; 0x6A; 0x81; 0x23; 0x81; 0x22; 0x81; 0x21; 0x81; 0x20; 0x81; 0x1F; 0x81; 0x1E; 0x81; 0x1D; 0x81; 0x1C; 0x00 |]
let gtRcsOffsets = [| 0x81; 0x4D; 0x81; 0x11; 0x0D; 0x0C; 0x0E; 0x0F; 0x5A; 0x50; 0x44; 0x70; 0x71; 0x72; 0x60; 0x81; 0x2D; 0x85; 0x49; 0x81; 0x6A; 0x81; 0x23; 0x81; 0x22; 0x81; 0x21; 0x81; 0x20; 0x81; 0x1F; 0x81; 0x1E; 0x81; 0x1D; 0x81; 0x1C; 0x43; 0x6C; 0x82; 0x6A; 0x82; 0x6B; 0x86; 0x01; 0x32; 0x8D; 0x73; 0x82; 0x62; 0x82; 0x62; 0x82; 0x62; 0x82; 0x62; 0x82; 0x62; 0x82; 0x62; 0x0A; 0x27; 0x30; 0x5E; 0x5F; 0x81; 0x56; 0x5C; 0x54; 0x55; 0x56; 0x82; 0x07; 0x83; 0x00; 0x83; 0x01; 0x83; 0x02; 0x83; 0x03; 0x83; 0x04; 0x83; 0x05; 0x83; 0x06; 0x83; 0x07; 0x83; 0x08; 0x83; 0x09; 0x83; 0x0A; 0x83; 0x0B; 0x83; 0x0C; 0x83; 0x0D; 0x83; 0x0E; 0x83; 0x0F; 0x83; 0x10; 0x83; 0x11; 0x83; 0x12; 0x83; 0x13; 0x83; 0x14; 0x83; 0x15; 0x83; 0x16; 0x83; 0x17; 0x83; 0x18; 0x83; 0x19; 0x83; 0x1A; 0x83; 0x1B; 0x83; 0x1C; 0x83; 0x1D; 0x83; 0x1E; 0x83; 0x1F; 0x1A; 0x21; 0x81; 0x00 |]

let gtMiLri = 0x22 <<< 23
let gtLriPosted = 1 <<< 12
let gtLriCsMmio = 1 <<< 19

// set_offsets(regs, data, engine, close = inhibit)
let gtSetOffsets (regs: KPtr) (data: int[]) (eBase: int) =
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
            kWr32 regs ((r * 4) * 1<bytes>) (gtMiLri ||| (2 * count - 1) ||| (if posted = 1 then gtLriPosted else 0) ||| gtLriCsMmio)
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
                kWr32 regs ((r * 4) * 1<bytes>) (eBase + (off <<< 2))
                r <- r + 2
                k <- k + 1
    kWr32 regs ((r * 4) * 1<bytes>) ((0x0A <<< 23) ||| 1)    // close: MI_BATCH_BUFFER_END | BIT(0)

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

let gtCtxRegs (c: int) = kAdd gtCtxLrc.[c] 4096<bytes>

// Value slot of register `off` (engine-relative) in the state page, or -1.
let gtCtxSlot (c: int) (off: int) =
    let regs = gtCtxRegs c
    let want = gtEngBase gtCtxEng.[c] + off
    let mutable i = 1
    let mutable found = -1
    while found < 0 && i < 1023 do
        if kRd32 regs ((i * 4) * 1<bytes>) = want then found <- i + 1
        i <- i + 1
    found

let gtCtxInitRegs (c: int) =
    let e = gtCtxEng.[c]
    let regs = gtCtxRegs c
    kZero regs 4096<bytes>
    gtSetOffsets regs (if gtEngClass e = 0 then gtRcsOffsets else gtXcsOffsets) (gtEngBase e)
    // init_common_regs (inhibit): INHIBIT_SYN_CTX_SWITCH on, RESTORE_INHIBIT on
    kWr32 regs ((ctxContextControl * 4) * 1<bytes>) (gtMasked 8 ||| gtMasked 1)
    kWr32 regs ((ctxTimestamp * 4) * 1<bytes>) 0
    kWr32 regs ((ctxBbState * 4) * 1<bytes>) 0
    // init_ppgtt_regs (4-level): PML4 in PDP0
    let pml4 = gtVmPml4Addr gtCtxVm.[c]
    kWr32 regs ((ctxPdp0Udw * 4) * 1<bytes>) (dmaHi32 pml4)
    kWr32 regs ((ctxPdp0Ldw * 4) * 1<bytes>) (dmaLo32 pml4)
    // __reset_stop_ring (rcs: MI_MODE in the image)
    let mm = gtCtxSlot c rMiMode
    if mm > 0 then kWr32 regs ((mm * 4) * 1<bytes>) (stopRing <<< 16)
    // lrc_update_regs
    kWr32 regs ((ctxRingStart * 4) * 1<bytes>) gtCtxRingGgtt.[c]
    kWr32 regs ((ctxRingHead * 4) * 1<bytes>) 0
    kWr32 regs ((ctxRingTail * 4) * 1<bytes>) 0
    kWr32 regs ((ctxRingCtl * 4) * 1<bytes>) (((gtRingBytes - 4096) &&& 0x1FF000) ||| 1)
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
    let lh = gtTmpH.[0]
    let rg = gtAllocGgtt gtRingBytes gtTmpH
    let bc = gtCtxBc c
    let tl = if rg = 0 then 0 else fenceTimelineNew gtDev (kAdd bc 8<bytes>)
    if tl = 0 then
        if rg <> 0 then
            gtGgttUnmap rg (gtRingBytes / 4096)
            bufRelease gtTmpH.[0]
        gtGgttUnmap lg pages
        bufRelease lh
        -1
    else
    gtCtxLrcH.[c] <- lh
    gtCtxLrc.[c] <- bufAddrPtr lh
    gtCtxLrcGgtt.[c] <- lg
    gtCtxLrcPages.[c] <- pages
    gtCtxRingH.[c] <- gtTmpH.[0]
    gtCtxRing.[c] <- bufAddrPtr gtTmpH.[0]
    gtCtxRingGgtt.[c] <- rg
    gtCtxEng.[c] <- e
    gtCtxVm.[c] <- vm
    gtCtxOwner.[c] <- owner
    gtCtxBanned.[c] <- 0
    gtCtxUsed.[c] <- 1
    kWr64 bc 0<bytes> 0L
    gtCtxTl.[c] <- tl
    gtCtxInitRegs c
    c

// lrc_descriptor: LRCA | legacy 64-bit (4-level PPGTT) | valid | privilege,
// SW context id in 47:37 (never 0x7FF = idle).
let gtCtxDesc (c: int) =
    let force = if gtCtxForce.[c] = 1 then 4 else 0
    (int64 gtCtxLrcGgtt.[c] &&& 4294967295L) ||| (3L <<< 3) ||| 1L ||| (1L <<< 8) ||| int64 force ||| (int64 (c + 1) <<< 37)

// ============================================================================
// Ring emission
// ============================================================================
let gtEmit (c: int) (v: int) =
    kWr32 gtCtxRing.[c] (gtCtxTail.[c] * 1<bytes>) v
    gtCtxTail.[c] <- (gtCtxTail.[c] + 4) &&& (gtRingBytes - 1)

// Free ring space (bytes) using the HEAD the hardware saved in the image.
let gtRingSpace (c: int) =
    let head = kRd32 (gtCtxRegs c) ((ctxRingHead * 4) * 1<bytes>) &&& (gtRingBytes - 4)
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
    elif gtCtxEng.[c] = GT_VCS then
        // Gen12 XCS: stalling flush before the separate post-sync seqno
        // store. The media writes must be visible before the fence signals.
        gtEmit c (MI_FLUSH_DW ||| 2)
        gtEmit c 0
        gtEmit c 0
        gtEmit c 0
        gtEmit c MI_STORE_DWORD_IMM_GGTT
        gtEmit c (gtCtxBcGgtt c)
        gtEmit c 0
        gtEmit c seq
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
let gtJobBos = 8
let gtJobUsed : int[] = Array.zeroCreate 128
let gtJobCtx : int[] = Array.zeroCreate 128
let gtJobFence : int[] = Array.zeroCreate 128
let gtJobStart : int64<us>[] = Array.zeroCreate 128
let gtJobBoN : int[] = Array.zeroCreate 128
let gtJobBo : int[] = Array.zeroCreate 1024      // gtJobMax * gtJobBos
let gtJobKva : int[] = Array.zeroCreate 1024     // kernel-VM mapping to undo at retire (va), 0 = none
let gtJobKpages : int[] = Array.zeroCreate 1024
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
let gtJobHold (j: int) (bo: int) (kva: int) (kpages: int) =
    let n = gtJobBoN.[j]
    if n < gtJobBos then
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

let gtKmap (phys: DmaAddr) (bytes: int) (cache: int) =
    let raw = dmaRaw phys
    let va = raw &&& (gpuAddrLm - 1L)
    let baseVa = va &&& ~~~4095L
    let pages = int ((va + int64 bytes + 4095L) / 4096L - baseVa / 4096L)
    let baseDma = dmaOfDevice (raw &&& ~~~4095L)
    let _ = gtVmMapPhys gtKvm (gpuVaOf baseVa) baseDma pages cache
    gpuVaOf va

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
    kWr32 (gtCtxRegs c) ((ctxRingTail * 4) * 1<bytes>) gtCtxTail.[c]
    cpuSfence ()
    gtEWr e rElsq (int (d &&& 4294967295L))
    gtEWr e (rElsq + 4) (int (d >>> 32))
    gtEWr e (rElsq + 8) 0
    gtEWr e (rElsq + 12) 0
    gtEWr e rElCtrl 1                                       // EL_CTRL_LOAD
    gtEngPending.[e] <- c + 1
    gtSubmits <- gtSubmits + 1

let gtCtxHasWork (c: int) = if gtCtxUsed.[c] = 1 && gtCtxBanned.[c] = 0 && gtCtxTail.[c] <> gtCtxSubTail.[c] then 1 else 0

let gtEngKick (e: int) =
    if gtGuc = 0 && gtEngQuarantined.[e] = 0 && gtEngPending.[e] = 0 then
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

// The pointer may precede entry visibility. A recheck is actionable only
// for a real entry; otherwise wait for the IRQ or ownership deadline.
let gtCsbReady (e: int) =
    let hwsp = gtEngHwsp.[e]
    let wp = kRd32 hwsp gtCsbWriteOff &&& 0xF
    if wp >= gtCsbEntries || wp = gtEngCsbRead.[e] then false
    else
        dmaRmb ()
        kRd64 hwsp (gtCsbOff ((gtEngCsbRead.[e] + 1) % gtCsbEntries)) <> -1L

// Process new CSB entries of engine e.
let gtCsbProcess (e: int) =
    let hwsp = gtEngHwsp.[e]
    let wp = kRd32 hwsp gtCsbWriteOff &&& 0xF
    dmaRmb ()
    let mutable ready = wp < gtCsbEntries
    while ready && gtEngCsbRead.[e] <> wp do
        let i = (gtEngCsbRead.[e] + 1) % gtCsbEntries
        let off = gtCsbOff i
        let entry = kRd64 hwsp off
        // Gen12 can publish the pointer before the entry is visible.
        if entry = -1L then ready <- false
        else
            kWr64 hwsp off -1L
            gtEngCsbRead.[e] <- i
            let toId = int ((entry >>> 15) &&& 0x7FFL)
            gtCsbEvents <- gtCsbEvents + 1
            if (entry &&& 1L) <> 0L then gtEngPending.[e] <- 0
            gtEngInflight.[e] <- (if toId = 0x7FF then 0 else toId)
            if toId <> 0x7FF then gtEngLast.[e] <- toId

// ============================================================================
// Retire, faults, hangs, engine reset
// ============================================================================
let mutable gtHangUs = 200000            // no breadcrumb progress for this long = hang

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
            let c = gtJobCtx.[j]
            if gtEngQuarantined.[gtCtxEng.[c]] = 0 && (gtGuc = 0 || gtCtxBanned.[c] = 0 || gtCtxRetireHold.[c] = 0) then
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
        gtCtxBanFrom.[c] <- from
        if gtGuc = 0 || gtCtxRetireHold.[c] = 0 then fenceTimelineBan gtCtxTl.[c] from
        putS "[GT] ctx "
        putd c
        putS " banned ("
        putS why
        putS "), fences from seqno "
        putd from
        putS " will signal with error\n"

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
    if fin = 0 then
        gtEngQuarantined.[e] <- 1
        putS "[GT] reset timed out; engine quarantined\n"
    else
    gtEWr e rResetCtl (gtMaskedOff 1)
    gtEnableExeclists e
    gtResetCsb e
    gtEngResets.[e] <- gtEngResets.[e] + 1
    gtResets <- gtResets + 1
    gpuFenceChanged ()
    if ready = 0 then putS "[GT] reset completed without READY_TO_RESET\n"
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

let gtFaultCtxGuc (e: int) =
    let id = (gtERd e rExecStatusHi >>> 5) &&& 0x7FF
    if id > 0 && id <= gtCtxMax then id - 1
    else
        let mutable best = -1
        let mutable bt = 0L<us>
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
        let va = (u32ToI64 d0 <<< 12) ||| (int64 (d1 &&& 0xF) <<< 44)
        let faultType = (v >>> 1) &&& 3
        let e = gtEngOfFaultId ((v >>> 12) &&& 0x1F)
        gtFaults <- gtFaults + 1
        gtWr regRingFault (v &&& ~~~1)
        putS "[GT] page fault: engine="
        putS (if e >= 0 then gtEngName e else "?")
        putS " va="
        putxL va
        putS " type="
        putd faultType
        if (d1 &&& 16) <> 0 then putS " (GGTT)"
        nl ()
        if e >= 0 && gtGuc = 1 then
            let c = gtFaultCtxGuc e
            if c >= 0 then gtCtxBan c "page fault"
        elif e >= 0 then
            let c = if gtEngInflight.[e] > 0 then gtEngInflight.[e] - 1 else gtEngLast.[e] - 1
            if c >= 0 && gtEngQuarantined.[e] = 0 then
                // Don't publish an error fence while the context may still DMA.
                if gtEngInflight.[e] - 1 = c then gtEngReset e "faulting context"
                else gtCtxBan c "page fault"

// A breadcrumb can become visible while the proc is examining the fault
// register. Publish only the samples taken before that check, and never
// publish success for a context the check just banned.
let gtSampleBreadcrumbs () =
    let mutable c = 0
    while c < gtCtxMax do
        if gtCtxUsed.[c] = 1 && gtCtxBanned.[c] = 0 then
            let bc = gtCtxBc c
            kWr32 bc 12<bytes> (kRd32 bc 0<bytes> &&& 0xFFFFFF)
        c <- c + 1
    dmaRmb ()

let gtPublishBreadcrumbs () =
    let mutable c = 0
    while c < gtCtxMax do
        if gtCtxUsed.[c] = 1 && gtCtxBanned.[c] = 0 && gtEngQuarantined.[gtCtxEng.[c]] = 0 then
            fenceTimelineSignalTo gtCtxTl.[c] (kRd32 (gtCtxBc c) 12<bytes>)
        c <- c + 1

// Hangcheck: an engine with a context that has unretired work and whose
// breadcrumb has not moved for gtHangUs.
let gtHangCheck (e: int) =
    let c = gtEngInflight.[e] - 1
    if c >= 0 then
        let seq = fenceTlCurrent gtCtxTl.[c]
        if seq <> gtEngLastSeq.[e] then
            gtEngLastSeq.[e] <- seq
            gtEngBusySince.[e] <- gtNow ()
        elif gtNow () - gtEngBusySince.[e] >= gtUs gtHangUs then
            // Even after the breadcrumb, context teardown needs the final
            // CSB switch-out to return ownership of the context image.
            gtEngReset e (if gtJobOldest c >= 0 then "hang (no progress)" else "hang (no CSB switch-out)")
    elif gtEngPending.[e] > 0 && gtNow () - gtEngBusySince.[e] >= gtUs gtHangUs then
        gtEngReset e "hang (no CSB promotion)"

let gtCheckEir (e: int) =
    let eir = gtERd e rEir
    if eir <> 0 && gtEngInflight.[e] > 0 then gtEngReset e "CS error"

let gtAnyBusy () =
    let mutable e = 0
    let mutable busy = if gtJobsLive > 0 then 1 else 0
    while gtGuc = 0 && busy = 0 && e < gtEngCount do
        if gtEngInflight.[e] > 0 || gtEngPending.[e] > 0 then busy <- 1
        e <- e + 1
    busy

// One service pass: sample completions, drain CSBs, check faults, publish
// successful completions, retire, hangcheck, submit and park when idle.
let gtService () =
    if gtUp = 1 then
        let sample = gtParked = 0 && gtJobsLive > 0
        if sample then gtSampleBreadcrumbs ()
        let mutable e = 0
        while e < gtEngCount do
            if gtGuc = 0 && gtEngQuarantined.[e] = 0 then gtCsbProcess e
            e <- e + 1
        // registers only while unparked (forcewake held)
        if gtParked = 0 then
            gtCheckFaults ()
            e <- 0
            while e < gtEngCount do
                if gtGuc = 0 && gtEngQuarantined.[e] = 0 then gtCheckEir e
                e <- e + 1
        if sample then gtPublishBreadcrumbs ()
        gtRetire ()
        let beforeReset = gtResets
        e <- 0
        while e < gtEngCount do
            if gtGuc = 0 && gtEngQuarantined.[e] = 0 then gtHangCheck e
            gtEngKick e
            e <- e + 1
        // A reset can publish error fences after the first retirement pass.
        // No further interrupt is required for those grants to become idle.
        if gtResets <> beforeReset then gtRetire ()
        gpuBoReap ()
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
    if gtGuc = 0 || gtCtxRetireHold.[c] = 0 then fenceTimelineBan gtCtxTl.[c] (fenceSeq f)
    f

// Run a batch buffer (in the context's PPGTT at `va`) holding `bos`.
let gtSubmitBatch (c: int) (va: GpuVa) (bos: int[]) (nbos: int) =
    gtUnpark ()
    if gtEngQuarantined.[gtCtxEng.[c]] = 1 then -1
    elif gtCtxBanned.[c] = 1 then gtBannedFence c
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
    gtEmit c (int (int64 va &&& 4294967295L))
    gtEmit c (int (int64 va >>> 32))
    gtJobClose j c

// Track 2: capability-validated per-client PPGTT raw batch submission.
// Strictly verifies client ownership & VM domain for batch + bound BOs,
// page bounds, and raw Gen12 command framing (ZERO shader compiler).
// Returns fence (> 0) on submit or negative HW_ERR_* on rejection.
let gtSubmitClientBatch (vm: int) (owner: int) (c: int) (batchBo: int) (batchOff: int64) (batchBytes: int) (boundBos: int[]) (nBound: int) =
    if vm <= 0 || owner <= 0 || c < 0 || c >= gtCtxMax || gtCtxUsed.[c] = 0 then HW_ERR_BAD_CLIENT
    elif gtCtxVm.[c] <> vm || gtCtxOwner.[c] <> owner then HW_ERR_OWNERSHIP
    elif boCheckOwned batchBo owner vm = 0 then HW_ERR_OWNERSHIP
    elif nBound < 0 || nBound > HW_MAX_BATCH_BOS || nBound > boundBos.Length then HW_ERR_BAD_ARG
    elif batchOff < 0L || (batchOff &&& 3L) <> 0L || batchBytes < 4 || (batchBytes &&& 3) <> 0 || batchBytes > HW_MAX_BATCH_BYTES then HW_ERR_BAD_BOUNDS
    elif batchOff > int64 (boSize batchBo) || int64 batchBytes > int64 (boSize batchBo) - batchOff then HW_ERR_BAD_BOUNDS
    else
        let mutable ok = 1
        let mutable i = 0
        while ok = 1 && i < nBound do
            if boCheckOwned boundBos.[i] owner vm = 0 then ok <- 0
            i <- i + 1
        if ok = 0 then HW_ERR_OWNERSHIP
        else
            let cpu = boCpuMap batchBo
            if kIsNull cpu then HW_ERR_BAD_HANDLE
            else
                let nWords = batchBytes / 4
                let words = Array.zeroCreate<int> nWords
                let mutable wi = 0
                while wi < nWords do
                    words.[wi] <- kRd32 cpu ((int batchOff + wi * 4) * 1<bytes>)
                    wi <- wi + 1
                boCpuUnmap batchBo
                let vrc = hwValidateIntelBatch words batchBytes
                if vrc <> HW_OK then vrc
                else
                    let allBos = Array.zeroCreate<int> (nBound + 1)
                    allBos.[0] <- batchBo
                    let mutable bi = 0
                    while bi < nBound do
                        allBos.[bi + 1] <- boundBos.[bi]
                        bi <- bi + 1
                    let va = gpuVaAdd (boDmaAddr batchBo (int batchOff * 1<bytes>) |> dmaRaw |> gpuVaOf) 0<bytes>
                    let f = gtSubmitBatch c va allBos (nBound + 1)
                    if f < 0 then HW_ERR_TABLE_FULL else f

// Blitter commands straight into a kernel ring (addresses in the kernel VM).
// XY_FAST_COLOR_BLT (gen120.xml): 32 bpp, linear, MOCS index << 1 in 27:21.
let gtEmitFastColor (c: int) (dst: GpuVa) (pitch: int) (x: int) (y: int) (w: int) (h: int) (argb: int) (mocs: int) =
    gtEmit c ((2 <<< 29) ||| (0x44 <<< 22) ||| (2 <<< 19) ||| 9)
    gtEmit c ((pitch - 1) ||| ((mocs <<< 1) <<< 21))
    gtEmit c ((y <<< 16) ||| x)
    gtEmit c (((y + h) <<< 16) ||| (x + w))
    gtEmit c (int (int64 dst &&& 4294967295L))
    gtEmit c (int (int64 dst >>> 32))
    gtEmit c 0
    gtEmit c (argb &&& gpuM32)
    gtEmit c 0
    gtEmit c 0
    gtEmit c 0

// XY_FAST_COPY_BLT: linear source, 32 bpp. Tiled destination pitch is in dwords.
let gtEmitFastCopy (c: int) (src: GpuVa) (spitch: int) (sx: int) (sy: int)
                   (dst: GpuVa) (dpitch: int) (dx: int) (dy: int) (w: int) (h: int) (dt: int) =
    gtEmit c ((2 <<< 29) ||| (0x42 <<< 22) ||| (dt <<< 13) ||| 8)
    gtEmit c ((3 <<< 24) ||| (if dt = 0 then dpitch else dpitch / 4))
    gtEmit c ((dy <<< 16) ||| dx)
    gtEmit c (((dy + h) <<< 16) ||| (dx + w))
    gtEmit c (int (int64 dst &&& 4294967295L))
    gtEmit c (int (int64 dst >>> 32))
    gtEmit c ((sy <<< 16) ||| sx)
    gtEmit c spitch
    gtEmit c (int (int64 src &&& 4294967295L))
    gtEmit c (int (int64 src >>> 32))

let mutable gtKbcs = -1          // kernel blitter context

// Fill a rectangle of a 32 bpp linear surface at DMA address `dst` (the
// surface is `bytes` long).  `bo` (optional, 0 = none) is held until done.
let gtBlitFill (dst: DmaAddr) (bytes: int) (pitch: int) (x: int) (y: int) (w: int) (h: int) (argb: int) (cache: int) (bo: int) =
    let c = gtKbcs
    gtUnpark ()
    if c < 0 || gtEngQuarantined.[GT_BCS] = 1 || gtCtxBanned.[c] = 1 || gtRingSpace c < 256 then -1
    else
    let j = gtJobNew c
    if j < 0 then -1
    else
    if bo <> 0 then gtJobHold j bo 0 0
    let va = gtKmap dst bytes cache
    if gtVmTlbDirty = 1 then gtTlbInvalidate ()
    gtEmit c MI_ARB_CHECK
    gtEmitFastColor c va pitch x y w h argb (if cache = BO_CACHE_UC then gtMocsUc else gtMocsWb)
    gtJobClose j c

let gtBlitCopy (src: DmaAddr) (sbytes: int) (spitch: int) (sx: int) (sy: int)
               (dst: DmaAddr) (dbytes: int) (dpitch: int) (dx: int) (dy: int) (w: int) (h: int) (sbo: int) (dbo: int) =
    let c = gtKbcs
    gtUnpark ()
    if c < 0 || gtEngQuarantined.[GT_BCS] = 1 || gtCtxBanned.[c] = 1 || gtRingSpace c < 256 then -1
    else
    let j = gtJobNew c
    if j < 0 then -1
    else
    if sbo <> 0 then gtJobHold j sbo 0 0
    if dbo <> 0 then gtJobHold j dbo 0 0
    let srcVa = gtKmap src sbytes BO_CACHE_WB
    let dstVa = gtKmap dst dbytes BO_CACHE_WB
    if gtVmTlbDirty = 1 then gtTlbInvalidate ()
    gtEmit c MI_ARB_CHECK
    gtEmitFastCopy c srcVa spitch sx sy dstVa dpitch dx dy w h 0
    gtJobClose j c

// Copy-engine hooks of the generic BO layer (gpu_bo.fs) for every device whose
// copies the Intel GT blitter does (the iGPU itself and the test LMEM
// carve-out): linear byte ranges as 1024-pixel-wide 32 bpp surfaces.
let gtLinH (bytes: int) = (bytes + 4095) / 4096
let gtDevCopy (d: int) (src: DmaAddr) (dst: DmaAddr) (bytes: int) =
    if (gdCopyKind (d)) <> 1 || (bytes &&& 4095) <> 0 then -1
    else gtBlitCopy src bytes 4096 0 0 dst bytes 4096 0 0 1024 (gtLinH bytes) 0 0
let gtDevClear (d: int) (dst: DmaAddr) (bytes: int) (v: int) =
    if (gdCopyKind (d)) <> 1 || (bytes &&& 4095) <> 0 then -1
    else gtBlitFill dst bytes 4096 0 0 1024 (gtLinH bytes) v BO_CACHE_WB 0

// ============================================================================
// GT interrupt (i915 gen11_gt_irq_handler), emitted into J's MSI stub through
// the display MSI stub. Runs with master off, rax/rcx/rdx saved, rcx = BAR0.
// For each GT bank (r8 = 0 or 4), read GT_INTR_DW. For each set bit, write
// IIR_SELECTOR, poll INTR_IDENTITY valid (bit 31, bounded), and W1C that
// identity. W1C the bank's DW, then wake once if either bank had pending work
// (r9d), using the same atomic protocol as Stubs.stubWakeTemplate.
// Build the GT interrupt fragment in caller-owned kernel memory.
let gtBuildIsrExtra (dst: KPtr) (counter: KPtr) : int<bytes> =
    let template : byte[] =
        [|
        0x53uy; 0x56uy; 0x57uy; 0x41uy; 0x50uy; 0x41uy; 0x51uy // save rbx, rsi, rdi, r8, r9
        0x45uy; 0x31uy; 0xC0uy; 0x45uy; 0x31uy; 0xC9uy         // r8d = bank offset, r9d = any pending
        0x42uy; 0x8Buy; 0xBCuy; 0x01uy; 0x18uy; 0x00uy; 0x19uy; 0x00uy // bank: edi = GT_INTR_DW
        0x41uy; 0x09uy; 0xF9uy; 0x89uy; 0xF8uy; 0x85uy; 0xC0uy; 0x74uy; 0x3Buy
        0x89uy; 0xC2uy; 0xF7uy; 0xDAuy; 0x21uy; 0xC2uy          // edx = lowest pending bit
        0x42uy; 0x89uy; 0x94uy; 0x01uy; 0x70uy; 0x00uy; 0x19uy; 0x00uy // IIR_SELECTOR
        0xBBuy; 0xD0uy; 0x07uy; 0x00uy; 0x00uy                  // poll budget
        0x42uy; 0x8Buy; 0xB4uy; 0x01uy; 0x60uy; 0x00uy; 0x19uy; 0x00uy // poll INTR_IDENTITY
        0x85uy; 0xF6uy; 0x78uy; 0x08uy; 0xF3uy; 0x90uy; 0xFFuy; 0xCBuy; 0x75uy; 0xEEuy; 0xEBuy; 0x08uy
        0x42uy; 0x89uy; 0xB4uy; 0x01uy; 0x60uy; 0x00uy; 0x19uy; 0x00uy // W1C INTR_IDENTITY
        0x31uy; 0xD0uy; 0x75uy; 0xCDuy                          // remove bit, continue
        0x42uy; 0x89uy; 0xBCuy; 0x01uy; 0x18uy; 0x00uy; 0x19uy; 0x00uy // W1C GT_INTR_DW
        0x41uy; 0x83uy; 0xC0uy; 0x04uy; 0x41uy; 0x83uy; 0xF8uy; 0x08uy; 0x75uy; 0xAAuy // next bank
        0x45uy; 0x85uy; 0xC9uy; 0x74uy; 22uy                   // skip wake if no GT interrupt
        0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy // rax = counter
        0x48uy; 0xBAuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy // rdx = shared signal entry
        0xFFuy; 0xD2uy                                          // call rdx
        0x41uy; 0x59uy; 0x41uy; 0x58uy; 0x5Fuy; 0x5Euy; 0x5Buy
        |]
    let mutable i = 0
    while i < template.Length do
        kWr8 dst (i * 1<bytes>) (int template.[i])
        i <- i + 1
    kWrPtr dst 106<bytes> counter
    kWr64 dst 116<bytes> (isrSignalEntry ())
    template.Length * 1<bytes>

// ============================================================================
// Bring-up entry (run once, from the GT proc)
// ============================================================================
let gtLogInit () =
    putS "[GT] init: "
    putS gtInfo.Name
    putS (if gtGuc = 1 then " GuC" else " execlists")
    putS ", GGTT window "
    putxL (u32ToI64 gtGgttBase)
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
    if gtEngCount > GT_VCS && (gtMediaDisable &&& 1) <> 0 then gtEngCount <- GT_VCS
    gtParked <- 0
    let rok = gtFullReset ()
    gtIrqReset ()
    gtSetupPat ()
    gtSetupMocs ()
    gtApplyWa ()
    gtRc6Enable ()
    gtGgttInit ()
    let bc = gtAllocGgtt 4096 gtTmpH
    gtBcPage <- bufAddrPtr gtTmpH.[0]
    gtBcGgtt <- bc
    let mutable ok = rok = 1 && bc <> 0
    let mutable e = 0
    while ok && e < gtEngCount do
        ok <- gtEngInit e = 1
        e <- e + 1
    gtKvm <- if ok then gtVmNew () else 0
    gtKbcs <- if gtKvm <> 0 then gtCtxNew GT_BCS gtKvm 0 else -1
    if gtKbcs < 0 then
        putS "[GT] init FAILED (reset="
        putd rok
        putS ")\n"
    else
        gtUp <- 1
        gtLogInit ()
    gtPark ()

let gtInit (did: int) =
    if gtUp = 0 then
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
