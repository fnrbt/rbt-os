[<AutoOpen>]
module IntelAudio

// ============================================================================
// Display audio, display side (Intel HSW+ "AUD_*" registers), run by the GPU
// proc.  This is the display half of what i915 does in intel_audio.c
// (Linux 7.0); the HD Audio half is os/hda.fs.
//
// Codec enable/disable (hsw_audio_codec_enable / _disable):
//   - mdAudioOn runs at the end of a successful output enable (or an adopted
//     firmware-lit output) when the sink has audio.
//   - mdAudioOff runs at the start of an output disable, before the
//     transcoder goes off.
// The HDA codec sees the result through the hardware:
//   - AUDIO_OUTPUT_ENABLE is the codec pin's presence detect.
//   - The transcoder's DDI select is the codec pin.
// As in i915, the hardware ELD buffer is left invalid.  The ELD goes to the
// audio driver as a message, the way i915 hands it over through the audio
// component (get_eld).
//
// i915's audio component becomes two rings.  The kernel creates them
// Mode changes and ELD requests travel over the explicitly wired duplex port.
// Requests and notifications are words; ELD replies use an owned bounded
// buffer. The GPU proc serves the request endpoint from its output tick.
// ============================================================================

[<Struct>]
type DisplayAudioPort = { Send: SendEndpoint; Receive: RecvEndpoint }

let displayAudioConnect () =
    let struct (_, req, receiver) = endpointCreate 32
    let struct (_, events, listen) = endpointCreate 32
    if req = 0L<sendendpoint> || events = 0L<sendendpoint> then failwith "audio: display connection"
    struct ({ Send = req; Receive = listen }, { Send = events; Receive = receiver })

let displayAudioMove port who =
    { Send = endpointMoveSend port.Send who false
      Receive = endpointMoveRecv port.Receive who false }

let displayAudioAbsent = { Send = 0L<sendendpoint>; Receive = 0L<recvendpoint> }

let adGetPower = 1
let adPutPower = 2
let adSyncRate = 3
let adGetEld = 4
let adEvNotify = 0x90
let adEldMax = 128
let adMsgBytes = 8 + adEldMax

// registers (intel_audio_regs.h)
let regAudCfg (t: int) = 0x65000 + t * 0x100
let regAudMCts (t: int) = 0x65028 + t * 0x100
let regAudPinEldCpVld = 0x650C0
let regAudChicken = 0x65F10
let regAudFreqCntrl = 0x65900
let regAudPinBufCtl = 0x48414
let regAudTsCdclkM = 0x65EA0
let regAudTsCdclkN = 0x65EA4
let audCfgNValueIndex = 1 <<< 29
let audCfgNProgEnable = 1 <<< 28
let audCfgNMask = (0xFF <<< 20) ||| (0xFFF <<< 4)
let audCfgPixClkMask = 0xF <<< 16
let audMCtsProgEnable = 1 <<< 20
let audMCtsValueIndex = 1 <<< 21
let audFreqGen12 = IntelScanout.audFreqGen12Val          // 8T, PULLCLKS 0, BCLK 96 MHz
let audOutEn (t: int) = 4 <<< (4 * t)
let audEldValid (t: int) = 1 <<< (4 * t)

// Private to the GPU process. No endpoint or connector state is looked up.
type DisplayAudio =
    { Wire: DisplayAudioPort
      Slots: int array
      Clocks: int array
      Tmds: int array
      Rates: int array
      Eld: int array
      EldLength: int array
      mutable PowerRefs: int
      mutable WellOwned: bool
      mutable UseSwDpMaud: bool
      mutable FreqCntrl: int
      mutable LastTsCdclk: int
      mutable Initialized: bool }

let displayAudioState wire =
    { Wire = wire; Slots = [| -1; -1; -1; -1 |]
      Clocks = Array.zeroCreate 4; Tmds = Array.zeroCreate 4; Rates = Array.zeroCreate 4
      Eld = Array.zeroCreate (4 * adEldMax); EldLength = Array.zeroCreate 4
      PowerRefs = 0; WellOwned = false; UseSwDpMaud = false; FreqCntrl = -1
      LastTsCdclk = -1; Initialized = false }

let adEdid (s: int) (i: int) = mdEdidAt s i

// Byte offset of the first CTA extension block, or -1.
let adCtaBlock (s: int) =
    if s < 0 || s >= mdEdidLen.Length then -1
    else
    let n = (gpuMin mdEdidMax mdEdidLen.[s]) / 128
    let mutable b = -1
    let mutable k = 1
    while k < n do
        if b < 0 && adEdid s (k * 128) = 0x02 then b <- k * 128
        k <- k + 1
    b

// drm_detect_monitor_audio: CTA basic audio, or any audio data block.
let adSinkHasAudio (s: int) =
    let b = adCtaBlock s
    if b < 0 then 0
    elif (adEdid s (b + 3)) &&& 0x40 <> 0 then 1
    else
    let d = adEdid s (b + 2)
    let dLim = if d >= 4 && d <= 127 then b + d else b
    let mutable has = 0
    let mutable o = b + 4
    let mutable stop = 0
    while o < dLim && stop = 0 do
        let hdr = adEdid s o
        let nextO = o + 1 + (hdr &&& 0x1F)
        if nextO > dLim then stop <- 1
        else
            if hdr >>> 5 = 1 then has <- 1
            o <- nextO
    has

// drm_edid_to_eld for transcoder t: header, monitor name (0xFC
// descriptor, up to 13 chars), SADs (at most 15), speaker allocation, AI
// bit from the HDMI VSDB, connection type.  eld[6] (A/V sync delay) is 0:
// no latency fields are used.
let private adBuildEld (a: DisplayAudio) (s: int) (t: int) =
    if s >= 0 && s < mdEdidLen.Length && t >= 0 && t < 4 then
        let e = t * adEldMax
        let mutable i = 0
        while i < adEldMax do
            a.Eld.[e + i] <- 0
            i <- i + 1
        let mutable mnl = 0
        let mutable dsc = 54
        while dsc < 126 do
            if mnl = 0 && adEdid s dsc = 0 && adEdid s (dsc + 1) = 0 && adEdid s (dsc + 3) = 0xFC then
                let mutable k = 0
                let mutable stop = 0
                while k < 13 && stop = 0 do
                    let c = adEdid s (dsc + 5 + k)
                    if c = 0x0A then stop <- 1
                    else
                        a.Eld.[e + 20 + k] <- c
                        k <- k + 1
                mnl <- k
            dsc <- dsc + 18
        let b = adCtaBlock s
        let rev = if b >= 0 then adEdid s (b + 1) else 0
        a.Eld.[e + 0] <- 2 <<< 3
        a.Eld.[e + 4] <- (rev <<< 5) ||| mnl
        a.Eld.[e + 16] <- adEdid s 8
        a.Eld.[e + 17] <- adEdid s 9
        a.Eld.[e + 18] <- adEdid s 10
        a.Eld.[e + 19] <- adEdid s 11
        let mutable sads = 0
        let mutable ai = 0
        if b >= 0 then
            let d = adEdid s (b + 2)
            let dLim = if d >= 4 && d <= 127 then b + d else b
            let mutable o = b + 4
            let mutable stop = 0
            while o < dLim && stop = 0 do
                let hdr = adEdid s o
                let tag = hdr >>> 5
                let len = hdr &&& 0x1F
                let nextO = o + 1 + len
                if nextO > dLim then stop <- 1
                else
                    if tag = 1 then
                        let mutable j = 0
                        while j + 3 <= len && sads < 15 do
                            a.Eld.[e + 20 + mnl + sads * 3] <- adEdid s (o + 1 + j)
                            a.Eld.[e + 21 + mnl + sads * 3] <- adEdid s (o + 2 + j)
                            a.Eld.[e + 22 + mnl + sads * 3] <- adEdid s (o + 3 + j)
                            sads <- sads + 1
                            j <- j + 3
                    if tag = 4 && len >= 1 then a.Eld.[e + 7] <- adEdid s (o + 1)
                    if tag = 3 && len >= 6 && adEdid s (o + 1) = 0x03 && adEdid s (o + 2) = 0x0C && adEdid s (o + 3) = 0 then
                        if (adEdid s (o + 6)) &&& 0x80 <> 0 then ai <- 2
                    o <- nextO
        let conn = if moIsDp s = 1 then 4 else 0
        a.Eld.[e + 5] <- (sads <<< 4) ||| conn ||| ai
        let baseline = 16 + mnl + sads * 3
        a.Eld.[e + 2] <- (baseline + 3) / 4
        a.EldLength.[t] <- 4 + a.Eld.[e + 2] * 4

// One vblank of pipe p (PIPE_FRMCOUNT), at most 100 ms.
let adWaitVblank (p: int) =
    if p >= 0 && p < 4 then
        let f0 = intelRd ((regPipeFrmCount p) * 1<regoff>)
        if f0 <> -1 then
            let _ = mdWait (regPipeFrmCount p) (-1) (f0 + 1) 100000
            ()

// audio_config_hdmi_pixel_clock: index of the pixel clock, else 25.2 MHz.
let adHdmiClocks : int[] =
    [| 25175; 25200; 27000; 27027; 54000; 54054; 74176; 74250;
       148352; 148500; 296703; 297000; 593407; 594000 |]
let adHdmiClockIdx (clk: int) = IntelScanout.hdmiAudioClockIdx clk

// audio_config_hdmi_get_n, 24 bpp table: only 297/594 MHz TMDS (and the
// /1.001 rates) have fixed N; everything else uses automatic N (0).
let adHdmiN (rate: int) (tmds: int) = IntelScanout.hdmiAudioN rate tmds

// hsw_audio_config_update
let private adConfigUpdate (a: DisplayAudio) (s: int) (t: int) =
    if s >= 0 && s < moSlots () && t >= 0 && t < 4 then
        if moIsDp s = 1 then
            // DP: time stamps, hardware Maud/Naud by default (AUD_M_CTS_M_VALUE_INDEX = 1, M_PROG_ENABLE = 0);
            // opt-in software Maud/Naud when a.UseSwDpMaud = true.
            let linkRate = if moRate.[s] > 0 then moRate.[s] else a.Tmds.[t]
            if a.Tmds.[t] <> linkRate && linkRate > 0 then
                a.Tmds.[t] <- linkRate
            let curCfg = intelRd ((regAudCfg t) * 1<regoff>)
            if curCfg <> -1 then
                let curM = intelRd ((regAudMCts t) * 1<regoff>)
                let struct (cfgVal, mVal, _, _) =
                    IntelScanout.dpAudioRegVals curCfg (if curM <> -1 then curM else 0) a.Rates.[t] linkRate a.UseSwDpMaud
                intelWr ((regAudCfg t) * 1<regoff>) cfgVal
                if curM <> -1 then
                    intelWr ((regAudMCts t) * 1<regoff>) mVal
        else
            let cur = intelRd ((regAudCfg t) * 1<regoff>)
            if cur <> -1 then
                let v = IntelScanout.hdmiAudioCfgVal cur a.Clocks.[t] a.Rates.[t] a.Tmds.[t]
                intelWr ((regAudCfg t) * 1<regoff>) v
                let curM = intelRd ((regAudMCts t) * 1<regoff>)
                if curM <> -1 then
                    intelWr ((regAudMCts t) * 1<regoff>) (IntelScanout.hdmiAudioMCtsVal curM)

// Read-only DP Maud/Naud plumbing check for transcoder p.
// Returns (linkRateKHz, audioRateHz, maud, naud), or (0, 0, 0, 0) when inactive / non-DP.
let mdAudioDpMaudCheck (a: DisplayAudio) (p: int) =
    if p >= 0 && p < 4 && a.Slots.[p] >= 0 && moIsDp a.Slots.[p] = 1 then
        let linkRate = a.Tmds.[p]
        let audioRate = a.Rates.[p]
        let naud = IntelScanout.dpAudioNaudDefault
        let maud = IntelScanout.dpAudioMaud audioRate linkRate naud
        struct (linkRate, audioRate, maud, naud)
    else struct (0, 0, 0, 0)

// Guard AUD_* accesses on mdAudioOff / adSyncRate / mdAudioSyncDpLink when
// HSW_PWR_WELL_CTL2 is unreadable (-1) or when pwSkl PW_2 is powered down.
let private adWellReady () =
    let pwrCtl = intelRd (regPwrCtl * 1<regoff>)
    IntelScanout.audioWellReady pwrCtl (mdI ()).PowerWells

// Sync DisplayAudio cached DP link rate and AUD_* config when a DP link
// retrain changes moRate.[s] while audio.Slots.[p] = s.
// Returns 1 when synced or not needed, 0 when power well is off or rate invalid.
let mdAudioSyncDpLink (a: DisplayAudio) (s: int) (p: int) =
    if s >= 0 && s < moSlots () && p >= 0 && p < 4 && moIsDp s = 1 && a.Slots.[p] = s then
        let oldRate = a.Tmds.[p]
        let newRate = moRate.[s]
        if IntelScanout.dpAudioNeedsLinkUpdate true true oldRate newRate then
            if adWellReady () then
                adConfigUpdate a s p
                putS "[AUDIO] "
                mdPutSlot s
                putS " DP link rate "
                putd oldRate
                putS "->"
                putd newRate
                putS " kHz, audio config updated\n"
                if IntelScanout.isValidDpAudioLinkRate newRate then 1 else 0
            else
                putS "[AUDIO] power well off, skipping DP link rate sync\n"
                0
        else 1
    else 1

let private adNotify (a: DisplayAudio) (port: int) =
    endpointTrySend a.Wire.Send (adEvNotify ||| (port <<< 8)) |> ignore

// Re-program AUD_TS_CDCLK_M/N on display 13+ after a runtime CDCLK change
// (cdclk_change_post).  Safe no-op when audio is uninitialized, displayVer < 13,
// the audio power well is down or unreadable, or newCdclk is non-positive /
// below 400 kHz / -1.  Records LastTsCdclk only after programming so adPowerGet
// can catch up when PW_2 comes back up.
let adOnCdclkChange (a: DisplayAudio) (newCdclk: int) =
    if a.Initialized then
        let ver = (mdI ()).DisplayVer
        if ver >= 13 then
            let tsN = IntelScanout.audioTsCdclkN newCdclk
            if tsN > 0 && IntelScanout.audioWellIsOn (intelRd (regPwrCtl * 1<regoff>)) (mdI ()).PowerWells then
                intelWr (regAudTsCdclkN * 1<regoff>) tsN
                intelWr (regAudTsCdclkM * 1<regoff>) (60 ||| (1 <<< 31))
                a.LastTsCdclk <- newCdclk

// intel_audio_component_init + cdclk_change_post: AUD_FREQ_CNTRL value to
// restore at get_power (BIOS value on Gen9..11, AUD_FREQ_GEN12 on Gen12+);
// AUD_TS_CDCLK M/N on display 13+.
let private adInitOnce (a: DisplayAudio) =
    if not a.Initialized then
        let ver = (mdI ()).DisplayVer
        let pwrCtl = if ver >= 12 then 0 else intelRd (regPwrCtl * 1<regoff>)
        if IntelScanout.audioFreqCntrlShouldCapture ver pwrCtl (mdI ()).PowerWells then
            a.Initialized <- true
            let saved = if ver >= 12 then audFreqGen12 else intelRd (regAudFreqCntrl * 1<regoff>)
            a.FreqCntrl <- IntelScanout.audioFreqCntrlVal ver saved
            adOnCdclkChange a mdCdclk

let private adActiveSlots (a: DisplayAudio) =
    let mutable n = 0
    let mutable t = 0
    while t < 4 do
        if a.Slots.[t] >= 0 then n <- n + 1
        t <- t + 1
    n

// Whether pipes B or C (which share PW_2 on pwSkl) are active or unreadable.
let private adPipesBcActive (pwrCtl: int) =
    let mutable active = false
    let mutable s = 0
    while s < moSlots () do
        if moPipe.[s] >= 1 then active <- true
        s <- s + 1
    if not active && IntelScanout.audioWellIsOn pwrCtl (mdI ()).PowerWells then
        let cb = intelRd ((IntelScanout.sklTransConfReg false 1) * 1<regoff>)
        let cc = intelRd ((IntelScanout.sklTransConfReg false 2) * 1<regoff>)
        if cb = -1 || cc = -1 || (cb &&& 0xC0000000) <> 0 || (cc &&& 0xC0000000) <> 0 then
            active <- true
    active

// Acquire the audio power well, tracking ownership on pwSkl when DisplayAudio
// transitions PW_2 from off -> on. Guards -1 MMIO reads and rolls back PW_2 if
// fuse PG fails after DisplayAudio turned it on. Returns struct (ok, pwrBefore)
// so callers (e.g. adPowerGet) reuse the pre-acquire HSW_PWR_WELL_CTL2 read.
let private adAcquireWell (a: DisplayAudio) (idx: int) =
    if idx < 0 || idx > 15 then struct (0, -1)
    else
    let wells = (mdI ()).PowerWells
    let pwrBefore = intelRd (regPwrCtl * 1<regoff>)
    if pwrBefore = -1 then struct (0, -1)
    else
        let reqBit = 1 <<< (2 * idx + 1)
        let stateBit = 1 <<< (2 * idx)
        let wasRequested = (pwrBefore &&& reqBit) <> 0
        let wasOn = (pwrBefore &&& stateBit) <> 0
        let ok = mdWellOn regPwrCtl idx
        let f = if ok = 1 then mdWaitFusePg (idx + 1) else 0
        if ok = 1 && f = 1 then
            if wells = 3 && not wasRequested && not wasOn then
                a.WellOwned <- true
            struct (1, pwrBefore)
        else
            if IntelScanout.audioShouldReleaseWell wells (not wasRequested && not wasOn) a.PowerRefs (adActiveSlots a) false then
                let pwrNow = intelRd (regPwrCtl * 1<regoff>)
                if pwrNow <> -1 && (pwrNow &&& reqBit) <> 0 && not (adPipesBcActive pwrNow) then
                    let _ = mdWellOff regPwrCtl idx
                    ()
            struct (0, pwrBefore)

// Release PW_2 on pwSkl when DisplayAudio turned it on, no HDA power ref or
// audio slot remains, and pipes B/C are off.
let adMaybeReleaseWell (a: DisplayAudio) =
    let wells = (mdI ()).PowerWells
    if IntelScanout.audioShouldReleaseWell wells a.WellOwned a.PowerRefs (adActiveSlots a) false then
        let pwrCtl = intelRd (regPwrCtl * 1<regoff>)
        if pwrCtl <> -1 && not (adPipesBcActive pwrCtl) then
            let idx = IntelScanout.audioPowerWellIdx wells
            if IntelScanout.audioWellDisableVal pwrCtl wells = -1 then
                a.WellOwned <- false
            elif mdWellOff regPwrCtl idx = 1 then
                a.WellOwned <- false
            else
                putS "[AUDIO] PW_2 release timeout\n"

// On pwSkl (Gen9), pipe A lives in PW_1 while AUD_* registers live in PW_2.
// Ensure PW_2 is powered before touching AUD_* when pipe A drives an
// audio-capable sink while pipes B/C are off. Does not bump a.PowerRefs
// (that tracks HDA component get_power/put_power separately); ownership is
// tracked via a.WellOwned so mdAudioOff can release PW_2 when idle.
let private adEnsurePowerWellForPipe (a: DisplayAudio) (p: int) =
    let wells = (mdI ()).PowerWells
    if IntelScanout.audioNeedsPowerWell wells p then
        let idx = IntelScanout.audioPowerWellIdx wells
        let struct (ok, _) = adAcquireWell a idx
        if ok = 1 then 1
        else
            putS "[AUDIO] power well unavailable for pipe "
            putc (65 + p)
            nl ()
            0
    else 1

// hsw_audio_codec_enable + intel_audio_codec_enable for output slot s on
// pipe/transcoder p.  clk = pixel clock (kHz).
let mdAudioOn (a: DisplayAudio) (s: int) (p: int) (clk: int) =
    if s >= 0 && s < moSlots () && p >= 0 && p < 4 && p < (mdI ()).Pipes && a.Wire.Send <> 0L<sendendpoint> then
        let k = moKind.[s]
        if (k = 1 || k = 2) && a.Slots.[p] < 0 && adSinkHasAudio s = 1 then
            if adEnsurePowerWellForPipe a p = 1 then
                adInitOnce a
                a.Clocks.[p] <- clk
                a.Tmds.[p] <- moRate.[s]
                let curVld = intelRd (regAudPinEldCpVld * 1<regoff>)
                if curVld <> -1 then
                    intelWr (regAudPinEldCpVld * 1<regoff>) (curVld ||| audOutEn p)
                adWaitVblank p
                let curVld2 = intelRd (regAudPinEldCpVld * 1<regoff>)
                if curVld2 <> -1 then
                    intelWr (regAudPinEldCpVld * 1<regoff>) (curVld2 &&& ~~~(audEldValid p))
                adConfigUpdate a s p
                adBuildEld a s p
                a.Slots.[p] <- s
                putS "[AUDIO] "
                mdPutSlot s
                putS " audio on, transcoder "
                putc (65 + p)
                putS ", "
                putd a.EldLength.[p]
                putS " bytes ELD\n"
                adNotify a (moPort s)

// hsw_audio_codec_disable + intel_audio_codec_disable.
let mdAudioOff (a: DisplayAudio) (s: int) =
    if s >= 0 && s < moSlots () then
        let mutable t = 0
        while t < 4 do
            if a.Slots.[t] = s then
                if adWellReady () then
                    let curCfg = intelRd ((regAudCfg t) * 1<regoff>)
                    if curCfg <> -1 then
                        intelWr ((regAudCfg t) * 1<regoff>) (IntelScanout.audioOffCfgVal curCfg (moIsDp s = 1))
                    let curVld = intelRd (regAudPinEldCpVld * 1<regoff>)
                    if curVld <> -1 then
                        intelWr (regAudPinEldCpVld * 1<regoff>) (curVld &&& ~~~(audEldValid t))
                    adWaitVblank t
                    adWaitVblank t
                    let curVld2 = intelRd (regAudPinEldCpVld * 1<regoff>)
                    if curVld2 <> -1 then
                        intelWr (regAudPinEldCpVld * 1<regoff>) (curVld2 &&& ~~~(audOutEn t))
                else
                    putS "[AUDIO] power well off, skipping AUD_* disable writes\n"
                a.Slots.[t] <- -1
                a.EldLength.[t] <- 0
                adMaybeReleaseWell a
                putS "[AUDIO] "
                mdPutSlot s
                putS " audio off\n"
                adNotify a (moPort s)
            t <- t + 1

// The transcoder whose audio is on for DDI port `port`, or -1.
let private adTrOfPort (a: DisplayAudio) (port: int) =
    let mutable r = -1
    let mutable t = 0
    while t < 4 do
        if a.Slots.[t] >= 0 && moPort a.Slots.[t] = port then r <- t
        t <- t + 1
    r

// Audio power: PW_3 on display 12 (tgl_pwdoms_pw_3), PW_2 on display 13
// (xelpd_pwdoms_pw_2) and display 9 (skl_power_wells_main) hold
// POWER_DOMAIN_AUDIO_PLAYBACK.  AUD_PIN_BUF_CTL is Gen12+ only.
// On display 13+, also syncs deferred AUD_TS_CDCLK_M/N if PW_2 was brought up
// or mdCdclk changed while PW_2 was down.
let private adPowerGet (a: DisplayAudio) =
    if a.PowerRefs > 0 then
        a.PowerRefs <- IntelScanout.audioPowerRefNext a.PowerRefs 1
    else
        let ver = (mdI ()).DisplayVer
        let wells = (mdI ()).PowerWells
        let idx = IntelScanout.audioPowerWellIdx wells
        let wasInit = a.Initialized
        let struct (ok, pwrBefore) = adAcquireWell a idx
        if ok = 1 then
            let pwrWasOn = IntelScanout.audioWellIsOn pwrBefore wells
            adInitOnce a
            if a.FreqCntrl <> -1 then
                intelWr (regAudFreqCntrl * 1<regoff>) a.FreqCntrl
            if IntelScanout.audioHasPinBufCtl ver then
                let curBuf = intelRd (regAudPinBufCtl * 1<regoff>)
                if curBuf <> -1 then
                    intelWr (regAudPinBufCtl * 1<regoff>) (curBuf ||| (1 <<< 31))
            if IntelScanout.audioShouldSyncTsCdclk wasInit ver pwrWasOn a.LastTsCdclk mdCdclk then
                adOnCdclkChange a mdCdclk
            a.PowerRefs <- IntelScanout.audioPowerRefNext a.PowerRefs 1
        else
            putS "[AUDIO] power well unavailable for get_power\n"

let private adPowerPut (a: DisplayAudio) =
    a.PowerRefs <- IntelScanout.audioPowerRefNext a.PowerRefs -1
    if a.PowerRefs = 0 then
        adMaybeReleaseWell a

let private adReply (a: DisplayAudio) port t =
    let h = bufAlloc adMsgBytes
    if h > 0 then
        let p = bufAddrK (bufH h)
        let len = if t >= 0 && t < 4 then gpuMax 0 (gpuMin adEldMax a.EldLength.[t]) else 0
        kWr32 p 0<bytes> port
        kWr32 p 4<bytes> len
        let mutable i = 0
        while i < len do
            kWr8 p (8<bytes> + i * 1<bytes>) a.Eld.[t * adEldMax + i]
            i <- i + 1
        bufSetLen h (8 + len)
        // Buffer handles have a generation above bit 15; notifications
        // are small scalar words on the same ordered endpoint.
        if pcmSendBuf a.Wire.Send h <> 1 then bufRelease h

let private adRequest (a: DisplayAudio) (m: int) =
    let kind = m &&& 255
    let port = (m >>> 8) &&& 15
    if kind = adGetPower then
        adPowerGet a
    elif kind = adPutPower then
        adPowerPut a
    elif kind = adSyncRate then
        let t = adTrOfPort a port
        if t >= 0 then
            a.Rates.[t] <- m >>> 12
            if adWellReady () then
                adConfigUpdate a a.Slots.[t] t
    elif kind = adGetEld then adReply a port (adTrOfPort a port)

let mdAudioService (a: DisplayAudio) =
    if a.Wire.Receive <> 0L<recvendpoint> then
        let mutable m = endpointTryRecv a.Wire.Receive
        while m >= 0 do
            adRequest a m
            m <- endpointTryRecv a.Wire.Receive
        if m = -2 then
            a.PowerRefs <- IntelScanout.audioPowerRefNext a.PowerRefs 0
            adMaybeReleaseWell a
