[<AutoOpen>]
module Hda

// ============================================================================
// Intel HD Audio controller + codecs (PCH HDA, class 04:03).
//
// One controller-owner proc (hdaProc) owns everything that touches the
// hardware: CORB/RIRB, the interrupt, stream descriptors, codec verbs, jack
// events.  Clients never touch registers; they talk to it through the audio
// interface below, exchanging PCM bufs (ipc.fs: out-of-heap, ref-counted)
// over scoped endpoints. Bulk PCM never lives in a GC heap.
//
// Codecs: every codec on the link is enumerated (STATESTS).  Analog codecs
// (Realtek ALC-series) get a playback path (speaker + headphone, auto-mute on
// the headphone jack, as Linux's generic parser builds it) and a capture path
// (internal mic).  Digital display codecs (Intel iDisp HDMI/DP) are
// enumerated: their pins, presence (pin sense PD) and ELD-valid show up as
// HDMI endpoints of the same interface.
//
// Audio interface: explicitly wired command/status and PCM endpoints (pcm.fs).
// Playback lanes share the controller's hardware-frame timeline but each
// keeps its own continuous source phase. Status fields record DMA progress,
// link delay, xruns, jack changes and the controller's GC statistics.
//   Events (driver -> one listener): jack changes, audEvJack ||| plugged
//   audCmdSink ||| 0/1: playback (stream 0) goes to the analog codec or to
//            the display codec's pin for the display sink with audio
//
// Display audio: the display driver (GPU proc, os/intel_audio.fs) enables
// audio on an output and sends adEvNotify; this driver asks for the ELD
// (adGetEld) and powers display audio (adGetPower) over its wired display
// port. This is i915's audio component (pin_eld_notify, get_eld,
// get_power, sync_audio_rate) as messages.
// ============================================================================

// controller registers
let private hdaGcap = 0x00<regoff>
let private hdaGctl = 0x08<regoff>
let private hdaStatests = 0x0E<regoff>
let private hdaIntctl = 0x20<regoff>
let private hdaIntsts = 0x24<regoff>
let private hdaCorbLo = 0x40<regoff>
let private hdaCorbWp = 0x48<regoff>
let private hdaCorbRp = 0x4A<regoff>
let private hdaCorbCtl = 0x4C<regoff>
let private hdaCorbSize = 0x4E<regoff>
let private hdaRirbLo = 0x50<regoff>
let private hdaRirbWp = 0x58<regoff>
let private hdaRintCnt = 0x5A<regoff>
let private hdaRirbCtl = 0x5C<regoff>
let private hdaRirbSts = 0x5D<regoff>
let private hdaDplLo = 0x70<regoff>
// stream descriptor offsets
let private sdCtl = 0x00<regoff>
let private sdSts = 0x03<regoff>
let private sdLpib = 0x04<regoff>
let private sdCbl = 0x08<regoff>
let private sdLvi = 0x0C<regoff>
let private sdFmt = 0x12<regoff>
let private sdBdlLo = 0x18<regoff>

let audPeriodSize = pcmPeriodSize
let audPeriodBytes = int audPeriodSize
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
let AS_BEHIND_MAX = 15  // most periods the DMA got ahead of the driver
let AS_LATE = 16        // refills that came after the DMA had started on the period
let AS_DISP_PORT = 17   // DDI port of the display sink with audio, -1 none
let AS_DISP_ELD = 18    // its ELD size (bytes)
let AS_DISP_SADS = 19   // short audio descriptors in the ELD
let AS_SINK = 20        // playback sink: 0 analog, 1 display
let AS_GC_IDLE = 21
let AS_GC_MAX_US = 22
let AS_GC_P99_US = 23
let AS_GC_MEASURED = 24
let AS_FIELDS = 25
let hdaGcUs (v: int) = if tscPerUs > 0 then v / tscPerUs else v

// ---------------------------------------------------------------- interface
let audStatGet (h: int) (field: int) : int = int (kRd64 (bufAddrK (bufH h)) (field * 8<bytes>))

// ---------------------------------------------------------------- driver state
// The proc creates this record in its own heap. Codec tables and the
// unsolicited-response queue live in a separate kernel allocation.
type private HdaState =
    { Client: AudioServer
      Display: DisplayAudioPort
      Play: PcmPlayback
      Mix: PcmPlayback
      Capture: PcmQueue
      mutable Mem: KPtr
      mutable OutPresent: int
      mutable InPresent: int
      mutable HdmiPins: int
      mutable HdmiPresent: int
      mutable HpPlugged: int
      mutable JackEvents: int
      mutable DiCad: int
      mutable DiCvt: int
      mutable DiPort: int
      mutable DiEldLen: int
      mutable DiSads: int
      mutable DiDp: int
      mutable DiActivePin: int
      mutable Sink: int
      Bar: MmioBase
      mutable Iss: int
      mutable Oss: int
      mutable Corb: DmaBuf
      mutable Bdl0: DmaBuf
      mutable Bdl1: DmaBuf
      mutable Ring0: DmaBuf
      mutable Ring1: DmaBuf
      mutable PosBuf: DmaBuf
      mutable CorbWpos: int
      mutable RirbRpos: int
      mutable Irqs: int
      mutable VerbTimeouts: int
      mutable CodecMask: int
      mutable UnsolN: int
      mutable RespVal: int
      mutable RespEx: int
      mutable AnCad: int
      mutable AnSpk: int
      mutable AnHp: int
      mutable AnMic: int
      mutable AnDacSpk: int
      mutable AnDacHp: int
      mutable AnAdc: int
      mutable AnMix: int
      mutable AnMixIdx: int }

let private hdaState (ports: AudioServer) display bar =
    { Client = ports
      Display = display
      Play = pcmPlayback (pcmQueue ports.Play)
      Mix = pcmPlayback (pcmQueue ports.Mix)
      Capture = pcmQueue ports.Capture
      Mem = kptrNull
      OutPresent = 0
      InPresent = 0
      HdmiPins = 0
      HdmiPresent = 0
      HpPlugged = 0
      JackEvents = 0
      DiCad = -1
      DiCvt = 0
      DiPort = -1
      DiEldLen = 0
      DiSads = 0
      DiDp = 0
      DiActivePin = 0
      Sink = 0
      Bar = bar
      Iss = 0
      Oss = 0
      Corb = 0<dmabuf>
      Bdl0 = 0<dmabuf>
      Bdl1 = 0<dmabuf>
      Ring0 = 0<dmabuf>
      Ring1 = 0<dmabuf>
      PosBuf = 0<dmabuf>
      CorbWpos = 0
      RirbRpos = 0
      Irqs = 0
      VerbTimeouts = 0
      CodecMask = 0
      UnsolN = 0
      RespVal = 0
      RespEx = 0
      AnCad = -1
      AnSpk = 0
      AnHp = 0
      AnMic = 0
      AnDacSpk = 0
      AnDacHp = 0
      AnAdc = 0
      AnMix = 0
      AnMixIdx = 0 }

let private tg (d: HdaState) (i: int) : int = int (kRd64 d.Mem (i * 8<bytes>))
let private ts (d: HdaState) (i: int) (v: int) = kWr64 d.Mem (i * 8<bytes>) (int64 v)
let private tgL (d: HdaState) (i: int) : int64 = kRd64 d.Mem (i * 8<bytes>)
let private tsL (d: HdaState) (i: int) (v: int64) = kWr64 d.Mem (i * 8<bytes>) v
// TGL+ DDI port -> iDisp pin (Linux intelhdmi.c probe_i915_tgl_hdmi map)
let diPinOfPort (port: int) =
    if port >= 0 && port < 4 then 4 + port * 2 elif port >= 4 && port < 9 then 0x0B + port - 4 else 0

let private hdaR32 (d: HdaState) off = regRd32 d.Bar off
let private hdaW32 (d: HdaState) off v = regWr32 d.Bar off v
let private hdaR16 (d: HdaState) off = regRd16 d.Bar off
let private hdaW16 (d: HdaState) off v = regWr16 d.Bar off v
let private hdaW8 (d: HdaState) off v = regWr8 d.Bar off v

// ---------------------------------------------------------------- PCI
// Composition selects the controller; the owner can only initialize this
// PCI function, not enumerate the bus or look up a replacement.
let hdaSelect () =
    let mutable found = None
    let mutable dev = 0
    while dev < 32 && Option.isNone found do
        if (pciRd32 (bdfOf 0 dev 0) 0<regoff> &&& 0xFFFF) <> 0xFFFF then
            let mutable f = 0
            while f < 8 && Option.isNone found do
                let b = bdfOf 0 dev f
                let id = pciRd32 b 0<regoff>
                if (id &&& 0xFFFF) = 0x8086 then
                    let cls = lsr32 (pciRd32 b 8<regoff>) 8
                    if cls >>> 8 = 0x0403 || cls = 0x040100 || cls = 0x048000 then
                        found <- Some (struct (b, id >>> 16 &&& 0xFFFF))
                f <- f + 1
        dev <- dev + 1
    found

// ---------------------------------------------------------------- controller
let private hdaWaitGctl (d: HdaState) (want: int) =
    let mutable i = 0
    while i < 1000 && (hdaR32 d hdaGctl &&& 1) <> want do
        spinUs 10L<us>
        i <- i + 1
    if (hdaR32 d hdaGctl &&& 1) = want then 1 else 0

// Link reset, then out of reset; codecs announce themselves in STATESTS
let private hdaResetLink (d: HdaState) () =
    hdaW16 d hdaStatests 0x7FFF
    hdaW32 d hdaGctl (hdaR32 d hdaGctl &&& ~~~1)
    let a = hdaWaitGctl d 0
    spinUs 100L<us>
    hdaW32 d hdaGctl (hdaR32 d hdaGctl ||| 1)
    let b = hdaWaitGctl d 1
    syncUntil Never (deadlineInUs 1000L<us>) |> ignore                  // >= 521 us for codecs to request an address
    d.CodecMask <- hdaR16 d hdaStatests
    a &&& b

let private hdaSetupCorbRirb (d: HdaState) () =
    let p = dmaBufDma d.Corb
    let r = dmaBufAt d.Corb 2048L<bytes>
    // CORB: stop, 256 entries, reset RP
    hdaW8 d hdaCorbCtl 0
    regWrDmaHalves d.Bar hdaCorbLo p
    hdaW8 d hdaCorbSize 2
    hdaW16 d hdaCorbRp 0x8000
    let mutable i = 0
    while i < 100 && (hdaR16 d hdaCorbRp &&& 0x8000) = 0 do
        spinUs 10L<us>
        i <- i + 1
    hdaW16 d hdaCorbRp 0
    i <- 0
    while i < 100 && (hdaR16 d hdaCorbRp &&& 0x8000) <> 0 do
        spinUs 10L<us>
        i <- i + 1
    hdaW16 d hdaCorbWp 0
    d.CorbWpos <- 0
    hdaW8 d hdaCorbCtl 2
    // RIRB: 256 entries, reset WP, interrupt after every response
    hdaW8 d hdaRirbCtl 0
    regWrDmaHalves d.Bar hdaRirbLo r
    hdaW16 d hdaRirbWp 0x8000
    d.RirbRpos <- 0
    hdaW16 d hdaRintCnt 1
    hdaW8 d hdaRirbCtl 3

// Next RIRB entry, or 0 (response in the driver state).
let private hdaRirbTake (d: HdaState) () =
    let wp = hdaR16 d hdaRirbWp &&& 0xFF
    if wp = d.RirbRpos then 0
    else
        dmaRmb ()
        d.RirbRpos <- (d.RirbRpos + 1) &&& 0xFF
        let e = 2048<bytes> + d.RirbRpos * 8<bytes>
        let corb = dmaBufK d.Corb
        d.RespVal <- sx32 (int64 (kRd32 corb e))
        d.RespEx <- kRd32 corb (e + 4<bytes>)
        1

let private hdaQueueUnsol (d: HdaState) (v: int) (ex: int) =
    if d.UnsolN < 16 then
        tsL d (528 + d.UnsolN) (u32ToI64 v ||| (int64 (ex &&& 0xF) <<< 32))
        d.UnsolN <- d.UnsolN + 1

// Send one verb, wait for its (solicited) response; unsolicited ones met on
// the way are queued for the jack handler.  -1 on timeout.
let private hdaVerb (d: HdaState) (cad: int) (nid: int) (verb: int) (payload: int) =
    let cmd =
        if verb < 16 then (cad <<< 28) ||| (nid <<< 20) ||| (verb <<< 16) ||| (payload &&& 0xFFFF)
        else (cad <<< 28) ||| (nid <<< 20) ||| ((verb &&& 0xFFF) <<< 8) ||| (payload &&& 0xFF)
    d.CorbWpos <- (d.CorbWpos + 1) &&& 0xFF
    kWr32 (dmaBufK d.Corb) (d.CorbWpos * 4<bytes>) cmd
    dmaWmb ()
    hdaW16 d hdaCorbWp d.CorbWpos
    let timeout = deadlineInUs 20000L<us>
    let mutable pending = true
    let mutable result = -1
    while pending && not (deadlinePassed timeout) do
        if hdaRirbTake d () = 1 then
            if (d.RespEx &&& 0x10) <> 0 then hdaQueueUnsol d d.RespVal d.RespEx
            else
                result <- d.RespVal
                pending <- false
        else spinUs 1L<us>
    if pending then d.VerbTimeouts <- d.VerbTimeouts + 1
    hdaW8 d hdaRirbSts 5
    result

let private hdaParam (d: HdaState) (cad: int) (nid: int) (p: int) = hdaVerb d cad nid 0xF00 p

// ---------------------------------------------------------------- codecs
// Per-codec widget tables (nid 0..63): caps, pin default config

let private hdaWType (d: HdaState) (cad: int) (nid: int) = ((tg d (0 + cad * 64 + nid)) >>> 20) &&& 0xF

// Connection list entry i of a widget (short form, 4 per verb)
let private hdaConn (d: HdaState) (cad: int) (nid: int) (i: int) =
    let r = hdaVerb d cad nid 0xF02 (i &&& ~~~3)
    (r >>> ((i &&& 3) * 8)) &&& 0x7F
let private hdaConnLen (d: HdaState) (cad: int) (nid: int) = hdaParam d cad nid 0x0E &&& 0x7F

let private hdaFindConn (d: HdaState) (cad: int) (nid: int) (target: int) =
    let n = hdaConnLen d cad nid
    let mutable idx = -1
    let mutable i = 0
    while i < n do
        if idx < 0 && hdaConn d cad nid i = target then idx <- i
        i <- i + 1
    idx

let private hdaScanCodec (d: HdaState) (cad: int) =
    ts d (516 + cad) (hdaParam d cad 0 0)
    let sub = hdaParam d cad 0 0x04
    let mutable n = (sub >>> 16) &&& 0xFF
    let cnt = sub &&& 0xFF
    while n < ((sub >>> 16) &&& 0xFF) + cnt do
        if (hdaParam d cad n 0x05 &&& 0xFF) = 1 then ts d (512 + cad) (n)
        n <- n + 1
    let afg = (tg d (512 + cad))
    if afg <> 0 then
        hdaVerb d cad afg 0x705 0 |> ignore            // AFG -> D0
        syncUntil Never (deadlineInUs 1000L<us>) |> ignore
        let ws = hdaParam d cad afg 0x04
        ts d (520 + cad) ((ws >>> 16) &&& 0xFF)
        ts d (524 + cad) (ws &&& 0xFF)
        let mutable w = (tg d (520 + cad))
        while w < (tg d (520 + cad)) + (tg d (524 + cad)) && w < 64 do
            ts d (0 + cad * 64 + w) (hdaParam d cad w 0x09)
            // widget power control (caps bit 10): D0, as the AFG
            if ((tg d (0 + cad * 64 + w)) &&& 0x400) <> 0 then hdaVerb d cad w 0x705 0 |> ignore
            if hdaWType d cad w = 4 then ts d (256 + cad * 64 + w) (hdaVerb d cad w 0xF1C 0)
            w <- w + 1

let private hdaPinDev (d: HdaState) (cad: int) (nid: int) = ((tg d (256 + cad * 64 + nid)) >>> 20) &&& 0xF
let private hdaPinConn (d: HdaState) (cad: int) (nid: int) = ((tg d (256 + cad * 64 + nid)) >>> 30) &&& 3

// Analog codec: chosen widgets (0 = none)
let private anHpTag = 1

// First DAC in a pin's connection list not already used (else the first)
let private hdaPickDac (d: HdaState) (cad: int) (pin: int) (avoid: int) =
    let n = hdaConnLen d cad pin
    let mutable first = 0
    let mutable pick = 0
    let mutable i = 0
    while i < n do
        let c = hdaConn d cad pin i
        if hdaWType d cad c = 0 then
            if first = 0 then first <- c
            if pick = 0 && c <> avoid then pick <- c
        i <- i + 1
    if pick <> 0 then pick else first

// An ADC whose input mixer/selector reaches the mic (mixer preferred, as the
// headset mic shares it)
let private hdaPickAdc (d: HdaState) (cad: int) =
    let mutable w = (tg d (520 + cad))
    while w < (tg d (520 + cad)) + (tg d (524 + cad)) && w < 64 do
        if hdaWType d cad w = 1 && d.AnMix = 0 then
            let m = hdaConn d cad w 0
            if hdaWType d cad m = 2 then
                let idx = hdaFindConn d cad m d.AnMic
                if idx >= 0 then
                    d.AnAdc <- w
                    d.AnMix <- m
                    d.AnMixIdx <- idx
        w <- w + 1

let private hdaScanAnalogPins (d: HdaState) (cad: int) =
    let mutable w = (tg d (520 + cad))
    while w < (tg d (520 + cad)) + (tg d (524 + cad)) && w < 64 do
        if hdaWType d cad w = 4 && hdaPinConn d cad w <> 1 then
            let kind = hdaPinDev d cad w
            if kind = 1 && d.AnSpk = 0 then d.AnSpk <- w
            if kind = 2 && d.AnHp = 0 then d.AnHp <- w
            if kind = 0xA && d.AnMic = 0 && hdaPinConn d cad w = 2 then d.AnMic <- w
        w <- w + 1

// Output amp caps of a widget, the AFG's unless it overrides (caps bit 3)
let private hdaOutAmpCaps (d: HdaState) (cad: int) (nid: int) =
    if ((tg d (0 + cad * 64 + nid)) &&& 8) <> 0 then hdaParam d cad nid 0x12
    else hdaParam d cad (tg d (512 + cad)) 0x12

// Amp: set output (both channels) on nid, unmuted, gain g
let private hdaAmpOut (d: HdaState) (cad: int) (nid: int) (g: int) = hdaVerb d cad nid 3 (0xB000 ||| g) |> ignore
let private hdaAmpIn (d: HdaState) (cad: int) (nid: int) (idx: int) (mute: int) (g: int) =
    hdaVerb d cad nid 3 (0x7000 ||| (idx <<< 8) ||| (mute <<< 7) ||| g) |> ignore

// Auto-mute: headphone in -> headphone only, else speaker
let private hdaApplyJack (d: HdaState) () =
    if d.AnCad >= 0 && d.AnHp <> 0 then
        let plugged = (hdaVerb d d.AnCad d.AnHp 0xF09 0 >>> 31) &&& 1
        d.HpPlugged <- plugged
        if d.AnSpk <> 0 then hdaVerb d d.AnCad d.AnSpk 0x707 (if plugged = 1 then 0 else 0x40) |> ignore
        hdaVerb d d.AnCad d.AnHp 0x707 (if plugged = 1 then 0xC0 else 0) |> ignore

let private hdaSetupAnalogOut (d: HdaState) () =
    let cad = d.AnCad
    if d.AnSpk <> 0 then
        d.AnDacSpk <- hdaPickDac d cad d.AnSpk 0
        hdaVerb d cad d.AnSpk 0x701 (hdaFindConn d cad d.AnSpk d.AnDacSpk) |> ignore
        hdaAmpOut d cad d.AnSpk 0
        hdaVerb d cad d.AnSpk 0x70C 2 |> ignore           // EAPD
        hdaAmpOut d cad d.AnDacSpk (hdaOutAmpCaps d cad d.AnDacSpk &&& 0x7F)
    if d.AnHp <> 0 then
        d.AnDacHp <- hdaPickDac d cad d.AnHp d.AnDacSpk
        hdaVerb d cad d.AnHp 0x701 (hdaFindConn d cad d.AnHp d.AnDacHp) |> ignore
        hdaAmpOut d cad d.AnHp 0
        hdaVerb d cad d.AnHp 0x70C 2 |> ignore
        hdaAmpOut d cad d.AnDacHp (hdaOutAmpCaps d cad d.AnDacHp &&& 0x7F)
        hdaVerb d cad d.AnHp 0x708 (0x80 ||| anHpTag) |> ignore   // unsol on presence
    hdaApplyJack d ()
    if d.AnDacSpk <> 0 || d.AnDacHp <> 0 then d.OutPresent <- 1

let private hdaSetupAnalogIn (d: HdaState) () =
    let cad = d.AnCad
    if d.AnMic <> 0 then hdaPickAdc d cad
    if d.AnAdc <> 0 then
        hdaVerb d cad d.AnMic 0x707 0x20 |> ignore        // input
        hdaAmpIn d cad d.AnMic 0 0 0                      // boost 0 dB
        let n = hdaConnLen d cad d.AnMix
        let mutable i = 0
        while i < n do
            hdaAmpIn d cad d.AnMix i (if i = d.AnMixIdx then 0 else 1) 0
            i <- i + 1
        let ofs = hdaParam d cad d.AnAdc 0x0D &&& 0x7F    // 0 dB step
        hdaAmpIn d cad d.AnAdc 0 0 ofs
        d.InPresent <- 1

let private hdaSetupAnalog (d: HdaState) (cad: int) =
    d.AnCad <- cad
    hdaScanAnalogPins d cad
    hdaSetupAnalogOut d ()
    hdaSetupAnalogIn d ()
    putS "[HDA] codec "
    putd cad
    putS " analog "
    putx32 (tg d (516 + cad))
    putS ": speaker 0x"; putx8 d.AnSpk
    putS " (dac 0x"; putx8 d.AnDacSpk
    putS ") headphone 0x"; putx8 d.AnHp
    putS " (dac 0x"; putx8 d.AnDacHp
    putS ") mic 0x"; putx8 d.AnMic
    putS " (adc 0x"; putx8 d.AnAdc
    putS " via 0x"; putx8 d.AnMix
    putS ") hp "
    if d.HpPlugged = 1 then putS "plugged\n" else putS "unplugged\n"

// Display codec: digital pins (caps bit 9), presence and ELD valid
let private hdaSetupHdmi (d: HdaState) (cad: int) =
    let mutable pins = 0
    let mutable present = 0
    let mutable eldv = 0
    let mutable w = (tg d (520 + cad))
    while w < (tg d (520 + cad)) + (tg d (524 + cad)) && w < 64 do
        if hdaWType d cad w = 4 && ((tg d (0 + cad * 64 + w)) &&& 0x200) <> 0 then
            pins <- pins + 1
            let s = hdaVerb d cad w 0xF09 0
            if (s >>> 31) &&& 1 = 1 then present <- present + 1
            if (s >>> 30) &&& 1 = 1 then eldv <- eldv + 1
        w <- w + 1
    d.HdmiPins <- d.HdmiPins + pins
    d.HdmiPresent <- d.HdmiPresent + present
    if d.DiCad < 0 then
        d.DiCad <- cad
        // first converter (audio output widget); converters are the pins'
        // mux inputs in NID order (Linux intel_hsw_fixup)
        let mutable c = (tg d (520 + cad))
        while c < (tg d (520 + cad)) + (tg d (524 + cad)) && c < 64 do
            if d.DiCvt = 0 && hdaWType d cad c = 0 then d.DiCvt <- c
            c <- c + 1
        // intel_haswell_enable_all_pins: vendor widget 0x02, verb 0x781 bit 0
        let v = hdaVerb d cad 2 0xF81 0
        if v >= 0 && (v &&& 1) = 0 then hdaVerb d cad 2 0x781 (v ||| 1) |> ignore
    putS "[HDA] codec "
    putd cad
    putS " display "
    putx32 (tg d (516 + cad))
    putS ": "
    putd pins
    putS " digital pins, "
    putd present
    putS " with a sink, "
    putd eldv
    putS " eld valid\n"

let private diSend (d: HdaState) (kind: int) (port: int) (arg: int) =
    if d.Display.Send <> 0L<sendendpoint> then
        endpointTrySend d.Display.Send (kind ||| (port <<< 8) ||| (arg <<< 12)) |> ignore

// After probe: power display audio and read every port's ELD (as snd-hda
// does for each pin once the component binds)
let private diProbe (d: HdaState) () =
    if d.DiCad >= 0 then
        diSend d adGetPower 0 0
        let mutable p = 0
        while p < 9 do
            diSend d adGetEld p 0
            p <- p + 1

// ELD (drm layout): monitor name at 20, mnl = eld[4] & 0x1f, SAD count eld[5] >> 4
let private diOnEld (d: HdaState) (p: KPtr) (size: int<bytes>) =
    let port = kRd32 p 0<bytes>
    let len = kRd32 p 4<bytes>
    let e = kAdd p 8<bytes>
    if len >= 20 && len <= adEldMax && len * 1<bytes> <= size - 8<bytes> then
        let fresh = if d.DiPort <> port || d.DiEldLen <> len then 1 else 0
        d.DiPort <- port
        d.DiEldLen <- len
        d.DiSads <- (kRd8 e 5<bytes> &&& 0xFF) >>> 4
        d.DiDp <- if (kRd8 e 5<bytes> &&& 0x0C) = 4 then 1 else 0
        if fresh = 1 then
            putS "[HDA] display port "
            putd port
            putS " (pin 0x"
            putx8 (diPinOfPort port)
            putS "): monitor '"
            let mnl = min (len - 20) (kRd8 e 4<bytes> &&& 0x1F)
            let mutable i = 0
            while i < mnl do
                putc (kRd8 e (20<bytes> + i * 1<bytes>) &&& 0xFF)
                i <- i + 1
            putS "' eld "
            putd len
            putS " bytes, "
            putd d.DiSads
            putS " SADs, "
            if (kRd8 e 5<bytes> &&& 0x0C) = 4 then putS "DP\n" else putS "HDMI\n"
    elif d.DiPort = port then
        d.DiPort <- -1
        d.DiEldLen <- 0
        d.DiSads <- 0
        putS "[HDA] display port "
        putd port
        putS ": audio off\n"

let private diService (d: HdaState) () =
    if d.Display.Receive <> 0L<recvendpoint> then
        let mutable m = endpointTryRecv d.Display.Receive
        while m > 0 do
            if m < 4096 && (m &&& 255) = adEvNotify then diSend d adGetEld (m >>> 8) 0
            elif m >= 4096 && pcmTakeBuf d.Display.Receive m <> 0 then
                let size = bufLen m * 1<bytes>
                if size >= 8<bytes> then
                    let p = bufAtK (bufH m) 0 (int size)
                    if p <> kptrNull then diOnEld d p size
                bufRelease m
            m <- endpointTryRecv d.Display.Receive
        if m = -2 then
            d.DiPort <- -1
            d.DiEldLen <- 0
            d.DiSads <- 0

let private hdaSetupCodecs (d: HdaState) () =
    let mutable cad = 0
    while cad < 4 do
        if (d.CodecMask >>> cad) &&& 1 = 1 then
            hdaScanCodec d cad
            let v = ((tg d (516 + cad)) >>> 16) &&& 0xFFFF
            if (tg d (512 + cad)) = 0 then
                putS "[HDA] codec "; putd cad; putS " has no audio function group\n"
            elif v = 0x8086 then hdaSetupHdmi d cad
            elif d.AnCad < 0 then hdaSetupAnalog d cad
        cad <- cad + 1

// ---------------------------------------------------------------- streams
// stream 0 = playback (first output SD), 1 = capture (first input SD)

let private stIndex (d: HdaState) (s: int) = if s = 0 then d.Iss else 0    // SD index
let stTag (s: int) = s + 1
let private stBase (d: HdaState) (s: int) = regSub d.Bar (0x80<regoff> + stIndex d s * 0x20<regoff>)
let stRingSize = audPeriodSize * audPeriods
let stRingBytes = int stRingSize
let stPeriodBytes = bytesI64 audPeriodSize

let private stBdl (d: HdaState) s = if s = 0 then d.Bdl0 else d.Bdl1

let private stSetup (d: HdaState) (s: int) =
    let bdl = dmaPages 1<pages>
    let ring = dmaPages (audPeriods * 1<pages>)
    if s = 0 then
        d.Bdl0 <- bdl
        d.Ring0 <- ring
    else
        d.Bdl1 <- bdl
        d.Ring1 <- ring
    let bdlK = dmaBufK bdl
    let mutable i = 0
    while i < audPeriods do
        dmaWrAddrAt bdl (i * 2) (dmaBufAt ring (int64 i * stPeriodBytes))
        kWr32 bdlK (i * 16<bytes> + 8<bytes>) audPeriodBytes
        kWr32 bdlK (i * 16<bytes> + 12<bytes>) 1                // IOC
        i <- i + 1

let private stPos (d: HdaState) (s: int) = kRd32 (dmaBufK d.PosBuf) (stIndex d s * 8<bytes>)

// Copy the next client buf into ring period n % audPeriods, the n-th period
// the DMA will play (absolute); silence if there is none: an underrun,
// unless the client asked to drain (end of stream)
let private stRefill (d: HdaState) (n: int64) =
    let dst = dmaBufKAt d.Ring0 ((n % int64 audPeriods) * stPeriodBytes)
    let frames = pcmRender dst pcmPeriodFrames d.Play d.Mix
    let used = frames * pcmFrameSize
    if frames > 0 then tsL d 572 (n * int64 audPeriodBytes + int64 used)
    if frames < pcmPeriodFrames then
        kZero (kAdd dst used) (audPeriodSize - used)
        if tg d 566 = 0 then ts d 544 (tg d 544 + 1)

// Captured period -> an empty client buffer; dropped without one.
let private stDeliver (d: HdaState) (p: int) =
    let h = pcmTake d.Capture audPeriodSize false
    if h <> 0<bufh> then
        kCopy (bufAddrK h) (dmaBufKAt d.Ring1 (int64 p * stPeriodBytes)) audPeriodSize
        pcmReturn d.Capture h audPeriodSize
    else ts d 547 (tg d 547 + 1)

// Codec side of a stream: converter format + tag (both DACs for playback)
// Audio infoframe in the pin's DIP packet 0 (Linux hdmi_pin_setup_infoframe):
// HDMI 84 01 0a csum CC..; DP 84 1b 44 CC..; 2 channels (CC = 1), CA 0
let private diInfoframe (d: HdaState) (pin: int) (dp: int) =
    let cad = d.DiCad
    hdaVerb d cad pin 0x730 0 |> ignore
    hdaVerb d cad pin 0x732 0 |> ignore              // stop transmission
    let b0 = 0x84
    let b1 = if dp = 1 then 0x1B else 0x01
    let b2 = if dp = 1 then 0x44 else 0x0A
    let b3 = if dp = 1 then 0x01 else (0x100 - ((0x84 + 0x01 + 0x0A + 0x01) &&& 0xFF)) &&& 0xFF
    let b4 = if dp = 1 then 0 else 0x01
    hdaVerb d cad pin 0x730 0 |> ignore
    let mutable i = 0
    while i < 32 do
        let v = if i = 0 then b0 elif i = 1 then b1 elif i = 2 then b2 elif i = 3 then b3 elif i = 4 then b4 else 0
        hdaVerb d cad pin 0x731 v |> ignore
        i <- i + 1
    hdaVerb d cad pin 0x730 0 |> ignore
    hdaVerb d cad pin 0x732 0xC0 |> ignore           // best effort

// Display playback path (Linux hdmi_pcm_open + hdmi_setup_stream): pin
// selects the converter, 2 channels, channel map, infoframe, pin out, then
// the display side gets the sample rate (sync_audio_rate)
let private diStreamOn (d: HdaState) (on: int) =
    let pin = if on = 1 then diPinOfPort d.DiPort else d.DiActivePin
    if d.DiCad >= 0 && d.DiCvt <> 0 && pin <> 0 then
        let cad = d.DiCad
        if on = 1 then
            let n = hdaConnLen d cad pin
            let idx = if n > 0 then hdaFindConn d cad pin d.DiCvt else 0
            hdaVerb d cad pin 0x701 idx |> ignore
            hdaVerb d cad pin 0x705 0 |> ignore
            hdaVerb d cad d.DiCvt 0x705 0 |> ignore
            hdaVerb d cad d.DiCvt 2 audFmt |> ignore
            hdaVerb d cad d.DiCvt 0x72D 1 |> ignore        // 2 channels
            hdaVerb d cad pin 0x734 0x00 |> ignore       // ASP slot 0 <- channel 0
            hdaVerb d cad pin 0x734 0x11 |> ignore       // ASP slot 1 <- channel 1
            diInfoframe d pin d.DiDp
            hdaAmpOut d cad pin 0
            hdaVerb d cad pin 0x707 0x40 |> ignore       // pin out
            diSend d adSyncRate d.DiPort (int pcmNativeRate)
            hdaVerb d cad d.DiCvt 0x706 ((stTag 0) <<< 4) |> ignore
            d.DiActivePin <- pin
        else
            hdaVerb d cad d.DiCvt 0x706 0 |> ignore
            hdaVerb d cad pin 0x732 0 |> ignore
            d.DiActivePin <- 0
            let pc = hdaVerb d cad pin 0xF07 0
            if pc >= 0 then hdaVerb d cad pin 0x707 (pc &&& ~~~0x40) |> ignore

let private stCodecOn (d: HdaState) (s: int) (on: int) =
    let v = if on = 1 then (stTag s) <<< 4 else 0
    if s = 0 && d.Sink = 1 then diStreamOn d on
    elif s = 0 then
        if d.AnDacSpk <> 0 then
            hdaVerb d d.AnCad d.AnDacSpk 2 audFmt |> ignore
            hdaVerb d d.AnCad d.AnDacSpk 0x706 v |> ignore
        if d.AnDacHp <> 0 && d.AnDacHp <> d.AnDacSpk then
            hdaVerb d d.AnCad d.AnDacHp 2 audFmt |> ignore
            hdaVerb d d.AnCad d.AnDacHp 0x706 v |> ignore
    else
        hdaVerb d d.AnCad d.AnAdc 2 audFmt |> ignore
        hdaVerb d d.AnCad d.AnAdc 0x706 v |> ignore

let private stStart (d: HdaState) (s: int) (epoch: Deadline option) =
    let b = stBase d s
    regWr8 b sdCtl 0
    regWr8 b sdCtl 1                           // SRST
    spinUs 10L<us>
    regWr8 b sdCtl 0
    spinUs 10L<us>
    regWr8 b sdSts 0x1C
    regWrDmaHalves b sdBdlLo (dmaBufDma (stBdl d s))
    regWr32 b sdCbl stRingBytes
    regWr16 b sdLvi (audPeriods - 1)
    regWr16 b sdFmt audFmt
    regWr8 b (sdCtl + 2<regoff>) ((stTag s) <<< 4)
    stCodecOn d s 1
    tsL d (570 + s) 0L
    tsL d (572 + s) 0L
    ts d (568 + s) (0)
    ts d (566 + s) (0)
    tsL d (574 + s) 0L
    ts d (544 + s) 0
    ts d (546 + s) 0
    ts d (550 + s) 0
    ts d (552 + s) 0
    ts d (554 + s) 0
    ts d (556 + s) 0
    ts d (558 + s) 0
    if s = 0 then
        let mutable p = 0
        while p < audPeriods do
            stRefill d (int64 p)
            p <- p + 1
        ts d (544 + 0) (0)                     // a short prefill is not an underrun
    dmaWmb ()
    hdaW32 d hdaIntctl (hdaR32 d hdaIntctl ||| (1 <<< stIndex d s) ||| 0xC0000000)
    let due = pcmAwaitEpoch epoch
    let connected = endpointSendRoom d.Client.Ack >= 0
    if not due || not connected then
        hdaW32 d hdaIntctl (hdaR32 d hdaIntctl &&& ~~~(1 <<< stIndex d s))
        stCodecOn d s 0
        if s = 0 then
            pcmResetPlayback d.Play
            pcmResetPlayback d.Mix
        else pcmCancel d.Capture
        if connected then -110 else -125
    else
        regWr8 b sdCtl 0x1E                   // RUN | IOCE | FEIE | DEIE
        if Option.isSome epoch then pcmReportStart "[HDA] clock-start us="
        ts d (564 + s) 1
        0

let private stFlushFill (d: HdaState) (s: int) =
    if s = 0 then
        pcmResetPlayback d.Play
        pcmResetPlayback d.Mix
    else pcmCancel d.Capture

let private stStop (d: HdaState) (s: int) =
    let b = stBase d s
    regWr8 b sdCtl 0
    let mutable i = 0
    while i < 100 && (regRd8 b sdCtl &&& 2) <> 0 do
        spinUs 10L<us>
        i <- i + 1
    hdaW32 d hdaIntctl (hdaR32 d hdaIntctl &&& ~~~(1 <<< stIndex d s))
    regWr8 b sdSts 0x1C
    let stopped = (regRd8 b sdCtl &&& 2) = 0
    if stopped then stCodecOn d s 0
    ts d (564 + s) (if stopped then 0 else 2)
    stFlushFill d s
    if stopped then 0 else -110

// Position: posbuf (DMA side) drives everything; LPIB (link side) trails it
// by what sits in the controller FIFO.
let private stTrack (d: HdaState) (s: int) =
    // LPIB first: it only trails posbuf, so read in this order pos >= lpib
    let lpib = regRd32 (stBase d s) sdLpib
    let pos = stPos d s
    let delta = (pos - (tg d (568 + s)) + stRingBytes) % stRingBytes
    tsL d (570 + s) (tgL d (570 + s) + int64 delta)
    ts d (568 + s) pos
    let delay = (pos - lpib + stRingBytes) % stRingBytes
    if delay > stRingBytes / 2 then ts d (552 + s) ((tg d (552 + s)) + 1)
    elif delay / 4 > (tg d (550 + s)) then ts d (550 + s) (delay / 4)

let private stService (d: HdaState) (s: int) =
    if (tg d (564 + s)) = 1 then
        let st = regRd8 (stBase d s) sdSts
        if st &&& 0x08 <> 0 then ts d (554 + s) ((tg d (554 + s)) + 1)
        regWr8 (stBase d s) sdSts (st &&& 0x1C)
        stTrack d s
        // every period the DMA has finished with since last time
        let moved = tgL d (570 + s)
        let done_ = moved / int64 audPeriodBytes
        let mutable period = tgL d (574 + s)
        let behind = int (done_ - period)
        if behind > tg d (556 + s) then ts d (556 + s) behind
        while period < done_ do
            let future = period + int64 audPeriods
            let late = moved > future * int64 audPeriodBytes
            if s = 0 then
                // the DMA already fetched (part of) this period: it played
                // stale data, an underrun the hardware cannot report
                if late then
                    ts d (558 + 0) ((tg d (558 + 0)) + 1)
                    ts d (544 + 0) ((tg d (544 + 0)) + 1)
                stRefill d future
            else
                if late then
                    ts d (558 + 1) ((tg d (558 + 1)) + 1)
                    ts d (546 + 1) ((tg d (546 + 1)) + 1)
                stDeliver d (int (period % int64 audPeriods))
            period <- period + 1L
        tsL d (574 + s) period
        if s = 0 && tg d 566 = 1 && moved >= tgL d 572 then
            // drained once the LINK has sent the last byte: posbuf (DMA)
            // runs ahead by what still sits in the controller FIFO (pos -
            // LPIB); stopping on posbuf alone cuts the last FIFO's worth
            let fifo = (stPos d 0 - regRd32 (stBase d 0) sdLpib + stRingBytes) % stRingBytes
            if fifo > stRingBytes / 2 || moved - int64 fifo >= tgL d 572 then
                let stopped = stStop d 0
                pcmAck d.Client.Ack (if stopped = 0 then audCmdDrain else stopped)

// ---------------------------------------------------------------- jack
let private hdaService (d: HdaState) () =
    // RIRB: unsolicited responses outside a verb
    while hdaRirbTake d () = 1 do
        if (d.RespEx &&& 0x10) <> 0 then hdaQueueUnsol d d.RespVal d.RespEx
    hdaW8 d hdaRirbSts 5
    let mutable i = 0
    while i < d.UnsolN do
        let u = tgL d (528 + i)
        let cad = int ((u >>> 32) &&& 0xFL)
        let tag = int ((u >>> 26) &&& 0x3FL)
        if cad = d.AnCad && tag = anHpTag then
            hdaApplyJack d ()
            d.JackEvents <- d.JackEvents + 1
            endpointTrySend d.Client.Events (audEvJack ||| d.HpPlugged) |> ignore
            putS "[HDA] jack: headphone "
            if d.HpPlugged = 1 then putS "plugged\n" else putS "unplugged\n"
        i <- i + 1
    d.UnsolN <- 0
    diService d ()
    if d.Sink = 1 && tg d 564 = 1 && d.DiPort < 0 then
        let draining = tg d 566 = 1
        let stopped = stStop d 0
        if draining then pcmAck d.Client.Ack (if stopped = 0 then -19 else stopped)
    pcmServiceQueue d.Play.Queue
    pcmServiceQueue d.Mix.Queue
    pcmServiceQueue d.Capture
    stService d 0
    stService d 1

// Status record for stream s, in a buf the client releases.
let private hdaStatus (d: HdaState) (s: int) =
    let h = bufAlloc (AS_FIELDS * 8)
    if h > 0 then
        let a = bufAddrK (bufH h)
        let put field (value: int) = kWr64 a (field * 8<bytes>) (int64 value)
        put AS_OUT d.OutPresent
        put AS_IN d.InPresent
        put AS_HDMI_PINS d.HdmiPins
        put AS_HDMI_PRESENT d.HdmiPresent
        put AS_HP d.HpPlugged
        put AS_JACK_EVENTS d.JackEvents
        kWr64 a (AS_FRAMES * 8<bytes>) (tgL d (570 + s) / 4L)
        put AS_UNDERRUNS (tg d (544 + s))
        put AS_OVERRUNS (tg d (546 + s))
        put AS_DELAY_MAX (tg d (550 + s))
        put AS_LPIB_AHEAD (tg d (552 + s))
        put AS_FIFO_ERR (tg d (554 + s))
        put AS_IRQS d.Irqs
        put AS_VERB_TIMEOUTS d.VerbTimeouts
        put AS_GC_COUNT (gcCollections ())
        put AS_GC_IDLE (gcIdleCollections ())
        put AS_GC_MEASURED (gcMeasuredCollections ())
        let rate = if tscPerUs > 0 then int64 tscPerUs else 1L
        put AS_GC_MAX_US (int (gcMeasuredMaxTicks () / rate))
        put AS_GC_P99_US (int (gcMeasuredPausePct 99 / rate))
        put AS_BEHIND_MAX (tg d (556 + s))
        put AS_LATE (tg d (558 + s))
        put AS_DISP_PORT d.DiPort
        put AS_DISP_ELD d.DiEldLen
        put AS_DISP_SADS d.DiSads
        put AS_SINK d.Sink
        bufSetLen h (AS_FIELDS * 8)
        if pcmSendBuf d.Client.Status h <> 1 then bufRelease h

let private hdaCommand (d: HdaState) (c: int) =
    let s = c &&& 0xFF
    let op = c &&& 0xF00
    let ack v = pcmAck d.Client.Ack v
    if c >= pcmTimedStart then
        let ready =
            if d.Sink = 1 then d.Oss > 0 && d.DiPort >= 0
            else d.Oss > 0 && d.OutPresent = 1
        if not ready then ack -19
        elif tg d 564 <> 0 || tg d 565 <> 0 || d.Play.Queue.Cancel || d.Mix.Queue.Cancel then ack -16
        else
            match pcmStartDeadline c with
            | Some time ->
                let started = stStart d 0 (Some time)
                ack (if started = 0 then audCmdStart else started)
            | None -> ack -22
    elif op = pcmMixRateCmd || op = pcmPlayRateCmd then
        let rate = pcmRateOfCode s
        if rate = 0<hz> then ack -22
        elif tg d 564 <> 0 then ack -16
        else
            let lane = if op = pcmMixRateCmd then d.Mix else d.Play
            lane.Rate <- rate
            ack c
    elif s > 1 then ack -22
    elif op = audCmdStart then
        let ready =
            if s = 1 then d.Iss > 0 && d.InPresent = 1
            elif d.Sink = 1 then d.Oss > 0 && d.DiPort >= 0
            else d.Oss > 0 && d.OutPresent = 1
        let status =
            if not ready then -19
            elif tg d (564 + s) <> 0
                 || (if s = 0 then d.Play.Queue.Cancel || d.Mix.Queue.Cancel else d.Capture.Cancel) then -16
            else
                let started = stStart d s None
                if started = 0 then c else started
        ack status
    elif op = audCmdStatus then hdaStatus d s
    elif op = audCmdSink then
        if tg d 564 = 0 then d.Sink <- (if s = 1 && d.DiPort >= 0 then 1 else 0)
        ack (audCmdSink ||| d.Sink)
    elif op = audCmdDrain && s = 0 then
        let state = tg d 564
        if state = 1 then ts d 566 1 else ack (if state = 0 then c else -110)
    elif op = audCmdStop then
        let state = tg d (564 + s)
        if state <> 0 then
            if state = 1 then
                if s = 0 && tg d 566 = 1 then ack -125
                stTrack d s
            let stopped = stStop d s
            ack (if stopped = 0 then c else stopped)
        else
            stFlushFill d s
            ack c
    else ack -22

// ---------------------------------------------------------------- bring-up
let private hdaWireInterrupt (b: Bdf) =
    if pciCapFind b 0x05 = 0<regoff> then Never
    else
        let w = irqWaitAlloc ()
        if msiProgram b (irqWaitVector w) bspLapicId then
            pciIntxDisable b
            WaitIrq w
        else Never

let private hdaInit (d: HdaState) () =
    let gcap = hdaR16 d hdaGcap
    d.Iss <- (gcap >>> 8) &&& 0xF
    d.Oss <- (gcap >>> 12) &&& 0xF
    d.Corb <- dmaPages 1<pages>
    d.PosBuf <- dmaPages 1<pages>
    if hdaResetLink d () = 0 then
        putS "[HDA] FAIL: controller did not leave reset\n"
        0
    else
    hdaSetupCorbRirb d ()
    regWrDmaFlagsHalves d.Bar hdaDplLo (dmaBufDma d.PosBuf) 1
    putS "[HDA] gcap "
    putx16 gcap
    putS " (in "
    putd d.Iss
    putS ", out "
    putd d.Oss
    putS ") codecs "
    putx8 d.CodecMask
    nl ()
    d.Mem <- pageAllocContiguousK 2
    if kIsNull d.Mem then failwith "HDA: codec table allocation failed"
    kZero d.Mem 8192<bytes>
    hdaSetupCodecs d ()
    stSetup d 0
    stSetup d 1
    1

// The controller-owner proc: counted MSI delivery, a client command, or a
// 5 ms tick (covers a lost interrupt; position is read from posbuf anyway)
let private hdaTick = 5L<ms>

// The driver proc probes and initialises the controller itself and owns all
// hda*/an*/st* state; without a controller it exits (clients' status
// requests then time out).
let private hdaProc (ports, display, bar, irq) =
    bufCapStrict ()
    putS "[HDA] driver pid="
    putd (int (selfPid ()))
    nl ()
    let d = hdaState ports display bar
    if hdaInit d () = 0 then putS "[HDA] FAIL: invalid controller\n"
    else
        match irq with
        | WaitIrq _ -> putS "[HDA] driver running, irq msi\n"
        | _ -> putS "[HDA] driver running, irq poll\n"
        let evt = Choose(irq, endpointRecvEvent d.Client.Control)
        hdaW32 d hdaIntctl 0xC0000000
        diProbe d ()
        let mutable connected = true
        while connected do
            let ackRoom = endpointSendRoom ports.Ack
            let statusRoom = endpointSendRoom ports.Status
            let canReply = ackRoom >= 2 && statusRoom > 0
            let r =
                if ackRoom < 0 || statusRoom < 0 then -2
                else syncUntil (if canReply then evt else irq) (deadlineInMs hdaTick)
            if r = -2 then
                connected <- false
                let mutable s = 0
                while s < 2 do
                    if tg d (564 + s) <> 0 then stStop d s |> ignore
                    else stFlushFill d s
                    s <- s + 1
            else
                if r = 1 then d.Irqs <- d.Irqs + 1
                if (r >= audCmdStart && r < 0x1000) || r >= pcmTimedStart then hdaCommand d r
                let sts = hdaR32 d hdaIntsts
                if sts <> 0 then hdaW8 d hdaRirbSts 5
                hdaService d ()

let hdaBoot ports display bdf device =
    let bar = pciBarOf bdf 0
    if not (barIsMem bar) then 0L<procidentity>
    else
        let wire who =
            let server = audioServerMove ports who
            let peer = displayAudioMove display who
            if not (audioServerWired server)
               || (display.Send <> 0L<sendendpoint> && (peer.Send = 0L<sendendpoint> || peer.Receive = 0L<recvendpoint>)) then None
            else
                pciEnable bdf true false true
                let mapped = barMap bar
                putS "[HDA] controller 8086:"
                putx16 device
                putS " at 00:"
                putx8 (bdfDev bdf)
                putc 46
                putd (bdfFn bdf)
                putS " bar0="
                putxL (int64 (barPhys bar))
                nl ()
                Some (server, peer, mapped, hdaWireInterrupt bdf)
        spawnWithEndpointWiring "hda" 0 (heapSize 0L<bytes>) 0L<bytes> wire hdaProc
