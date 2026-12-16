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
// bits, SDEIIR latched through SDEIMR.  A driver process polls SDEIIR
// (SDEIER stays 0: the MSI handler in gpu_intel.fs serves flips only).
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
    if moIsTc s = 1 then (if tcLiveMode (moTc s) <> 0 then 1 else 0)
    else ((intelRd regSdeIsr) >>> (moHpdBit s)) &&& 1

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

// Fill moKind + EDID/modes for slot s.  eDP keeps VDD on if found.
let mdDetect (s: int) =
    moKind.[s] <- 0
    mdEdidLen.[s] <- 0
    mdModeCount.[s] <- 0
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
let mdBringUp (s: int) =
    let m = if moKind.[s] > 0 then mdPickMode s else -1
    let p = if m >= 0 then mdFreePipe s else -1
    if m < 0 then
        if moKind.[s] > 0 then putS "[MODESET] no usable mode\n"
        0
    elif p < 0 then
        putS "[MODESET] no free pipe\n"
        0
    else mdEnable s p m

// ----------------------------------------------------------------------------
// Hotplug detect setup (icp_hpd_irq_setup / icp_ddi_hpd_detection_setup).
// ----------------------------------------------------------------------------
let mdHpdSetup () =
    mdHpdMask <- 0
    let mutable ddi = 0
    let mutable tc = 0
    let mutable s = 0
    while s < moSlots () do
        mdHpdMask <- mdHpdMask ||| (1 <<< (moHpdBit s))
        let pt = mdPt s
        if pt.HpdCtl = 0 then ddi <- ddi ||| (8 <<< pt.HpdShift)
        else tc <- tc ||| (8 <<< pt.HpdShift)
        if moIsTc s = 1 then
            mdDeHpdMask <- mdDeHpdMask ||| (1 <<< (16 + moTc s)) ||| (1 <<< moTc s)
        s <- s + 1
    if (mdI ()).IsDgfx = 0 then intelWr regHpdFilter 0xF8     // SHPD_FILTER_CNT (PCH <= TGP only)
    intelWr regSdeImr ((intelRd regSdeImr) &&& ~~~mdHpdMask)
    intelWr regHotplugDdi ddi
    intelWr regHotplugTc tc
    if mdHas featNorthTcHpd = 1 then
        // Type-C DP-alt / TBT: north GEN11_TC/TBT_HOTPLUG_CTL + DE HPD IMR.
        intelWr regTcHotplug (tc &&& 0x8888)
        intelWr regTbtHotplug (tc &&& 0x8888)
        intelWr regDeHpdImr ((intelRd regDeHpdImr) &&& ~~~mdDeHpdMask)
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
    let ctl = intelRd regPwrCtl
    let pw1 = ctl &&& 1
    if pw1 = 0 then 0
    elif mdPipeAInPg1 () = 1 && p = 0 then 1
    else (ctl >>> (2 * (mdPipeWell p))) &&& 1

let mdFirmwareLit () =
    let mutable lit = 0
    let mutable p = 0
    while p < 4 do
        if mdPipePowered p = 1 then
            let tc = (intelRd (regTransConf p)) >>> 31
            let pc = (intelRd (regPlaneCtl p 0)) >>> 31
            if (tc &&& 1) = 1 && (pc &&& 1) = 1 then lit <- 1
        p <- p + 1
    lit

// VBT: OpRegion, else (discrete) SPI flash (intel_bios_get_vbt order).
let mdVbtInit () =
    let ok = vbtInit gpuPciBus gpuPciDev gpuPciFunc
    if ok = 0 && (mdI ()).IsDgfx = 1 then
        let _ = vbtFromSpi ()
        ()

let mdColdStart () =
    putS "[MODESET] no firmware display: cold-start modeset\n"
    mdVbtInit ()
    mdCoreInit 0
    if mdHas featSnpsCal = 1 then snpsWaitCalibration ()
    mdHpdSetup ()
    let mutable n = 0
    let mutable s = 0
    while s < moSlots () do
        let k = mdDetect s
        if k > 0 then n <- n + mdBringUp s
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
    let ht = intelRd (regTr 0x60000 p)
    let vt = intelRd (regTr 0x6000C p)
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

// Combo DPLL feeding phy (DPCLKA select), recorded as in use by slot s.
let mdAdoptPllCombo (s: int) =
    let phy = moPhy s
    let pll = ((intelRd (mdDpclkaReg phy)) >>> (mdDpclkaShift phy)) &&& 3
    moPll.[s] <- pll
    mdPllUsers.[pll] <- mdPllUsers.[pll] ||| (1 <<< s)
    mdPllCfg0.[pll] <- intelRd mdPllCfg0Regs.[pll]
    mdPllCfg1.[pll] <- intelRd mdPllCfg1Regs.[pll]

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
let mdAdoptPipe (p: int) =
    let fc = intelRd (regTr 0x60400 p)
    let port = ((fc >>> 27) &&& 0xF) - 1
    let s = if fc >>> 31 &&& 1 = 1 && port >= 0 then mdSlotOfPort port else -1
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
    let src = intelRd (0x6001C + p * 0x1000)
    mpSlot.[p] <- s
    moPipe.[s] <- p
    mpW.[p] <- (src >>> 16) + 1
    mpH.[p] <- (src &&& 0xFFFF) + 1
    let m = mdFindTimings s p
    moMode.[s] <- m
    if moIsDp s = 1 then
        moLanes.[s] <- ((fc >>> 1) &&& 7) + 1
        moRate.[s] <- mdLinkRateOf s
    if m >= 0 then mpClk.[p] <- mdModeClk s m
    elif moIsDp s = 1 && moRate.[s] > 0 then
        mpClk.[p] <- ((intelRd (regTr 0x60040 p)) * (moRate.[s] / 10)) / ((intelRd (regTr 0x60044 p)) / 10)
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
    mdAudioOn s p mpClk.[p]
    1

let mdAdoptFirmware () =
    putS "[MODESET] firmware display: adopting it\n"
    mdVbtInit ()
    mdReadRefclk ()
    mdReadCdclk ()
    mdVoltLevel <- mdVoltageOf mdCdclk
    mdCoreUp <- 1
    let mutable p = 0
    while p < 4 do
        if mdPipePowered p = 1 && (intelRd (regTransConf p)) >>> 31 &&& 1 = 1 then
            let _ = mdAdoptPipe p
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
            if k > 0 then n <- n + mdBringUp s
        s <- s + 1
    putS "[MODESET] handoff done: "
    putd n
    putS " more output(s) lit\n"

// ----------------------------------------------------------------------------
// Hand pipes lit after the takeover to gpu_intel.fs (mirror of the primary).
// ----------------------------------------------------------------------------
let mdTakenOver () = if intelPipe >= 0 && intelFbCpu0 <> 0 then 1 else 0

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
let mdModeHz (s: int) (m: int) =
    let t = (mdModeAt s m mfHtot) * (mdModeAt s m mfVtot)
    if t = 0 then 0 else ((mdModeAt s m mfClock) * 1000000) / t

let mdOutModeAt (o: int) (m: int) (f: int) =
    if o < 0 || o >= moSlots () || m < 0 || m >= mdModeCount.[o] then 0
    elif f = gpuOutModeW then mdModeAt o m mfHact
    elif f = gpuOutModeH then mdModeAt o m mfVact
    elif f = gpuOutModeHz then mdModeHz o m
    elif f = gpuOutModeClk then mdModeAt o m mfClock
    elif f = gpuOutModePref then ((mdModeAt o m mfFlags) >>> 2) &&& 1
    else 0

let mdOutModeCount (o: int) = if o < 0 || o >= moSlots () then 0 else mdModeCount.[o]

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
        gpuOutHz.[s] <- if moMode.[s] >= 0 then mdModeHz s moMode.[s] else 0
    else
        gpuOutState.[s] <- if moKind.[s] > 0 then 1 else 0
        gpuOutMode.[s] <- -1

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

// Lit DP output whose sink is still there with a trained link: keep it
// (i915 detect + link check), no modeset.
let mdStillGood (s: int) =
    if mdLive s = 1 && moPipe.[s] >= 0 && moIsDp s = 1 then
        let _ = mdReadStatus s
        if mdCrDone s = 1 && mdEqDone s = 1 then 1 else 0
    else 0

let mdOnLongFull (s: int) =
    let live = mdLive s
    if live = 1 then mdPutHpd s " long pulse: connected\n" else mdPutHpd s " long pulse: disconnected\n"
    if moPipe.[s] >= 0 then
        mdRelease s
        mdDisable s
    if live = 0 && moIsTc s = 1 then tcDisconnect (moTc s)
    if live = 1 then
        let k = mdDetect s
        let ok = if k > 0 then mdBringUp s else 0
        if ok = 1 then
            mdAdopt moPipe.[s]
            mdPutHpd s " plugged: pipe "
            putc (65 + moPipe.[s])
            putS " lit (#"
            putd mdHpdEvents
            putS ")\n"
        else mdPutHpdEnd s " plugged: nothing lit"
    else mdPutHpdEnd s " unplugged: outputs off"

let mdOnLong (s: int) =
    if mdStillGood s = 1 then mdPutHpd s " long pulse: still connected, link OK\n"
    else mdOnLongFull s

// Short pulse: service IRQ vector, then check the link (CR + EQ + align).
let mdLinkOk (s: int) =
    let _ = mdReadStatus s
    if mdCrDone s = 1 && mdEqDone s = 1 then 1 else 0

let mdOnShort (s: int) =
    mdPutHpd s " short pulse\n"
    if moIsDp s = 1 && moPipe.[s] >= 0 then
        let v = mdDpcdRead1 (moPort s) 0x201
        if v > 0 then
            let _ = mdDpcdWrite1 (moPort s) 0x201 v
            ()
        if mdLinkOk s = 0 then
            mdPutHpd s " link lost: retraining\n"
            let m = moMode.[s]
            let p = moPipe.[s]
            mdRelease s
            mdDisable s
            let _ = mdModeFits s m
            let ok = mdEnable s p m
            if ok = 1 then mdAdopt p
            if ok = 1 then mdPutHpdEnd s " retrained" else mdPutHpdEnd s " retrain FAILED"
        else mdPutHpdEnd s " link OK"

// ----------------------------------------------------------------------------
// Entry points for the GPU proc (gpuDoOutEnable / Disable / Retrain).
// ----------------------------------------------------------------------------
// Light output o at mode m (-1 = preferred / largest that fits).  1/0.
let intelOutEnable (o: int) (m: int) =
    if o < 0 || o >= moSlots () || moKind.[o] = 0 then 0
    else
    if moPipe.[o] >= 0 then mdDisable o
    let mm = if m >= 0 && m < mdModeCount.[o] && mdModeFits o m = 1 then m else mdPickMode o
    let p = if mm >= 0 then mdFreePipe o else -1
    let ok = if p >= 0 then mdEnable o p mm else 0
    mdOutPublish o
    ok

let intelOutDisable (o: int) =
    if o >= 0 && o < moSlots () then
        if moPipe.[o] >= 0 then mdDisable o
        if moIsTc o = 1 && mdLive o = 0 then tcDisconnect (moTc o)
        mdOutPublish o
    1

// Full re-enable at the current mode (link loss).
let intelOutRetrain (o: int) =
    if o < 0 || o >= moSlots () || moPipe.[o] < 0 then 0
    else
    let m = moMode.[o]
    let p = moPipe.[o]
    mdDisable o
    let _ = mdModeFits o m
    let ok = mdEnable o p m
    mdOutPublish o
    ok

// Event-mode hotplug (a GPU proc consumes gpuOut events): detect + report.
let mdReportLong (s: int) =
    let live = mdLive s
    if live = 1 then
        let k = mdDetect s
        mdOutPublish s
        if k > 0 then gpuOutEventPush gpuOutEvConnect s
        mdPutHpdEnd s " reported connect"
    else
        gpuOutState.[s] <- 0
        gpuOutEventPush gpuOutEvDisconnect s
        mdPutHpdEnd s " reported disconnect"

let mdReportShort (s: int) =
    if moIsDp s = 1 && moPipe.[s] >= 0 then
        let v = mdDpcdRead1 (moPort s) 0x201
        if v > 0 then
            let _ = mdDpcdWrite1 (moPort s) 0x201 v
            ()
        if mdLinkOk s = 0 then
            gpuOutEventPush gpuOutEvRetrain s
            mdPutHpdEnd s " reported link loss"

let mdHpdSlotAt (s: int) (r: int) (sh: int) =
    let v = intelRd r
    let st = (v >>> sh) &&& 3
    if st <> 0 then intelWr r ((v &&& ~~~(0x33333333)) ||| (st <<< sh))   // W1C just ours
    if gpuOutConsumer = 1 then
        if st &&& 2 <> 0 then mdReportLong s
        elif st &&& 1 <> 0 then mdReportShort s
    elif st &&& 2 <> 0 then
        mdOnLong s
        mdOutPublish s
    elif st &&& 1 <> 0 then mdOnShort s

let mdHpdSlot (s: int) = mdHpdSlotAt s (mdPulseReg s) (mdPulseShift s)

// Type-C DP-alt / TBT pulses (gen11_hpd_irq_handler).
let mdHpdPollDe () =
    let iir = (intelRd regDeHpdIir) &&& mdDeHpdMask
    if iir <> 0 then
        intelWr regDeHpdIir iir
        mdHpdEvents <- mdHpdEvents + 1
        let mutable s = 2
        while s < moSlots () do
            let tc = moTc s
            if (iir >>> (16 + tc)) &&& 1 = 1 then mdHpdSlotAt s regTcHotplug (4 * tc)
            elif (iir >>> tc) &&& 1 = 1 then mdHpdSlotAt s regTbtHotplug (4 * tc)
            s <- s + 1

let mdHpdPoll () =
    if mdDeHpdMask <> 0 then mdHpdPollDe ()
    let iir = (intelRd regSdeIir) &&& mdHpdMask
    if iir <> 0 then
        intelWr regSdeIir iir
        mdHpdEvents <- mdHpdEvents + 1
        let mutable s = 0
        while s < moSlots () do
            if (iir >>> (moHpdBit s)) &&& 1 = 1 then mdHpdSlot s
            s <- s + 1

// One hotplug service pass, run by the GPU proc (never by another proc).
let mdHpdService () =
    if mdHpdOn = 1 then
        if mdHpdStarted = 0 then
            mdHpdStarted <- 1
            putS "[HPD] hotplug service started (GPU proc)\n"
        mdHpdPoll ()
    mdAudioService ()

// ----------------------------------------------------------------------------
// Orderly shutdown (all outputs off, PLLs off) so a later driver (Linux)
// starts from a clean, consistent state.
// ----------------------------------------------------------------------------
let mdShutdown () =
    mdHpdOn <- 0
    let mutable s = moSlots () - 1
    while s >= 0 do
        if moPipe.[s] >= 0 then
            mdRelease s
            mdDisable s
        s <- s - 1

// ----------------------------------------------------------------------------
// Bind hook: runs before gpu_intel.fs's bind.
// ----------------------------------------------------------------------------

let mdBind () =
    if intelBound = 0 then
        intelBar0 <- gpuPciBar0
        pciEnableMemoryBusMaster gpuPciBus gpuPciDev gpuPciFunc
        let mapped = if intelBar0 = 0 then 0 else pageMapIdentityRange intelBar0 intelBar0Bytes
        if mapped = 1 then
            mdInfoInit gpuPciDid
            if mdFirmwareLit () = 0 then mdColdStart () else mdAdoptFirmware ()
    if intelBound = 0 && mdCoreUp = 1 then
        gpuOutModeCountHook <- fun o -> mdOutModeCount o
        gpuOutModeAtHook <- fun o m f -> mdOutModeAt o m f
        mdOutPublishAll ()
    intelGpuBind ()
    // Hotplug + shutdown run in the GPU proc (gpu_out.fs dispatch entries).
    gpuDoOutService <- fun () -> mdHpdService ()
    gpuDoOutEnable <- fun o m -> intelOutEnable o m
    gpuDoOutDisable <- fun o -> intelOutDisable o
    gpuDoOutRetrain <- fun o -> intelOutRetrain o
    gpuOutQuiesce <- fun () -> mdShutdown ()

gpuBindIntel <- fun () -> mdBind ()
