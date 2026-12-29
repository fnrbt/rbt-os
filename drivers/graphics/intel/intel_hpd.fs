[<AutoOpen>]
module IntelHpd

// ============================================================================
// Output detection, the cold-start modeset, and hotplug (track J2).
//
// Bind: when firmware lit no pipe, bring up the display core, detect sinks
// (eDP via AUX with panel VDD; external ports by SDE live state, DPCD over
// AUX = DP, else EDID over GMBUS = HDMI/DVI), modeset every one with its
// preferred mode on its own pipe, then hand over to gpu_intel.fs, which
// takes the lit pipes over exactly as after a firmware (GOP) handoff.
//
// Hotplug (ICP+ SDE): SHOTPLUG_CTL_DDI/TC enables + sticky long/short pulse
// bits, SDEIIR latched through SDEIMR. The display ISR acknowledges and
// accumulates enabled sources; the GPU process handles the pulses.
// Long pulse: re-detect, modeset on plug, disable on unplug.  Short pulse
// (DP): read the link status, retrain (full output re-enable) when lost.
// ============================================================================

let regSdeIsr = 0xC4000
let regSdeImr = 0xC4004
let regSdeIir = 0xC4008
let regSdeIer = 0xC400C
let regHotplugDdi = 0xC4030
let regHotplugTc = 0xC4034
let regHpdFilter = 0xC4038

let mutable mdHpdMask = 0          // SDE bits we watch
let mutable mdHpdOn = 0
let mutable mdHpdStarted = 0
let mutable mdHpdEvents = 0

let regDeHpdImr = 0x44474
let regDeHpdIir = 0x44478
let regTbtHotplug = 0x44030
let regTcHotplug = 0x44038
let mutable mdDeHpdMask = 0

let mdLive (s: int) =
    if s < 0 || s >= moSlots () then 0
    elif moIsTc s = 1 then (if tcLiveMode (moTc s) <> 0 then 1 else 0)
    else
    let sde = intelRd (regSdeIsr * 1<regoff>)
    if sde = -1 then 0 else (sde >>> (moHpdBit s)) &&& 1

// ----------------------------------------------------------------------------
// Detection.
// ----------------------------------------------------------------------------
let mdAuxWellOn (s: int) =
    let _ = mdWellOn regPwrAux (moPort s)
    ()

let mdProbeDp (s: int) =
    if moIsTc s = 0 then mdAuxWellOn s
    let ok = mdReadDpcd s
    if ok = 1 then
        mdLogDpcd s
        let n = mdReadEdid 0 (moPort s) s
        if n = 0 then putS "[MODESET] EDID over AUX failed\n"
    ok

let mdProbeHdmi (s: int) =
    let n = mdReadEdid 1 (moPin s) s
    if n > 0 then 1 else 0

let mdLogDetect (s: int) =
    putS "[MODESET] "
    mdPutSlot s
    let k = moKind.[s]
    putS (if k = 1 then ": DP sink" elif k = 2 then ": HDMI sink" elif k = 3 then ": DVI sink" elif k = 4 then ": eDP panel" else ": nothing connected")
    nl ()
    if k > 0 then mdLogModes s

let private mdClearSink (s: int) =
    moKind.[s] <- 0
    moMode.[s] <- -1
    mdEdidLen.[s] <- 0
    mdParseEdid s
    moRate.[s] <- 0
    moLanes.[s] <- 0
    moDpcdRev.[s] <- 0
    moMaxRate.[s] <- 0
    moMaxLanes.[s] <- 0
    moTps3.[s] <- 0
    moTps4.[s] <- 0
    moAuxRdInt.[s] <- 0
    moRateSel.[s] <- -1
    moTrainFails.[s] <- 0

// Fill moKind + EDID/modes for slot s.  eDP keeps VDD on if found.
let mdDetect (s: int) =
    mdClearSink s
    if s = 0 && (mdI ()).HasEdp = 1 then
        mdVddOn ()
        let ok = mdProbeDp 0
        if ok = 1 then moKind.[0] <- 4 else mdVddOff ()
    elif moIsTc s = 1 then
        let tc = moTc s
        tcDisconnect tc
        let mode = tcLiveMode tc
        let ok = if mode <> 0 then tcConnect tc mode else 0
        if ok = 1 then
            putS "[MODESET] "
            mdPutSlot s
            putS " Type-C "
            tcPutMode mode
            putS " x"
            putd tcLanes.[tc]
            nl ()
            let dp = mdProbeDp s
            if dp = 1 then moKind.[s] <- 1
            elif mode = 3 && mdProbeHdmi s = 1 then
                mdParseEdid s
                moKind.[s] <- if mdSinkHdmi.[s] = 1 then 2 else 3
            if moKind.[s] = 0 then tcDisconnect tc
    elif mdLive s = 1 then
        let dp = mdProbeDp s
        if dp = 1 then moKind.[s] <- 1
        elif mdProbeHdmi s = 1 then
            mdParseEdid s
            moKind.[s] <- if mdSinkHdmi.[s] = 1 then 2 else 3
    if moKind.[s] > 0 then mdParseEdid s
    if moKind.[s] = 2 || moKind.[s] = 3 then moKind.[s] <- if mdSinkHdmi.[s] = 1 then 2 else 3
    mdLogDetect s
    moKind.[s]

let mdFreePipe (s: int) =
    let mutable p = if s = 0 || (mdI ()).HasEdp = 0 then 0 else 1
    let mutable found = -1
    while found < 0 && p < 4 do
        if mpSlot.[p] < 0 then found <- p
        p <- p + 1
    found

// Mode + pipe for a detected slot, then enable.
let mdBringUp audio (s: int) =
    let m = if moKind.[s] > 0 then mdPickMode s else -1
    let p = if m >= 0 then mdFreePipe s else -1
    if m < 0 then
        if moKind.[s] > 0 then putS "[MODESET] no usable mode\n"
        0
    elif p < 0 then
        putS "[MODESET] no free pipe\n"
        0
    else mdEnable audio s p m

// ----------------------------------------------------------------------------
// Hotplug detect setup (icp_hpd_irq_setup / icp_ddi_hpd_detection_setup).
// ----------------------------------------------------------------------------
let mdHpdSetup () =
    mdHpdMask <- 0
    mdDeHpdMask <- 0
    let mutable ddi = 0
    let mutable tc = 0
    let mutable s = 0
    while s < moSlots () do
        let hpdBit = moHpdBit s
        if hpdBit >= 0 && hpdBit < 32 then
            mdHpdMask <- mdHpdMask ||| (1 <<< hpdBit)
        let pt = mdPt s
        if pt.HpdCtl = 0 then ddi <- ddi ||| (8 <<< pt.HpdShift)
        else tc <- tc ||| (8 <<< pt.HpdShift)
        if moIsTc s = 1 then
            let tcIdx = moTc s
            if tcIdx >= 0 && tcIdx < 6 then
                mdDeHpdMask <- mdDeHpdMask ||| (1 <<< (16 + tcIdx)) ||| (1 <<< tcIdx)
        s <- s + 1
    if (mdI ()).IsDgfx = 0 then intelWr (regHpdFilter * 1<regoff>) 0xF8     // SHPD_FILTER_CNT (PCH <= TGP only)
    let sdeImr = intelRd (regSdeImr * 1<regoff>)
    if sdeImr <> -1 then intelWr (regSdeImr * 1<regoff>) (sdeImr &&& ~~~mdHpdMask)
    intelWr (regHotplugDdi * 1<regoff>) ddi
    intelWr (regHotplugTc * 1<regoff>) tc
    if mdHas featNorthTcHpd = 1 then
        // Type-C DP-alt / TBT: north GEN11_TC/TBT_HOTPLUG_CTL + DE HPD IMR.
        intelWr (regTcHotplug * 1<regoff>) (tc &&& 0x888888)
        intelWr (regTbtHotplug * 1<regoff>) (tc &&& 0x888888)
        let deImr = intelRd (regDeHpdImr * 1<regoff>)
        if deImr <> -1 then intelWr (regDeHpdImr * 1<regoff>) (deImr &&& ~~~mdDeHpdMask)
    mdHpdOn <- 1

// Sticky pulse status of slot s from SHOTPLUG_CTL: 2 = long, 1 = short.
let mdPulseReg (s: int) = if (mdPt s).HpdCtl = 0 then regHotplugDdi else regHotplugTc
let mdPulseShift (s: int) = (mdPt s).HpdShift

// ----------------------------------------------------------------------------
// Cold start.
// ----------------------------------------------------------------------------
// A pipe was lit by firmware: transcoder + plane enabled (only read
// registers in powered wells).
let mdPipePowered (p: int) =
    if p < 0 || p >= 4 then 0
    else
    let ctl = intelRd (regPwrCtl * 1<regoff>)
    if ctl = -1 then 0
    else
    let pw1 = ctl &&& 1
    if pw1 = 0 then 0
    elif mdPipeAInPg1 () = 1 && p = 0 then 1
    else
        let w = mdPipeWell p
        if w < 0 || w > 15 then 0 else (ctl >>> (2 * w)) &&& 1

let mdEdpTransForPipe (p: int) =
    if mdHas featSklDpll = 1 then
        let conf = intelRd (regTransConfEdp * 1<regoff>)
        if conf <> -1 && (conf >>> 31) &&& 1 = 1 then
            let fc = intelRd (0x6F400 * 1<regoff>)
            if fc <> -1 && IntelScanout.sklEdpTransPipe fc = p then 1 else 0
        else 0
    else 0

let mdFirmwareLit () =
    let mutable lit = 0
    let pipes = gpuMin 4 (mdI ()).Pipes
    let mutable p = 0
    while p < pipes do
        if mdPipePowered p = 1 then
            let tc =
                if mdEdpTransForPipe p = 1 then 1
                else
                    let tcRaw = intelRd ((regTransConf p) * 1<regoff>)
                    if tcRaw = -1 then 0 else (tcRaw >>> 31) &&& 1
            let pcRaw = intelRd ((regPlaneCtl p 0) * 1<regoff>)
            if tc = 1 && pcRaw <> -1 && ((pcRaw >>> 31) &&& 1) = 1 then lit <- 1
        p <- p + 1
    lit

// VBT: OpRegion, else (discrete) SPI flash (intel_bios_get_vbt order).
let mdVbtInit () =
    let ok = vbtInit gpuPciBus gpuPciDev gpuPciFunc
    if ok = 0 && (mdI ()).IsDgfx = 1 then
        let _ = vbtFromSpi ()
        ()

let mdColdStart audio =
    putS "[MODESET] no firmware display: cold-start modeset\n"
    mdVbtInit ()
    mdCoreInit 0
    if mdHas featSnpsCal = 1 then snpsWaitCalibration ()
    mdHpdSetup ()
    let mutable n = 0
    let mutable s = 0
    while s < moSlots () do
        let k = mdDetect s
        if k > 0 then n <- n + mdBringUp audio s
        s <- s + 1
    if moKind.[0] = 4 then mdVddOff ()
    putS "[MODESET] cold start done: "
    putd n
    putS " output(s) lit\n"

// ----------------------------------------------------------------------------
// Firmware handoff (GOP or a previous driver lit the display): read the lit
// pipes back into the output state, so hotplug, retrain and disable work on
// them, then light any connected sink firmware left dark.
// ----------------------------------------------------------------------------
let mdSlotOfPort (port: int) =
    let mutable r = -1
    let mutable s = 0
    while s < moSlots () do
        if r < 0 && moPort s = port then r <- s
        s <- s + 1
    r

// Mode index matching the pipe's timings (EDID list), else -1.
let mdFindTimings (s: int) (p: int) =
    if s < 0 || s >= mdModeCount.Length || p < 0 || p >= 4 then -1
    else
    let ht = intelRd ((mdTrReg s p 0x60000) * 1<regoff>)
    let vt = intelRd ((mdTrReg s p 0x6000C) * 1<regoff>)
    if ht = -1 || vt = -1 then -1
    else
    let ha = (ht &&& 0xFFFF) + 1
    let htot = (ht >>> 16) + 1
    let va = (vt &&& 0xFFFF) + 1
    let vtot = (vt >>> 16) + 1
    let mutable r = -1
    let mutable m = 0
    while m < mdModeCount.[s] do
        if r < 0 && mdModeAt s m mfHact = ha && mdModeAt s m mfVact = va
           && mdModeAt s m mfHtot = htot && mdModeAt s m mfVtot = vtot then r <- m
        m <- m + 1
    r

// Combo DPLL feeding phy (DPCLKA select, or DPLL_CTRL2 on Gen9), recorded as in use by slot s.
let mdAdoptPllCombo (s: int) =
    if mdHas featSklDpll = 1 then
        let port = moPort s
        let ctrl2 = intelRd (0x6C05C * 1<regoff>)
        if port >= 0 && port <= 4 && ctrl2 <> -1 then
            let pll = (ctrl2 >>> (port * 3 + 1)) &&& 3
            moPll.[s] <- pll
            mdPllUsers.[pll] <- mdPllUsers.[pll] ||| (1 <<< s)
            if pll >= 1 && pll <= 3 then
                let c0 = intelRd ((IntelScanout.sklDpllCfgcr1Reg pll) * 1<regoff>)
                let c1 = intelRd ((IntelScanout.sklDpllCfgcr2Reg pll) * 1<regoff>)
                if c0 <> -1 then mdPllCfg0.[pll] <- c0
                if c1 <> -1 then mdPllCfg1.[pll] <- c1
    else
    let phy = moPhy s
    let dpclka = if (mdI ()).DpclkaMod > 0 then intelRd ((mdDpclkaReg phy) * 1<regoff>) else -1
    if dpclka <> -1 then
        let pll = (dpclka >>> (mdDpclkaShift phy)) &&& 3
        moPll.[s] <- pll
        mdPllUsers.[pll] <- mdPllUsers.[pll] ||| (1 <<< s)
        let c0 = intelRd (mdPllCfg0Regs.[pll] * 1<regoff>)
        let c1 = intelRd (mdPllCfg1Regs.[pll] * 1<regoff>)
        if c0 <> -1 then mdPllCfg0.[pll] <- c0
        if c1 <> -1 then mdPllCfg1.[pll] <- c1

// PLL of a lit non-Type-C slot: SNPS -> its own MPLLB, combo -> the DPLL
// selected in DPCLKA.
let mdAdoptPll (s: int) =
    if mdPhyType s = phySnps then moPll.[s] <- 20 + moPhy s
    else mdAdoptPllCombo s

// Sink caps + EDID of a lit slot, without re-running the connect sequence.
let mdAdoptSink (s: int) (mode: int) =
    mdEdidLen.[s] <- 0
    mdModeCount.[s] <- 0
    if mode = 2 || mode = 3 then
        let n = mdReadEdid 1 (moPin s) s
        if n > 0 then mdParseEdid s
    else
        if moIsTc s = 0 then mdAuxWellOn s
        let ok = mdReadDpcd s
        if ok = 1 then
            let n = mdReadEdid 0 (moPort s) s
            if n > 0 then mdParseEdid s
        else putS "[MODESET] adopt: DPCD read failed\n"

let mdLinkRateOf (s: int) =
    let bw = mdDpcdRead1 (moPort s) 0x100
    if bw > 0 then bw * 27000
    else
        let sel = mdDpcdRead1 (moPort s) 0x115
        if sel >= 0 && sel < 8 then moEdpRates.[s * 8 + sel] else 0

// Adopt lit pipe p; returns 1 when its output was recognised.
let mdAdoptPipe audio (p: int) =
    if p < 0 || p >= 4 then 0
    else
    let edpTrans = mdEdpTransForPipe p
    let fc = intelRd ((if edpTrans = 1 then 0x6F400 else regTr 0x60400 p) * 1<regoff>)
    if fc = -1 then 0
    else
    let port =
        if edpTrans = 1 then 0
        elif mdHas featSklDpll = 1 then (fc >>> 28) &&& 7
        else ((fc >>> 27) &&& 0xF) - 1
    let validPort = if mdHas featSklDpll = 1 && edpTrans = 0 then port >= 1 else port >= 0
    let s = if fc >>> 31 &&& 1 = 1 && validPort then mdSlotOfPort port else -1
    if s < 0 then 0
    else
    let ddiMode = (fc >>> 24) &&& 7
    let kind = if s = 0 then 4 elif ddiMode = 2 then 1 elif ddiMode = 1 then 3 else 2
    // no eDP on the platform: slot 0 is an external DDI like the others
    let kind = if kind = 4 && (mdI ()).HasEdp = 0 then (if ddiMode = 2 then 1 elif ddiMode = 1 then 3 else 2) else kind
    moKind.[s] <- kind
    if moIsTc s = 1 then
        let _ = tcAdopt (moTc s)
        ()
    mdAdoptSink s (if moIsDp s = 1 then 1 else 2)
    if kind = 2 || kind = 3 then moKind.[s] <- if mdSinkHdmi.[s] = 1 then 2 else 3
    let src = intelRd ((0x6001C + p * 0x1000) * 1<regoff>)
    mpSlot.[p] <- s
    moPipe.[s] <- p
    mpW.[p] <- if src <> -1 then (src >>> 16) + 1 else 0
    mpH.[p] <- if src <> -1 then (src &&& 0xFFFF) + 1 else 0
    let m = mdFindTimings s p
    moMode.[s] <- m
    if moIsDp s = 1 then
        moLanes.[s] <- ((fc >>> 1) &&& 7) + 1
        moRate.[s] <- mdLinkRateOf s
    if m >= 0 then mpClk.[p] <- mdModeClk s m
    elif moIsDp s = 1 && moRate.[s] > 0 then
        let lmRaw = intelRd ((mdTrReg s p 0x60040) * 1<regoff>)
        let lnRaw = intelRd ((mdTrReg s p 0x60044) * 1<regoff>)
        let lm = lmRaw &&& 0xFFFFFF
        let ln = lnRaw &&& 0xFFFFFF
        if lmRaw > 0 && lnRaw > 0 && lm > 0 && ln > 0 then
            let clk64 = int64 lm * int64 moRate.[s] / int64 ln
            if clk64 > 0L && clk64 <= 0x7FFFFFFFL then mpClk.[p] <- int clk64
    if moIsDp s = 0 then
        moRate.[s] <- mpClk.[p]
        moLanes.[s] <- 4
    moVic.[s] <- if m >= 0 then mdFindVic s m else 0
    moLimited.[s] <- if kind <> 3 && kind <> 4 && moVic.[s] > 1 then 1 else 0
    moScramble.[s] <- fc &&& 1
    if moIsTc s = 1 then moPll.[s] <- 10 + moTc s else mdAdoptPll s
    putS "[MODESET] adopted "
    mdPutSlot s
    putS " -> pipe "
    putc (65 + p)
    putc 32
    putd mpW.[p]
    putc 120
    putd mpH.[p]
    putS " "
    putd mpClk.[p]
    putS "kHz"
    if moIsDp s = 1 then
        putS " DP "
        putd moRate.[s]
        putS "kHz x"
        putd moLanes.[s]
    if m < 0 then putS " (mode not in EDID)"
    nl ()
    mdAudioOn audio s p mpClk.[p]
    1

let mdAdoptFirmware audio =
    putS "[MODESET] firmware display: adopting it\n"
    mdVbtInit ()
    mdReadRefclk ()
    mdReadCdclk ()
    mdVoltLevel <- mdVoltageOf mdCdclk
    mdCoreUp <- 1
    let pipes = gpuMin 4 (mdI ()).Pipes
    let mutable p = 0
    while p < pipes do
        if mdPipePowered p = 1 then
            let tcRaw = intelRd ((regTransConf p) * 1<regoff>)
            if mdEdpTransForPipe p = 1 || (tcRaw <> -1 && ((tcRaw >>> 31) &&& 1) = 1) then
                let _ = mdAdoptPipe audio p
                ()
        p <- p + 1
    mdHpdSetup ()
    // Connected sinks firmware left dark.
    let mutable n = 0
    let mutable s = 1
    if (mdI ()).HasEdp = 0 then s <- 0
    while s < moSlots () do
        if moPipe.[s] < 0 && mdLive s = 1 then
            let k = mdDetect s
            if k > 0 then n <- n + mdBringUp audio s
        s <- s + 1
    putS "[MODESET] handoff done: "
    putd n
    putS " more output(s) lit\n"

// ----------------------------------------------------------------------------
// Hand pipes lit after the takeover to gpu_intel.fs (mirror of the primary).
// ----------------------------------------------------------------------------
let mdTakenOver () = if intelPipe >= 0 && not (kIsNull intelFbCpu0) then 1 else 0

let mdAdopt (p: int) =
    if mdTakenOver () = 1 && p <> intelPipe then
        if intelSecFb.[p] <> 0 && intelSecW.[p] = mpW.[p] && intelSecH.[p] = mpH.[p] then
            intelSecCopyBox p (intelDrawBuf ()) (intelDrawStride ()) 0 0 intelModeW intelModeH
            cpuSfence ()
            intelSecProgram p
            let st = intelSecWaitLive p
            intelSecMask <- intelSecMask ||| (1 <<< p)
            intelLogSec p st
        else intelSecTakeover p

let mdRelease (s: int) =
    let p = moPipe.[s]
    if p >= 0 then intelSecMask <- intelSecMask &&& ~~~(1 <<< p)

// ----------------------------------------------------------------------------
// Outputs for the compositor (gpu_out.fs): output id = slot.
// ----------------------------------------------------------------------------
let mdOutModeAt (o: int) (m: int) (f: int) =
    if o < 0 || o >= moSlots () || m < 0 || m >= mdModeCount.[o] then 0
    elif f = gpuOutModeW then mdModeAt o m mfHact
    elif f = gpuOutModeH then mdModeAt o m mfVact
    elif f = gpuOutModeHz then mdRefreshMilliHz o m
    elif f = gpuOutModeClk then mdModeAt o m mfClock
    elif f = gpuOutModePref then ((mdModeAt o m mfFlags) >>> 2) &&& 1
    else 0

let mdOutModeCount (o: int) = if o < 0 || o >= moSlots () then 0 else mdModeCount.[o]

let mutable private primaryRefresh = 0
let displayRefreshMilliHz () = primaryRefresh

// Publish slot s's state into gpuOut* (boot, or from the GPU proc).
let mdOutPublish (s: int) =
    gpuOutConn.[s] <- moKind.[s]
    gpuOutName.[s] <- 65 + moPort s
    let p = moPipe.[s]
    gpuOutPipe.[s] <- p
    if p >= 0 then
        gpuOutState.[s] <- 2
        gpuOutW.[s] <- mpW.[p]
        gpuOutH.[s] <- mpH.[p]
        gpuOutMode.[s] <- moMode.[s]
        gpuOutHz.[s] <- if moMode.[s] >= 0 then mdRefreshMilliHz s moMode.[s] else 0
    else
        gpuOutState.[s] <- if moKind.[s] > 0 then 1 else 0
        gpuOutW.[s] <- 0
        gpuOutH.[s] <- 0
        gpuOutHz.[s] <- 0
        gpuOutMode.[s] <- -1
    let mutable primary = 0
    while primary < gpuOutMax && gpuOutState.[primary] <> 2 do primary <- primary + 1
    primaryRefresh <- if primary = gpuOutMax then 0 else gpuOutHz.[primary]

let mdOutPublishAll () =
    let mutable s = 0
    while s < moSlots () do
        mdOutPublish s
        s <- s + 1

// ----------------------------------------------------------------------------
// Hotplug handling.
// ----------------------------------------------------------------------------
let mdPutHpd (s: int) (what: string) =
    putS "[HPD] "
    mdPutSlot s
    putS what

// Outcome line, tagged with the event number: "... (#N)\n".
let mdPutHpdEnd (s: int) (what: string) =
    mdPutHpd s what
    putS " (#"
    putd mdHpdEvents
    putS ")\n"

let private mdStopOutput audio (s: int) =
    if moPipe.[s] >= 0 then
        mdRelease s
        mdDisable audio s

let private mdForgetSink (s: int) =
    if moIsTc s = 1 then tcDisconnect (moTc s)
    else
        let _ = mdWellOff regPwrAux (moPort s)
        ()
    mdClearSink s

// A long pulse requests re-detection, even if the main link never lost
// lock: EDID and receiver capabilities belong to this detection, not the pipe.
let mdOnLong audio (s: int) =
    let live = mdLive s
    if live = 1 then mdPutHpd s " long pulse: connected\n" else mdPutHpd s " long pulse: disconnected\n"
    mdStopOutput audio s
    if live = 1 then
        let k = mdDetect s
        let ok = if k > 0 then mdBringUp audio s else 0
        if ok = 1 then
            mdAdopt moPipe.[s]
            mdPutHpd s " plugged: pipe "
            putc (65 + moPipe.[s])
            putS " lit (#"
            putd mdHpdEvents
            putS ")\n"
        else mdPutHpdEnd s " plugged: nothing lit"
    else
        let wasConnected = moKind.[s] > 0 || moPipe.[s] >= 0
        mdForgetSink s
        if wasConnected then mdPutHpdEnd s " unplugged: outputs off"
        else mdPutHpdEnd s " already disconnected"

// Short pulse: service IRQ vector, then check the link (CR + EQ + align).
let mdLinkOk (s: int) =
    if mdReadStatus s = 6 && mdCrDone s = 1 && mdEqDone s = 1 then 1 else 0

let private mdCurrentModeKnown (s: int) =
    moMode.[s] >= 0 && moMode.[s] < mdModeCount.[s] && moRate.[s] > 0 && moLanes.[s] > 0

let private mdRetrainCurrent audio (s: int) =
    let m = moMode.[s]
    let p = moPipe.[s]
    // Start with the working tuple. If it fails, search for a new one.
    mdStopOutput audio s
    let ok = mdReenableDp audio s p m
    if ok = 1 then mdAdopt p
    ok

let mdOnShort audio (s: int) =
    mdPutHpd s " short pulse\n"
    if moIsDp s = 1 && moPipe.[s] >= 0 then
        let v = mdDpcdRead1 (moPort s) 0x201
        if v > 0 then
            let _ = mdDpcdWrite1 (moPort s) 0x201 v
            ()
        if mdLinkOk s = 0 then
            // A firmware mode need not appear in EDID. Never modeset with
            // its missing index; re-probe the connected monitor instead.
            if (moKind.[s] <> 4 && mdLive s = 0) || not (mdCurrentModeKnown s) then mdOnLong audio s
            else
                mdPutHpd s " link lost: retraining\n"
                if mdRetrainCurrent audio s = 1 then mdPutHpdEnd s " retrained"
                else mdPutHpdEnd s " retrain FAILED"
            mdOutPublish s
        else mdPutHpdEnd s " link OK"

// ----------------------------------------------------------------------------
// Entry points for the GPU proc (called directly from its loop).
// ----------------------------------------------------------------------------
// Light output o at mode m (-1 = preferred / largest that fits).  1/0.
let intelOutEnable audio (o: int) (m: int) =
    if o < 0 || o >= moSlots () || moKind.[o] = 0 then 0
    else
    if moPipe.[o] >= 0 then mdDisable audio o
    let mm = if m >= 0 && m < mdModeCount.[o] && mdModeFits o m = 1 then m else mdPickMode o
    let p = if mm >= 0 then mdFreePipe o else -1
    let ok = if p >= 0 then mdEnable audio o p mm else 0
    mdOutPublish o
    ok

let intelOutDisable audio (o: int) =
    if o >= 0 && o < moSlots () then
        if moPipe.[o] >= 0 then mdDisable audio o
        if moIsTc o = 1 && mdLive o = 0 then tcDisconnect (moTc o)
        mdOutPublish o
    1

// Full re-enable at the current mode (link loss).
let intelOutRetrain audio (o: int) =
    if o < 0 || o >= moSlots () || moPipe.[o] < 0 || moIsDp o = 0 || not (mdCurrentModeKnown o) then 0
    else
        let ok = mdRetrainCurrent audio o
        mdOutPublish o
        ok

// Event-mode hotplug (a GPU proc consumes gpuOut events): detect + report.
let mdReportLong audio (s: int) =
    let live = mdLive s
    mdStopOutput audio s
    if live = 1 then
        let k = mdDetect s
        mdOutPublish s
        if k > 0 then gpuOutEventPush gpuOutEvConnect s
        mdPutHpdEnd s " reported connect"
    else
        let wasConnected = moKind.[s] > 0 || moPipe.[s] >= 0
        mdForgetSink s
        mdOutPublish s
        if wasConnected then
            gpuOutEventPush gpuOutEvDisconnect s
            mdPutHpdEnd s " reported disconnect"
        else
            mdPutHpdEnd s " ignored duplicate disconnect"

let mdReportShort (s: int) =
    if moIsDp s = 1 && moPipe.[s] >= 0 then
        let v = mdDpcdRead1 (moPort s) 0x201
        if v > 0 then
            let _ = mdDpcdWrite1 (moPort s) 0x201 v
            ()
        if mdLinkOk s = 0 then
            gpuOutEventPush gpuOutEvRetrain s
            mdPutHpdEnd s " reported link loss"

let mdHpdSlotAt audio (s: int) (r: int) (sh: int) =
    let v = intelRd (r * 1<regoff>)
    if v <> -1 then
        let st = (v >>> sh) &&& 3
        if st <> 0 then intelWr (r * 1<regoff>) ((v &&& ~~~(0x33333333)) ||| (st <<< sh))   // W1C just ours
        if gpuOutConsumer = 1 then
            if st &&& 2 <> 0 then mdReportLong audio s
            elif st &&& 1 <> 0 then mdReportShort s
        elif st &&& 2 <> 0 then
            mdOnLong audio s
            mdOutPublish s
        elif st &&& 1 <> 0 then mdOnShort audio s

let mdHpdSlot audio (s: int) = mdHpdSlotAt audio s (mdPulseReg s) (mdPulseShift s)

// Type-C DP-alt / TBT pulses (gen11_hpd_irq_handler).
let private mdHpdDispatch audio de sde =
    if de <> 0 then
        mdHpdEvents <- mdHpdEvents + 1
        for s = 2 to moSlots () - 1 do
            let tc = moTc s
            if tc >= 0 && tc < 6 then
                if (de >>> (16 + tc)) &&& 1 = 1 then mdHpdSlotAt audio s regTcHotplug (4 * tc)
                if (de >>> tc) &&& 1 = 1 then mdHpdSlotAt audio s regTbtHotplug (4 * tc)
    if sde <> 0 then
        mdHpdEvents <- mdHpdEvents + 1
        for s = 0 to moSlots () - 1 do
            if (sde >>> (moHpdBit s)) &&& 1 = 1 then mdHpdSlot audio s

// One hotplug service pass, run by the GPU proc (never by another proc).
let mdHpdService audio =
    if mdHpdOn = 1 && intelMsiOn = 1 then
        if mdHpdStarted = 0 then
            mdHpdStarted <- 1
            intelWr (regSdeIer * 1<regoff>) mdHpdMask
            if mdHas featNorthTcHpd = 1 then intelWr (regDeHpdIer * 1<regoff>) mdDeHpdMask
            putS "[HPD] hotplug service started (GPU proc)\n"
        let de = int (kXchg64 intelIrqFlag 24<bytes> 0L) &&& mdDeHpdMask
        let sde = int (kXchg64 intelIrqFlag 16<bytes> 0L) &&& mdHpdMask
        mdHpdDispatch audio de sde

// ----------------------------------------------------------------------------
// Orderly shutdown (all outputs off, PLLs off) so a later driver (Linux)
// starts from a clean, consistent state.
// ----------------------------------------------------------------------------
let mdShutdown audio =
    if mdHpdStarted = 1 then
        intelWr (regSdeIer * 1<regoff>) 0
        if mdHas featNorthTcHpd = 1 then intelWr (regDeHpdIer * 1<regoff>) 0
        mdHpdStarted <- 0
    mdHpdOn <- 0
    let mutable s = moSlots () - 1
    while s >= 0 do
        if moPipe.[s] >= 0 then
            mdRelease s
            mdDisable audio s
        s <- s - 1

// ----------------------------------------------------------------------------
// Bind hook: runs before gpu_intel.fs's bind.
// ----------------------------------------------------------------------------

// SKL/KBL have pre-TGL, port-indexed AUX channels. Verify the link at
// both ends before starting an idle pipe. eDP 1.4 may use LINK_RATE_SET
// instead of LINK_BW_SET. This does not train or change the sink.
let private mdSklLinkOk (link: IntelScanout.SklLink) =
    let port = link.Port
    if mdDpcdRead port 0x100 3 <> 3 then false
    else
        let bw = mdRx.[1]
        let lanes = mdRx.[2]
        let training = mdRx.[3]
        let rate =
            if bw <> 0 then bw * 27000
            elif port <> 0 then 0
            else
                let index = mdDpcdRead1 port 0x115
                if index < 0 || index >= 8 || mdDpcdRead port (0x10 + index * 2) 2 <> 2 then 0
                else (mdRx.[1] ||| (mdRx.[2] <<< 8)) * 20
        rate = link.Rate && lanes = (link.Lanes ||| (if link.Enhanced then 128 else 0)) &&
        training &&& 0x2F = 0 && mdDpcdRead port 0x202 6 = 6 &&
        IntelScanout.dpAligned link.Lanes mdRx.[1] mdRx.[2] mdRx.[3]

let private mdSklStart surface read =
    match IntelScanout.sklIdleLink read with
    | None -> ()
    | Some link ->
        let port = link.Port
        // AUX helpers use intelMmio. Restore the previous value after the
        // probe: GT diagnostics must not treat this as a bound Gen12 GPU.
        let previous = intelMmio
        intelSetBar0P gpuPciBar0P
        // Require the base block's preferred, progressive RGB DTD, with
        // separate sync and a mode matching the GOP allocation exactly.
        // EDID 1.4 6 bpc panels (common on T460 FHD) enable spatial dithering.
        let valid =
            mdReadEdidBlock 0 port port 0 = 1 && mdEdidAt port 18 = 1 &&
            mdEdidAt port 19 >= 3 && mdEdidAt port 20 &&& 128 <> 0 &&
            mdEdidAt port 24 &&& 2 <> 0 && mdEdidAt port 71 &&& 0xF9 = 0x18
        let bpc = if valid then IntelScanout.edidBpc (mdEdidAt port 19) (mdEdidAt port 20) else 0
        let dither = bpc = 6
        mdModeCount.[port] <- 0
        if valid && (bpc = 6 || bpc = 8) then mdParseDtd port 54 1
        putS "[GPU-INTEL] Gen9 cold pipe A DDI "
        putc (65 + port)
        if mdModeCount.[port] = 0 then putS ": no preferred DP timing\n"
        else
            let get f = mdModeAt port 0 f
            let timing: IntelScanout.SklTiming =
                { Clock = get mfClock; Width = get mfHact; Height = get mfVact
                  HStart = get mfHss; HEnd = get mfHse; HTotal = get mfHtot
                  VStart = get mfVss; VEnd = get mfVse; VTotal = get mfVtot
                  Flags = get mfFlags }
            let write reg v = intelWr (reg * 1<regoff>) v
            if timing.Width <> gpuFbWidth || timing.Height <> gpuFbHeight then putS ": GOP size mismatch\n"
            elif bpc <> 6 && bpc <> 8 then putS ": unsupported bpc\n"
            elif not (mdSklLinkOk link) then putS ": sink link not trained\n"
            elif IntelScanout.startSklPipeBpc link timing bpc dither surface gpuFbStride intelAperBytes read write delayUs then
                putS (if bpc = 6 then ": DP SST 6bpc+dither latched\n" else ": DP SST 8bpc latched\n")
            else putS ": start failed\n"
        intelMmio <- previous

// BAR2 is the CPU view of the GGTT. Keep the firmware mapping, pitch and
// padding. Earlier generations must not run the Gen12 power/PHY sequence.
let intelBindScanout gen allowGen9 =
    intelResetScanout ()
    let bdf = bdfOf gpuPciBus gpuPciDev gpuPciFunc
    let gop = gpuFbK ()
    let regsBar = pciBarOf bdf 0
    let matches = kIsNull gop || intelIsAper gop = 1
    if matches && intelHasAper () = 1 && barPhys (pciBarOf bdf 2) = paddrOf (int64 intelAper) &&
       barIsMem regsBar && barBytes regsBar >= 0x80000L<bytes> &&
       int64 gpuPciBar0P <> 0L && pciRd16 bdf 4<regoff> &&& 2 <> 0 &&
       pageMapIdentityRangeP gpuPciBar0P 0x80000 = 1 then
        let regs = mmioOf (int64 gpuPciBar0P)
        let read reg = regRd32 regs (reg * 1<regoff>)
        let lpc = bdfOf 0 31 0
        let layout =
            if gen >= 7 && gen <= 9 && gpuPciBus = 0 && gpuPciDev = 2 && gpuPciFunc = 0 &&
               pciRd16 lpc 0<regoff> = 0x8086 && pciRd16 lpc 10<regoff> = 0x0601 then
                IntelScanout.pchPwm gpuPciDid (pciRd16 lpc 2<regoff>)
            else 0
        let ddi = layout <> 0 && barBytes regsBar >= 0xC9000L<bytes> && pageMapIdentityRangeP gpuPciBar0P 0xC9000 = 1
        if ddi && layout = 2 && not (kIsNull gop) && kDiff gop intelAper <= 0x7FFFFFFFL<bytes> then
            mdSklStart (int (kDiff gop intelAper)) read
        let mutable pipe = 0
        let accelerate = gen = 9 && allowGen9
        // Gen9 Core: never touch pipes or transcoders in an unpowered PW2,
        // with or without a GOP. BXT/GLK have other wells.
        let count =
            if gen < 7 then 2
            elif gen = 9 && not (IntelScanout.isGen9LpDid gpuPciDid) then IntelScanout.gen9PoweredPipes read
            else 3
        while pipe < count && gpuReady = 0 do
            match IntelScanout.readPlane gpuPciDid gen pipe intelAperBytes read with
            | Some (struct (surface, w, h, pitch)) ->
                let fb = kAdd intelAper (surface * 1<bytes>)
                if kIsNull gop || (gop = fb && gpuFbWidth = w && gpuFbHeight = h && gpuFbStride = pitch) then
                    gpuSetFb fb
                    gpuFbWidth <- w
                    gpuFbHeight <- h
                    gpuFbStride <- pitch
                    gpuBackend <- 6
                    gpuReady <- 1
                    // This plane may be stale, on a stopped pipe. Only flip
                    // the single running pipe that shows the same surface.
                    let active =
                        if accelerate then IntelScanout.gen9AdoptPipe gpuPciDid count surface w h pitch intelAperBytes read
                        else -1
                    let shown = if active >= 0 then active else pipe
                    putS "[GPU-INTEL] aperture gen="
                    putd gen
                    putS " pipe="
                    putd shown
                    putS " mode="
                    putd w
                    putc 120
                    putd h
                    putS " pitch="
                    putd pitch
                    nl ()
                    if ddi then
                        intelAdoptDdi layout shown (count = 3) read
                        let mutable other = shown + 1
                        while other < count do
                            intelLogExternalRoute other read
                            other <- other + 1
                    if active >= 0 then intelAdoptGen9 active surface
                    elif accelerate then putS "[GPU-INTEL] Gen9 pipe stopped, shared or unknown; retained firmware scanout\n"
            | None -> ()
            pipe <- pipe + 1
    if gpuReady = 0 then
        gpuBackend <- 0
        if not (kIsNull gop) then gpuReady <- 1
        putS "[GPU-INTEL] no compatible primary; leaving firmware display unchanged\n"

let mdBind audio =
    if intelBound = 0 then
        intelIsDgfx <- intelIsDgfxId gpuPciDid
        let bdf = bdfOf gpuPciBus gpuPciDev gpuPciFunc
        intelSetBar0P gpuPciBar0P
        pciEnable bdf true false true
        let mapped = if int64 gpuPciBar0P = 0L then 0 else pageMapIdentityRangeP gpuPciBar0P intelBar0Bytes
        if mapped = 1 then
            mdInfoInit gpuPciDid
            let lpc = bdfOf 0 31 0
            mdPchIsCnp <-
                if (mdI ()).DisplayVer < 10 && gpuPciBus = 0 && gpuPciDev = 2 && gpuPciFunc = 0 &&
                   pciRd16 lpc 0<regoff> = 0x8086 && pciRd16 lpc 10<regoff> = 0x0601 &&
                   IntelScanout.pchIsCnp (pciRd16 lpc 2<regoff>) then 1
                else 0
            if mdPchIsCnp = 1 then putS "[MODESET] PCH: CNP/CMP (SFUSE_STRAP rawclk, CNP GMBUS pins)\n"
            tcInitTgl ()
            if mdFirmwareLit () = 0 then mdColdStart audio else mdAdoptFirmware audio
    if intelBound = 0 && mdCoreUp = 1 then
        mdOutPublishAll ()
    intelGpuBind ()
    // No active pipe or failed scanout allocation: retain hotplug delivery
    // for the output manager even though no flip was submitted.
    if mdCoreUp = 1 && mdHpdOn = 1 && kIsNull intelIrqFlag then intelIrqTryEnable ()
