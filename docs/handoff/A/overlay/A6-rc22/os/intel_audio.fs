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
// (hdaBoot) before either proc exists.  The procs share no state and make
// no cross-proc calls.
//   audDispReq  HDA proc -> GPU proc, 32-byte msgs:
//                 [0] kind  [4] port  [8] transcoder (-1 = SST)  [12] arg
//     adGetPower   (get_power): audio power well on; the first get restores
//                  AUD_FREQ_CNTRL and sets AUD_PIN_BUF_ENABLE.  Answered
//                  adEvPower [12] = CDCLK kHz.
//     adPutPower   (put_power): refcount only.
//     adSyncRate   (sync_audio_rate) [12] = sample rate: AUD_CONFIG N for HDMI.
//     adGetEld     (get_eld): answered adEvEld.
//   audDispEv   GPU proc -> HDA proc:
//     adEvNotify   (pin_eld_notify) port, transcoder: audio on that port was
//                  enabled or disabled.  Ask adGetEld for the new state.
//     adEvEld      [12] = 1 audio enabled / 0 not, [16] ELD length,
//                  [20..] ELD bytes (drm_edid_to_eld layout).
//     adEvPower    [12] = CDCLK kHz.
// The GPU proc reads audDispReq from its 20 ms output service tick
// (mdAudioService).
// ============================================================================

let mutable audDispReq = 0
let mutable audDispEv = 0

let adGetPower = 1
let adPutPower = 2
let adSyncRate = 3
let adGetEld = 4
let adEvPower = 0x81
let adEvEld = 0x84
let adEvNotify = 0x90
let adEldMax = 128
let adMsgBytes = 20 + 128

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
let audFreqGen12 = (2 <<< 14) ||| (1 <<< 4)          // 8T, PULLCLKS 0, BCLK 96 MHz
let audOutEn (t: int) = 4 <<< (4 * t)
let audEldValid (t: int) = 1 <<< (4 * t)

// per transcoder (GPU proc state): output slot with audio on, or -1
let adTrSlot : int[] = [| -1; -1; -1; -1 |]
let adTrClk : int[] = Array.zeroCreate 4            // pixel clock, kHz
let adTrTmds : int[] = Array.zeroCreate 4           // HDMI TMDS / port clock, kHz
let adTrRate : int[] = Array.zeroCreate 4           // sample rate from the audio driver
let adEld : int[] = Array.zeroCreate (4 * 128)
let adEldLen : int[] = Array.zeroCreate 4
let mutable adPowerRefs = 0
let mutable adInit = 0
let mutable adNotifies = 0

let adEdid (s: int) (i: int) = mdEdidAt s i

// Byte offset of the first CTA extension block, or -1.
let adCtaBlock (s: int) =
    let n = mdEdidLen.[s] / 128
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
    let mutable has = 0
    let mutable o = b + 4
    while o < b + d && d >= 4 do
        let hdr = adEdid s o
        if hdr >>> 5 = 1 then has <- 1
        o <- o + 1 + (hdr &&& 0x1F)
    has

// drm_edid_to_eld into adEld for transcoder t: header, monitor name (0xFC
// descriptor, up to 13 chars), SADs (at most 15), speaker allocation, AI
// bit from the HDMI VSDB, connection type.  eld[6] (A/V sync delay) is 0:
// no latency fields are used.
let adBuildEld (s: int) (t: int) =
    let e = t * adEldMax
    let mutable i = 0
    while i < adEldMax do
        adEld.[e + i] <- 0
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
                    adEld.[e + 20 + k] <- c
                    k <- k + 1
            mnl <- k
        dsc <- dsc + 18
    let b = adCtaBlock s
    let rev = if b >= 0 then adEdid s (b + 1) else 0
    adEld.[e + 0] <- 2 <<< 3
    adEld.[e + 4] <- (rev <<< 5) ||| mnl
    adEld.[e + 16] <- adEdid s 8
    adEld.[e + 17] <- adEdid s 9
    adEld.[e + 18] <- adEdid s 10
    adEld.[e + 19] <- adEdid s 11
    let mutable sads = 0
    let mutable ai = 0
    if b >= 0 then
        let d = adEdid s (b + 2)
        let mutable o = b + 4
        while o < b + d && d >= 4 do
            let hdr = adEdid s o
            let tag = hdr >>> 5
            let len = hdr &&& 0x1F
            if tag = 1 then
                let mutable j = 0
                while j + 3 <= len && sads < 15 do
                    adEld.[e + 20 + mnl + sads * 3] <- adEdid s (o + 1 + j)
                    adEld.[e + 21 + mnl + sads * 3] <- adEdid s (o + 2 + j)
                    adEld.[e + 22 + mnl + sads * 3] <- adEdid s (o + 3 + j)
                    sads <- sads + 1
                    j <- j + 3
            if tag = 4 && len >= 1 then adEld.[e + 7] <- adEdid s (o + 1)
            if tag = 3 && len >= 6 && adEdid s (o + 1) = 0x03 && adEdid s (o + 2) = 0x0C && adEdid s (o + 3) = 0 then
                if (adEdid s (o + 6)) &&& 0x80 <> 0 then ai <- 2
            o <- o + 1 + len
    let conn = if moIsDp s = 1 then 4 else 0
    adEld.[e + 5] <- (sads <<< 4) ||| conn ||| ai
    let baseline = 16 + mnl + sads * 3
    adEld.[e + 2] <- (baseline + 3) / 4
    adEldLen.[t] <- 4 + adEld.[e + 2] * 4

// One vblank of pipe p (PIPE_FRMCOUNT), at most 100 ms.
let adWaitVblank (p: int) =
    let f0 = intelRd (regPipeFrmCount p)
    let _ = mdWait (regPipeFrmCount p) (-1) (f0 + 1) 100000
    ()

// audio_config_hdmi_pixel_clock: index of the pixel clock, else 25.2 MHz.
let adHdmiClocks : int[] =
    [| 25175; 25200; 27000; 27027; 54000; 54054; 74176; 74250;
       148352; 148500; 296703; 297000; 593407; 594000 |]
let adHdmiClockIdx (clk: int) =
    let mutable r = 1
    let mutable i = 0
    while i < 14 do
        if adHdmiClocks.[i] = clk then r <- i
        i <- i + 1
    r

// audio_config_hdmi_get_n, 24 bpp table: only 297/594 MHz TMDS (and the
// /1.001 rates) have fixed N; everything else uses automatic N (0).
let adHdmiN (rate: int) (tmds: int) =
    if rate = 48000 then
        if tmds = 296703 then 5824 elif tmds = 297000 then 5120
        elif tmds = 593407 then 5824 elif tmds = 594000 then 6144 else 0
    elif rate = 44100 then
        if tmds = 296703 then 4459 elif tmds = 297000 then 4704
        elif tmds = 593407 then 8918 elif tmds = 594000 then 9408 else 0
    elif rate = 32000 then
        if tmds = 296703 then 5824 elif tmds = 297000 then 3072
        elif tmds = 593407 then 5824 elif tmds = 594000 then 3072 else 0
    else 0

// hsw_audio_config_update
let adConfigUpdate (s: int) (t: int) =
    if moIsDp s = 1 then
        // DP: time stamps, hardware Maud/Naud
        mdRmw (regAudCfg t) (audCfgNValueIndex ||| audCfgPixClkMask ||| audCfgNMask ||| audCfgNProgEnable) audCfgNValueIndex
    else
        let mutable v = intelRd (regAudCfg t)
        v <- v &&& ~~~(audCfgNValueIndex ||| audCfgPixClkMask ||| audCfgNProgEnable)
        v <- v ||| ((adHdmiClockIdx adTrClk.[t]) <<< 16)
        let n = adHdmiN adTrRate.[t] adTrTmds.[t]
        if n <> 0 then
            v <- (v &&& ~~~audCfgNMask) ||| ((n >>> 12) <<< 20) ||| ((n &&& 0xFFF) <<< 4) ||| audCfgNProgEnable
        intelWr (regAudCfg t) v
        mdRmw (regAudMCts t) (audMCtsProgEnable ||| audMCtsValueIndex) 0

let adNotify (port: int) =
    if audDispEv <> 0 then
        let m = msgAlloc 32
        if m > 0 then
            msgWriteI32 m 0 adEvNotify
            msgWriteI32 m 4 port
            msgWriteI32 m 8 (-1)
            msgWriteI32 m 12 0
            if ringTryWriteWake audDispEv m = 0 then msgRelease m
            else adNotifies <- adNotifies + 1

// intel_audio_component_init + cdclk_change_post: AUD_FREQ_CNTRL value to
// restore at get_power; AUD_TS_CDCLK M/N on display 13+.
let adInitOnce () =
    if adInit = 0 then
        adInit <- 1
        if (mdI ()).DisplayVer >= 13 && mdCdclk > 0 then
            intelWr regAudTsCdclkN (mdCdclk * 60 / 24000)
            intelWr regAudTsCdclkM (60 ||| (1 <<< 31))

// hsw_audio_codec_enable + intel_audio_codec_enable for output slot s on
// pipe/transcoder p.  clk = pixel clock (kHz).
let mdAudioOn (s: int) (p: int) (clk: int) =
    let k = moKind.[s]
    if p >= 0 && p < 4 && (k = 1 || k = 2) && adTrSlot.[p] < 0 && adSinkHasAudio s = 1 then
        adInitOnce ()
        adTrClk.[p] <- clk
        adTrTmds.[p] <- moRate.[s]
        mdRmw regAudPinEldCpVld 0 (audOutEn p)
        adWaitVblank p
        mdRmw regAudPinEldCpVld (audEldValid p) 0
        adConfigUpdate s p
        adBuildEld s p
        adTrSlot.[p] <- s
        putS "[AUDIO] "
        mdPutSlot s
        putS " audio on, transcoder "
        putc (65 + p)
        putS ", "
        putd adEldLen.[p]
        putS " bytes ELD\n"
        adNotify (moPort s)

// hsw_audio_codec_disable + intel_audio_codec_disable.
let mdAudioOff (s: int) =
    let mutable t = 0
    while t < 4 do
        if adTrSlot.[t] = s then
            mdRmw (regAudCfg t) (audCfgNValueIndex ||| audCfgNMask)
                (audCfgNProgEnable ||| (if moIsDp s = 1 then audCfgNValueIndex else 0))
            mdRmw regAudPinEldCpVld (audEldValid t) 0
            adWaitVblank t
            adWaitVblank t
            mdRmw regAudPinEldCpVld (audOutEn t) 0
            adTrSlot.[t] <- -1
            adEldLen.[t] <- 0
            putS "[AUDIO] "
            mdPutSlot s
            putS " audio off\n"
            adNotify (moPort s)
        t <- t + 1

// The transcoder whose audio is on for DDI port `port`, or -1.
let adTrOfPort (port: int) =
    let mutable r = -1
    let mutable t = 0
    while t < 4 do
        if adTrSlot.[t] >= 0 && moPort adTrSlot.[t] = port then r <- t
        t <- t + 1
    r

// Audio power: PW_3 on display 12 (tgl_pwdoms_pw_3), PW_2 on display 13
// (xelpd_pwdoms_pw_2) hold POWER_DOMAIN_AUDIO_PLAYBACK.
let adPowerGet () =
    let idx = if (mdI ()).PowerWells = pwTgl then 2 else 1
    let _ = mdWellOn regPwrCtl idx
    let _ = mdWaitFusePg (idx + 1)
    adInitOnce ()
    if adPowerRefs = 0 then
        intelWr regAudFreqCntrl audFreqGen12
        mdRmw regAudPinBufCtl 0 (1 <<< 31)
    adPowerRefs <- adPowerRefs + 1

// msg payload as a KPtr (until M6's MsgH gives msgPayload : MsgH -> KPtr)
let adMsgK (m: int) : KPtr = kptrOf (int64 (msgPayload m))

let adReply (kind: int) (port: int) (t: int) (arg: int) =
    let m = msgAlloc adMsgBytes
    if m > 0 then
        msgWriteI32 m 0 kind
        msgWriteI32 m 4 port
        msgWriteI32 m 8 t
        msgWriteI32 m 12 arg
        msgWriteI32 m 16 0
        if kind = adEvEld && t >= 0 then
            msgWriteI32 m 16 adEldLen.[t]
            let e = adMsgK m
            let mutable i = 0
            while i < adEldLen.[t] do
                kWr8 e (20<bytes> + i * 1<bytes>) adEld.[t * adEldMax + i]
                i <- i + 1
        if ringTryWriteWake audDispEv m = 0 then msgRelease m

let adRequest (m: int) =
    let kind = msgReadI32 m 0
    let port = msgReadI32 m 4
    let arg = msgReadI32 m 12
    if kind = adGetPower then
        adPowerGet ()
        adReply adEvPower port (-1) mdCdclk
    elif kind = adPutPower then
        if adPowerRefs > 0 then adPowerRefs <- adPowerRefs - 1
    elif kind = adSyncRate then
        let t = adTrOfPort port
        if t >= 0 then
            adTrRate.[t] <- arg
            adConfigUpdate adTrSlot.[t] t
    elif kind = adGetEld then
        let t = adTrOfPort port
        adReply adEvEld port t (if t >= 0 then 1 else 0)

// GPU proc: serve the audio driver's requests (called from its service tick).
let mdAudioService () =
    if audDispReq <> 0 && audDispEv <> 0 then
        let mutable m = ringTryRead audDispReq
        while m > 0 do
            adRequest m
            msgRelease m
            m <- ringTryRead audDispReq
