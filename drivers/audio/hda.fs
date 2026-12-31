[<AutoOpen>]
module Hda

module HW = HdaWire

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
// Display audio: the display driver (GPU proc, drivers/audio/intel_audio.fs) enables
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
let private hdaRirbSize = 0x5E<regoff>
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
let audCmdProgress = 0x700      // one status after the next playback period or stop
let audEvJack = 0x1000
let audEvDisplay = 0x2000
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
      Irq: Event
      Route: int
      mutable Rearm: bool
      mutable DisplayOpen: bool
      mutable Progress: bool
      mutable PlayEpoch: int64<us>
      mutable CaptureEpoch: int64<us>
      mutable VerbTimeouts: int
      mutable CodecMask: int
      mutable UnsolN: int
      mutable RespVal: int
      mutable RespEx: int
      mutable AnCad: int
      mutable AnSpk: int
      mutable AnHp: int
      mutable HpSense: bool
      mutable HpUnsol: bool
      mutable AnMic: int
      mutable AnDacSpk: int
      mutable AnDacHp: int
      mutable AnAdc: int
      mutable AnMix: int
      mutable AnMixIdx: int
      mutable AnMixCount: int
      mutable AnAdcIdx: int
      Connections: int[]
      AdcInputs: int[]
      StatusPool: int[]
      mutable ServiceStreams: (HdaState -> unit) }

let private hdaState (ports: AudioServer) (display: DisplayAudioPort) bar irq route =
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
      Irq = irq
      Route = route
      Rearm = false
      DisplayOpen = display.Receive <> 0L<recvendpoint>
      Progress = false
      PlayEpoch = 0L<us>
      CaptureEpoch = 0L<us>
      VerbTimeouts = 0
      CodecMask = 0
      UnsolN = 0
      RespVal = 0
      RespEx = 0
      AnCad = -1
      AnSpk = 0
      AnHp = 0
      HpSense = false
      HpUnsol = false
      AnMic = 0
      AnDacSpk = 0
      AnDacHp = 0
      AnAdc = 0
      AnMix = 0
      AnMixIdx = 0
      AnMixCount = 0
      AnAdcIdx = 0
      Connections = Array.zeroCreate 256
      AdcInputs = Array.zeroCreate 256
      StatusPool = Array.zeroCreate 2
      ServiceStreams = fun _ -> () }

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
    let mutable v = hdaR32 d hdaGctl
    while i < 1000 && not (isOnes32 v) && (v &&& 1) <> want do
        spinUs 10L<us>
        v <- hdaR32 d hdaGctl
        i <- i + 1
    if not (isOnes32 v) && (v &&& 1) = want then 1 else 0

// Pure HDA STATESTS mask (bits 14:0 = SDI[14:0]); 0 when link reset failed or disconnected.
let hdaStatestsMask (raw: int) (resetOk: bool) : int =
    if not resetOk || raw = 0xFFFF || isOnes32 raw then 0 else raw &&& 0x7FFF

// Link reset, then out of reset; codecs announce themselves in STATESTS
let private hdaResetLink (d: HdaState) () =
    let gctl0 = hdaR32 d hdaGctl
    if isOnes32 gctl0 then 0
    else
        hdaW16 d hdaStatests 0x7FFF
        hdaW32 d hdaGctl (gctl0 &&& ~~~1)
        let a = hdaWaitGctl d 0
        spinUs 100L<us>
        let gctl1 = hdaR32 d hdaGctl
        if a = 0 || isOnes32 gctl1 then 0
        else
            hdaW32 d hdaGctl (gctl1 ||| 1)
            let b = hdaWaitGctl d 1
            if b = 0 then
                d.CodecMask <- 0
                0
            else
                syncUntil Never (deadlineInUs 1000L<us>) |> ignore                  // >= 521 us for codecs to request an address
                d.CodecMask <- hdaStatestsMask (hdaR16 d hdaStatests) true
                a &&& b

// Pure HDA CORBRP.RST wait check (bit 15): 0xFFFF = disconnected.
let hdaCorbRstOk (rp: int) (wantSet: bool) : bool =
    rp <> 0xFFFF && not (isOnes32 rp) && ((rp &&& 0x8000) <> 0) = wantSet

// Pure HDA SDnCTL.SRST wait check (bit 0): 0xFF = disconnected.
let hdaSdSrstOk (ctl: int) (wantSet: bool) : bool =
    ctl <> 0xFF && not (isOnes32 ctl) && ((ctl &&& 1) <> 0) = wantSet

// Pure HDA stop check for CORBCTL.CORBRUN / RIRBCTL.RIRBDMAEN / SDnCTL.RUN (bit 1): 0xFF = disconnected.
let hdaRingStopped (ctl: int) : bool =
    ctl <> 0xFF && not (isOnes32 ctl) && (ctl &&& 2) = 0

// Pure HDA GCAP check: rejects 0xFFFF/all-ones disconnect and controllers with zero ISS+OSS streams.
let hdaGcapValid (gcap: int) : bool =
    gcap <> 0xFFFF && not (isOnes32 gcap) && ((gcap >>> 8) &&& 0xFF) <> 0

// CORBSIZE/RIRBSIZE check: rejects disconnect (0xFF). When caps bits[6:4]=0 (fixed size),
// requires current size bits[1:0]=2 (256 entries); otherwise requires cap bit 6 (0x40 = 256 entries).
let hdaRingSizeCapOk (raw: int) : bool =
    if raw = 0xFF || isOnes32 raw then false
    else
        let cap = (raw >>> 4) &&& 0x7
        if cap = 0 then (raw &&& 0x3) = 2
        else (cap &&& 0x4) <> 0

// Valid TGL+ display audio DDI port range (matches diPinOfPort 0..8).
let hdaDisplayPortValid (port: int) : bool =
    port >= 0 && port < 9

// HDA 1.0a §3.3.1/§3.3.35: GCAP bit 0 (64OK) enables 64-bit DMA addresses;
// CORB/RIRB/DPLBASE/BDL require 128-byte alignment and non-zero base.
let hdaDmaWindowOk (addr: int64) (bytes: int) (gcap: int) : bool =
    addr > 0L && bytes > 0 && (addr &&& 127L) = 0L &&
    ((gcap &&& 1) <> 0 || (addr <= 0x100000000L && int64 bytes <= 0x100000000L - addr))

// Stop CORB, RIRB, and position-buffer DMA engines (safe when controller is disconnected).
let private hdaStopEngines (d: HdaState) () =
    let cctl = regRd8 d.Bar hdaCorbCtl
    if cctl <> 0xFF && (cctl &&& 2) <> 0 then
        hdaW8 d hdaCorbCtl 0
        let mutable i = 0
        let mutable v = regRd8 d.Bar hdaCorbCtl
        while i < 100 && v <> 0xFF && (v &&& 2) <> 0 do
            spinUs 10L<us>
            v <- regRd8 d.Bar hdaCorbCtl
            i <- i + 1
    let rctl = regRd8 d.Bar hdaRirbCtl
    if rctl <> 0xFF && (rctl &&& 2) <> 0 then
        hdaW8 d hdaRirbCtl 0
        let mutable i = 0
        let mutable v = regRd8 d.Bar hdaRirbCtl
        while i < 100 && v <> 0xFF && (v &&& 2) <> 0 do
            spinUs 10L<us>
            v <- regRd8 d.Bar hdaRirbCtl
            i <- i + 1
    let dpl = hdaR32 d hdaDplLo
    if not (isOnes32 dpl) && (dpl &&& 1) <> 0 then
        hdaW32 d hdaDplLo (dpl &&& ~~~1)

let private hdaSetupCorbRirb (d: HdaState) () =
    if isOnes32 (hdaR32 d hdaGctl) then 0
    else
        let p = dmaBufDma d.Corb
        let r = dmaBufAt d.Corb 2048L<bytes>
        // CORB: stop, wait CORBRUN=0, 256 entries, reset RP
        hdaW8 d hdaCorbCtl 0
        let mutable i = 0
        let mutable cctl = regRd8 d.Bar hdaCorbCtl
        while i < 100 && cctl <> 0xFF && (cctl &&& 2) <> 0 do
            spinUs 10L<us>
            cctl <- regRd8 d.Bar hdaCorbCtl
            i <- i + 1
        if not (hdaRingStopped cctl) || not (hdaRingSizeCapOk (regRd8 d.Bar hdaCorbSize)) then 0
        else
        regWrDmaHalves d.Bar hdaCorbLo p
        hdaW8 d hdaCorbSize 2
        hdaW16 d hdaCorbRp 0x8000
        i <- 0
        let mutable rp = hdaR16 d hdaCorbRp
        while i < 100 && rp <> 0xFFFF && (rp &&& 0x8000) = 0 do
            spinUs 10L<us>
            rp <- hdaR16 d hdaCorbRp
            i <- i + 1
        if not (hdaCorbRstOk rp true) then 0
        else
            hdaW16 d hdaCorbRp 0
            i <- 0
            rp <- hdaR16 d hdaCorbRp
            while i < 100 && rp <> 0xFFFF && (rp &&& 0x8000) <> 0 do
                spinUs 10L<us>
                rp <- hdaR16 d hdaCorbRp
                i <- i + 1
            if not (hdaCorbRstOk rp false) then 0
            else
                hdaW16 d hdaCorbWp 0
                d.CorbWpos <- 0
                hdaW8 d hdaCorbCtl 2
                // RIRB: stop, wait RIRBDMAEN=0, 256 entries, reset WP, interrupt after every response
                hdaW8 d hdaRirbCtl 0
                i <- 0
                let mutable rctl = regRd8 d.Bar hdaRirbCtl
                while i < 100 && rctl <> 0xFF && (rctl &&& 2) <> 0 do
                    spinUs 10L<us>
                    rctl <- regRd8 d.Bar hdaRirbCtl
                    i <- i + 1
                if not (hdaRingStopped rctl) || not (hdaRingSizeCapOk (regRd8 d.Bar hdaRirbSize)) then
                    hdaStopEngines d ()
                    0
                else
                    regWrDmaHalves d.Bar hdaRirbLo r
                    hdaW8 d hdaRirbSize 2
                    hdaW16 d hdaRirbWp 0x8000
                    d.RirbRpos <- 0
                    hdaW16 d hdaRintCnt 1
                    hdaW8 d hdaRirbCtl 3
                    // GCTL.UNSOL gates the entire link, independently of each pin's tag.
                    let gctl = hdaR32 d hdaGctl
                    if isOnes32 gctl then
                        hdaStopEngines d ()
                        0
                    else
                        hdaW32 d hdaGctl (gctl ||| 0x100)
                        1

// Pure 256-entry CORB/RIRB pointer wrap and RIRBSTS clear-mask helpers.
let hdaCorbNext (wpos: int) : int =
    (wpos + 1) &&& 0xFF

// Returns next RIRB read index (0..255), -1 if empty, -2 if disconnected.
let hdaRirbNext (rawWp: int) (rpos: int) : int =
    if isOnes32 rawWp || rawWp = 0xFFFF then -2
    else
        let wp = rawWp &&& 0xFF
        let rp = rpos &&& 0xFF
        if wp = rp then -1 else (rp + 1) &&& 0xFF

// W1C clear mask for HDA RIRBSTS (bit 0 = RINTFL, bit 2 = RIRBOIS); 0 on disconnect.
let hdaRirbStsClear (sts: int) : int =
    if isOnes32 sts || sts = 0xFF then 0 else sts &&& 5

// Pure circular DMA ring delta (pos - prev mod size), or -1 on disconnect/out-of-range.
let hdaRingDelta (cur: int) (prev: int) (size: int) : int =
    if size <= 0 || isOnes32 cur || isOnes32 prev then -1
    elif cur < 0 || cur >= size || prev < 0 || prev >= size then -1
    else (cur - prev + size) % size

// Next RIRB entry, or 0 (response in the driver state).
let private hdaRirbTake (d: HdaState) () =
    let next = hdaRirbNext (hdaR16 d hdaRirbWp) d.RirbRpos
    if next < 0 then 0
    else
        dmaRmb ()
        d.RirbRpos <- next
        let e = 2048<bytes> + next * 8<bytes>
        let corb = dmaBufK d.Corb
        d.RespVal <- sx32 (int64 (kRd32 corb e))
        d.RespEx <- kRd32 corb (e + 4<bytes>)
        1

let private hdaQueueUnsol (d: HdaState) (v: int) (ex: int) =
    if d.UnsolN < 16 then
        tsL d (528 + d.UnsolN) (u32ToI64 v ||| (int64 (ex &&& 0xF) <<< 32))
        d.UnsolN <- d.UnsolN + 1

let private hdaInterrupt (d: HdaState) =
    d.Irqs <- d.Irqs + 1
    d.Rearm <- d.Route >= 0

let private hdaRearm (d: HdaState) =
    if d.Rearm then
        d.Rearm <- false
        match d.Irq with
        | WaitIrq w -> ioapicRearmIntx d.Route w
        | _ -> ()

let private hdaAckRirb (d: HdaState) =
    // W1C before looking at the producer index. A later DMA publication
    // must either be visible to the drain or generate another interrupt.
    let rsts = hdaRirbStsClear (regRd8 d.Bar hdaRirbSts)
    if rsts <> 0 then hdaW8 d hdaRirbSts rsts

// Send one verb, wait for its (solicited) response; unsolicited ones met on
// the way are queued for the jack handler.  -1 on timeout.
let private hdaVerb (d: HdaState) (cad: int) (nid: int) (verb: int) (payload: int) =
    if hdaR16 d hdaRirbWp = 0xFFFF then
        d.VerbTimeouts <- d.VerbTimeouts + 1
        -1
    else
        let cmd =
            if verb < 16 then (cad <<< 28) ||| (nid <<< 20) ||| (verb <<< 16) ||| (payload &&& 0xFFFF)
            else (cad <<< 28) ||| (nid <<< 20) ||| ((verb &&& 0xFFF) <<< 8) ||| (payload &&& 0xFF)
        // Keep stream IOC bits enabled in hdaIntctl during codec verbs so audio DMA
        // never stalls for up to 20 ms! Service any active stream IOC inline on wake.
        d.CorbWpos <- hdaCorbNext d.CorbWpos
        kWr32 (dmaBufK d.Corb) (d.CorbWpos * 4<bytes>) cmd
        dmaWmb ()
        hdaW16 d hdaCorbWp d.CorbWpos
        let timeout = deadlineInUs 20000L<us>
        let mutable pending = true
        let mutable gone = false
        let mutable result = -1
        let mutable finished = false
        while pending && not finished do
            hdaAckRirb d
            let intsts = hdaR32 d hdaIntsts
            if not (isOnes32 intsts) && (intsts &&& 0x3FFFFFFF) <> 0 then
                d.ServiceStreams d
            hdaRearm d
            if hdaR16 d hdaRirbWp = 0xFFFF then
                gone <- true
                finished <- true
            elif hdaRirbTake d () = 1 then
                if (d.RespEx &&& 0x10) <> 0 then hdaQueueUnsol d d.RespVal d.RespEx
                elif d.RespEx &&& 15 = cad then
                    result <- d.RespVal
                    pending <- false
                finished <- deadlinePassed timeout
            elif deadlinePassed timeout then finished <- true
            else
                match d.Irq with
                | Never ->
                    // An unrouted link can complete a verb synchronously
                    // in two 48 kHz link frames. Allow the full response
                    // timeout if the codec needs longer.
                    syncUntil Never (deadlineEarliest timeout (deadlineInUs 50L<us>)) |> ignore
                    if hdaRirbNext (hdaR16 d hdaRirbWp) d.RirbRpos = -1 then
                        syncUntil Never timeout |> ignore
                | _ ->
                    if syncUntil d.Irq timeout = 1 then hdaInterrupt d
        if pending then d.VerbTimeouts <- d.VerbTimeouts + 1
        result

let private hdaParam (d: HdaState) (cad: int) (nid: int) (p: int) = hdaVerb d cad nid 0xF00 p

// ---------------------------------------------------------------- codecs
// Per-codec widget tables (nid 0..63): caps, pin default config

let private hdaWType (d: HdaState) (cad: int) (nid: int) =
    let start = tg d (520 + cad)
    if nid < start || nid >= start + tg d (524 + cad) || nid >= 64 then -1
    else (tg d (cad * 64 + nid) >>> 20) &&& 0xF

// Linux snd_hdac_get_connections: GET_CONNECT_LIST addresses *encoded*
// entries, but SET_CONNECT_SEL and input amp indices count *expanded*
// entries. Keep unknown widget numbers in the list so indices never shift.
let hdaDecodeConnections (dest: int[]) count (word: int) bits entries =
    if entries = 0 then count
    elif (bits <> 8 && bits <> 16) || count < 0 || count >= dest.Length || entries < 0 || entries > 32 / bits then -1
    else
        let mask = (1 <<< (bits - 1)) - 1
        let mutable n = count
        let mutable i = 0
        while i < entries && n >= 0 do
            let raw = word >>> (i * bits)
            let last = raw &&& mask
            let range = raw &&& (mask + 1) <> 0
            let first = if not range then last elif n = 0 then 0 else dest.[n - 1] + 1
            if first = 0 || first > last || last - first >= dest.Length - n then n <- -1
            else
                for v = first to last do
                    dest.[n] <- v
                    n <- n + 1
            i <- i + 1
        n

// HDA 1.0a §7.3.3.10 GET_POWER_STATE (0xF05): bits [7:4] = PS-Act,
// bit 8 = PS-Error, bit 10 = PS-SettingsReset. Returns 1 ok, 0 pending, -1 err.
let hdaPowerStateMatch (raw: int) (target: int) : int =
    if raw = -1 || (raw &&& 0x100) <> 0 || (target = 0 && (raw &&& 0x400) <> 0) then -1
    elif ((raw >>> 4) &&& 0xF) = (target &&& 0xF) then 1
    else 0

let private hdaSetPower (d: HdaState) (cad: int) (nid: int) (state: int) =
    let target = state &&& 0xF
    if hdaVerb d cad nid 0x705 target = -1 then false
    else
        let mutable i = 0
        let mutable st = 0
        while st = 0 && i < 20 do
            st <- hdaPowerStateMatch (hdaVerb d cad nid 0xF05 0) target
            if st = 0 then
                spinUs 500L<us>
                i <- i + 1
        st = 1

// Rank candidate capture pins for analog codecs (combo-jack / headset mic
// fallback). Higher is preferred; 0 = unusable.
let hdaPickHeadsetMic (dev: int) (conn: int) (caps: int) : int =
    if (caps &&& 0x200) <> 0 || conn = 1 then 0
    elif dev = 0xA && conn = 2 then 3   // fixed internal mic
    elif dev = 0xA then 2               // external / combo headset mic jack
    elif dev = 8 then 1                 // line-in fallback
    else 0

let private hdaConnections (d: HdaState) cad nid (dest: int[]) =
    let param =
        if tg d (cad * 64 + nid) &&& 0x100 = 0 then 0
        else hdaParam d cad nid 0x0E
    let bits = if param &&& 0x80 = 0 then 8 else 16
    let length = if param = -1 then 0 else param &&& 0x7F
    let mutable i = 0
    let mutable n = 0
    while i < length && n >= 0 do
        let entries = min (length - i) (32 / bits)
        let word = hdaVerb d cad nid 0xF02 i
        n <- if word = -1 then -1 else hdaDecodeConnections dest n word bits entries
        i <- i + entries
    max n 0

let private hdaConnIndex (d: HdaState) count target =
    let mutable idx = 0
    while idx < count && d.Connections.[idx] <> target do idx <- idx + 1
    if idx < count then idx else -1

let private hdaScanCodec (d: HdaState) (cad: int) =
    let vid = hdaParam d cad 0 0
    ts d (516 + cad) (if vid = -1 then 0 else vid)
    let sub = hdaParam d cad 0 0x04
    if sub <> -1 then
        let start = (sub >>> 16) &&& 0xFF
        let cnt = min (sub &&& 0xFF) (256 - start)
        let mutable n = start
        while n < start + cnt do
            let ftype = hdaParam d cad n 0x05
            if ftype <> -1 && (ftype &&& 0xFF) = 1 then ts d (512 + cad) n
            n <- n + 1
    let afg = (tg d (512 + cad))
    if afg <> 0 then
        hdaSetPower d cad afg 0 |> ignore              // AFG D3 -> D0
        syncUntil Never (deadlineInUs 1000L<us>) |> ignore
        let ws = hdaParam d cad afg 0x04
        if ws <> -1 then
            ts d (520 + cad) ((ws >>> 16) &&& 0xFF)
            ts d (524 + cad) (ws &&& 0xFF)
            let mutable w = (tg d (520 + cad))
            while w < (tg d (520 + cad)) + (tg d (524 + cad)) && w < 64 do
                let wcaps = hdaParam d cad w 0x09
                if wcaps = -1 then ts d (0 + cad * 64 + w) 0
                else
                    ts d (0 + cad * 64 + w) wcaps
                    // widget power control (caps bit 10): D3 -> D0, wait PS-Act
                    if (wcaps &&& 0x400) <> 0 then hdaSetPower d cad w 0 |> ignore
                    if hdaWType d cad w = 4 then
                        let pcfg = hdaVerb d cad w 0xF1C 0
                        // Mark timed-out pins as connectivity=No Connection (bits 31:30 = 01).
                        ts d (256 + cad * 64 + w) (if pcfg = -1 then 0x40000000 else pcfg)
                w <- w + 1

let private hdaPinDev (d: HdaState) (cad: int) (nid: int) = ((tg d (256 + cad * 64 + nid)) >>> 20) &&& 0xF
let private hdaPinConn (d: HdaState) (cad: int) (nid: int) = ((tg d (256 + cad * 64 + nid)) >>> 30) &&& 3

// Analog codec: chosen widgets (0 = none)
let private anHpTag = 1

// Only the analog probe owns this short-lived actor. Never expose codec
// verbs, memory, or even a hardware connection index across the boundary.
let private hdaPolicy actor op payload =
    match rtActorCall actor (HW.message op payload) with
    | Some reply when HW.operation reply = op -> HW.body reply
    | _ -> 0L

let private hdaAnalogWidget d cad nid kind =
    nid <> 0 && hdaWType d cad nid = kind && tg d (cad * 64 + nid) &&& 0x200 = 0

let private hdaAnalogPins d cad actor =
    let mutable ok = true
    let start = tg d (520 + cad)
    for w = max 1 start to min 63 (start + tg d (524 + cad) - 1) do
        let digital = (tg d (cad * 64 + w) >>> 9) &&& 1
        let facts = HW.descriptor w (hdaWType d cad w) digital (hdaPinDev d cad w) (hdaPinConn d cad w)
        if hdaPolicy actor HW.widget facts <> 1L then ok <- false
    let pins = if ok then hdaPolicy actor HW.pins 0L else 0L
    let spk = HW.node pins 0
    let hp = HW.node pins 6
    let output w = hdaAnalogWidget d cad w 4 && hdaPinConn d cad w <> 1
    if output spk && hdaPinDev d cad spk <= 1 then d.AnSpk <- spk
    if output hp && hdaPinDev d cad hp = 2 then d.AnHp <- hp
    pins

let private hdaPickDac d cad pin actor =
    let n = hdaConnections d cad pin d.Connections
    let mutable pick = 0L
    let mutable i = 0
    while i < n do
        let mutable inputs = 0L
        for j = 0 to min 7 (n - i - 1) do
            let w = d.Connections.[i + j]
            if w < 64 then inputs <- inputs ||| (int64 w <<< (j * 6))
        pick <- hdaPolicy actor HW.playback (HW.outputs pin inputs)
        i <- i + 8
    if pick > 63L || not (hdaAnalogWidget d cad (int pick) 0) then 0
    else
        let idx = hdaConnIndex d n (int pick)
        if idx < 0 then 0
        else
            if n > 1 then hdaVerb d cad pin 0x701 idx |> ignore
            int pick

// Stream only reachable paths. The actor can prefer the current observation
// or stop the search, but cannot name a different widget or amp index.
let private hdaPickAdc d cad actor =
    let mutable w = tg d (520 + cad)
    let mutable donePicking = false
    while w < tg d (520 + cad) + tg d (524 + cad) && w < 64 && not donePicking do
        if hdaAnalogWidget d cad w 1 then
            let inputs = hdaConnections d cad w d.AdcInputs
            let mutable i = 0
            while i < inputs && not donePicking do
                let m = d.AdcInputs.[i]
                let kind = hdaWType d cad m
                let direct = m = d.AnMic
                if direct || kind = 2 || kind = 3 then
                    let n = if direct then 0 else hdaConnections d cad m d.Connections
                    let idx = if direct then 0 else hdaConnIndex d n d.AnMic
                    if idx >= 0 && (kind <> 2 || n <= 16) then
                        let via = if direct then 0 else m
                        let action = hdaPolicy actor HW.capture (HW.path d.AnMic w via n)
                        if action = HW.prefer || action = HW.complete then
                            donePicking <- action = HW.complete
                            d.AnAdc <- w
                            d.AnAdcIdx <- if inputs > 1 then i else -1
                            d.AnMix <- via
                            d.AnMixIdx <- idx
                            d.AnMixCount <- n
                i <- i + 1
        w <- w + 1

// Output amp caps of a widget, the AFG's unless it overrides (caps bit 3)
let private hdaOutAmpCaps (d: HdaState) (cad: int) (nid: int) =
    if ((tg d (0 + cad * 64 + nid)) &&& 8) <> 0 then hdaParam d cad nid 0x12
    else hdaParam d cad (tg d (512 + cad)) 0x12

// Amp: set output (both channels) on nid, unmuted, gain g
let private hdaAmpOut (d: HdaState) (cad: int) (nid: int) (g: int) = hdaVerb d cad nid 3 (0xB000 ||| g) |> ignore
let private hdaAmpIn (d: HdaState) (cad: int) (nid: int) (idx: int) (mute: int) (g: int) =
    hdaVerb d cad nid 3 (0x7000 ||| (idx <<< 8) ||| (mute <<< 7) ||| g) |> ignore

// Cirrus Logic CS4206 (1013:4206) / CS4208 (1013:4208) Apple iMac17,1 speaker
// GPIO/EAPD amp quirk (Linux sound/pci/hda/patch_cirrus.c cs420x_fixup_imac27_122).
// AFG GPIO0 = HP amp/sense, GPIO1 = L/R speaker amp, GPIO3 = sub/speaker amp power.
// Non-Cirrus codecs skip this completely and emit zero extra verbs.
let hdaCirrusVendor = 0x1013
let hdaCs4206Device = 0x4206
let hdaCs4208Device = 0x4208
let hdaCirrusGpioMask = 0x0B       // GPIO0 | GPIO1 | GPIO3
let hdaCirrusGpioDir = 0x0B        // outputs
let hdaCirrusGpioSpkOn = 0x0B      // speakers + HP sense active (HP unplugged)
let hdaCirrusGpioHpOn = 0x01       // speakers muted, HP amp active (HP plugged)

let hdaIsCirrusAppleCodec (codecId: int) : bool =
    let vendor = (codecId >>> 16) &&& 0xFFFF
    let device = codecId &&& 0xFFFF
    vendor = hdaCirrusVendor && (device = hdaCs4206Device || device = hdaCs4208Device)

let hdaCirrusGpioData (hpPlugged: int) : int =
    if hpPlugged = 1 then hdaCirrusGpioHpOn else hdaCirrusGpioSpkOn

let hdaEmitCirrusAppleInit (emit: int -> int -> int -> unit) (codecId: int) (afg: int) (spkPin: int) (hpPlugged: int) : bool =
    if not (hdaIsCirrusAppleCodec codecId) || afg <= 0 then false
    else
        // Enable GPIO mask, output direction, and initial speaker/HP amp state on AFG
        emit afg 0x716 hdaCirrusGpioMask
        emit afg 0x717 hdaCirrusGpioDir
        emit afg 0x715 (hdaCirrusGpioData hpPlugged)
        if spkPin > 0 then
            let spkActive = hpPlugged <> 1
            emit spkPin 0x705 0x00                                  // D0 power state
            emit spkPin 0x70C (if spkActive then 0x02 else 0x00)    // EAPD enable/disable
            emit spkPin 0x707 (if spkActive then 0x40 else 0x00)    // PIN_OUT
            emit spkPin 0x003 0xB000                                // unmute output amp L+R
        true

let hdaEmitCirrusAppleJack (emit: int -> int -> int -> unit) (codecId: int) (afg: int) (spkPin: int) (hpPlugged: int) : bool =
    if not (hdaIsCirrusAppleCodec codecId) || afg <= 0 then false
    else
        emit afg 0x715 (hdaCirrusGpioData hpPlugged)
        if spkPin > 0 then
            emit spkPin 0x70C (if hpPlugged = 1 then 0x00 else 0x02)
        true

// A speaker-only machine still needs PIN_OUT. A fixed headphone output
// without usable presence detection stays live and never mutes the speaker.
let private hdaApplyJack (d: HdaState) () =
    let cad = d.AnCad
    if d.HpSense then
        let sense = hdaVerb d cad d.AnHp 0xF09 0
        if sense <> -1 then d.HpPlugged <- (sense >>> 31) &&& 1
    if d.AnDacSpk <> 0 then
        hdaVerb d cad d.AnSpk 0x707 (if d.HpPlugged = 1 then 0 else 0x40) |> ignore
    if d.AnDacHp <> 0 then
        hdaVerb d cad d.AnHp 0x707 (if d.HpPlugged = 1 || not d.HpSense then 0xC0 else 0) |> ignore
    let codecId = tg d (516 + cad)
    if hdaIsCirrusAppleCodec codecId then
        let afg = tg d (512 + cad)
        hdaEmitCirrusAppleJack (fun nid verb param -> hdaVerb d cad nid verb param |> ignore) codecId afg d.AnSpk d.HpPlugged |> ignore

let private hdaSetupPin (d: HdaState) pin actor =
    let cad = d.AnCad
    let dac = if pin = 0 then 0 else hdaPickDac d cad pin actor
    if dac <> 0 then
        let caps = hdaParam d cad pin 0x0C
        if tg d (cad * 64 + pin) &&& 4 <> 0 then hdaAmpOut d cad pin 0
        if caps <> -1 && caps &&& 0x10000 <> 0 then hdaVerb d cad pin 0x70C 2 |> ignore
        if tg d (cad * 64 + dac) &&& 4 <> 0 then
            let ampCaps = hdaOutAmpCaps d cad dac
            if ampCaps <> -1 then hdaAmpOut d cad dac (ampCaps &&& 0x7F)
        if pin = d.AnHp then
            let cfg = tg d (256 + cad * 64 + pin)
            d.HpSense <- caps <> -1 && caps &&& 4 <> 0 && cfg &&& 0x100 = 0
            d.HpUnsol <- d.HpSense && tg d (cad * 64 + pin) &&& 0x80 <> 0
            if d.HpUnsol then hdaVerb d cad pin 0x708 (0x80 ||| anHpTag) |> ignore
    dac

let private hdaSetupAnalogOut (d: HdaState) actor =
    d.AnDacSpk <- hdaSetupPin d d.AnSpk actor
    d.AnDacHp <- hdaSetupPin d d.AnHp actor
    let cad = d.AnCad
    let codecId = tg d (516 + cad)
    if hdaIsCirrusAppleCodec codecId then
        let afg = tg d (512 + cad)
        hdaEmitCirrusAppleInit (fun nid verb param -> hdaVerb d cad nid verb param |> ignore) codecId afg d.AnSpk d.HpPlugged |> ignore
    hdaApplyJack d ()
    if d.AnDacSpk <> 0 || d.AnDacHp <> 0 then d.OutPresent <- 1

let private hdaSetupAnalogIn (d: HdaState) actor pins =
    let cad = d.AnCad
    let tryMic pin rank =
        if d.AnAdc = 0 && hdaAnalogWidget d cad pin 4 &&
           hdaPickHeadsetMic (hdaPinDev d cad pin) (hdaPinConn d cad pin) (tg d (cad * 64 + pin)) = rank then
            let pinCaps = hdaParam d cad pin 0x0C
            if pinCaps = -1 || pinCaps &&& 0x20 <> 0 then
                d.AnMic <- pin
                hdaPickAdc d cad actor
                if d.AnAdc = 0 then d.AnMic <- 0
    tryMic (HW.node pins 12) 3
    tryMic (HW.node pins 18) 2
    tryMic (HW.node pins 24) 1
    if d.AnAdc <> 0 then
        // snd_hda_get_default_vref: preserve firmware PIN_VREF50 on pins
        // offering 80% too (only when VREF50 is advertised in pin caps).
        // Line input and digital mics need no bias.
        let bias =
            if hdaPinDev d cad d.AnMic <> 0xA then 0
            else
                let pinCaps = hdaParam d cad d.AnMic 0x0C
                if pinCaps = -1 then 0
                elif pinCaps &&& 0x1000 <> 0 then
                    let cur = hdaVerb d cad d.AnMic 0xF07 0
                    if cur <> -1 && (cur &&& 0x07) = 1 && pinCaps &&& 0x0200 <> 0 then 1
                    elif cur = -1 then (if pinCaps &&& 0x0200 <> 0 then 1 else 0)
                    else 4
                elif pinCaps &&& 0x0200 <> 0 then 1
                elif pinCaps &&& 0x2000 <> 0 then 5
                elif pinCaps &&& 0x0400 <> 0 then 2
                else 0
        hdaVerb d cad d.AnMic 0x707 (0x20 ||| bias) |> ignore
        if tg d (cad * 64 + d.AnMic) &&& 2 <> 0 then hdaAmpIn d cad d.AnMic 0 0 0
        if d.AnMix <> 0 then
            if hdaWType d cad d.AnMix = 3 then
                hdaVerb d cad d.AnMix 0x701 d.AnMixIdx |> ignore
            else
                for i = 0 to d.AnMixCount - 1 do
                    hdaAmpIn d cad d.AnMix i (if i = d.AnMixIdx then 0 else 1) 0
        if d.AnAdcIdx >= 0 then hdaVerb d cad d.AnAdc 0x701 d.AnAdcIdx |> ignore
        let caps = tg d (cad * 64 + d.AnAdc)
        if caps &&& 2 <> 0 then
            let source = if caps &&& 8 <> 0 then d.AnAdc else tg d (512 + cad)
            let inCaps = hdaParam d cad source 0x0D
            if inCaps <> -1 then hdaAmpIn d cad d.AnAdc 0 0 (inCaps &&& 0x7F)
        d.InPresent <- 1

let private hdaSetupAnalog (d: HdaState) (cad: int) =
    d.AnCad <- cad
    match rtActorOpen 12 with
    | None -> putS "[HDA] analog route actor unavailable\n"
    | Some actor ->
        let pins = hdaAnalogPins d cad actor
        hdaSetupAnalogOut d actor
        hdaSetupAnalogIn d actor pins
        rtActorClose actor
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
            if s <> -1 then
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

// Pure HDA display ELD header/payload bounds check (prevents size - 8 underflow).
let hdaEldValid (len: int) (size: int) (maxLen: int) : bool =
    size >= 8 && len >= 20 && len <= maxLen && len <= size - 8

// ELD (drm layout): monitor name at 20, mnl = eld[4] & 0x1f, SAD count eld[5] >> 4
let private diOnEld (d: HdaState) (p: KPtr) (size: int<bytes>) =
    let port = kRd32 p 0<bytes>
    let len = kRd32 p 4<bytes>
    let e = kAdd p 8<bytes>
    if hdaDisplayPortValid port && hdaEldValid len (int size) adEldMax then
        let fresh = if d.DiPort <> port || d.DiEldLen <> len then 1 else 0
        d.DiPort <- port
        d.DiEldLen <- len
        d.DiSads <- (kRd8 e 5<bytes> &&& 0xFF) >>> 4
        d.DiDp <- if (kRd8 e 5<bytes> &&& 0x0C) = 4 then 1 else 0
        if fresh = 1 then
            endpointTrySend d.Client.Events audEvDisplay |> ignore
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
        d.DiDp <- 0
        putS "[HDA] display port "
        putd port
        putS ": audio off\n"

let private diService (d: HdaState) () =
    if d.DisplayOpen then
        let mutable remaining = 16
        let mutable m = endpointTryRecv d.Display.Receive
        while m > 0 && remaining > 0 do
            if m < 4096 && (m &&& 255) = adEvNotify then
                let port = m >>> 8
                if hdaDisplayPortValid port then diSend d adGetEld port 0
            elif m >= 4096 && pcmTakeBuf d.Display.Receive m <> 0 then
                let size = bufLen m * 1<bytes>
                if size >= 8<bytes> then
                    let p = bufAtK (bufH m) 0 (int size)
                    if p <> kptrNull then diOnEld d p size
                bufRelease m
            remaining <- remaining - 1
            if remaining > 0 then m <- endpointTryRecv d.Display.Receive
        if m = -2 then
            d.DisplayOpen <- false
            d.DiPort <- -1
            d.DiEldLen <- 0
            d.DiSads <- 0
            d.DiDp <- 0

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
    let gcap = hdaR16 d hdaGcap
    let bdl = dmaPagesTry 1<pages>
    let ring = dmaPagesTry (audPeriods * 1<pages>)
    if not (hdaGcapValid gcap) || not (dmaBufValid bdl && dmaBufValid ring) ||
       not (hdaDmaWindowOk (dmaRaw (dmaBufDma bdl)) 4096 gcap) ||
       not (hdaDmaWindowOk (dmaRaw (dmaBufDma ring)) stRingBytes gcap) then
        dmaFree bdl
        dmaFree ring
        false
    else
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
        true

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
            let n = hdaConnections d cad pin d.Connections
            // Intel hides the connection list on some iDisp generations;
            // our first converter is input zero on those pins.
            let idx = if n = 0 then 0 else hdaConnIndex d n d.DiCvt
            if idx >= 0 then hdaVerb d cad pin 0x701 idx |> ignore
            hdaSetPower d cad pin 0 |> ignore
            hdaSetPower d cad d.DiCvt 0 |> ignore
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

let private stFlushFill (d: HdaState) (s: int) =
    if s = 0 then
        pcmResetPlayback d.Play
        pcmResetPlayback d.Mix
    else pcmCancel d.Capture

let private stStart (d: HdaState) (s: int) (epoch: Deadline option) =
    let b = stBase d s
    if regRd8 b sdCtl = 0xFF then
        stFlushFill d s
        -19
    else
    regWr8 b sdCtl 0
    regWr8 b sdCtl 1                           // SRST
    let mutable sr = 0
    let mutable ctl = regRd8 b sdCtl
    while sr < 100 && ctl <> 0xFF && (ctl &&& 1) = 0 do
        spinUs 10L<us>
        ctl <- regRd8 b sdCtl
        sr <- sr + 1
    if not (hdaSdSrstOk ctl true) then
        stFlushFill d s
        if ctl = 0xFF then -19 else -110
    else
    regWr8 b sdCtl 0
    sr <- 0
    ctl <- regRd8 b sdCtl
    while sr < 100 && ctl <> 0xFF && (ctl &&& 1) <> 0 do
        spinUs 10L<us>
        ctl <- regRd8 b sdCtl
        sr <- sr + 1
    if not (hdaSdSrstOk ctl false) then
        stFlushFill d s
        if ctl = 0xFF then -19 else -110
    else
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
    let intctl = hdaR32 d hdaIntctl
    if not (isOnes32 intctl) then
        hdaW32 d hdaIntctl (intctl ||| (1 <<< stIndex d s) ||| 0xC0000000)
    let due = pcmAwaitEpoch epoch
    let connected = endpointSendRoom d.Client.Ack >= 0
    if not due || not connected then
        let ic = hdaR32 d hdaIntctl
        if not (isOnes32 ic) then
            hdaW32 d hdaIntctl (ic &&& ~~~(1 <<< stIndex d s))
        stCodecOn d s 0
        stFlushFill d s
        if connected then -110 else -125
    else
        let ctl = regRd8 b sdCtl
        if ctl = 0xFF then
            let ic = hdaR32 d hdaIntctl
            if not (isOnes32 ic) then
                hdaW32 d hdaIntctl (ic &&& ~~~(1 <<< stIndex d s))
            stCodecOn d s 0
            stFlushFill d s
            -19
        else
            regWr8 b sdCtl 0x1E                   // RUN | IOCE | FEIE | DEIE
            match d.Irq with
            | Never ->
                if s = 0 then d.PlayEpoch <- nowUs () else d.CaptureEpoch <- nowUs ()
            | _ -> ()
            if Option.isSome epoch then pcmReportStart "[HDA] clock-start us="
            ts d (564 + s) 1
            0

let private stStop (d: HdaState) (s: int) =
    let b = stBase d s
    let ctl0 = regRd8 b sdCtl
    if ctl0 = 0xFF then
        ts d (564 + s) 0
        stFlushFill d s
        -19
    else
        regWr8 b sdCtl 0
        let mutable i = 0
        let mutable ctl = regRd8 b sdCtl
        while i < 100 && ctl <> 0xFF && (ctl &&& 2) <> 0 do
            spinUs 10L<us>
            ctl <- regRd8 b sdCtl
            i <- i + 1
        if ctl = 0xFF then
            ts d (564 + s) 0
            stFlushFill d s
            -19
        else
            let intctl = hdaR32 d hdaIntctl
            if not (isOnes32 intctl) then hdaW32 d hdaIntctl (intctl &&& ~~~(1 <<< stIndex d s))
            regWr8 b sdSts 0x1C
            let stopped = hdaRingStopped ctl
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
    let delta = hdaRingDelta pos (tg d (568 + s)) stRingBytes
    if delta >= 0 then
        tsL d (570 + s) (tgL d (570 + s) + int64 delta)
        ts d (568 + s) pos
    let delay = hdaRingDelta pos lpib stRingBytes
    if delay >= 0 then
        if delay > stRingBytes / 2 then ts d (552 + s) ((tg d (552 + s)) + 1)
        elif delay / 4 > (tg d (550 + s)) then ts d (550 + s) (delay / 4)

let private stService (d: HdaState) (s: int) =
    if (tg d (564 + s)) = 1 then
        let st = regRd8 (stBase d s) sdSts
        if st = 0xFF then
            let draining = s = 0 && tg d 566 = 1
            ts d (566 + s) 0
            stStop d s |> ignore
            if draining then pcmAck d.Client.Ack -19
        else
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
            let fifo = hdaRingDelta (stPos d 0) (regRd32 (stBase d 0) sdLpib) stRingBytes
            if fifo < 0 || fifo > stRingBytes / 2 || moved - int64 fifo >= tgL d 572 then
                let stopped = stStop d 0
                pcmAck d.Client.Ack (if stopped = 0 then audCmdDrain else stopped)

// ---------------------------------------------------------------- jack
let private hdaService (d: HdaState) (sense: bool) =
    hdaAckRirb d
    let mutable remaining = 255
    while remaining > 0 && hdaRirbTake d () = 1 do
        remaining <- remaining - 1
        if (d.RespEx &&& 0x10) <> 0 then hdaQueueUnsol d d.RespVal d.RespEx
    // Pins lacking unsolicited notification can be sampled on an explicit
    // status or start request, never by a background jack timer.
    let mutable checkJack = d.HpSense && not d.HpUnsol && sense
    for i = 0 to d.UnsolN - 1 do
        let u = tgL d (528 + i)
        let cad = int ((u >>> 32) &&& 0xFL)
        let tag = int ((u >>> 26) &&& 0x3FL)
        if cad = d.AnCad && tag = anHpTag then checkJack <- true
    d.UnsolN <- 0
    if checkJack then
        let old = d.HpPlugged
        hdaApplyJack d ()
        if d.HpPlugged <> old then
            d.JackEvents <- d.JackEvents + 1
            endpointTrySend d.Client.Events (audEvJack ||| d.HpPlugged) |> ignore
            putS "[HDA] jack: headphone "
            if d.HpPlugged = 1 then putS "plugged\n" else putS "unplugged\n"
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

// Acquire a pooled 4 KiB status buffer whose client ref has been released (bufRefs = 1),
// avoiding a fresh 4 KiB page allocation on every audCmdStatus / audCmdProgress reply.
let private hdaAcquireStatusBuf (d: HdaState) : int * bool =
    let mutable found = 0
    let mutable emptySlot = -1
    let mutable i = 0
    while found = 0 && i < d.StatusPool.Length do
        let h = d.StatusPool.[i]
        if h > 0 && bufRefs h = 1 then
            bufRetain h
            found <- h
        elif h = 0 && emptySlot < 0 then
            emptySlot <- i
        i <- i + 1
    if found > 0 then found, true
    else
        let h = bufAlloc (AS_FIELDS * 8)
        if h > 0 && emptySlot >= 0 then
            bufRetain h
            d.StatusPool.[emptySlot] <- h
            h, true
        else h, false

// Status record for stream s, in a pooled buf the client releases.
let private hdaStatus (d: HdaState) (s: int) =
    let h, _pooled = hdaAcquireStatusBuf d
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
        if pcmSendBuf d.Client.Status h <> 1 then
            bufRelease h
            endpointTrySend d.Client.Status 0 |> ignore
    else endpointTrySend d.Client.Status 0 |> ignore

let private hdaProgress (d: HdaState) =
    d.Progress <- false
    hdaStatus d 0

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
    elif c = audCmdProgress then
        if tg d 564 = 1 then d.Progress <- true
        else hdaStatus d 0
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
            if s = 0 && d.Progress then hdaProgress d
            ack (if stopped = 0 then c else stopped)
        else
            stFlushFill d s
            ack c
    else ack -22

// Bring PCI function to D0, force Intel PCH TCSEL[2:0] -> TC0, and enable DMA snooping.
let private hdaPchPrepare (b: Bdf) =
    let pm = pciCapFind b 0x01
    if pm >= 0x40<regoff> then
        let csr = pciRd16 b (pm + 4<regoff>)
        if csr <> 0xFFFF && (csr &&& 3) <> 0 then
            pciWr16 b (pm + 4<regoff>) (csr &&& ~~~3)
            spinUs 10000L<us>
    if (pciRd32 b 0<regoff> &&& 0xFFFF) = 0x8086 then
        let tcsel = pciRd16 b 0x44<regoff>
        if tcsel <> 0xFFFF && (tcsel &&& 7) <> 0 then
            pciWr16 b 0x44<regoff> (tcsel &&& ~~~7)
        let devc = pciRd16 b 0x78<regoff>
        if devc <> 0xFFFF && (devc &&& 0x0800) <> 0 then
            pciWr16 b 0x78<regoff> (devc &&& ~~~0x0800)

// ---------------------------------------------------------------- bring-up
let private hdaWireInterrupt (b: Bdf) acpi =
    // Disable legacy INTx BEFORE programming MSI/MSI-X to prevent spurious dual-delivery.
    pciIntxDisable b
    let w = irqWaitAlloc ()
    if msiProgram b (irqWaitVector w) bspLapicId then
        struct (WaitIrq w, -1)
    elif msixOn b then
        msixSetVector b 0 (irqWaitVector w) bspLapicId
        struct (WaitIrq w, -1)
    else
        let route = pciIntxRoute acpi b
        if route >= 0 && ioapicBindIntx route w then
            let cmd = pciRd16 b 4<regoff>
            if cmd <> 0xFFFF then pciWr16 b 4<regoff> (cmd &&& ~~~0x400)
            struct (WaitIrq w, route)
        else
            pciIntxDisable b
            irqWaitFree w true |> ignore
            struct (Never, -1)

let private hdaReleaseInterrupt (bdf: Bdf) (irq: Event) (route: int) =
    match irq with
    | WaitIrq w when route >= 0 ->
        pciIntxDisable bdf
        ioapicUnbindIntx route w
        irqWaitFree w true |> ignore
    | WaitIrq w ->
        let mutable stopped = true
        let msi = pciCapFind bdf 0x05
        if msi >= 0x40<regoff> then
            let off = msi + 2<regoff>
            let ctl = pciRd16 bdf off
            if ctl <> 0xFFFF && (ctl &&& 1) <> 0 then pciWr16 bdf off (ctl &&& ~~~1)
            if (pciRd16 bdf off &&& 1) <> 0 then stopped <- false
        let msix = pciCapFind bdf 0x11
        if msix >= 0x40<regoff> then
            let off = msix + 2<regoff>
            let ctl = pciRd16 bdf off
            if ctl <> 0xFFFF && (ctl &&& 0x8000) <> 0 then pciWr16 bdf off ((ctl ||| 0x4000) &&& ~~~0x8000)
            if (pciRd16 bdf off &&& 0x8000) <> 0 then stopped <- false
        irqWaitFree w stopped |> ignore
    | _ -> ()

let private hdaInit (d: HdaState) (bdf: Bdf) () =
    let gcap = hdaR16 d hdaGcap
    if not (hdaGcapValid gcap) then
        putS (if gcap = 0xFFFF then "[HDA] FAIL: controller disconnected\n" else "[HDA] FAIL: invalid GCAP (no streams)\n")
        0
    else
    d.Iss <- (gcap >>> 8) &&& 0xF
    d.Oss <- (gcap >>> 12) &&& 0xF
    let corb = dmaPagesTry 1<pages>
    let posBuf = dmaPagesTry 1<pages>
    if not (dmaBufValid corb && dmaBufValid posBuf) ||
       not (hdaDmaWindowOk (dmaRaw (dmaBufDma corb)) 4096 gcap) ||
       not (hdaDmaWindowOk (dmaRaw (dmaBufDma posBuf)) 4096 gcap) then
        dmaFree corb
        dmaFree posBuf
        putS "[HDA] FAIL: DMA buffer allocation failed\n"
        0
    else
    d.Corb <- corb
    d.PosBuf <- posBuf
    // Quiesce any firmware DMA engines and reset the link BEFORE enabling Bus Mastering.
    hdaStopEngines d ()
    if hdaResetLink d () = 0 then
        putS "[HDA] FAIL: controller did not leave reset\n"
        dmaFree d.Corb
        dmaFree d.PosBuf
        0
    else
    pciEnable bdf true false true
    if hdaSetupCorbRirb d () = 0 then
        putS "[HDA] FAIL: CORB/RIRB reset failed\n"
        dmaFree d.Corb
        dmaFree d.PosBuf
        0
    else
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
    let mem = pageAllocContiguousK 2
    if kIsNull mem then
        putS "[HDA] FAIL: codec table allocation failed\n"
        hdaStopEngines d ()
        dmaFree d.Corb
        dmaFree d.PosBuf
        0
    else
    d.Mem <- mem
    kZero d.Mem 8192<bytes>
    hdaW32 d hdaIntctl 0xC0000000
    hdaSetupCodecs d ()
    if not (stSetup d 0) || not (stSetup d 1) then
        putS "[HDA] FAIL: stream DMA buffer allocation failed\n"
        hdaW32 d hdaIntctl 0
        hdaStopEngines d ()
        dmaFree d.Bdl0
        dmaFree d.Ring0
        dmaFree d.Bdl1
        dmaFree d.Ring1
        d.Bdl0 <- 0<dmabuf>
        d.Ring0 <- 0<dmabuf>
        d.Bdl1 <- 0<dmabuf>
        d.Ring1 <- 0<dmabuf>
        pageFreeContiguousK d.Mem 2<pages>
        d.Mem <- kptrNull
        dmaFree d.Corb
        dmaFree d.PosBuf
        0
    else 1

// Only an unroutable controller needs a software media clock. The next
// buffer becomes due when DMA crosses a period boundary at 48 kHz.
let private hdaMediaDue (d: HdaState) =
    match d.Irq with
    | Never ->
        let mutable due = deadlineNever
        let now = nowUs ()
        let period = int64 pcmPeriodFrames * 1000000L
        let rate = int64 pcmNativeRate
        for s = 0 to 1 do
            if tg d (564 + s) = 1 then
                let epoch = if s = 0 then d.PlayEpoch else d.CaptureEpoch
                let next = int64 (now - epoch) * rate / period + 1L
                let us = (next * period + rate - 1L) / rate
                due <- deadlineEarliest due (deadlineAtUs (epoch + us * 1L<us>))
        due
    | _ -> deadlineNever

// The driver proc probes and initialises the controller itself and owns all
// hda*/an*/st* state; without a controller it exits (clients' status
// requests then time out).
let private hdaProc (ports, display, bar, bdf, acpi) =
    bufCapStrict ()
    putS "[HDA] driver pid="
    putd (int (selfPid ()))
    nl ()
    // Mask interrupts before wiring MSI/MSI-X/INTx and resetting link.
    if not (isOnes32 (regRd32 bar hdaIntctl)) then regWr32 bar hdaIntctl 0
    let struct (irq, route) = hdaWireInterrupt bdf acpi
    let d = hdaState ports display bar irq route
    if hdaInit d bdf () = 0 then putS "[HDA] FAIL: invalid controller\n"
    else
        match irq with
        | WaitIrq _ when route >= 0 -> putS "[HDA] driver running, irq intx\n"
        | WaitIrq _ -> putS "[HDA] driver running, irq msi\n"
        | _ -> putS "[HDA] driver running, no IRQ route, DMA period deadlines\n"
        d.ServiceStreams <- fun st ->
            stService st 0
            stService st 1
        diProbe d ()
        let control = EndpointReadable ports.Control
        let interrupt = Wrap(irq, fun _ -> 0)
        let displayWake = Choose(interrupt, EndpointReadable d.Display.Receive)
        let displayControl = Choose(displayWake, control)
        let plainControl = Choose(interrupt, control)
        let mutable connected = true
        while connected do
            let slots = if d.Progress then 2 else 1
            let r = pcmTryCommand ports 2 slots
            if r = ENDPOINT_CLOSED then
                connected <- false
                for s = 0 to 1 do
                    if tg d (564 + s) <> 0 then stStop d s |> ignore
                    else stFlushFill d s
                if not (isOnes32 (hdaR32 d hdaIntctl)) then hdaW32 d hdaIntctl 0
                for i = 0 to d.StatusPool.Length - 1 do
                    if d.StatusPool.[i] > 0 then
                        bufRelease d.StatusPool.[i]
                        d.StatusPool.[i] <- 0
                hdaStopEngines d ()
            else
                let period = tgL d 574
                let sense = r >= pcmTimedStart || r = audCmdStart || r = audCmdStatus
                hdaService d sense
                if d.Progress && (tg d 564 <> 1 || tgL d 574 <> period) then hdaProgress d
                if (r >= audCmdStart && r < 0x1000) || r >= pcmTimedStart then hdaCommand d r
                hdaRearm d
                let sts = hdaR32 d hdaIntsts
                if d.UnsolN > 0 || hdaRirbNext (hdaR16 d hdaRirbWp) d.RirbRpos >= 0
                   || (not (isOnes32 sts) && sts &&& 0x80000000 <> 0) then
                    procCheckpoint () |> ignore
                else
                    let hardware = if d.DisplayOpen then displayWake else interrupt
                    let normal = if d.DisplayOpen then displayControl else plainControl
                    let demand = pcmControlWait ports normal hardware 2 (if d.Progress then 2 else 1)
                    let events = pcmWait d.Play.Queue d.Mix.Queue d.Capture demand
                    if syncUntil events (hdaMediaDue d) = 0 then hdaInterrupt d
    hdaReleaseInterrupt bdf irq route
    acpiCloseClient acpi

// Generic AudioControl / AudioStream adapters for Intel HDA.
let private hdaEndpointInfo (d: HdaState) (endpointId: int) : AudioControl.EndpointInfo =
    let isDisplay = endpointId = 1
    let kind =
        if isDisplay then AudioControl.EndpointKind.Display
        elif d.HpPlugged <> 0 then AudioControl.EndpointKind.Headphone
        else AudioControl.EndpointKind.Speaker
    let present = if isDisplay then d.HdmiPresent <> 0 else d.OutPresent <> 0
    { Id = endpointId
      Kind = kind
      IsOutput = true
      IsDefault = (d.Sink = endpointId)
      Jack = if present then AudioControl.JackState.Plugged else AudioControl.JackState.Unplugged
      VolumePermille = 1000us
      Muted = false }

let hdaJackEventFrame (endpointId: int) (kind: AudioControl.EndpointKind) (plugged: bool) : Wire.Frame =
    let state = if plugged then AudioControl.JackState.Plugged else AudioControl.JackState.Unplugged
    AudioControl.ResponseCodec.encode (AudioControl.Response.Changed (endpointId, kind, state, 1000us, false))

let hdaBufferDoneFrame (sequence: int) (frames: int) (xruns: int) : Wire.Frame =
    AudioStream.EventCodec.encode (AudioStream.Event.BufferDone (sequence, frames, xruns))

let private hdaHandleAudioControl (d: HdaState) (frame: Wire.Frame) : Wire.Frame =
    let reply =
        match AudioControl.RequestCodec.tryDecode frame with
        | Some (AudioControl.Request.SetDefault endpointId) ->
            if endpointId = 0 && d.OutPresent <> 0 then
                d.Sink <- 0
                AudioControl.Response.Ack AudioControl.ControlError.Ok
            elif endpointId = 1 && d.HdmiPresent <> 0 then
                d.Sink <- 1
                AudioControl.Response.Ack AudioControl.ControlError.Ok
            else AudioControl.Response.Ack AudioControl.ControlError.Disconnected
        | Some (AudioControl.Request.SetVolume (endpointId, permille, muted)) ->
            if permille > 1000us then AudioControl.Response.Ack AudioControl.ControlError.Denied
            elif endpointId = 0 || endpointId = 1 then
                let info = hdaEndpointInfo d endpointId
                AudioControl.Response.Changed (endpointId, info.Kind, info.Jack, permille, muted)
            else AudioControl.Response.Ack AudioControl.ControlError.NotFound
        | Some (AudioControl.Request.SetStreamGain (_, permille, _)) ->
            if permille <= 1000us then AudioControl.Response.Ack AudioControl.ControlError.Ok
            else AudioControl.Response.Ack AudioControl.ControlError.Denied
        | Some AudioControl.Request.ListEndpoints
        | Some AudioControl.Request.ListStreams ->
            AudioControl.Response.Ack AudioControl.ControlError.Ok
        | None ->
            AudioControl.Response.Ack AudioControl.ControlError.Denied
    AudioControl.ResponseCodec.encode reply

let hdaBoot ports display bdf device acpi =
    let bar = pciBarOf bdf 0
    if not (barIsMem bar) || barPrefetch bar || barBytes bar < 0x100L<bytes> then 0L<procidentity>
    else
        let wire who =
            let server = audioServerMove ports who
            let peer = displayAudioMove display who
            if not (audioServerWired server)
               || (display.Send <> 0L<sendendpoint> && (peer.Send = 0L<sendendpoint> || peer.Receive = 0L<recvendpoint>)) then None
            else
                hdaPchPrepare bdf
                // Enable MMIO decode only; Bus Mastering is enabled in hdaInit after link reset.
                pciEnable bdf true false false
                let mapped = barMap bar
                if mapped = mmioOf 0L then None
                else
                putS "[HDA] controller 8086:"
                putx16 device
                putS " at 00:"
                putx8 (bdfDev bdf)
                putc 46
                putd (bdfFn bdf)
                putS " bar0="
                putxL (int64 (barPhys bar))
                nl ()
                match acpiBindClient acpi who with
                | Some client -> Some (server, peer, mapped, bdf, client)
                | None -> None
        spawnWithEndpointWiring "hda" 0 (heapSize 0L<bytes>) 0L<bytes> wire hdaProc
