/// Display power management: the DC state machine the DMC firmware runs
/// (DC5 / DC6 entry and exit, DC9), and the glue between the register
/// interface and the DMC / PSR models (Dmc.fs, Psr.fs).
///
/// DC_STATE_EN (0x45504, in PG0) is the driver's *permission*; the DMC
/// enters a DC state on its own when the display is idle:
///   * the main DMC firmware is loaded (program, stack, handler table);
///   * DC_STATE_EN allows DC5 (bits 1:0 = 1) or DC6 (= 2);
///   * the power wells above PG1 are off (display 12: PW_3+, i915
///     assert_can_enable_dc5 "high_pg"; display 13: PW_2);
///   * no pipe is fetching: every enabled pipe is in a link-off PSR state.
/// DC6 passes through DC5, so both DMC debug counters advance.  In DC5/6
/// PG1 is off and its context is saved by the DMC; any access to a PG1+
/// register (the display engine 0x40000..0x7FFFF, outside the PG0
/// power-control and interrupt-master registers) makes the hardware exit
/// to DC0 first, and the DMC restores the context it owns (pre-Xe2 has no
/// DMC wakelock).  What the DMC does not restore is lost (Dmc.losePg1;
/// ADL-S also drops the main-DMC HRR handler, i915 fixup_dmc_evt).
/// Writing a DC_STATE_EN value that disallows the current state exits
/// synchronously.
///
/// DC9 (DC_STATE_EN bit 3, written by bxt_enable_dc9 with PW1 and all
/// wells off before runtime suspend) powers PG0 down: the DMC program and
/// its registers are lost; i915 reloads them (intel_dmc_load_program) on
/// resume after bxt_disable_dc9.
module FakeGpu.PowerMgmt

open FakeGpu.Regs

let private DC_ENTRY_NS = 200_000L         // DMC idle detection + PG1 save
let private pwState (g: Gpu) (idx: int) = g.U32 0x45404 &&& (1u <<< (2 * idx)) <> 0u

/// xelpd (ADL-P) and xelpdp (MTL) share the PWR_WELL_CTL layout: PW_1,
/// PW_2, PW_A..PW_D at idx 5..8 holding pipes A..D (intel_display_power_map.c).
let xelpdLayout (g: Gpu) =
    g.Desc.PowerWells = Platform.XelpdWells || g.Desc.PowerWells = Platform.XelpdpWells

let private log (g: Gpu) (s: string) =
    let p = g.Pm
    if p.LogCount < 400 then
        p.LogCount <- p.LogCount + 1
        g.Log("[vfio-fakegpu] i915 dc " + s)

/// Registers in PG0 / outside the display engine: accessing them does not
/// wake the display from DC5/6.
let private pg0 (reg: int) =
    reg < 0x40000 || reg >= 0x80000                         // GT, PCH/SDE, DMC, GGTT ...
    || (reg >= 0x45400 && reg < 0x45540)                    // PWR_WELL_CTL*, DC_STATE_EN/DEBUG
    || (reg >= 0x44200 && reg < 0x44240)                    // DE interrupt master (gen11: in GU)
    || (reg >= 0x5F000 && reg < 0x60000)                    // pipe DMC (display 13: PG0)

/// DC5/6 entry conditions, except the delay.
let eligible (g: Gpu) =
    let en = g.U32 Dmc.DC_STATE_EN
    let allow = en &&& 3u
    allow <> 0u && en &&& Dmc.DC_STATE_EN_DC9 = 0u && Dmc.mainLoaded g
    && (if g.Desc.PowerWells = Platform.SklWells then not (pwState g 15)
        elif xelpdLayout g then not (pwState g 1)
        else not (pwState g 2 || pwState g 3 || pwState g 4))
    && Seq.forall (fun p -> not g.Pipes.[p].Enabled || Psr.deep g p) [ 0..3 ]

// ------------------------------------------------- context loss

/// Display register ranges whose power-on values are kept (reset image).
let private imageRanges =
    [ 0x40000, 0x80000          // display engine
      0x160000, 0x170000 ]      // combo PHYs A, C, D, E (B is at 0x6C000)

/// Capture the power-on register values (call after the BAR is initialised
/// and before seed state is applied).
let captureReset (g: Gpu) =
    let img = g.Pm.ResetImage
    img.Clear()
    for page in g.Bar0.PageNumbers do
        let b = int page * 4096
        if List.exists (fun (lo, hi) -> b >= lo && b < hi) imageRanges then
            for off in b .. 4 .. b + 4092 do
                let v = g.U32 off
                if v <> 0u then img.[off] <- v
    g.Pm.WellState <- g.U32 0x45404 &&& 0x55555555u

let private resetValue (g: Gpu) (reg: int) =
    match g.Pm.ResetImage.TryGetValue reg with
    | true, v -> v
    | _ -> 0u

/// Return [lo, hi) to its power-on values.
let private loseRange (g: Gpu) (lo: int) (hi: int) =
    for page in g.Bar0.PageNumbers do
        let b = int page * 4096
        if b + 4096 > lo && b < hi then
            for off in max lo b .. 4 .. min hi (b + 4096) - 4 do
                let r = resetValue g off
                if g.U32 off <> r then g.Put(off, r)
    for KeyValue(off, v) in g.Pm.ResetImage do
        if off >= lo && off < hi && g.U32 off <> v then g.Put(off, v)

let private loseReg (g: Gpu) (reg: int) = loseRange g reg (reg + 4)

/// DE interrupt units (ISR +0, IMR +4, IIR +8, IER +C): the mask, identity
/// and enable registers lose their programming; the ISRs follow the live
/// event/pin state (vblank, hotplug live status) and are never "lost".
let private loseIrqUnits (g: Gpu) (lo: int) (hi: int) =
    for r in lo .. 16 .. hi - 16 do loseRange g (r + 4) (r + 16)

/// Combo PHY register blocks and their PHY_MISC (ICL_PHY_MISC 0x64C00 + 4 n):
/// ADL-S A..E, ADL-P A..B (intel_combo_phy_regs.h _ICL_COMBOPHY).
let private comboPhys (g: Gpu) =
    Platform.comboPhys g.Desc

let private loseComboPhy (g: Gpu) (phy: int) =
    let b = (comboPhys g).[phy]
    loseRange g b (b + 0x1000)
    loseReg g (0x64C00 + 4 * phy)

/// DC5/DC6: the DMC restores the context it saved (PG1 in DC6), combo PHY A included,
/// but not the other combo PHYs (i915 gen9_disable_dc_states: "DMC retains
/// HW context only for port A, the other combo PHY's HW context for port B
/// is lost after DC transitions", restored by intel_combo_phy_init).
let private loseDc56 (g: Gpu) =
    for phy in 1 .. (comboPhys g).Length - 1 do loseComboPhy g phy

/// DC9 (display core power down): what i915 restores on DC9 exit is lost --
/// icl_display_core_init(resume): PCH reset handshake (HSW_NDE_RSTWRN_OPT),
/// all combo PHYs, CDCLK (CDCLK_CTL, DE PLL), DBUF (DBUF_CTL_S0..3), MBUS
/// (MBUS_ABOX*_CTL, MBUS_CTL), BW_BUDDY, DMC, GEN11_CHICKEN_DCPR_2,
/// XELPD_DISPLAY_ERR_FATAL_MASK; intel_irq_resume: the display interrupt
/// units; intel_hpd_init: TC/TBT hotplug control; skl_watermark_ipc_update:
/// DISP_ARB_CTL2.
let private loseDc9 (g: Gpu) =
    Dmc.losePg0 g
    for phy in 0 .. (comboPhys g).Length - 1 do loseComboPhy g phy
    for r in [ 0x46408; 0x46000; 0x46070; 0x45008; 0x44FE8; 0x44300; 0x44304
               0x45038; 0x45048; 0x4504C; 0x4438C; 0x45130; 0x45134; 0x45140; 0x45144
               0x46434; 0x4421C; 0x44030; 0x44038; 0x45004 ] do
        loseReg g r
    loseIrqUnits g 0x44400 0x44480                           // DE pipe/port/misc/hpd IMR/IIR/IER

/// Pipe interrupt and pipe/transcoder/plane state of `pipe` lost with its
/// power well (i915 re-inits the interrupt unit in
/// gen8_irq_power_well_post_enable and reprograms the pipe on modeset).
let private losePipe (g: Gpu) (pipe: int) =
    loseIrqUnits g (0x44400 + 0x10 * pipe) (0x44410 + 0x10 * pipe)
    loseRange g (0x60000 + 0x1000 * pipe) (0x61000 + 0x1000 * pipe)
    loseRange g (0x68000 + 0x800 * pipe) (0x68800 + 0x800 * pipe)    // pipe scalers
    loseRange g (0x70000 + 0x1000 * pipe) (0x71000 + 0x1000 * pipe)
    g.Pm.Psr.[pipe].Reset()
    g.Pm.FbcCleanFrames.[min pipe 1] <- 0
    Irq.updateLine g

/// Pipes powered by PWR_WELL_CTL index `idx`.  ADL-S (tgl_power_wells_main):
/// PW_3/4/5 (idx 2..4) = pipes B..D; pipe A is in PW_1 (lost only in DC9).
/// ADL-P (xelpd): PW_A..PW_D (idx 5..8) = pipes A..D.
let private pipesOfWell (g: Gpu) (idx: int) =
    if g.Desc.PowerWells = Platform.SklWells then (if idx = 15 then [ 1; 2 ] else [])
    elif xelpdLayout g then (if idx >= 5 && idx <= 8 then [ idx - 5 ] else [])
    elif idx >= 2 && idx <= 4 then [ idx - 1 ]
    else []

let private wellsChanged (g: Gpu) =
    let now = g.U32 0x45404 &&& 0x55555555u
    let was = g.Pm.WellState
    g.Pm.WellState <- now
    for idx in 0..15 do
        let bit = 1u <<< (2 * idx)
        if was &&& bit <> 0u && now &&& bit = 0u then
            let pipes = pipesOfWell g idx
            for p in pipes do
                if not g.Pipes.[p].Enabled then losePipe g p
            if not pipes.IsEmpty then
                log g ("power well idx " + string idx + " off: pipe " + String.concat "," (pipes |> List.map pipeName) + " context lost")

let private enterDc (g: Gpu) (dc: int) =
    let p = g.Pm
    p.Dc <- dc
    p.Dc5Count <- p.Dc5Count + 1u
    if dc = 6 then
        p.Dc6Count <- p.Dc6Count + 1u
        Dmc.losePg1 g
        if g.Desc.Dc6LosesHrrHandler then
            // ADL-S: the main DMC HRR (vblank A) handler is not restored
            // after DC6 (i915 fixup_dmc_evt zeroes it up front).
            for n in 0..7 do
                let ctl = 0x8F034 + 4 * n
                let id = (g.U32 ctl >>> 8) &&& 0xFFu
                if id = 0x32u || id = 0x2Eu then
                    g.Put(ctl, 0u)
                    g.Put(0x8F004 + 4 * n, 0u)
    loseDc56 g
    Psr.onDcEntry g
    log g ("enter DC" + string dc + " (DC5 count " + string p.Dc5Count + ", DC6 count " + string p.Dc6Count + ")")

let private exitDc (g: Gpu) (why: string) =
    let p = g.Pm
    if p.Dc = 5 || p.Dc = 6 then
        if p.LogCount < 400 then log g ("exit DC" + string p.Dc + " (" + why + ")")
        p.Dc <- 0
        p.EligibleSinceNs <- -1L

/// Bring the DC state machine up to the current model time.
let update (g: Gpu) =
    let p = g.Pm
    Psr.settle g
    if p.Dc = 0 then
        if eligible g then
            if p.EligibleSinceNs < 0L then p.EligibleSinceNs <- g.CurNs
            elif g.CurNs - p.EligibleSinceNs >= DC_ENTRY_NS then
                enterDc g (if g.U32 Dmc.DC_STATE_EN &&& 3u = Dmc.DC_STATE_EN_UPTO_DC6 then 6 else 5)
        else p.EligibleSinceNs <- -1L
    elif (p.Dc = 5 || p.Dc = 6) && not (eligible g) then exitDc g "idle condition ended"

let private dcStateWrite (g: Gpu) (old: uint32) (v: uint32) =
    let p = g.Pm
    // DC_STATE_DC3CO_STATUS (29) is status: software can only clear it.
    let v = (v &&& ~~~(1u <<< 29)) ||| (old &&& v &&& (1u <<< 29))
    g.Put(Dmc.DC_STATE_EN, v)
    let allow = v &&& 3u
    if (p.Dc = 6 && allow <> Dmc.DC_STATE_EN_UPTO_DC6) || (p.Dc = 5 && allow = 0u) then
        exitDc g ("DC_STATE_EN=0x" + v.ToString("x8"))
    if v &&& Dmc.DC_STATE_EN_DC9 <> 0u && old &&& Dmc.DC_STATE_EN_DC9 = 0u then
        // bxt_enable_dc9: entered with PW1 off (icl_display_core_uninit).
        if not (pwState g 0) then
            p.Dc <- 9
            loseDc9 g
            log g "enter DC9 (DMC program and registers lost)"
        else log g "DC9 allowed with PW1 still on: not entered"
    elif v &&& Dmc.DC_STATE_EN_DC9 = 0u && p.Dc = 9 then
        p.Dc <- 0
        log g "exit DC9"
    p.EligibleSinceNs <- -1L
    update g

/// Called before every register access (`reg`): wake from DC5/6 on a
/// PG1+ access.
let access (g: Gpu) (reg: int) =
    Rc6.access g reg
    Freq.update g
    update g
    let p = g.Pm
    if (p.Dc = 5 || p.Dc = 6) && not (pg0 reg) then
        exitDc g ("access 0x" + reg.ToString("x5"))
    if p.Dc = 0 && not (pg0 reg) then p.EligibleSinceNs <- -1L

// ------------------------------------------------- pcode: memory / SAGV

/// The memory subsystem behind the display, as pcode reports it
/// (ICL_PCODE_MEM_SUBSYSYSTEM_INFO): a board with SAGV enabled in the
/// BIOS, so pcode advertises several QGV points and the display can mask
/// them (ICL_PCODE_SAGV_DE_MEM_SS_CONFIG).  ADL-S: dual-channel DDR4-3200
/// with 4 QGV points (DDR4-2133..3200) and 3 PSF GV points.  ADL-P:
/// LPDDR5-4800, 4 channels (x16 subchannels), 4 QGV points, 3 PSF points.
/// QGV point: (dclk in 16.667 MHz units, tRP, tRCD, tRDPRE, tRAS) in dclk.
let private qgvPoints (g: Gpu) = g.Desc.QgvPoints
let private psfPoints = [| 0x20u; 0x30u; 0x40u |]

let private reportWmLatency (g: Gpu) =
    if g.Pm.Reported.Add "wm_latency_served" then
        let values = String.concat " " (g.Desc.WmLatencyUs |> Array.map string)
        g.Log($"[vfio-fakegpu] i915 wm latency served (us): {values} platform={g.Desc.Name}")

let private pcodeDone (g: Gpu) (mbox: uint32) (err: uint32) =
    g.Put(I915_PCU_MAILBOX, (mbox &&& ~~~(I915_PCU_READY ||| 0xFFu)) ||| err)

/// GEN9_PCODE_READ_MEM_LATENCY (skl_read_wm_latency): DATA, not the
/// mailbox parameters, selects the four-byte group. i915 always requests
/// both groups, even on six-level parts. Return zero for unused levels.
let internal readWmLatency (g: Gpu) (v: uint32) =
    let group = g.U32 I915_PCU_DATA
    if g.Desc.MemInfoMmio then pcodeDone g v 0xFFu // GEN6_PCODE_UNIMPLEMENTED_CMD
    elif group > 1u then pcodeDone g v 3u          // GEN7_PCODE_ILLEGAL_DATA
    else
        let wm = g.Desc.WmLatencyUs
        let first = int group * 4
        let mutable data = 0u
        for i in first .. min (first + 3) (wm.Length - 1) do
            data <- data ||| (uint32 wm.[i] <<< (8 * (i - first)))
        g.Put(I915_PCU_DATA, data)
        pcodeDone g v 0u
        reportWmLatency g

/// pcode commands of the memory subsystem / SAGV; other commands are left
/// to Display (returns false).
let private pcode (g: Gpu) (v: uint32) : bool =
    let cmd = v &&& 0xFFu
    let p1 = (v >>> 8) &&& 0xFFu
    let p2 = (v >>> 16) &&& 0xFFu
    if v &&& I915_PCU_READY = 0u then false
    elif cmd = 0x06u then readWmLatency g v; true
    elif g.Desc.DisplayVer = 9 && cmd = 0x21u then
        // GEN9_PCODE_SAGV_CONTROL: unlike ICL's QGV masks this is a
        // binary request. DATA bit 0 reports completion of the freeze.
        match g.U32 I915_PCU_DATA with
        | (0u | 3u) as req ->
            g.Pm.SagvDisabled <- (req = 0u)
            g.Put(I915_PCU_DATA, if g.Pm.SagvDisabled then 1u else 0u)
            pcodeDone g v 0u
        | _ -> pcodeDone g v 3u // GEN7_PCODE_ILLEGAL_DATA
        true
    elif g.Desc.DisplayVer = 9 && (cmd = 0x0Du || cmd = 0x0Eu || cmd = 0x23u) then
        pcodeDone g v 0xFFu // no ICL memory subsystem or Gen12 block-time query
        true
    elif not (cmd = 0x0Du || cmd = 0x0Eu || cmd = 0x23u) then false
    else
        let pts = qgvPoints g
        match cmd with
        | 0x0Du when p1 = 0u ->
            let dtype, chans = g.Desc.DramType, g.Desc.DramChannels
            g.Put(I915_PCU_DATA, dtype ||| (chans <<< 4) ||| (uint32 pts.Length <<< 8) ||| (uint32 psfPoints.Length <<< 12))
            pcodeDone g v 0u
        | 0x0Du when p1 = 1u && int p2 < pts.Length ->
            let (dclk, trp, trcd, trdpre, tras) = pts.[int p2]
            g.Put(I915_PCU_DATA, dclk ||| (trp <<< 16) ||| (trcd <<< 24))
            g.Put(I915_PCU_DATA1, trdpre ||| (tras <<< 8))
            pcodeDone g v 0u
        | 0x0Du when p1 = 2u ->
            g.Put(I915_PCU_DATA, psfPoints |> Array.mapi (fun i c -> c <<< (8 * i)) |> Array.fold (|||) 0u)
            pcodeDone g v 0u
        | 0x0Du -> pcodeDone g v 0xFFu                       // GEN6_PCODE_UNIMPLEMENTED_CMD
        | 0x0Eu ->
            // Request: QGV points to mask in 7:0, PSF GV points in 10:8.
            // Reply (DATA): QGV status 1:0, PSF status 3:2 (0 = safe, 2 =
            // rejected).  Masking every advertised point is rejected.
            let req = g.U32 I915_PCU_DATA
            let qgvAll = (1u <<< pts.Length) - 1u
            let psfAll = (1u <<< psfPoints.Length) - 1u
            let q = req &&& 0xFFu &&& qgvAll
            let pf = (req >>> 8) &&& 7u &&& psfAll
            let rej = (if q = qgvAll then 2u else 0u) ||| (if pf = psfAll then 8u else 0u)
            if rej = 0u then
                if g.Pm.QgvMask <> (req &&& 0x7FFu) then
                    if g.Pm.LogCount < 400 then
                        g.Pm.LogCount <- g.Pm.LogCount + 1
                        g.Log("[vfio-fakegpu] i915 pcode SAGV QGV mask 0x" + q.ToString("x") + " PSF mask 0x" + pf.ToString("x")
                              + (if q = qgvAll - (1u <<< (pts.Length - 1)) then " (SAGV off: fixed at the top point)" else ""))
                g.Pm.QgvMask <- req &&& 0x7FFu
            else Lint.report g "pcode_qgv_rejected" I915_PCU_DATA ("SAGV_DE_MEM_SS_CONFIG request 0x" + req.ToString("x") + " masks every advertised point")
            g.Put(I915_PCU_DATA, rej)
            pcodeDone g v 0u
        | _ ->
            g.Put(I915_PCU_DATA, g.Desc.SagvBlockUs)
            pcodeDone g v 0u
        true

// ------------------------------------------------- display 14 (MTL)

/// Memory subsystem info over MMIO (display 14+; it replaces the pcode
/// ICL_PCODE_MEM_SUBSYSYSTEM_INFO query, intel_dram.c xelpdp_get_dram_info,
/// intel_bw.c mtl_read_qgv_point_info).  Read-only, filled by the memory
/// controller firmware at boot:
///   MTL_MEM_SS_INFO_GLOBAL 0x45700: DDR type 3:0, populated channels 7:4,
///     enabled QGV points 11:8 (no PSF GV points on display 14).
///   MTL_MEM_SS_INFO_QGV_POINT_LOW(n) 0x45710 + 8n: tRCD 31:24, tRP 23:16,
///     DCLK 15:0 (16.667 MHz units); _HIGH(n) +4: tRAS 16:8, tRDPRE 7:0.
/// One enabled point means SAGV is not controlled (intel_bw.c): i915 then
/// sends no SAGV / QGV-restrict requests.
let MTL_MEM_SS_INFO_GLOBAL = 0x45700
let MTL_MEM_SS_INFO_QGV_POINT = 0x45710

let private memInfoRead (g: Gpu) (reg: int) : uint32 option =
    if g.Desc.DisplayVer = 9 then
        // MCHBAR mirror: KBL ULT board geometry (bat-kbl-2), DDR4,
        // one 4 GiB single-rank x16 DIMM per channel, S slots empty.
        match reg with
        | 0x145000 -> Some g.Desc.DramType
        | 0x14500C | 0x145010 -> Some ((1u <<< 8) ||| 4u)
        | _ -> None
    elif not g.Desc.MemInfoMmio then None
    else
        let pts = g.Desc.QgvPoints
        if reg = MTL_MEM_SS_INFO_GLOBAL then
            Some ((g.Desc.DramType &&& 0xFu) ||| ((g.Desc.DramChannels &&& 0xFu) <<< 4) ||| ((uint32 pts.Length &&& 0xFu) <<< 8))
        elif reg >= MTL_MEM_SS_INFO_QGV_POINT && reg < MTL_MEM_SS_INFO_QGV_POINT + 8 * 8 && reg &&& 3 = 0 then   // I915_NUM_QGV_POINTS = 8
            let n = (reg - MTL_MEM_SS_INFO_QGV_POINT) / 8
            if n >= pts.Length then Some 0u
            else
                let (dclk, trp, trcd, trdpre, tras) = pts.[n]
                if (reg - MTL_MEM_SS_INFO_QGV_POINT) % 8 = 0 then Some ((dclk &&& 0xFFFFu) ||| ((trp &&& 0xFFu) <<< 16) ||| ((trcd &&& 0xFFu) <<< 24))
                else Some ((trdpre &&& 0xFFu) ||| ((tras &&& 0x1FFu) <<< 8))
        elif reg = 0x4578C then Some g.Desc.SagvBlockUs // MTL_LATENCY_QCLK_SAGV 12:0
        elif reg >= 0x45780 && reg <= 0x45788 && reg &&& 3 = 0 then
            // MTL_LATENCY_LPx_LPy: even level 12:0, odd level 28:16 (us).
            let lat i = uint32 g.Desc.WmLatencyUs.[i] &&& 0x1FFFu
            let l = 2 * ((reg - 0x45780) / 4)
            if l = 0 then reportWmLatency g
            Some (lat l ||| (lat (l + 1) <<< 16))
        else None

/// PM Demand (display 14+, intel_pmdemand.c): the display tells the Punit
/// what it needs (QGV point / bandwidth, voltage index, active pipes, DBUF
/// slices and PHYs in XELPDP_INITIATE_PMDEMAND_REQUEST(0) 0x45230; CDCLK,
/// max DDI clock, scalers and PLLs in REQUEST(1) 0x45234) and sets
/// REQ_ENABLE (REQUEST(1) bit 31).  The Punit applies the request, clears
/// REQ_ENABLE (and the in-flight status, GEN12_DCPR_STATUS_1 bit 26) and
/// answers with DE_MISC IIR bit 3 XELPDP_PMDEMAND_RSP.  i915 waits 10 ms
/// for both (drm_WARN in check_prev_transaction, drm_err "timed out waiting
/// for Punit PM Demand Response").  The Punit has no reason to refuse or
/// time out here (RSPTOUT_ERR, bit 27, and RM_TIMEOUT, bit 29, are never
/// raised); the request completes at once.
let XELPDP_PMDEMAND_REQUEST0 = 0x45230
let XELPDP_PMDEMAND_REQUEST1 = 0x45234
let XELPDP_PMDEMAND_REQ_ENABLE = 1u <<< 31
let GEN12_DCPR_STATUS_1 = 0x46440
let XELPDP_PMDEMAND_INFLIGHT = 1u <<< 26
let XELPDP_PMDEMAND_RSP = 1u <<< 3
let private DE_MISC_IMR = 0x44464

let private pmDemandWrite (g: Gpu) (v: uint32) =
    g.Put(XELPDP_PMDEMAND_REQUEST1, v &&& ~~~XELPDP_PMDEMAND_REQ_ENABLE)
    if v &&& XELPDP_PMDEMAND_REQ_ENABLE <> 0u then
        let r0 = g.U32 XELPDP_PMDEMAND_REQUEST0
        let qgv = int ((r0 >>> 8) &&& 0xFu)
        if g.Opts.HwLint && qgv >= max 1 g.Desc.QgvPoints.Length then
            Lint.report g "pmdemand_qgv_index" XELPDP_PMDEMAND_REQUEST0
                ("PM Demand QCLK_GV_INDEX " + string qgv + " but only " + string g.Desc.QgvPoints.Length + " QGV point(s) are enabled")
        g.Pm.PmDemandCount <- g.Pm.PmDemandCount + 1
        if g.Pm.LogCount < 400 then
            log g ("PM Demand request 0x" + r0.ToString("x8") + " 0x" + v.ToString("x8") + " -> Punit ack (#" + string g.Pm.PmDemandCount + ")")
        g.Put(GEN12_DCPR_STATUS_1, g.U32 GEN12_DCPR_STATUS_1 &&& ~~~XELPDP_PMDEMAND_INFLIGHT)
        if g.U32 DE_MISC_IMR &&& XELPDP_PMDEMAND_RSP = 0u then
            g.Put(I915_DE_MISC_IIR, g.U32 I915_DE_MISC_IIR ||| XELPDP_PMDEMAND_RSP)
        Irq.updateLine g

/// AUX power wells on xelpdp (intel_display_power_well.c xelpdp_aux_power_well_*):
/// no PWR_WELL_CTL_AUX; the request is XELPDP_DP_AUX_CH_CTL bit 19
/// (POWER_REQUEST) of the channel itself and the state is bit 18
/// (POWER_STATUS, read-only), which follows the request (i915 sleeps a fixed
/// 600 us and then checks it: "power well ... state mismatch" otherwise).
let private AUX_POWER_REQUEST = 1u <<< 19
let private AUX_POWER_STATUS = 1u <<< 18

let private auxPowerMirror (g: Gpu) (reg: int) =
    let v = g.U32 reg
    let st = if v &&& AUX_POWER_REQUEST <> 0u then AUX_POWER_STATUS else 0u
    if v &&& AUX_POWER_STATUS <> st then g.Put(reg, (v &&& ~~~AUX_POWER_STATUS) ||| st)

/// Register write owned by the power-management models.
let write (g: Gpu) (reg: int) (old: uint32) (v: uint32) : bool =
    Rc6.beforeWrite g reg
    if reg = Dmc.DC_STATE_EN then dcStateWrite g old v; true
    elif reg = I915_PCU_MAILBOX && pcode g v then true
    elif reg = XELPDP_PMDEMAND_REQUEST1 && g.Desc.DisplayVer >= 14 then pmDemandWrite g v; true
    elif (g.Desc.MemInfoMmio || g.Desc.DisplayVer = 9) && memInfoRead g reg |> Option.isSome then true    // read-only
    elif Freq.write g reg v then true
    elif Fbc.write g reg then true
    elif Dmc.write g reg old v then true
    elif Psr.write g reg old v then (update g; true)
    else false

/// Live register reads.
let read (g: Gpu) (reg: int) : uint32 option =
    match Dmc.read g reg with
    | Some v -> Some v
    | None ->
    match Rc6.read g reg with
    | Some v -> Some v
    | None ->
    match Freq.read g reg with
    | Some v -> Some v
    | None ->
    match memInfoRead g reg with
    | Some v -> Some v
    | None -> Psr.read g reg

/// Side effects of a write handled elsewhere (PSR exit triggers).
let afterWrite (g: Gpu) (reg: int) (old: uint32) (v: uint32) =
    Rc6.afterWrite g reg v
    Psr.afterWrite g reg old v
    Fbc.afterWrite g reg old v
    if reg >= 0x45400 && reg < 0x45410 then wellsChanged g
    if g.Desc.PowerWells = Platform.XelpdpWells && Pica.isXelpdpAuxCtl reg then auxPowerMirror g reg
    if reg = 0x45404 || reg = 0x45400 || (reg >= 0x70000 && reg < 0x74000) then update g

// ------------------------------------------------- PCI power state

/// Config offset of the PCI Power Management capability.
let PM_CAP = 0xD0

/// PMCSR low byte: PowerState (1:0; D0 and D3hot only, D1/D2 are not
/// supported and ignored), NoSoftReset (bit 3, read-only 1).  D3hot -> D0
/// keeps the device state (NoSoftReset).
let pmcsrWrite (g: Gpu) (cfg: byte[]) (b: byte) =
    let ps = int b &&& 3
    if ps = 0 || ps = 3 then
        let d3 = ps = 3
        if d3 <> g.Pm.D3 then log g (if d3 then "PCI D0 -> D3hot" else "PCI D3hot -> D0")
        g.Pm.D3 <- d3
        cfg.[PM_CAP + 4] <- byte ps ||| 0x08uy

/// A BAR access in D3hot: memory decode is off (the function only answers
/// config cycles), so reads return all-ones and writes are dropped.  The
/// driver must not touch the device there; reported once as a lint.
let d3Access (g: Gpu) (region: int) (off: uint64) (isWrite: bool) =
    if g.Opts.HwLint then
        Lint.report g "mmio_in_d3hot" (int off)
            ((if isWrite then "write" else "read") + " of BAR" + string region + "+0x" + off.ToString("x") + " while the device is in D3hot")
    true

/// TRANSCONF disable of pipe `pipe` (the engine of its transcoder stops).
let onPipeOff (g: Gpu) (pipe: int) = Psr.onPipeOff g pipe
