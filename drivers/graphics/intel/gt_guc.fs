[<AutoOpen>]
module GtGuc
// ============================================================================
// GuC submission backend (v70 ABI), the way i915 7.0 drives it on Gen12
// (gt/uc/intel_uc.c __uc_init_hw, intel_guc_fw.c, intel_huc_fw.c,
// intel_guc_ct.c, intel_guc_submission.c):
//   WOPCM partition (write-once, intel_wopcm.c layout) -> GuC reset ->
//   HuC DMA -> boot params -> RSA (UOS_RSA_SCRATCH) -> GuC DMA (UOS_MOVE @8K)
//   -> GUC_STATUS READY -> CTB over MMIO SELF_CFG + CONTROL_CTB -> HuC auth
//   -> per context REGISTER_CONTEXT / UPDATE_CONTEXT_POLICIES /
//   SCHED_CONTEXT_MODE_SET, new work = SCHED_CONTEXT, teardown = mode set
//   disable -> DEREGISTER_CONTEXT.  G2H: MODE_DONE, DEREGISTER_DONE,
//   CONTEXT_RESET (the GuC reset the engine: the context is guilty).
// Same GT engine interface as execlists (gt_intel.fs hooks gtGuc*H); if the
// firmware is missing or does not boot, the GT keeps execlists.
// ============================================================================

let gucRegStatus = 0xC000
let gucRegWopcmSize = 0xC050
let gucRegShimCtl = 0xC064
let gucRegScratch (i: int) = 0xC180 + 4 * i
let gucRegRsa (i: int) = 0xC200 + 4 * i
let gucRegDma0Lo = 0xC300
let gucRegDma0Hi = 0xC304
let gucRegDma1Lo = 0xC308
let gucRegDma1Hi = 0xC30C
let gucRegDmaSize = 0xC310
let gucRegDmaCtrl = 0xC314
let gucRegWopcmOff = 0xC340
let gucRegHucInfo = 0xC1DC
let gucRegPmConfig = 0x13816C
let gucRegMmio (i: int) = 0x190240 + 4 * i
let gucRegHostIntr = 0x1901F0
let gucRegSgEnable = 0x190038
let gucRegSgMask = 0x1900E8
let gucGdrstGuc = 1 <<< 3

let gucDmaStart = 1
let gucUosMove = 1 <<< 4
let gucHucUkernel = 1 <<< 9
let gucCssBytes = 128
let gucWopcmBytes = 2 * 1048576
let gucCtxRsvd = 36 * 1024

// HXG
let gucTypeRequest = 0
let gucTypeEvent = 1
let gucTypeFast = 2
let gucTypeFail = 6
let gucTypeOk = 7
let gucAcSched = 0x1000
let gucAcModeSet = 0x1001
let gucAcModeDone = 0x1002
let gucAcCtxReset = 0x1008
let gucAcCtxPolicies = 0x100B
let gucAcAuthHuc = 0x4000
let gucAcRegister = 0x4502
let gucAcDeregister = 0x4503
let gucAcDeregDone = 0x4600
let gucAcSelfCfg = 0x0508
let gucAcControlCtb = 0x4509

// State
let mutable gucUp = 0
let mutable gucHuc = 0                 // HuC authenticated
let mutable gucBlob = kptrNull         // CTB blob CPU address
let mutable gucBlobGgtt = 0
let mutable gucBlobH = 0
let gucH2gDesc = 0
let gucG2hDesc = 2048
let gucH2gCmds = 4096
let gucH2gBytes = 4096
let gucG2hCmds = 8192
let gucG2hBytes = 16384
let mutable gucH2gSent = 0
let mutable gucG2hSeen = 0
let mutable gucFails = 0
let mutable gucCtxResets = 0
let mutable gucFence = 1
let gucH : int[] = Array.zeroCreate 1
let gucSz : int[] = Array.zeroCreate 1
let gucMsg : int[] = Array.zeroCreate 16
// firmware objects: [0] ggtt, [1] cpu, [2] upload bytes, [3] rsa offset, [4] rsa bytes
let gucFwG : int[] = Array.zeroCreate 5
let gucFwH : int[] = Array.zeroCreate 5
// per context: 0 not at GuC, 1 registered+enabled, 2 disable sent,
// 3 deregister sent, 4/5 waiting for CTB space for deregister/disable
let gucCtxSt : int[] = Array.zeroCreate 64
let gucCtxSince : int64<us>[] = Array.zeroCreate 64
let mutable gucHangDue = deadlineNever
let private gucControlLimit : Deadline[] = Array.zeroCreate 64
let gucCtxSeq : int[] = Array.zeroCreate 64
let gucCtxSubSeq : int[] = Array.zeroCreate 64             // last seqno handed to the GuC

let gucLog (s: string) =
    putS "[GT-GUC] "
    putS s

// ---- firmware image: CSS header, ucode, RSA (intel_uc_fw.c layout) ----
// Copies the image into a GGTT-mapped GT buffer; 1 = ok.
let gucFwPlace (h: int) (bytes: int) (o: int[]) =
    if bytes < gucCssBytes then 0
    else
        let src = bufAddrPtr h
        let hdrDw = u32ToI64 (kRd32 src 4<bytes>)
        let sizeDw = u32ToI64 (kRd32 src 24<bytes>)
        let keyDw = u32ToI64 (kRd32 src 28<bytes>)
        let ucode = (sizeDw - hdrDw) * 4L
        let up = int64 gucCssBytes + ucode
        if kRd32 src 16<bytes> <> 0x8086 || ucode <= 0L || up + keyDw * 4L > int64 bytes then 0
        else
            let g = gtAllocGgtt bytes gucH
            if g = 0 then 0
            else
                kCopy (bufAddrPtr gucH.[0]) src (bytes * 1<bytes>)
                cpuSfence ()
                o.[0] <- g
                o.[1] <- gucH.[0]
                o.[2] <- int up
                o.[3] <- int up
                o.[4] <- int (keyDw * 4L)
                1

let gucFwLoad (client: FwClient) (name: string) (o: int[]) =
    let h = gtFwGet client name gucSz
    if h = 0 then 0
    else
        let ok = gucFwPlace h gucSz.[0] o
        bufRelease h
        ok

// ---- WOPCM (intel_wopcm.c: HuC at 0, GuC above it, HW contexts on top) ----
let gucWopcmInit () =
    let sz = gtRd gucRegWopcmSize
    let off = gtRd gucRegWopcmOff
    if (sz &&& 1) = 1 && (off &&& 1) = 1 then
        gtHex "[GT-GUC] WOPCM already locked: base=" (off &&& 0xFFFFC000)
        gtHex " size=" (sz &&& 0xFFFFF000)
        nl ()
        1
    else
        let hucUp = if gucFwH.[2] > 0 then gucFwH.[2] else 0
        let base0 = (hucUp + 16384 + 16383) &&& ~~~16383
        let lim = gucWopcmBytes - gucCtxRsvd
        let wbase = if base0 < lim then base0 else lim
        let size = (lim - wbase) &&& 0xFFFFF000
        let agent = if hucUp > 0 then 2 else 0
        gtWr gucRegWopcmSize size
        gtWr gucRegWopcmOff (wbase ||| agent)
        let rs = gtRd gucRegWopcmSize
        let ro = gtRd gucRegWopcmOff
        gtHex "[GT-GUC] WOPCM base=" wbase
        gtHex " size=" size
        nl ()
        if rs &&& (0xFFFFF000 ||| 1) = (size ||| 1) && ro &&& (0xFFFFC000 ||| 3) = (wbase ||| agent ||| 1) then 1 else 0

// ---- uC DMA (uc_fw_xfer) ----
let gucDma (o: int[]) (dst: int) (flags: int) =
    gtWr gucRegDma0Lo o.[0]
    gtWr gucRegDma0Hi 0
    gtWr gucRegDma1Lo dst
    gtWr gucRegDma1Hi (7 <<< 16)                            // DMA_ADDRESS_SPACE_WOPCM
    gtWr gucRegDmaSize o.[2]
    gtWr gucRegDmaCtrl (gtMasked (flags ||| gucDmaStart))
    let ok = gtWaitReg gucRegDmaCtrl gucDmaStart 0 100000
    gtWr gucRegDmaCtrl (gtMaskedOff flags)
    ok

// __intel_uc_reset_hw: GuC domain reset, then MIA must be in reset.
let gucSanitize () =
    gtWr regGdrst gucGdrstGuc
    let ok = gtWaitReg regGdrst gucGdrstGuc 0 500000
    if ok = 1 && (gtRd gucRegStatus &&& 1) = 1 then 1 else 0

// guc_prepare_xfer (graphics < 12.55)
let gucPrepareXfer () =
    gtWr gucRegShimCtl ((1 <<< 1) ||| (1 <<< 9) ||| (1 <<< 10) ||| (1 <<< 15) ||| 1 ||| (1 <<< 2))
    gtWr gucRegPmConfig 1                                   // GT_DOORBELL_ENABLE

// Unsigned right-shift of GGTT ADS base so high GGTT addresses (>= 2 GiB, e.g. 0xF00xxxxx)
// are never sign-extended into SOFT_SCRATCH(5).
let gucAdsScratchParam (ads: int) : int = (lsr32 ads 12) <<< 1

// Populate minimal valid GuC v70 guc_ads (intel_guc_fwif.h) inside the 16 KiB ADS blob:
//   0x0000: struct guc_ads (reg_state_list[5][16], scheduler_policies, gt_system_info,
//           private_data, private_data_size, eng_state_size[5], golden_context_lrca[5],
//           capture_instance[2][5], capture_class[2][5], capture_global[2])
//   0x0400: struct guc_policies (dpc_promote_time=500000, max_num_work_items=15, is_valid=1)
//   0x0500: struct guc_gt_system_info (engine_enabled_masks[5], generic_gt_sysinfo)
//   0x0600: empty guc_mmio_reg_set / guc_capture_list headers
//   0x2000: 8 KiB private_data workspace
let gucInitAds (adsBase: KPtr) (adsGgtt: int) (engCount: int) (rcsStateBytes: int) (bcsStateBytes: int) (vcsStateBytes: int) =
    if not (kIsNull adsBase) && adsGgtt <> 0 then
        kZero adsBase 16384<bytes>
        let policiesOff = 0x0400
        let sysInfoOff = 0x0500
        let regEmptyOff = 0x0600
        let capEmptyOff = 0x0640
        let privOff = 0x2000
        let privSize = 0x2000
        // Empty guc_mmio_reg_set (address=0, count=0) and empty guc_capture_list header (size=8, count=0)
        kWr32 adsBase (regEmptyOff * 1<bytes>) 0
        kWr32 adsBase ((regEmptyOff + 4) * 1<bytes>) 0
        kWr32 adsBase (capEmptyOff * 1<bytes>) 8
        kWr32 adsBase ((capEmptyOff + 4) * 1<bytes>) 0
        // Point reg_state_list[5][16] (offsets 0x000..0x13C) at empty reg set
        let mutable i = 0
        while i < 80 do
            kWr32 adsBase ((i * 4) * 1<bytes>) (adsGgtt + regEmptyOff)
            i <- i + 1
        // struct guc_policies at +0x400
        kWr32 adsBase (policiesOff * 1<bytes>) 500000     // dpc_promote_time (us)
        kWr32 adsBase ((policiesOff + 4) * 1<bytes>) 15   // max_num_work_items
        kWr32 adsBase ((policiesOff + 8) * 1<bytes>) 1    // is_valid = 1
        kWr32 adsBase ((policiesOff + 12) * 1<bytes>) 0   // global_flags
        // struct guc_gt_system_info at +0x500
        kWr8 adsBase (sysInfoOff * 1<bytes>) 1                                        // RENDER_CLASS (RCS0)
        kWr8 adsBase ((sysInfoOff + 1) * 1<bytes>) (if engCount > GT_VCS then 1 else 0) // VIDEO_DECODE_CLASS (VCS0)
        kWr8 adsBase ((sysInfoOff + 2) * 1<bytes>) 0                                  // VIDEO_ENHANCEMENT_CLASS
        kWr8 adsBase ((sysInfoOff + 3) * 1<bytes>) 1                                  // COPY_ENGINE_CLASS (BCS0)
        kWr8 adsBase ((sysInfoOff + 4) * 1<bytes>) 0                                  // OTHER_CLASS
        kWr32 adsBase ((sysInfoOff + 8) * 1<bytes>) 1                                 // SLICE_ENABLED = 1
        kWr32 adsBase ((sysInfoOff + 16) * 1<bytes>) 16                               // DOORBELL_COUNT_PER_SQIDI
        // struct guc_ads header pointers
        kWr32 adsBase 0x144<bytes> (adsGgtt + policiesOff)   // scheduler_policies
        kWr32 adsBase 0x148<bytes> (adsGgtt + sysInfoOff)    // gt_system_info
        kWr32 adsBase 0x14C<bytes> (adsGgtt + privOff)       // private_data
        kWr32 adsBase 0x150<bytes> privSize                  // private_data_size
        // eng_state_size[GUC_MAX_ENGINE_CLASSES] (0x154..0x164)
        kWr32 adsBase 0x154<bytes> rcsStateBytes
        kWr32 adsBase 0x158<bytes> vcsStateBytes
        kWr32 adsBase 0x15C<bytes> 0
        kWr32 adsBase 0x160<bytes> bcsStateBytes
        kWr32 adsBase 0x164<bytes> 0
        // capture_instance[2][5] (0x17C), capture_class[2][5] (0x1A4), capture_global[2] (0x1CC)
        let capGgtt = adsGgtt + capEmptyOff
        i <- 0
        while i < 22 do
            kWr32 adsBase ((0x17C + i * 4) * 1<bytes>) capGgtt
            i <- i + 1
        cpuSfence ()

// guc_init_params / intel_guc_write_params
let gucWriteParams did rev (ads: int) =
    gtWr (gucRegScratch 0) 0
    gtWr (gucRegScratch 1) 0                                 // LOG: no log buffer
    gtWr (gucRegScratch 2) ((1 <<< 18) ||| (1 <<< 14) ||| (1 <<< 22))   // WA: POLLCS, PRE_PARSER, TSC_CHECK_ON_RC6
    gtWr (gucRegScratch 3) 0                                 // FEATURE: scheduler on, no SLPC
    gtWr (gucRegScratch 4) (1 <<< 6)                         // DEBUG: GUC_LOG_DISABLED
    gtWr (gucRegScratch 5) (gucAdsScratchParam ads)          // ADS (unsigned shift)
    gtWr (gucRegScratch 6) ((did <<< 16) ||| rev)            // DEVID
    let mutable i = 7
    while i <= 14 do
        gtWr (gucRegScratch i) 0
        i <- i + 1

// guc_xfer_rsa_mmio (256-byte key)
let gucXferRsa () =
    let mutable i = 0
    while i < 64 do
        gtWr (gucRegRsa i) (kRd32 (bufAddrPtr gucFwG.[1]) ((gucFwG.[3] + 4 * i) * 1<bytes>))
        i <- i + 1

// guc_wait_ucode: ukernel READY (0xF0); bootrom / ukernel failure codes end it.
let gucWaitBoot () =
    let t0 = gtNow ()
    let mutable st = 0
    let mutable r = 0
    while r = 0 do
        st <- gtRd gucRegStatus
        let uk = (st >>> 8) &&& 0xFF
        let br = (st >>> 1) &&& 0x7F
        if uk = 0xF0 then r <- 1
        elif br = 0x50 || br = 0x48 || uk = 0x60 then r <- -1
        elif gtNow () - t0 > gtUs 1000000 then r <- -2
        else delayUs 250
    if r <> 1 then gtHex "[GT-GUC] load failed: GUC_STATUS=" st
    if r <> 1 then nl ()
    r

// ---- MMIO H2G (intel_guc_send_mmio) ----
let gucMmio (d0: int) (d1: int) (d2: int) (d3: int) =
    gtWr (gucRegMmio 0) d0
    gtWr (gucRegMmio 1) d1
    gtWr (gucRegMmio 2) d2
    gtWr (gucRegMmio 3) d3
    gtWr gucRegHostIntr 1                                    // GUC_SEND_TRIGGER
    let ok = gtWaitReg (gucRegMmio 0) (1 <<< 31) (1 <<< 31) 100000
    let r = gtRd (gucRegMmio 0)
    if ok = 1 && ((r >>> 28) &&& 7) = gucTypeOk then r &&& 0x0FFFFFFF else -1

let gucSelfCfg (key: int) (len: int) (v: int) =
    gucMmio gucAcSelfCfg ((key <<< 16) ||| len) v 0

// ---- CTB (intel_guc_ct.c, v70 descriptors: head, tail, status) ----
let gucCtEnable () =
    let g = gtAllocGgtt (gucG2hCmds + gucG2hBytes) gucH
    if g = 0 then 0
    else
        gucBlobH <- gucH.[0]
        gucBlob <- bufAddrPtr gucBlobH
        gucBlobGgtt <- g
        let r0 = gucSelfCfg 0x0903 2 (g + gucH2gDesc)
        let r1 = gucSelfCfg 0x0902 2 (g + gucH2gCmds)
        let r2 = gucSelfCfg 0x0904 1 gucH2gBytes
        let r3 = gucSelfCfg 0x0906 2 (g + gucG2hDesc)
        let r4 = gucSelfCfg 0x0905 2 (g + gucG2hCmds)
        let r5 = gucSelfCfg 0x0907 1 gucG2hBytes
        let c = gucMmio gucAcControlCtb 1 0 0
        if r0 < 0 || r1 < 0 || r2 < 0 || r3 < 0 || r4 < 0 || r5 < 0 || c < 0 then 0 else 1

// Send gucMsg[0..n-1] (HXG) on the H2G ring; 1 = queued.
let gucCtSpace () =
    let desc = kAdd gucBlob (gucH2gDesc * 1<bytes>)
    let size = gucH2gBytes / 4
    (kRd32 desc 0<bytes> - kRd32 desc 4<bytes> - 1 + size) % size

let gucCtSend (typ: int) (n: int) =
    let desc = kAdd gucBlob (gucH2gDesc * 1<bytes>)
    let size = gucH2gBytes / 4
    let status = kRd32 desc 8<bytes>
    let head = kRd32 desc 0<bytes>
    let tail = kRd32 desc 4<bytes>
    dmaRmb ()
    if status <> 0 || head < 0 || head >= size || tail < 0 || tail >= size || n <= 0 || n >= size then 0
    else
    let space = (head - tail - 1 + size) % size
    if space < n + 1 then 0
    else
        let cmds = kAdd gucBlob (gucH2gCmds * 1<bytes>)
        gucFence <- (gucFence + 1) &&& 0xFFFF
        kWr32 cmds ((4 * tail) * 1<bytes>) ((gucFence <<< 16) ||| n)
        let mutable t = (tail + 1) % size
        let mutable i = 0
        while i < n do
            let v = if i = 0 then (typ <<< 28) ||| gucMsg.[0] else gucMsg.[i]
            kWr32 cmds ((4 * t) * 1<bytes>) v
            t <- (t + 1) % size
            i <- i + 1
        cpuSfence ()
        kWr32 desc 4<bytes> t
        cpuMfence ()
        gtWr gucRegHostIntr 1
        gucH2gSent <- gucH2gSent + 1
        1

let gucSend1 (ac: int) (a: int) =
    gucMsg.[0] <- ac
    gucMsg.[1] <- a
    gucCtSend gucTypeFast 2

let gucSend2 (ac: int) (a: int) (b: int) =
    gucMsg.[0] <- ac
    gucMsg.[1] <- a
    gucMsg.[2] <- b
    gucCtSend gucTypeFast 3

// ---- contexts ----
let gucCtxId (c: int) = c + 1

// __guc_action_register_context_v70 (guc_ctxt_registration_info)
let gucRegister (c: int) =
    let lrca = gtCtxLrcGgtt.[c] ||| (3 <<< 3) ||| 1 ||| (1 <<< 8)
    gucMsg.[0] <- gucAcRegister
    gucMsg.[1] <- 1                                          // CONTEXT_REGISTRATION_FLAG_KMD
    gucMsg.[2] <- gucCtxId c
    gucMsg.[3] <- gtEngClass gtCtxEng.[c]
    gucMsg.[4] <- 1                                          // logical instance mask
    gucMsg.[5] <- 0
    gucMsg.[6] <- 0
    gucMsg.[7] <- 0
    gucMsg.[8] <- 0
    gucMsg.[9] <- 0
    gucMsg.[10] <- lrca
    gucMsg.[11] <- 0
    gucCtSend gucTypeFast 12

// guc_context_policy_init_v70: quantum 1 ms, preemption timeout 100 ms,
// normal priority.
let gucPolicies (c: int) =
    gucMsg.[0] <- gucAcCtxPolicies
    gucMsg.[1] <- gucCtxId c
    gucMsg.[2] <- (0x2001 <<< 16) ||| 1
    gucMsg.[3] <- 1000
    gucMsg.[4] <- (0x2002 <<< 16) ||| 1
    gucMsg.[5] <- 100000
    gucMsg.[6] <- (0x2003 <<< 16) ||| 1
    gucMsg.[7] <- 2                                          // GUC_CLIENT_PRIORITY_NORMAL
    gucCtSend gucTypeFast 8

// New work for context c: its tail goes into the image, then the GuC is told.
// A context that had finished everything submitted before was idle: its
// hang clock starts now, not at the last service pass before the GT proc slept.
let gucSubmit (c: int) =
    let tl = gtCtxTl.[c]
    if fenceSeqGe (fenceTlCurrent tl) gucCtxSubSeq.[c] = 1 then gucCtxSince.[c] <- 0L<us>
    gucCtxSubSeq.[c] <- fenceTlLast tl
    gtCtxSubTail.[c] <- gtCtxTail.[c]
    kWr32 (gtCtxRegs c) ((ctxRingTail * 4) * 1<bytes>) gtCtxTail.[c]
    cpuSfence ()
    if gucCtxSt.[c] = 0 then
        // Reserve the entire registration sequence: a partial sequence must
        // never be retried as another REGISTER_CONTEXT.
        if gucCtSpace () >= 26 then
            let a = gucRegister c
            let b = gucPolicies c
            let d = gucSend2 gucAcModeSet (gucCtxId c) 1
            if a = 1 && b = 1 && d = 1 then
                gtCtxRetireHold.[c] <- 1
                gucCtxSt.[c] <- 1
        else gtCtxSubTail.[c] <- -1
    elif gucCtxSt.[c] = 1 then
        if gucSend1 gucAcSched (gucCtxId c) = 0 then gtCtxSubTail.[c] <- -1
    gtSubmits <- gtSubmits + 1

let gucKick (e: int) =
    let mutable c = 0
    while c < gtCtxMax do
        if gtCtxEng.[c] = e && gtCtxHasWork c = 1 then gucSubmit c
        c <- c + 1

// Take a context off the GuC (ban or close): disable, then deregister on
// MODE_DONE.
let private gucControlStage c stage =
    gucCtxSt.[c] <- stage
    let limit = deadlineInUs (gtUs gtHangUs)
    gucControlLimit.[c] <- limit
    gucHangDue <- deadlineEarliest gucHangDue limit

let gucRetire (c: int) =
    if gucCtxSt.[c] = 1 then
        gucControlStage c (if gucSend2 gucAcModeSet (gucCtxId c) 0 = 1 then 2 else 5)


// ---- G2H (ct_handle_event / ct_handle_response) ----
let gucOnModeDone (id: int) (en: int) =
    let c = id - 1
    if c >= 0 && c < gtCtxMax && en = 0 && gucCtxSt.[c] = 2 then
        gucControlStage c (if gucSend1 gucAcDeregister id = 1 then 3 else 4)

let gucOnDeregDone (id: int) =
    let c = id - 1
    if c >= 0 && c < gtCtxMax then
        gucCtxSt.[c] <- 0
        gtCtxRetireHold.[c] <- 0
        if gtCtxBanned.[c] = 1 then fenceTimelineBan gtCtxTl.[c] gtCtxBanFrom.[c]

let gucOnCtxReset (id: int) =
    let c = id - 1
    gucCtxResets <- gucCtxResets + 1
    gtResets <- gtResets + 1
    gpuFenceChanged ()
    putS "[GT-GUC] GuC reset the engine of ctx "
    putd c
    nl ()
    if c >= 0 && c < gtCtxMax then
        if gtCtxUsed.[c] = 1 then gtCtxBan c "GuC engine reset"

let gucMsgRead (cmds: KPtr) (p: int) (size: int) (k: int) =
    kRd32 cmds ((4 * ((p + k) % size)) * 1<bytes>)

let gucOnMsg (p: int) (n: int) (size: int) (cmds: KPtr) =
    let hxg = gucMsgRead cmds p size 0
    let typ = (hxg >>> 28) &&& 7
    let ac = hxg &&& 0xFFFF
    gucG2hSeen <- gucG2hSeen + 1
    if typ = gucTypeFail then
        gucFails <- gucFails + 1
        gtHex "[GT-GUC] H2G failed: " hxg
        nl ()
    elif typ = gucTypeEvent && ac = gucAcModeDone && n >= 3 then gucOnModeDone (gucMsgRead cmds p size 1) (gucMsgRead cmds p size 2)
    elif typ = gucTypeEvent && ac = gucAcDeregDone && n >= 2 then gucOnDeregDone (gucMsgRead cmds p size 1)
    elif typ = gucTypeEvent && ac = gucAcCtxReset && n >= 2 then gucOnCtxReset (gucMsgRead cmds p size 1)

let gucG2hPoll () =
    let desc = kAdd gucBlob (gucG2hDesc * 1<bytes>)
    let cmds = kAdd gucBlob (gucG2hCmds * 1<bytes>)
    let size = gucG2hBytes / 4
    let status = kRd32 desc 8<bytes>
    let tail = kRd32 desc 4<bytes>
    dmaRmb ()
    let mutable head = kRd32 desc 0<bytes>
    if status = 0 && tail >= 0 && tail < size && head >= 0 && head < size then
        let mutable guard = 0
        let mutable valid = true
        while valid && head <> tail && guard < 256 do
            let avail = (tail - head + size) % size
            let hdr = kRd32 cmds ((4 * head) * 1<bytes>)
            let n = hdr &&& 0xFF
            if 1 + n > avail then valid <- false
            else
                if n > 0 then gucOnMsg ((head + 1) % size) n size cmds
                head <- (head + 1 + n) % size
                guard <- guard + 1
        kWr32 desc 0<bytes> head

// ---- hang check per context (the GuC owns the engines) ----
let gucHangOne (c: int) =
    let seq = fenceTlCurrent gtCtxTl.[c]
    if gtJobOldest c < 0 then gucCtxSince.[c] <- 0L<us>
    else
        if seq <> gucCtxSeq.[c] || gucCtxSince.[c] = 0L<us> then
            gucCtxSeq.[c] <- seq
            gucCtxSince.[c] <- gtNow ()
        let limit = lyrDeadlineAt gucCtxSince.[c] (gtUs gtHangUs)
        if deadlinePassed limit then
            gtCtxBan c "hang (no progress)"
            gucRetire c
        else gucHangDue <- deadlineEarliest gucHangDue limit

// A banned context still enabled at the GuC: take it off.
let gucCtxCheck (c: int) =
    if gucCtxSt.[c] >= 2 then
        // Only a transition starts a timeout. On loss of the completion
        // keep the DMA hold until a real late response, never resubmit it.
        if gucCtxSt.[c] = 4 && gucSend1 gucAcDeregister (gucCtxId c) = 1 then gucControlStage c 3
        elif gucCtxSt.[c] = 5 && gucSend2 gucAcModeSet (gucCtxId c) 0 = 1 then gucControlStage c 2
        let due = gucControlLimit.[c]
        if deadlinePassed due then
            gucControlLimit.[c] <- deadlineNever
            gucLog "context retirement timed out; retaining DMA\n"
        else gucHangDue <- deadlineEarliest gucHangDue due
    elif gtCtxBanned.[c] = 0 then gucHangOne c
    elif gucCtxSt.[c] = 1 then gucRetire c

let gucService () =
    gucHangDue <- deadlineNever
    gucG2hPoll ()
    let mutable e = 0
    while e < gtEngCount do
        gucKick e
        e <- e + 1
    let mutable c = 0
    while c < gtCtxMax do
        if gtCtxUsed.[c] = 1 then gucCtxCheck c
        c <- c + 1

// The GT proc's service pass: gt_intel.fs gtService, plus the GuC side.
let gtSvc () =
    gtService ()
    if gtGuc = 1 then
        let before = gpuFenceEpoch ()
        gucService ()
        // DEREGISTER_DONE may have just released the last DMA hold.
        if before <> gpuFenceEpoch () then
            gtRetire ()
            gpuBoReap ()
            if gtAnyBusy () = 0 then gtPark ()

// A G2H interrupt can cover more than one bounded drain. Recheck the
// producer index after publishing head and before sleeping on that IRQ.
let gucHasEvents () =
    if gtGuc = 0 then false
    else
        let desc = kAdd gucBlob (gucG2hDesc * 1<bytes>)
        kRd32 desc 0<bytes> <> kRd32 desc 4<bytes>

// gt_proc close path: a context is reusable once the GuC has let it go.
let gtGucCtxIdle (c: int) =
    if gtJobOldest c >= 0 then 0
    elif gucCtxSt.[c] = 1 then
        gucRetire c
        0
    elif gucCtxSt.[c] = 0 then 1
    else 0

// ---- bring-up (__uc_init_hw) ----
let gucFreeGgtt (g: int) (h: int) =
    if h <> 0 then
        gtGgttUnmap g (bufCap h / 4096)
        bufRelease h

let gucFreeFw (o: int[]) =
    if o.[1] <> 0 then
        gucFreeGgtt o.[0] o.[1]
        o.[0] <- 0
        o.[1] <- 0
        o.[2] <- 0

let gucBoot did rev (ads: int) =
    if gucSanitize () = 0 then
        gucLog "GuC reset failed\n"
        0
    else
        let hd = if gucFwH.[2] > 0 then gucDma gucFwH 0 gucHucUkernel else 1
        if hd = 0 then
            gucLog "HuC DMA timeout\n"
            0
        else
            gucPrepareXfer ()
            gucWriteParams did rev ads
            gucXferRsa ()
            let gd = gucDma gucFwG 0x2000 gucUosMove
            if gd = 0 then
                gucLog "uC DMA timeout\n"
                0
            else gucWaitBoot ()

let gucHucAuth () =
    if gucFwH.[2] > 0 then
        gucMsg.[0] <- gucAcAuthHuc
        gucMsg.[1] <- gucFwH.[0] + gucFwH.[3]
        let _ = gucCtSend gucTypeRequest 2
        let ok = gtWaitReg gucRegHucInfo 1 1 50000
        gucHuc <- ok
        gucLog (if ok = 1 then "HuC authenticated\n" else "HuC authentication failed\n")

// Called in the GT proc after gtInit (engines idle, nothing submitted yet).
let gtGucBringUp useIrq did rev (client: FwClient) (gucName: string) (hucName: string) =
    gtUnpark ()
    let loadedG = gucFwLoad client gucName gucFwG
    let okG = if loadedG = 1 && gucFwG.[4] = 256 then 1 else 0
    let okH = if okG = 1 then gucFwLoad client hucName gucFwH else 0
    if okG = 0 then
        gucFreeFw gucFwG
        gucLog "no GuC firmware: execlists submission\n"
    else
        let ads = gtAllocGgtt 16384 gucH
        let adsH = if ads <> 0 then gucH.[0] else 0
        if ads <> 0 && adsH <> 0 then
            gucInitAds (bufAddrPtr adsH) ads gtEngCount (gtEngCtxPages GT_RCS * 4096) (gtEngCtxPages GT_BCS * 4096) (if gtEngCount > GT_VCS then gtEngCtxPages GT_VCS * 4096 else 0)
        let w = gucWopcmInit ()
        let b = if w = 1 && ads <> 0 then gucBoot did rev ads else 0
        let ct = if b = 1 then gucCtEnable () else 0
        if ct = 0 then
            if gucSanitize () = 1 then
                gucLog "bring-up failed: execlists submission\n"
                gucFreeGgtt gucBlobGgtt gucBlobH
                gucBlobH <- 0
                gucBlob <- kptrNull
                gucBlobGgtt <- 0
                gucFreeGgtt ads adsH
                gucFreeFw gucFwH
                gucFreeFw gucFwG
            else
                // The uC may still DMA. Keep its mappings and refuse GT work
                // rather than reuse them underneath a live device.
                gucLog "reset failed: GT unavailable\n"
                gtUp <- 0
        else
            // gen11_enable_guc_interrupts: GUC2HOST (bit 15 of the GuC's
            // half) raises GT_INTR_DW0 bit 25; the GT ISR acks it through the
            // identity register like an engine bit and wakes this proc.
            if useIrq then
                gtWr gucRegSgEnable (1 <<< 31)
                gtWr gucRegSgMask 0x7FFFFFFF
            gucHucAuth ()
            gtGuc <- 1
            gucUp <- 1
            putS "[GT-GUC] GuC running: submission via GuC (fw "
            putd gucFwG.[2]
            putS " B, HuC "
            putd okH
            putS ")\n"
    gtPark ()
