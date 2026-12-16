[<AutoOpen>]
module Hda

// ============================================================================
// Intel HD Audio controller + codecs (PCH HDA, class 04:03).
//
// One controller-owner proc (hdaProc) owns everything that touches the
// hardware: CORB/RIRB, the interrupt, stream descriptors, codec verbs, jack
// events.  Clients never touch registers; they talk to it through the audio
// interface below, exchanging PCM bufs (ipc.fs: out-of-heap, ref-counted)
// over rings.  PCM never lives in a GC heap.
//
// Codecs: every codec on the link is enumerated (STATESTS).  Analog codecs
// (Realtek ALC-series) get a playback path (speaker + headphone, auto-mute on
// the headphone jack, as Linux's generic parser builds it) and a capture path
// (internal mic).  Digital display codecs (Intel iDisp HDMI/DP) are
// enumerated: their pins, presence (pin sense PD) and ELD-valid show up as
// HDMI endpoints of the same interface.
//
// Audio interface (driver-neutral).  Processes interact only through rings
// and buf handles: the rings below are created before any client exists;
// everything else (state, counters, jack changes) comes as messages.
//   audPeriodBytes          one period = one buf: 4096 bytes, S16_LE stereo
//                           48 kHz = 1024 frames
//   (audFillRing s), (audDoneRing s)   per stream s (0 playback, 1 capture):
//       playback: client -> audFill: bufs of PCM to play (the reference moves
//                 to the driver); driver -> audDone: the buf back once its
//                 data is in the DMA ring (the client refills and resends).
//       capture:  client -> audFill: empty bufs; driver -> audDone: filled.
//   audCtl  (client -> driver): audCmdStart / audCmdDrain / audCmdStop |
//            stream; audAck (driver -> client) answers each command.
//            audCmdStatus | stream: the driver answers on audStat with a buf
//            (the client releases it) of 64-bit fields, audStatGet h AS_*:
//     AS_OUT / AS_IN          analog playback / capture endpoint exists
//     AS_HDMI_PINS / AS_HDMI_PRESENT  display audio pins / pins with a sink
//     AS_HP                   headphone jack state; AS_JACK_EVENTS
//     AS_FRAMES               frames the DMA engine moved (DMA position buffer)
//     AS_UNDERRUNS / AS_OVERRUNS  periods the DMA reached with no client data
//                             (silence played) / captured with no empty buf
//                             (data dropped); like real hardware the stream
//                             keeps running
//     AS_DELAY_MAX            largest posbuf - LPIB distance (frames): data in
//                             the controller FIFO, not yet on the link
//     AS_LPIB_AHEAD, AS_FIFO_ERR   things real hardware never shows
//     AS_IRQS, AS_VERB_TIMEOUTS, AS_GC_* (the driver's own GC pauses, us)
//   audEvents (driver -> one listener): jack changes, audEvJack ||| plugged
//   audCmdSink ||| 0/1: playback (stream 0) goes to the analog codec or to
//            the display codec's pin for the display sink with audio
//
// Display audio: the display driver (GPU proc, os/intel_audio.fs) enables
// audio on an output and sends adEvNotify; this driver asks for the ELD
// (adGetEld) and powers display audio (adGetPower) over the audDispReq /
// audDispEv rings.  This is i915's audio component (pin_eld_notify, get_eld,
// get_power, sync_audio_rate) as messages.
// ============================================================================

// Zero-extends a 32-bit register/DMA word: a no-op on a 32-bit int, and the
// low 32 bits under fsc's 64-bit int (whose ptrRead32 / hex literals
// >= 0x80000000 sign-extend)
let hdaMask32 : int = int 0xFFFFFFFFL
let hdaDmaLo (d: DmaAddr) : int = int (dmaRaw d &&& 0xFFFFFFFFL)
let hdaDmaHi (d: DmaAddr) : int = int (dmaRaw d >>> 32)
let hdaVector = 0x5A

// controller registers
let hdaGcap = 0x00
let hdaGctl = 0x08
let hdaWakeen = 0x0C
let hdaStatests = 0x0E
let hdaIntctl = 0x20
let hdaIntsts = 0x24
let hdaCorbLo = 0x40
let hdaCorbHi = 0x44
let hdaCorbWp = 0x48
let hdaCorbRp = 0x4A
let hdaCorbCtl = 0x4C
let hdaCorbSize = 0x4E
let hdaRirbLo = 0x50
let hdaRirbHi = 0x54
let hdaRirbWp = 0x58
let hdaRintCnt = 0x5A
let hdaRirbCtl = 0x5C
let hdaRirbSts = 0x5D
let hdaDplLo = 0x70
let hdaDplHi = 0x74
// stream descriptor offsets
let sdCtl = 0x00
let sdSts = 0x03
let sdLpib = 0x04
let sdCbl = 0x08
let sdLvi = 0x0C
let sdFifos = 0x10
let sdFmt = 0x12
let sdBdlLo = 0x18
let sdBdlHi = 0x1C

let audPeriodSize = 4096<bytes>
let audPeriodBytes = int audPeriodSize      // for the int APIs (bufAlloc, SD registers)
// 8 periods (171 ms) of DMA ring: native procs are cooperative, so the
// driver's wakeup can lag the interrupt by tens of ms under load
let audPeriods = 8
let audFmt = 0x0011              // 48 kHz, 16 bit, 2 channels
let audCmdStart = 0x100
let audCmdDrain = 0x200
let audCmdStop = 0x300
let audCmdStatus = 0x400
let audCmdSink = 0x500          // ||| 0 analog, ||| 1 display (the sink with audio)
let audEvJack = 0x1000
// status record fields (8 bytes each)
let AS_OUT = 0
let AS_IN = 1
let AS_HDMI_PINS = 2
let AS_HDMI_PRESENT = 3
let AS_HP = 4
let AS_JACK_EVENTS = 5
let AS_FRAMES = 6
let AS_UNDERRUNS = 7
let AS_OVERRUNS = 8
let AS_DELAY_MAX = 9
let AS_LPIB_AHEAD = 10
let AS_FIFO_ERR = 11
let AS_IRQS = 12
let AS_VERB_TIMEOUTS = 13
let AS_GC_COUNT = 14
let AS_GC_IDLE = 15
let AS_GC_MAX_US = 16
let AS_GC_P99_US = 17
let AS_BEHIND_MAX = 18    // most periods the DMA got ahead of the driver
let AS_LATE = 19          // refills that came after the DMA had started on the period
let AS_DISP_PORT = 20     // DDI port of the display sink with audio, -1 none
let AS_DISP_ELD = 21      // its ELD size (bytes)
let AS_DISP_SADS = 22     // short audio descriptors in the ELD
let AS_SINK = 23          // playback sink: 0 analog, 1 display
let AS_FIELDS = 24

// ---------------------------------------------------------------- interface
// rings (created by hdaBoot, before the driver and any client exist)
let mutable audCtl = 0
let mutable audAck = 0
let mutable audStat = 0
let mutable audEvents = 0
let mutable audFill0 = 0
let mutable audFill1 = 0
let mutable audDone0 = 0
let mutable audDone1 = 0
let audFillRing (s: int) = if s = 0 then audFill0 else audFill1
let audDoneRing (s: int) = if s = 0 then audDone0 else audDone1
let audStatGet (h: int) (field: int) : int = int (kRd64 (bufAddrK (bufH h)) (field * 8<bytes>))

// ---------------------------------------------------------------- driver state
// Owned by the driver proc.  Tables live in hdaMem (pages the driver
// allocates: no kernel-heap arrays), 8-byte slots:
//   0 caps[cad*64+nid]  256 pin config  512 afg[cad]  516 vendor  520 first
//   widget  524 widget count  528 unsolicited queue (16)
//   544 + 2*k + stream: per-stream counters/state (k = 0..15, see below)
let mutable hdaMem = kptrNull
let tg (i: int) : int = int (kRd64 hdaMem (i * 8<bytes>))
let ts (i: int) (v: int) = kWr64 hdaMem (i * 8<bytes>) (int64 v)
// slots that hold a 64-bit value / a kernel pointer
let tgL (i: int) : int64 = kRd64 hdaMem (i * 8<bytes>)
let tsL (i: int) (v: int64) = kWr64 hdaMem (i * 8<bytes>) v
let tgK (i: int) : KPtr = kRdPtr hdaMem (i * 8<bytes>)
let tsK (i: int) (v: KPtr) = kWrPtr hdaMem (i * 8<bytes>) v
let mutable audOutPresent = 0
let mutable audInPresent = 0
let mutable audHdmiPins = 0
let mutable audHdmiPresent = 0
let mutable audHpPlugged = 0
let mutable audJackEvents = 0
// display codec + the display driver's view of its ports (from adEvEld)
let mutable diCad = -1
let mutable diCvt = 0
let mutable diCvtIdx = 0
let mutable diPort = -1           // port with audio enabled + ELD, -1 none
let mutable diEldLen = 0
let mutable diSads = 0
let mutable diDp = 0              // ELD connection type DisplayPort
let mutable diCdclk = 0
let mutable diPower = 0
let mutable audSink = 0
// TGL+ DDI port -> iDisp pin (Linux intelhdmi.c probe_i915_tgl_hdmi map)
let diPinOfPort (port: int) =
    if port >= 0 && port < 4 then 4 + port * 2 elif port >= 4 && port < 9 then 0x0B + port - 4 else 0

// ---------------------------------------------------------------- device
let mutable hdaFound = 0
let mutable hdaBus = 0
let mutable hdaDev = 0
let mutable hdaFunc = 0
let mutable hdaDevId = 0
let mutable hdaBar : MmioBase = mmioOf 0L
let mutable hdaIss = 0
let mutable hdaOss = 0
let mutable hdaCorb = kptrNull   // page: CORB at +0 (1 KiB), RIRB at +2048 (2 KiB)
let mutable hdaPosBuf = kptrNull // page: DMA position buffer
let mutable hdaCorbWpos = 0
let mutable hdaRirbRpos = 0
let mutable hdaMsi = 0
let mutable hdaFlagPage = kptrNull
let mutable hdaIrqs = 0
let mutable hdaVerbTimeouts = 0
let mutable hdaCodecMask = 0
let mutable hdaUnsolN = 0

let hdaR32 (off: int) = mmioRd32 hdaBar off &&& hdaMask32
let hdaW32 (off: int) (v: int) = mmioWr32 hdaBar off (v &&& hdaMask32)
let hdaR16 (off: int) = mmioRd16 hdaBar off &&& 0xFFFF
let hdaW16 (off: int) (v: int) = mmioWr16 hdaBar off (v &&& 0xFFFF)
let hdaR8 (off: int) = mmioRd8 hdaBar off &&& 0xFF
let hdaW8 (off: int) (v: int) = mmioWr8 hdaBar off (v &&& 0xFF)

// ---------------------------------------------------------------- PCI
let hdaProbeFn (bus: int) (dev: int) (func: int) =
    let id = pciRead32 bus dev func 0
    if (id &&& 0xFFFF) = 0x8086 && hdaFound = 0 then
        let cls = (pciRead32 bus dev func 8 >>> 8) &&& 0xFFFFFF
        // 04:03 HD Audio; 04:01 / 04:80 are what PCH HDA reports when the
        // DSP is enabled (snd_hda_intel binds those too on SKL+)
        if (cls >>> 8) = 0x0403 || cls = 0x040100 || cls = 0x040380 || cls = 0x048000 then
            hdaBus <- bus
            hdaDev <- dev
            hdaFunc <- func
            hdaDevId <- (id >>> 16) &&& 0xFFFF
            hdaFound <- 1

let hdaFind () =
    let mutable dev = 0
    while dev < 32 do
        let id = pciRead32 0 dev 0 0
        if (id &&& 0xFFFF) <> 0xFFFF then
            let mutable f = 0
            while f < 8 do
                hdaProbeFn 0 dev f
                f <- f + 1
        dev <- dev + 1
    hdaFound

let hdaBarBase () : MmioBase =
    let lo = int64 (pciRead32 hdaBus hdaDev hdaFunc 0x10) &&& 0xFFFFFFFFL
    if (lo &&& 6L) = 4L then
        let hi = int64 (pciRead32 hdaBus hdaDev hdaFunc 0x14) &&& 0xFFFFFFFFL
        mmioOf ((hi <<< 32) ||| (lo &&& 0xFFFFFFF0L))
    else mmioOf (lo &&& 0xFFFFFFF0L)

// ---------------------------------------------------------------- controller
let hdaWaitGctl (want: int) =
    let mutable i = 0
    while i < 1000 && (hdaR32 hdaGctl &&& 1) <> want do
        delayUs 10
        i <- i + 1
    if (hdaR32 hdaGctl &&& 1) = want then 1 else 0

// Link reset, then out of reset; codecs announce themselves in STATESTS
let hdaResetLink () =
    hdaW16 hdaStatests 0x7FFF
    hdaW32 hdaGctl (hdaR32 hdaGctl &&& ~~~1)
    let a = hdaWaitGctl 0
    delayUs 100
    hdaW32 hdaGctl (hdaR32 hdaGctl ||| 1)
    let b = hdaWaitGctl 1
    delayUs 1000                  // >= 521 us for codecs to request an address
    hdaCodecMask <- hdaR16 hdaStatests
    a &&& b

let hdaSetupCorbRirb () =
    let p = dmaOfKva hdaCorb
    let r = dmaOfKva (kAdd hdaCorb 2048<bytes>)
    // CORB: stop, 256 entries, reset RP
    hdaW8 hdaCorbCtl 0
    hdaW32 hdaCorbLo (hdaDmaLo p)
    hdaW32 hdaCorbHi (hdaDmaHi p)
    hdaW8 hdaCorbSize 2
    hdaW16 hdaCorbRp 0x8000
    let mutable i = 0
    while i < 100 && (hdaR16 hdaCorbRp &&& 0x8000) = 0 do
        delayUs 10
        i <- i + 1
    hdaW16 hdaCorbRp 0
    i <- 0
    while i < 100 && (hdaR16 hdaCorbRp &&& 0x8000) <> 0 do
        delayUs 10
        i <- i + 1
    hdaW16 hdaCorbWp 0
    hdaCorbWpos <- 0
    hdaW8 hdaCorbCtl 2
    // RIRB: 256 entries, reset WP, interrupt after every response
    hdaW8 hdaRirbCtl 0
    hdaW32 hdaRirbLo (hdaDmaLo r)
    hdaW32 hdaRirbHi (hdaDmaHi r)
    hdaW16 hdaRirbWp 0x8000
    hdaRirbRpos <- 0
    hdaW16 hdaRintCnt 1
    hdaW8 hdaRirbCtl 3

// Next RIRB entry, or 0 (response in *hdaRespVal / hdaRespEx)
let mutable hdaRespVal = 0
let mutable hdaRespEx = 0
let hdaRirbTake () =
    let wp = hdaR16 hdaRirbWp &&& 0xFF
    if wp = hdaRirbRpos then 0
    else
        hdaRirbRpos <- (hdaRirbRpos + 1) &&& 0xFF
        let e = 2048<bytes> + hdaRirbRpos * 8<bytes>
        hdaRespVal <- kRd32 hdaCorb e &&& hdaMask32
        hdaRespEx <- kRd32 hdaCorb (e + 4<bytes>) &&& hdaMask32
        1

let hdaQueueUnsol (v: int) (ex: int) =
    if hdaUnsolN < 16 then
        tsL (528 + hdaUnsolN) ((int64 v &&& 0xFFFFFFFFL) ||| (int64 (ex &&& 0xF) <<< 32))
        hdaUnsolN <- hdaUnsolN + 1

// Send one verb, wait for its (solicited) response; unsolicited ones met on
// the way are queued for the jack handler.  -1 on timeout.
let hdaVerb (cad: int) (nid: int) (verb: int) (payload: int) =
    let cmd =
        if verb < 16 then (cad <<< 28) ||| (nid <<< 20) ||| (verb <<< 16) ||| (payload &&& 0xFFFF)
        else (cad <<< 28) ||| (nid <<< 20) ||| ((verb &&& 0xFFF) <<< 8) ||| (payload &&& 0xFF)
    hdaCorbWpos <- (hdaCorbWpos + 1) &&& 0xFF
    kWr32 hdaCorb (hdaCorbWpos * 4<bytes>) (cmd &&& hdaMask32)
    cpuMfence ()
    hdaW16 hdaCorbWp hdaCorbWpos
    let mutable result = -2
    let mutable spins = 0
    while result = -2 do
        if hdaRirbTake () = 1 then
            if (hdaRespEx &&& 0x10) <> 0 then hdaQueueUnsol hdaRespVal hdaRespEx
            else result <- hdaRespVal
        else
            spins <- spins + 1
            if spins > 20000 then
                hdaVerbTimeouts <- hdaVerbTimeouts + 1
                result <- -1
            else delayUs 1
    hdaW8 hdaRirbSts 5
    result

let hdaParam (cad: int) (nid: int) (p: int) = hdaVerb cad nid 0xF00 p

// ---------------------------------------------------------------- codecs
// Per-codec widget tables (nid 0..63): caps, pin default config

let hdaWType (cad: int) (nid: int) = ((tg (0 + cad * 64 + nid)) >>> 20) &&& 0xF

// Connection list entry i of a widget (short form, 4 per verb)
let hdaConn (cad: int) (nid: int) (i: int) =
    let r = hdaVerb cad nid 0xF02 (i &&& ~~~3)
    (r >>> ((i &&& 3) * 8)) &&& 0x7F
let hdaConnLen (cad: int) (nid: int) = hdaParam cad nid 0x0E &&& 0x7F

let hdaFindConn (cad: int) (nid: int) (target: int) =
    let n = hdaConnLen cad nid
    let mutable idx = -1
    let mutable i = 0
    while i < n do
        if idx < 0 && hdaConn cad nid i = target then idx <- i
        i <- i + 1
    idx

let hdaScanCodec (cad: int) =
    ts (516 + cad) (hdaParam cad 0 0)
    let sub = hdaParam cad 0 0x04
    let mutable n = (sub >>> 16) &&& 0xFF
    let cnt = sub &&& 0xFF
    while n < ((sub >>> 16) &&& 0xFF) + cnt do
        if (hdaParam cad n 0x05 &&& 0xFF) = 1 then ts (512 + cad) (n)
        n <- n + 1
    let afg = (tg (512 + cad))
    if afg <> 0 then
        hdaVerb cad afg 0x705 0 |> ignore            // AFG -> D0
        delayUs 1000
        let ws = hdaParam cad afg 0x04
        ts (520 + cad) ((ws >>> 16) &&& 0xFF)
        ts (524 + cad) (ws &&& 0xFF)
        let mutable w = (tg (520 + cad))
        while w < (tg (520 + cad)) + (tg (524 + cad)) && w < 64 do
            ts (0 + cad * 64 + w) (hdaParam cad w 0x09)
            // widget power control (caps bit 10): D0, as the AFG
            if ((tg (0 + cad * 64 + w)) &&& 0x400) <> 0 then hdaVerb cad w 0x705 0 |> ignore
            if hdaWType cad w = 4 then ts (256 + cad * 64 + w) (hdaVerb cad w 0xF1C 0)
            w <- w + 1

let hdaPinDev (cad: int) (nid: int) = ((tg (256 + cad * 64 + nid)) >>> 20) &&& 0xF
let hdaPinConn (cad: int) (nid: int) = ((tg (256 + cad * 64 + nid)) >>> 30) &&& 3

// Analog codec: chosen widgets (0 = none)
let mutable anCad = -1
let mutable anSpk = 0
let mutable anHp = 0
let mutable anMic = 0
let mutable anDacSpk = 0
let mutable anDacHp = 0
let mutable anAdc = 0
let mutable anMix = 0
let mutable anMixIdx = 0
let mutable anHpTag = 1

// First DAC in a pin's connection list not already used (else the first)
let hdaPickDac (cad: int) (pin: int) (avoid: int) =
    let n = hdaConnLen cad pin
    let mutable first = 0
    let mutable pick = 0
    let mutable i = 0
    while i < n do
        let c = hdaConn cad pin i
        if hdaWType cad c = 0 then
            if first = 0 then first <- c
            if pick = 0 && c <> avoid then pick <- c
        i <- i + 1
    if pick <> 0 then pick else first

// An ADC whose input mixer/selector reaches the mic (mixer preferred, as the
// headset mic shares it)
let hdaPickAdc (cad: int) =
    let mutable w = (tg (520 + cad))
    while w < (tg (520 + cad)) + (tg (524 + cad)) && w < 64 do
        if hdaWType cad w = 1 && anMix = 0 then
            let m = hdaConn cad w 0
            if hdaWType cad m = 2 then
                let idx = hdaFindConn cad m anMic
                if idx >= 0 then
                    anAdc <- w
                    anMix <- m
                    anMixIdx <- idx
        w <- w + 1

let hdaScanAnalogPins (cad: int) =
    let mutable w = (tg (520 + cad))
    while w < (tg (520 + cad)) + (tg (524 + cad)) && w < 64 do
        if hdaWType cad w = 4 && hdaPinConn cad w <> 1 then
            let d = hdaPinDev cad w
            if d = 1 && anSpk = 0 then anSpk <- w
            if d = 2 && anHp = 0 then anHp <- w
            if d = 0xA && anMic = 0 && hdaPinConn cad w = 2 then anMic <- w
        w <- w + 1

// Output amp caps of a widget, the AFG's unless it overrides (caps bit 3)
let hdaOutAmpCaps (cad: int) (nid: int) =
    if ((tg (0 + cad * 64 + nid)) &&& 8) <> 0 then hdaParam cad nid 0x12
    else hdaParam cad (tg (512 + cad)) 0x12

// Amp: set output (both channels) on nid, unmuted, gain g
let hdaAmpOut (cad: int) (nid: int) (g: int) = hdaVerb cad nid 3 (0xB000 ||| g) |> ignore
let hdaAmpIn (cad: int) (nid: int) (idx: int) (mute: int) (g: int) =
    hdaVerb cad nid 3 (0x7000 ||| (idx <<< 8) ||| (mute <<< 7) ||| g) |> ignore

// Auto-mute: headphone in -> headphone only, else speaker
let hdaApplyJack () =
    if anCad >= 0 && anHp <> 0 then
        let plugged = (hdaVerb anCad anHp 0xF09 0 >>> 31) &&& 1
        audHpPlugged <- plugged
        if anSpk <> 0 then hdaVerb anCad anSpk 0x707 (if plugged = 1 then 0 else 0x40) |> ignore
        hdaVerb anCad anHp 0x707 (if plugged = 1 then 0xC0 else 0) |> ignore

let hdaSetupAnalogOut () =
    let cad = anCad
    if anSpk <> 0 then
        anDacSpk <- hdaPickDac cad anSpk 0
        hdaVerb cad anSpk 0x701 (hdaFindConn cad anSpk anDacSpk) |> ignore
        hdaAmpOut cad anSpk 0
        hdaVerb cad anSpk 0x70C 2 |> ignore           // EAPD
        hdaAmpOut cad anDacSpk (hdaOutAmpCaps cad anDacSpk &&& 0x7F)
    if anHp <> 0 then
        anDacHp <- hdaPickDac cad anHp anDacSpk
        hdaVerb cad anHp 0x701 (hdaFindConn cad anHp anDacHp) |> ignore
        hdaAmpOut cad anHp 0
        hdaVerb cad anHp 0x70C 2 |> ignore
        hdaAmpOut cad anDacHp (hdaOutAmpCaps cad anDacHp &&& 0x7F)
        hdaVerb cad anHp 0x708 (0x80 ||| anHpTag) |> ignore   // unsol on presence
    hdaApplyJack ()
    if anDacSpk <> 0 || anDacHp <> 0 then audOutPresent <- 1

let hdaSetupAnalogIn () =
    let cad = anCad
    if anMic <> 0 then hdaPickAdc cad
    if anAdc <> 0 then
        hdaVerb cad anMic 0x707 0x20 |> ignore        // input
        hdaAmpIn cad anMic 0 0 0                      // boost 0 dB
        let n = hdaConnLen cad anMix
        let mutable i = 0
        while i < n do
            hdaAmpIn cad anMix i (if i = anMixIdx then 0 else 1) 0
            i <- i + 1
        let ofs = hdaParam cad anAdc 0x0D &&& 0x7F    // 0 dB step
        hdaAmpIn cad anAdc 0 0 ofs
        audInPresent <- 1

let hdaSetupAnalog (cad: int) =
    anCad <- cad
    hdaScanAnalogPins cad
    hdaSetupAnalogOut ()
    hdaSetupAnalogIn ()
    putS "[HDA] codec "
    putd cad
    putS " analog "
    putx32 (tg (516 + cad))
    putS ": speaker 0x"; putx8 anSpk
    putS " (dac 0x"; putx8 anDacSpk
    putS ") headphone 0x"; putx8 anHp
    putS " (dac 0x"; putx8 anDacHp
    putS ") mic 0x"; putx8 anMic
    putS " (adc 0x"; putx8 anAdc
    putS " via 0x"; putx8 anMix
    putS ") hp "
    if audHpPlugged = 1 then putS "plugged\n" else putS "unplugged\n"

// Display codec: digital pins (caps bit 9), presence and ELD valid
let hdaSetupHdmi (cad: int) =
    let mutable pins = 0
    let mutable present = 0
    let mutable eldv = 0
    let mutable w = (tg (520 + cad))
    while w < (tg (520 + cad)) + (tg (524 + cad)) && w < 64 do
        if hdaWType cad w = 4 && ((tg (0 + cad * 64 + w)) &&& 0x200) <> 0 then
            pins <- pins + 1
            let s = hdaVerb cad w 0xF09 0
            if (s >>> 31) &&& 1 = 1 then present <- present + 1
            if (s >>> 30) &&& 1 = 1 then eldv <- eldv + 1
        w <- w + 1
    audHdmiPins <- audHdmiPins + pins
    audHdmiPresent <- audHdmiPresent + present
    if diCad < 0 then
        diCad <- cad
        // first converter (audio output widget); converters are the pins'
        // mux inputs in NID order (Linux intel_hsw_fixup)
        let mutable c = (tg (520 + cad))
        while c < (tg (520 + cad)) + (tg (524 + cad)) && c < 64 do
            if diCvt = 0 && hdaWType cad c = 0 then diCvt <- c
            c <- c + 1
        // intel_haswell_enable_all_pins: vendor widget 0x02, verb 0x781 bit 0
        let v = hdaVerb cad 2 0xF81 0
        if v >= 0 && (v &&& 1) = 0 then hdaVerb cad 2 0x781 (v ||| 1) |> ignore
    putS "[HDA] codec "
    putd cad
    putS " display "
    putx32 (tg (516 + cad))
    putS ": "
    putd pins
    putS " digital pins, "
    putd present
    putS " with a sink, "
    putd eldv
    putS " eld valid\n"

let diSend (kind: int) (port: int) (arg: int) =
    if audDispReq <> 0 then
        let m = msgAlloc 32
        if m > 0 then
            msgWriteI32 m 0 kind
            msgWriteI32 m 4 port
            msgWriteI32 m 8 (-1)
            msgWriteI32 m 12 arg
            if ringTryWriteWake audDispReq m = 0 then msgRelease m

// After probe: power display audio and read every port's ELD (as snd-hda
// does for each pin once the component binds)
let diProbe () =
    if diCad >= 0 then
        diSend adGetPower 0 0
        let mutable p = 0
        while p < 9 do
            diSend adGetEld p 0
            p <- p + 1

// ELD (drm layout): monitor name at 20, mnl = eld[4] & 0x1f, SAD count eld[5] >> 4
let diOnEld (m: int) =
    let port = msgReadI32 m 4
    let en = msgReadI32 m 12
    let len = msgReadI32 m 16
    let e = m + 8 + 20
    if en = 1 && len >= 20 then
        let fresh = if diPort <> port || diEldLen <> len then 1 else 0
        diPort <- port
        diEldLen <- len
        diSads <- (ptrRead8 (e + 5) &&& 0xFF) >>> 4
        diDp <- if (ptrRead8 (e + 5) &&& 0x0C) = 4 then 1 else 0
        if fresh = 1 then
            putS "[HDA] display port "
            putd port
            putS " (pin 0x"
            putx8 (diPinOfPort port)
            putS "): monitor '"
            let mnl = ptrRead8 (e + 4) &&& 0x1F
            let mutable i = 0
            while i < mnl do
                putc (ptrRead8 (e + 20 + i) &&& 0xFF)
                i <- i + 1
            putS "' eld "
            putd len
            putS " bytes, "
            putd diSads
            putS " SADs, "
            if (ptrRead8 (e + 5) &&& 0x0C) = 4 then putS "DP\n" else putS "HDMI\n"
    elif diPort = port then
        diPort <- -1
        diEldLen <- 0
        diSads <- 0
        putS "[HDA] display port "
        putd port
        putS ": audio off\n"

let diService () =
    if audDispEv <> 0 then
        let mutable m = ringTryRead audDispEv
        while m > 0 do
            let k = msgReadI32 m 0
            if k = adEvNotify then diSend adGetEld (msgReadI32 m 4) 0
            elif k = adEvEld then diOnEld m
            elif k = adEvPower then
                diPower <- 1
                diCdclk <- msgReadI32 m 12
            msgRelease m
            m <- ringTryRead audDispEv

let hdaSetupCodecs () =
    let mutable cad = 0
    while cad < 4 do
        if (hdaCodecMask >>> cad) &&& 1 = 1 then
            hdaScanCodec cad
            let v = ((tg (516 + cad)) >>> 16) &&& 0xFFFF
            if (tg (512 + cad)) = 0 then
                putS "[HDA] codec "; putd cad; putS " has no audio function group\n"
            elif v = 0x8086 then hdaSetupHdmi cad
            elif anCad < 0 then hdaSetupAnalog cad
        cad <- cad + 1

// ---------------------------------------------------------------- streams
// stream 0 = playback (first output SD), 1 = capture (first input SD)

let stIndex (s: int) = if s = 0 then hdaIss else 0    // SD index
let stTag (s: int) = s + 1
let stBase (s: int) = 0x80 + stIndex s * 0x20
let stRingSize = audPeriodSize * audPeriods
let stRingBytes = int stRingSize

let stSetup (s: int) =
    tsK (560 + s) (pageAllocContiguousK 1)
    tsK (562 + s) (pageAllocContiguousK audPeriods)
    memzero (int (tgK (560 + s))) 4096
    memzero (int (tgK (562 + s))) stRingBytes
    let bdl = tgK (560 + s)
    let mutable i = 0
    while i < audPeriods do
        kWr64 bdl (i * 16<bytes>) (dmaRaw (dmaOfKva (kAdd (tgK (562 + s)) (i * audPeriodSize))))
        kWr32 bdl (i * 16<bytes> + 8<bytes>) audPeriodBytes
        kWr32 bdl (i * 16<bytes> + 12<bytes>) 1                // IOC
        i <- i + 1

let stPos (s: int) = kRd32 hdaPosBuf (stIndex s * 8<bytes>) &&& hdaMask32

// Copy the next client buf into ring period n % audPeriods, the n-th period
// the DMA will play (absolute); silence if there is none: an underrun,
// unless the client asked to drain (end of stream)
let stRefill (n: int) =
    let dst = int (kAdd (tgK (562 + 0)) ((n % audPeriods) * audPeriodSize))
    let b = ringTryRead (audFillRing 0)
    if b > 0 then
        bufTake b |> ignore
        memCopy dst (int (bufAddrK (bufH b))) audPeriodBytes
        ts (572 + 0) ((n + 1) * audPeriodBytes)
        if ringSendBuf (audDoneRing 0) b = 0 then bufRelease b
    else
        memzero dst audPeriodBytes
        if (tg (566 + 0)) = 0 then ts (544 + 0) ((tg (544 + 0)) + 1)

// Captured period p -> an empty client buf; dropped (overrun) without one
let stDeliver (p: int) =
    let b = ringTryRead (audFillRing 1)
    if b > 0 then
        bufTake b |> ignore
        memCopy (int (bufAddrK (bufH b))) (int (kAdd (tgK (562 + 1)) (p * audPeriodSize))) audPeriodBytes
        bufSetLen b audPeriodBytes
        if ringSendBuf (audDoneRing 1) b = 0 then
            bufRelease b
            ts (546 + 1) ((tg (546 + 1)) + 1)
    else ts (546 + 1) ((tg (546 + 1)) + 1)

// Codec side of a stream: converter format + tag (both DACs for playback)
// Audio infoframe in the pin's DIP packet 0 (Linux hdmi_pin_setup_infoframe):
// HDMI 84 01 0a csum CC..; DP 84 1b 44 CC..; 2 channels (CC = 1), CA 0
let diInfoframe (pin: int) (dp: int) =
    let cad = diCad
    hdaVerb cad pin 0x730 0 |> ignore
    hdaVerb cad pin 0x732 0 |> ignore              // stop transmission
    let b0 = 0x84
    let b1 = if dp = 1 then 0x1B else 0x01
    let b2 = if dp = 1 then 0x44 else 0x0A
    let b3 = if dp = 1 then 0x01 else (0x100 - ((0x84 + 0x01 + 0x0A + 0x01) &&& 0xFF)) &&& 0xFF
    let b4 = if dp = 1 then 0 else 0x01
    hdaVerb cad pin 0x730 0 |> ignore
    let mutable i = 0
    while i < 32 do
        let v = if i = 0 then b0 elif i = 1 then b1 elif i = 2 then b2 elif i = 3 then b3 elif i = 4 then b4 else 0
        hdaVerb cad pin 0x731 v |> ignore
        i <- i + 1
    hdaVerb cad pin 0x730 0 |> ignore
    hdaVerb cad pin 0x732 0xC0 |> ignore           // best effort

// Display playback path (Linux hdmi_pcm_open + hdmi_setup_stream): pin
// selects the converter, 2 channels, channel map, infoframe, pin out, then
// the display side gets the sample rate (sync_audio_rate)
let diStreamOn (on: int) =
    let pin = diPinOfPort diPort
    if diCad >= 0 && diCvt <> 0 && pin <> 0 then
        let cad = diCad
        if on = 1 then
            let n = hdaConnLen cad pin
            let idx = if n > 0 then hdaFindConn cad pin diCvt else diCvtIdx
            hdaVerb cad pin 0x701 idx |> ignore
            hdaVerb cad pin 0x705 0 |> ignore
            hdaVerb cad diCvt 0x705 0 |> ignore
            hdaVerb cad diCvt 2 audFmt |> ignore
            hdaVerb cad diCvt 0x72D 1 |> ignore        // 2 channels
            hdaVerb cad pin 0x734 0x00 |> ignore       // ASP slot 0 <- channel 0
            hdaVerb cad pin 0x734 0x11 |> ignore       // ASP slot 1 <- channel 1
            diInfoframe pin diDp
            hdaAmpOut cad pin 0
            hdaVerb cad pin 0x707 0x40 |> ignore       // pin out
            diSend adSyncRate diPort 48000
            hdaVerb cad diCvt 0x706 ((stTag 0) <<< 4) |> ignore
        else
            hdaVerb cad diCvt 0x706 0 |> ignore
            let pc = hdaVerb cad pin 0xF07 0
            if pc >= 0 then hdaVerb cad pin 0x707 (pc &&& ~~~0x40) |> ignore

let stCodecOn (s: int) (on: int) =
    let v = if on = 1 then (stTag s) <<< 4 else 0
    if s = 0 && audSink = 1 then diStreamOn on
    elif s = 0 then
        if anDacSpk <> 0 then
            hdaVerb anCad anDacSpk 2 audFmt |> ignore
            hdaVerb anCad anDacSpk 0x706 v |> ignore
        if anDacHp <> 0 && anDacHp <> anDacSpk then
            hdaVerb anCad anDacHp 2 audFmt |> ignore
            hdaVerb anCad anDacHp 0x706 v |> ignore
    else
        hdaVerb anCad anAdc 2 audFmt |> ignore
        hdaVerb anCad anAdc 0x706 v |> ignore

let stStart (s: int) =
    let b = stBase s
    hdaW8 (b + sdCtl) 0
    hdaW8 (b + sdCtl) 1                          // SRST
    delayUs 10
    hdaW8 (b + sdCtl) 0
    delayUs 10
    hdaW8 (b + sdSts) 0x1C
    hdaW32 (b + sdBdlLo) (hdaDmaLo (dmaOfKva (tgK (560 + s))))
    hdaW32 (b + sdBdlHi) (hdaDmaHi (dmaOfKva (tgK (560 + s))))
    hdaW32 (b + sdCbl) stRingBytes
    hdaW16 (b + sdLvi) (audPeriods - 1)
    hdaW16 (b + sdFmt) audFmt
    hdaW8 (b + sdCtl + 2) ((stTag s) <<< 4)
    stCodecOn s 1
    ts (570 + s) (0)
    ts (572 + s) (0)
    ts (568 + s) (0)
    ts (566 + s) (0)
    ts (574 + s) (0)
    if s = 0 then
        let mutable p = 0
        while p < audPeriods do
            stRefill p
            p <- p + 1
        ts (544 + 0) (0)                     // a short prefill is not an underrun
    cpuMfence ()
    hdaW32 hdaIntctl (hdaR32 hdaIntctl ||| (1 <<< stIndex s) ||| 0xC0000000)
    hdaW8 (b + sdCtl) 0x1E                       // RUN | IOCE | FEIE | DEIE
    ts (564 + s) (1)

// Client bufs still queued on a stopped stream's fill ring were given to
// this proc (ringSendBuf): take them and let them go.
let stFlushFill (s: int) =
    let mutable b = ringTryRead (audFillRing s)
    while b > 0 do
        bufTake b |> ignore
        bufRelease b
        b <- ringTryRead (audFillRing s)

let stStop (s: int) =
    let b = stBase s
    hdaW8 (b + sdCtl) 0
    let mutable i = 0
    while i < 100 && (hdaR8 (b + sdCtl) &&& 2) <> 0 do
        delayUs 10
        i <- i + 1
    hdaW8 (b + sdSts) 0x1C
    stCodecOn s 0
    ts (564 + s) (0)
    stFlushFill s

// Position: posbuf (DMA side) drives everything; LPIB (link side) trails it
// by what sits in the controller FIFO.
let stTrack (s: int) =
    // LPIB first: it only trails posbuf, so read in this order pos >= lpib
    let lpib = hdaR32 (stBase s + sdLpib)
    let pos = stPos s
    let d = (pos - (tg (568 + s)) + stRingBytes) % stRingBytes
    ts (570 + s) ((tg (570 + s)) + d)
    ts (568 + s) (pos)
    ts (548 + s) ((tg (570 + s)) / 4)
    let delay = (pos - lpib + stRingBytes) % stRingBytes
    if delay > stRingBytes / 2 then ts (552 + s) ((tg (552 + s)) + 1)
    elif delay / 4 > (tg (550 + s)) then ts (550 + s) (delay / 4)

let stService (s: int) =
    if (tg (564 + s)) = 1 then
        let st = hdaR8 (stBase s + sdSts)
        if st &&& 0x08 <> 0 then ts (554 + s) ((tg (554 + s)) + 1)
        hdaW8 (stBase s + sdSts) (st &&& 0x1C)
        stTrack s
        // every period the DMA has finished with since last time
        let done_ = (tg (570 + s)) / audPeriodBytes
        if done_ - (tg (574 + s)) > (tg (556 + s)) then ts (556 + s) (done_ - (tg (574 + s)))
        while (tg (574 + s)) < done_ do
            let h = (tg (574 + s))
            if s = 0 then
                // the DMA already fetched (part of) this period: it played
                // stale data, an underrun the hardware cannot report
                if (tg (570 + 0)) > (h + audPeriods) * audPeriodBytes then
                    ts (558 + 0) ((tg (558 + 0)) + 1)
                    ts (544 + 0) ((tg (544 + 0)) + 1)
                stRefill (h + audPeriods)
            else
                if (tg (570 + 1)) > (h + audPeriods) * audPeriodBytes then
                    ts (558 + 1) ((tg (558 + 1)) + 1)
                    ts (546 + 1) ((tg (546 + 1)) + 1)
                stDeliver (h % audPeriods)
            ts (574 + s) ((tg (574 + s)) + 1)
        if s = 0 && (tg (566 + 0)) = 1 && (tg (570 + 0)) >= (tg (572 + 0)) then
            // drained once the LINK has sent the last byte: posbuf (DMA)
            // runs ahead by what still sits in the controller FIFO (pos -
            // LPIB); stopping on posbuf alone cuts the last FIFO's worth
            let fifo = (stPos 0 - hdaR32 (stBase 0 + sdLpib) + stRingBytes) % stRingBytes
            if fifo > stRingBytes / 2 || (tg (570 + 0)) - fifo >= (tg (572 + 0)) then
                stStop 0
                ringTryWriteWake audAck (audCmdDrain ||| 0) |> ignore

// ---------------------------------------------------------------- jack
let hdaService () =
    // RIRB: unsolicited responses outside a verb
    while hdaRirbTake () = 1 do
        if (hdaRespEx &&& 0x10) <> 0 then hdaQueueUnsol hdaRespVal hdaRespEx
    hdaW8 hdaRirbSts 5
    let mutable i = 0
    while i < hdaUnsolN do
        let u = tgL (528 + i)
        let cad = int ((u >>> 32) &&& 0xFL)
        let tag = int ((u >>> 26) &&& 0x3FL)
        if cad = anCad && tag = anHpTag then
            hdaApplyJack ()
            audJackEvents <- audJackEvents + 1
            ringTryWriteWake audEvents (audEvJack ||| audHpPlugged) |> ignore
            putS "[HDA] jack: headphone "
            if audHpPlugged = 1 then putS "plugged\n" else putS "unplugged\n"
        i <- i + 1
    hdaUnsolN <- 0
    diService ()
    stService 0
    stService 1

let hdaGcUs (v: int) = if tscPerUs > 0 then v / tscPerUs else v

// Status record for stream s, in a buf the client releases
let hdaStatus (s: int) =
    let h = bufAlloc 4096
    if h > 0 then
        let a = bufAddrK (bufH h)
        // this proc's own context block (ipc.fs GC accounting takes it raw)
        let ctx = int (ctxSelfK ())
        gcAccount ctx
        let f = [| audOutPresent; audInPresent; audHdmiPins; audHdmiPresent; audHpPlugged;
                   audJackEvents; (tg (548 + s)); (tg (544 + s)); (tg (546 + s));
                   (tg (550 + s)); (tg (552 + s)); (tg (554 + s)); hdaIrqs; hdaVerbTimeouts;
                   gcStatAt ctx gstCount; gcStatAt ctx gstIdle; hdaGcUs (gcStatAt ctx gstMax);
                   hdaGcUs (gcPausePct ctx 99); (tg (556 + s)); (tg (558 + s));
                   diPort; diEldLen; diSads; audSink |]
        let mutable i = 0
        while i < AS_FIELDS do
            kWr64 a (i * 8<bytes>) (int64 f.[i])
            i <- i + 1
        bufSetLen h (AS_FIELDS * 8)
        if ringSendBuf audStat h = 0 then bufRelease h

let hdaCommand (c: int) =
    let s = c &&& 0xFF
    let op = c &&& 0xF00
    if op = audCmdStart then
        if (tg (564 + s)) = 0 then stStart s
        ringTryWriteWake audAck c |> ignore
    elif op = audCmdStatus then hdaStatus s
    elif op = audCmdSink then
        if (tg (564 + 0)) = 0 then audSink <- (if s = 1 && diPort >= 0 then 1 else 0)
        ringTryWriteWake audAck (audCmdSink ||| audSink) |> ignore
    elif op = audCmdDrain then
        if (tg (564 + 0)) = 1 then ts (566 + 0) (1)
        else ringTryWriteWake audAck c |> ignore
    else
        if (tg (564 + s)) = 1 then
            stTrack s
            stStop s
        ringTryWriteWake audAck c |> ignore

// ---------------------------------------------------------------- bring-up
let hdaSetupIrq () =
    hdaFlagPage <- pageAllocContiguousK 1
    let stub = pageAllocContiguousK 1
    let msi = pciFindCap hdaBus hdaDev hdaFunc 0x05
    if int64 hdaFlagPage <> 0L && int64 stub <> 0L && msi <> 0 then
        memzero (int hdaFlagPage) 4096
        igcWriteStub (int stub) (int hdaFlagPage) 1      // flag + wake + EOI (igc.fs)
        idtSetEntry hdaVector (int stub)
        let ctl = pciRead16 hdaBus hdaDev hdaFunc (msi + 2)
        pciWrite32 hdaBus hdaDev hdaFunc (msi + 4) (0xFEE <<< 20)
        if ctl &&& 0x80 <> 0 then
            pciWrite32 hdaBus hdaDev hdaFunc (msi + 8) 0
            pciWrite16 hdaBus hdaDev hdaFunc (msi + 12) hdaVector
        else pciWrite16 hdaBus hdaDev hdaFunc (msi + 8) hdaVector
        pciWrite16 hdaBus hdaDev hdaFunc (msi + 2) ((ctl &&& ~~~0x70) ||| 1)
        pciWrite16 hdaBus hdaDev hdaFunc 0x04 (pciRead16 hdaBus hdaDev hdaFunc 0x04 ||| 0x400)
        hdaMsi <- 1

let hdaInit () =
    hdaMem <- pageAllocContiguousK 2
    if int64 hdaMem = 0L then 0
    else
    memzero (int hdaMem) 8192
    if hdaFind () = 0 then 0
    else
    hdaBar <- hdaBarBase ()
    putS "[HDA] controller 8086:"
    putx16 hdaDevId
    putS " at 00:"
    putx8 hdaDev
    putc 46
    putd hdaFunc
    putS " bar0="
    putx32 (int (int64 hdaBar >>> 32))
    putx16 (int ((int64 hdaBar >>> 16) &&& 0xFFFFL))
    putx16 (int (int64 hdaBar &&& 0xFFFFL))
    nl ()
    pciEnableMemoryBusMaster hdaBus hdaDev hdaFunc
    pageMapIdentity4k (int hdaBar) |> ignore
    pageMapIdentity4k (int (int64 hdaBar + 4096L)) |> ignore
    let gcap = hdaR16 hdaGcap
    hdaIss <- (gcap >>> 8) &&& 0xF
    hdaOss <- (gcap >>> 12) &&& 0xF
    hdaCorb <- pageAllocContiguousK 1
    hdaPosBuf <- pageAllocContiguousK 1
    memzero (int hdaCorb) 4096
    memzero (int hdaPosBuf) 4096
    if hdaResetLink () = 0 then
        putS "[HDA] FAIL: controller did not leave reset\n"
        0
    else
    hdaSetupCorbRirb ()
    hdaW32 hdaDplLo (hdaDmaLo (dmaOfKva hdaPosBuf) ||| 1)
    hdaW32 hdaDplHi (hdaDmaHi (dmaOfKva hdaPosBuf))
    putS "[HDA] gcap "
    putx16 gcap
    putS " (in "
    putd hdaIss
    putS ", out "
    putd hdaOss
    putS ") codecs "
    putx8 hdaCodecMask
    nl ()
    hdaSetupCodecs ()
    stSetup 0
    stSetup 1
    hdaSetupIrq ()
    hdaW32 hdaIntctl 0xC0000000                  // GIE | CIE (RIRB, unsol)
    diProbe ()
    1

// The controller-owner proc: interrupt (MSI flag), a client command, or a
// 5 ms tick (covers a lost interrupt; position is read from posbuf anyway)
let hdaTick () = if tscPerUs > 0 then 5000 * tscPerUs else 5000000

// The driver proc probes and initialises the controller itself and owns all
// hda*/an*/st* state; without a controller it exits (clients' status
// requests then time out).
let hdaProc () =
    // client bufs arrive on the fill rings (given to this proc); capability
    // rules enforced for it
    ringSetReader audFill0
    ringSetReader audFill1
    bufCapStrict ()
    if hdaInit () = 0 then putS "[HDA] no HD Audio controller\n"
    else
    let evt =
        if hdaMsi = 1 then Choose(WaitFlag (int hdaFlagPage), Recv audCtl)
        else Recv audCtl
    putS "[HDA] driver running, irq "
    if hdaMsi = 1 then putS "msi\n" else putS "poll\n"
    let mutable running = 1
    while running = 1 do
        let r = sync evt (hdaTick ())
        if r = 1 then hdaIrqs <- hdaIrqs + 1
        if r >= audCmdStart then hdaCommand r
        let sts = hdaR32 hdaIntsts
        if sts <> 0 then hdaW8 hdaRirbSts 5
        hdaService ()

// Kernel side: only the rings, then the driver proc
let hdaBoot () =
    audDispReq <- ringCreate 32
    audDispEv <- ringCreate 32
    audCtl <- ringCreate 16
    audAck <- ringCreate 16
    audStat <- ringCreate 16
    audEvents <- ringCreate 16
    audFill0 <- ringCreate 64
    audFill1 <- ringCreate 64
    audDone0 <- ringCreate 64
    audDone1 <- ringCreate 64
    let drv = spawnWith 0 0 200 (fun () -> hdaProc ())
    putS "[HDA] driver pid="
    putd drv
    nl ()
    drv
