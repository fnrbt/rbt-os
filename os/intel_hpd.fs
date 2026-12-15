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
    if s = 0 then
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
    let mutable p = if s = 0 then 0 else 1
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
        if moIsTc s = 1 then
            tc <- tc ||| (8 <<< (4 * moTc s))
            mdDeHpdMask <- mdDeHpdMask ||| (1 <<< (16 + moTc s)) ||| (1 <<< moTc s)
        elif s = 0 || mdAdlp = 1 then ddi <- ddi ||| (8 <<< (4 * moPort s))
        else tc <- tc ||| (8 <<< (4 * (s - 1)))
        s <- s + 1
    intelWr regHpdFilter 0xF8
    intelWr regSdeImr ((intelRd regSdeImr) &&& ~~~mdHpdMask)
    intelWr regHotplugDdi ddi
    intelWr regHotplugTc tc
    if mdAdlp = 1 then
        // Type-C DP-alt / TBT: north GEN11_TC/TBT_HOTPLUG_CTL + DE HPD IMR.
        intelWr regTcHotplug (tc &&& 0x8888)
        intelWr regTbtHotplug (tc &&& 0x8888)
        intelWr regDeHpdImr ((intelRd regDeHpdImr) &&& ~~~mdDeHpdMask)
    mdHpdOn <- 1

// Sticky pulse status of slot s from SHOTPLUG_CTL: 2 = long, 1 = short.
let mdPulseReg (s: int) = if moIsTc s = 1 then regHotplugTc elif s = 0 || mdAdlp = 1 then regHotplugDdi else regHotplugTc
let mdPulseShift (s: int) = if moIsTc s = 1 then 4 * moTc s elif s = 0 || mdAdlp = 1 then 4 * moPort s else 4 * (s - 1)

// ----------------------------------------------------------------------------
// Cold start.
// ----------------------------------------------------------------------------
// A pipe was lit by firmware: transcoder + plane enabled (only read
// registers in powered wells).
let mdPipePowered (p: int) =
    let ctl = intelRd regPwrCtl
    let pw1 = ctl &&& 1
    if pw1 = 0 then 0
    elif mdAdlp = 0 && p = 0 then 1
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

let mdColdStart () =
    putS "[MODESET] no firmware display: cold-start modeset\n"
    let _ = vbtInit gpuPciBus gpuPciDev gpuPciFunc
    mdCoreInit 0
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

let mdOnLong (s: int) =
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

let mdHpdSlotAt (s: int) (r: int) (sh: int) =
    let v = intelRd r
    let st = (v >>> sh) &&& 3
    if st <> 0 then intelWr r ((v &&& ~~~(0x33333333)) ||| (st <<< sh))   // W1C just ours
    if st &&& 2 <> 0 then mdOnLong s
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

let mdHpdProc () =
    putS "[HPD] hotplug monitor started\n"
    // Poll every 20 ms (timed sync on Never = sleep).
    let period = 20000 * gpuMax 1 tscPerUs
    let mutable running = 1
    while running = 1 do
        let _ = sync Never period
        if mdHpdOn = 1 then mdHpdPoll ()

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
let mutable mdHpdPid = 0

let mdBind () =
    if intelBound = 0 then
        intelBar0 <- gpuPciBar0
        pciEnableMemoryBusMaster gpuPciBus gpuPciDev gpuPciFunc
        let mapped = if intelBar0 = 0 then 0 else pageMapIdentityRange intelBar0 intelBar0Bytes
        if mapped = 1 then
            mdAdlp <- intelIsDisplay13Id gpuPciDid
            if mdFirmwareLit () = 0 then mdColdStart ()
    intelGpuBind ()
    if mdHpdOn = 1 && mdHpdPid = 0 then
        mdHpdPid <- spawn (fun () -> mdHpdProc ())

gpuBindIntel <- fun () -> mdBind ()
