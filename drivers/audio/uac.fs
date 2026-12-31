module Uac

// UAC2 stereo playback / mono or stereo capture, 48 kHz S16_LE or packed
// S24_3LE at the device. The client ABI stays S16_LE stereo. The class
// process owns protocol and PCM state; only the xHCI process owns USB DMA.
// Capture buffers are one period (1024 stereo frames). Playback uses the
// same per-connection source clocks and bounded queues as HDA. Status is i64.
let uacPeriod = 4096<bytes>
let uacFrame = pcmFrameSize
let uacStartCmd = 0x100
let uacDrainCmd = 0x200
let uacStopCmd = 0x300
let uacStatusCmd = 0x400
let uacJackEvent = 0x1000
let uacReadyEvent = 0x2000
let uacOutField = 0
let uacInField = 1
let uacHeadphoneField = 4
let uacJackEventsField = 5
let uacFramesField = 6
let uacUnderrunsField = 7
let uacOverrunsField = 8
let uacMicField = 24
let uacRateField = 25
let uacErrorsField = 26
let uacBitsField = 27
let uacStatusField (h: BufH) (field: int) = int (kRd64 (bufAddrK h) (field * 8<bytes>))


// W.4 class message ABI: nine i64 fields, containing only scalar values and
// handles. Op 16 is BULK_OUT; ISO_OUT is 17. ISO results are actual|cc<<32.
let private ctrlOp = 10
let private setIfOp = 11
let private intrOp = 13
let private isoInOp = 14
let private stopOp = 15
let private isoOutOp = 17
let private wire (m: MsgH) (off: int<bytes>) = kRd64 (msgPayloadK (int m)) off
let private wirePut (m: MsgH) (off: int<bytes>) (v: int64) = kWr64 (msgPayloadK (int m)) off v
let private wireInt (m: MsgH) (off: int<bytes>) = int (wire m off)
let private newMsg () = usbClassAlloc () * 1<msgh>
let private dropMsg (m: MsgH) = msgRelease (int m)
let private allocOwned (n: int<bytes>) : OwnedBuf.OwnedBuf option =
    match OwnedBuf.allocZeroed n with
    | Ok b -> Some b
    | Error _ -> None
let private ownedHandle (b: OwnedBuf.OwnedBuf option) : BufH =
    match b with
    | Some o -> bufH (OwnedBuf.handle o)
    | None -> 0<bufh>
let private ownedPtr (b: OwnedBuf.OwnedBuf option) : KPtr =
    match b with
    | Some o -> OwnedBuf.ptr o
    | None -> kptrNull

[<Struct>]
type private UacWiring = { Notices: RecvEndpoint; Audio: AudioServer }

let private depth = 4
let private packets = 8

// The class proc owns descriptors, transport and stream state. Only scoped
// ports are delegated at startup; transfer arrays store handles, not USB DMA
// addresses or pointers into the driver heap.
type private UacState =
    { Wiring: UacWiring
      Play: PcmPlayback
      Mix: PcmPlayback
      Capture: PcmQueue
      mutable CaptureBuffer: BufH
      mutable CaptureOffset: int<bytes>
      mutable Request: RingH
      mutable Host: ProcIdentity
      mutable Replies: RingH
      mutable SyncReplies: RingH
      mutable SyncPending: MsgH
      mutable Slot: int
      mutable Online: bool
      mutable ControlIf: int
      mutable Io: OwnedBuf.OwnedBuf option
      mutable IrqDci: int
      mutable IrqBuf: OwnedBuf.OwnedBuf option
      mutable IrqMsg: MsgH
      mutable IrqActive: bool
      mutable Headphone: int
      mutable Microphone: int
      mutable JackEvents: int
      mutable Errors: int
      TerminalType: int array
      TerminalClock: int array
      Connector: int array // 1: output, 2: input
      ClockControl: int array
      StreamIf: int array
      StreamAlt: int array
      StreamDci: int array
      StreamTerminal: int array
      StreamChannels: int array
      StreamSample: int<bytes> array
      StreamPacket: int<bytes> array
      StreamReady: bool array
      TransferData: OwnedBuf.OwnedBuf option array
      TransferResult: OwnedBuf.OwnedBuf option array
      TransferMsg: MsgH array
      TransferActive: bool array
      TransferCount: int array
      StreamState: int array // off / running / draining / stopping
      StreamError: int array
      Pending: int array
      Frames: int array
      Underruns: int array
      Overruns: int array }

let private uacState (wiring: UacWiring) =
    { Wiring = wiring
      Play = pcmPlayback (pcmQueue wiring.Audio.Play)
      Mix = pcmPlayback (pcmQueue wiring.Audio.Mix)
      Capture = pcmQueue wiring.Audio.Capture
      CaptureBuffer = 0<bufh>
      CaptureOffset = 0<bytes>
      Request = 0<ringh>
      Host = 0L<procidentity>
      Replies = 0<ringh>
      SyncReplies = 0<ringh>
      SyncPending = 0<msgh>
      Slot = 0
      Online = false
      ControlIf = 0
      Io = None
      IrqDci = 0
      IrqBuf = None
      IrqMsg = 0<msgh>
      IrqActive = false
      Headphone = 0
      Microphone = 0
      JackEvents = 0
      Errors = 0
      TerminalType = Array.zeroCreate<int> 256
      TerminalClock = Array.zeroCreate<int> 256
      Connector = Array.zeroCreate<int> 256
      ClockControl = Array.zeroCreate<int> 256
      StreamIf = Array.zeroCreate<int> 2
      StreamAlt = Array.zeroCreate<int> 2
      StreamDci = Array.zeroCreate<int> 2
      StreamTerminal = Array.zeroCreate<int> 2
      StreamChannels = Array.zeroCreate<int> 2
      StreamSample = Array.zeroCreate<int<bytes>> 2
      StreamPacket = Array.zeroCreate<int<bytes>> 2
      StreamReady = Array.zeroCreate<bool> 2
      TransferData = Array.zeroCreate<OwnedBuf.OwnedBuf option> (2 * depth)
      TransferResult = Array.zeroCreate<OwnedBuf.OwnedBuf option> (2 * depth)
      TransferMsg = Array.zeroCreate<MsgH> (2 * depth)
      TransferActive = Array.zeroCreate<bool> (2 * depth)
      TransferCount = Array.zeroCreate<int> (2 * depth)
      StreamState = Array.zeroCreate<int> 2
      StreamError = Array.zeroCreate<int> 2
      Pending = Array.zeroCreate<int> 2
      Frames = Array.zeroCreate<int> 2
      Underruns = Array.zeroCreate<int> 2
      Overruns = Array.zeroCreate<int> 2 }

let private makeRequest (d: UacState) (m: MsgH) (op: int) (dci: int) (arg: int64) (size: int<bytes>) (data: BufH) (results: BufH) (reply: RingH) =
    wirePut m 0<bytes> (int64 op)
    wirePut m 8<bytes> (int64 ((d.Slot <<< 8) ||| dci))
    wirePut m 16<bytes> arg
    wirePut m 24<bytes> (int64 size)
    wirePut m 32<bytes> (int64 data)
    wirePut m 40<bytes> (int64 reply)
    wirePut m 48<bytes> 0L
    wirePut m 56<bytes> 0L
    wirePut m 64<bytes> (int64 results)

// Share cleaner-backed OwnedBuf grants to xhci-hw while keeping ours.
// Zero manual bufCancelGrant: we verify ring room first; peer death sweeps grants.
let private post (d: UacState) (m: MsgH) (data: OwnedBuf.OwnedBuf option) (results: OwnedBuf.OwnedBuf option) =
    let reader = int (int64 d.Host >>> 32)
    let give (b: OwnedBuf.OwnedBuf option) =
        match b with
        | None -> true
        | Some o ->
            match OwnedBuf.share reader o with
            | Ok _ -> true
            | Error _ -> false
    if reader <= 0 || ringCapacity (int d.Request) - ringUsed (int d.Request) <= 1 then false
    elif not (give data) then false
    elif not (give results) then false
    else usbClassSend (int d.Request) (int m) = 1

let private call (d: UacState) (op: int) (dci: int) (arg: int64) (size: int<bytes>) (data: OwnedBuf.OwnedBuf option) =
    if not d.Online then -19
    else
        let m = newMsg ()
        if m = 0<msgh> then -12
        else
            makeRequest d m op dci arg size (ownedHandle data) 0<bufh> d.SyncReplies
            if not (post d m data None) then
                dropMsg m
                -11
            else
                let deadline = deadlineInMs 3000L<ms>
                let evt = Recv (int d.SyncReplies)
                let mutable r = usbClassDecode (syncUntil evt deadline)
                // A completion from before disconnect can arrive after the
                // new device attaches. It cannot acknowledge this request.
                while r > 0 && r <> int m do
                    dropMsg (r * 1<msgh>)
                    r <- usbClassDecode (syncUntil evt deadline)
                if r <= 0 then
                    // Do not reuse a control buffer while the controller can
                    // still complete a timed-out transaction into it.
                    d.Online <- false
                    d.SyncPending <- m
                    -110
                else
                    let reply = r * 1<msgh>
                    let st = wireInt reply 48<bytes>
                    let short = op = ctrlOp && wireInt reply 24<bytes> <> int size
                    dropMsg reply
                    if st = -19 then d.Online <- false
                    if st = 0 && short then -5 else st

let private setIf (d: UacState) (iface: int) (alt: int) =
    call d setIfOp 0 (int64 (iface ||| (alt <<< 8))) 0<bytes> None

let private cur (d: UacState) (get: bool) (entity: int) (selector: int) (channel: int) (size: int<bytes>) =
    let bm = if get then 0xA1L else 0x21L
    let value = (selector <<< 8) ||| channel
    let index = (entity <<< 8) ||| d.ControlIf
    let setup = bm ||| 0x100L ||| (int64 value <<< 16) ||| (int64 index <<< 32)
    call d ctrlOp 0 setup size d.Io

// Device descriptors live in the ATTACH buffer only during configuration.
// Prefer native 16-bit AS alts regardless of their order in the descriptors.
let private packetFrames = 48
let private sampleRate = 48000<hz>
let private maxPacket = 512<bytes>

let private parseTerminal (d: UacState) (a: KPtr) (input: bool) =
    let t = kRd8 a 3<bytes>
    d.TerminalType.[t] <- kRd16 a 4<bytes>
    d.TerminalClock.[t] <- kRd8 a (if input then 7<bytes> else 8<bytes>)
    let controls = kRd16 a (if input then 14<bytes> else 9<bytes>)
    if (controls &&& 4) <> 0 && d.TerminalType.[t] <> 0x0101 then
        d.Connector.[t] <- if input then 2 else 1

let private featureDefaults (d: UacState) (a: KPtr) (n: int<bytes>) =
    let entity = kRd8 a 3<bytes>
    let channels = (int n - 6) / 4
    let p = ownedPtr d.Io
    let mutable c = 0
    while c < channels && d.Online do
        let controls = kRd32 a (5<bytes> + c * 4<bytes>)
        if (controls &&& 3) = 3 then
            kWr8 p 0<bytes> 0
            cur d false entity 1 c 1<bytes> |> ignore
        if d.Online && (controls &&& 12) = 12 then
            kWr16 p 0<bytes> 0
            cur d false entity 2 c 2<bytes> |> ignore
        c <- c + 1

let private parseConfig (d: UacState) (p: KPtr) (len: int<bytes>) (speed: int) =
    let mutable pos = 0<bytes>
    let mutable iface = -1
    let mutable alt = 0
    let mutable sub = 0
    let mutable terminal = 0
    let mutable channels = 0
    let mutable pcm = false
    let mutable sample = 0<bytes>
    let mutable withinFunction = false
    let mutable hasAssociation = false
    let mutable endIface = 256
    let mutable valid = true
    while pos + 2<bytes> <= len && valid && d.Online do
        let a = kAdd p pos
        let n = kRd8 a 0<bytes> * 1<bytes>
        let kind = kRd8 a 1<bytes>
        if n < 2<bytes> || n > len - pos then valid <- false
        elif kind = 11 && n >= 8<bytes> && kRd8 a 2<bytes> = d.ControlIf then
            hasAssociation <- true
            endIface <- d.ControlIf + kRd8 a 3<bytes>
        elif kind = 4 && n >= 9<bytes> then
            iface <- kRd8 a 2<bytes>
            alt <- kRd8 a 3<bytes>
            sub <- if kRd8 a 5<bytes> = 1 && kRd8 a 7<bytes> = 0x20 then kRd8 a 6<bytes> else 0
            if sub = 1 then withinFunction <- iface = d.ControlIf
            elif hasAssociation then withinFunction <- iface > d.ControlIf && iface < endIface
            terminal <- 0
            channels <- 0
            pcm <- false
            sample <- 0<bytes>
        elif kind = 0x24 && n >= 3<bytes> && withinFunction then
            let k = kRd8 a 2<bytes>
            if sub = 1 && iface = d.ControlIf then
                if k = 2 && n >= 17<bytes> then parseTerminal d a true
                elif k = 3 && n >= 12<bytes> then parseTerminal d a false
                elif k = 6 && n >= 10<bytes> then featureDefaults d a n
                elif k = 10 && n >= 8<bytes> then d.ClockControl.[kRd8 a 3<bytes>] <- kRd8 a 5<bytes>
            elif sub = 2 && alt > 0 then
                if k = 1 && n >= 16<bytes> then
                    terminal <- kRd8 a 3<bytes>
                    channels <- kRd8 a 10<bytes>
                    pcm <- kRd8 a 5<bytes> = 1 && (kRd32 a 6<bytes> &&& 1) <> 0
                elif k = 2 && n >= 6<bytes> then
                    let slot = kRd8 a 4<bytes>
                    let bits = kRd8 a 5<bytes>
                    sample <-
                        if kRd8 a 3<bytes> = 1 && (slot = 2 || slot = 3) && bits = slot * 8 then slot * 1<bytes>
                        else 0<bytes>
        elif kind = 5 && n >= 7<bytes> && withinFunction then
            let ep = kRd8 a 2<bytes>
            let attr = kRd8 a 3<bytes>
            let packet = kRd16 a 4<bytes> * 1<bytes>
            let interval = kRd8 a 6<bytes>
            let s = ep >>> 7
            let epNum = ep &&& 15
            if sub = 1 && iface = d.ControlIf && alt = 0 && (attr &&& 3) = 3 && s = 1 && epNum > 0 && packet >= 6<bytes> then
                d.IrqDci <- epNum * 2 + 1
            elif sub = 2 && pcm && sample > 0<bytes> && terminal > 0 && (attr &&& 0x33) = 1 && epNum > 0
                 && ((speed = 1 && interval = 1) || (speed = 3 && interval = 4))
                 && ((s = 0 && channels = 2 && ((attr &&& 12) = 8 || (attr &&& 12) = 12)) || (s = 1 && (channels = 1 || channels = 2)))
                 && (d.StreamAlt.[s] = 0 || sample < d.StreamSample.[s])
                 && packet >= packetFrames * channels * sample
                 && packet <= (if s = 1 then maxPacket elif speed = 1 then 1023<bytes> else 1024<bytes>) then
                d.StreamIf.[s] <- iface
                d.StreamAlt.[s] <- alt
                d.StreamDci.[s] <- epNum * 2 + s
                d.StreamTerminal.[s] <- terminal
                d.StreamChannels.[s] <- channels
                d.StreamSample.[s] <- sample
                // An adaptive OUT packet only needs one ms at our actual
                // rate, not wMaxPacketSize at the device's highest rate.
                d.StreamPacket.[s] <- if s = 0 then packetFrames * channels * sample else packet
        pos <- pos + n
    valid && pos = len

// As in Linux sound/usb/clock.c, don't disturb an already-running shared
// clock. Read back a rate change and honor the optional validity control.
let private clockValid (d: UacState) clock =
    if d.ClockControl.[clock] &&& 4 = 0 then true
    else cur d true clock 2 0 1<bytes> = 0 && kRd8 (ownedPtr d.Io) 0<bytes> = 1

let private clockReady (d: UacState) (clock: int) =
    let controls = d.ClockControl.[clock] &&& 3
    if clock = 0 || (controls &&& 1) = 0 then false
    else
        let a = ownedPtr d.Io
        let current () = cur d true clock 1 0 4<bytes> = 0 && kRd32 a 0<bytes> = int sampleRate
        let rateOk =
            if current () then true
            elif controls <> 3 || not d.Online then false
            else
                kWr32 a 0<bytes> (int sampleRate)
                cur d false clock 1 0 4<bytes> = 0 && current ()
        rateOk && clockValid d clock

let private readConnector (d: UacState) (entity: int) =
    let a = ownedPtr d.Io
    kWr8 a 0<bytes> 0
    if cur d true entity 2 0 6<bytes> = 0 then
        let plugged = if kRd8 a 0<bytes> > 0 then 1 else 0
        if d.Connector.[entity] = 1 then d.Headphone <- plugged else d.Microphone <- plugged
        true
    else false

// Four batches of eight 1 ms packets per endpoint. Each batch reuses its
// data/result buffers; only an idle batch may be submitted again.

let private allocTransfers (d: UacState) (s: int) =
    let mutable ok = true
    let mutable i = s * depth
    while i < (s + 1) * depth && ok do
        if Option.isNone d.TransferData.[i] then d.TransferData.[i] <- allocOwned (packets * maxPacket)
        if Option.isNone d.TransferResult.[i] then d.TransferResult.[i] <- allocOwned (packets * 8<bytes>)
        if d.TransferMsg.[i] = 0<msgh> then d.TransferMsg.[i] <- newMsg ()
        ok <- Option.isSome d.TransferData.[i] && Option.isSome d.TransferResult.[i] && d.TransferMsg.[i] <> 0<msgh>
        i <- i + 1
    ok

// Zero manual bufRelease: clearing OwnedBuf slots lets heap cleaners free off-heap pages.
let private freeTransfers (d: UacState) (s: int) =
    let mutable i = s * depth
    while i < (s + 1) * depth do
        if d.TransferMsg.[i] <> 0<msgh> then dropMsg d.TransferMsg.[i]
        d.TransferData.[i] <- None
        d.TransferResult.[i] <- None
        d.TransferMsg.[i] <- 0<msgh>
        i <- i + 1
    OwnedBuf.markBoundary ()

let private finishCapture (d: UacState) =
    if d.CaptureBuffer <> 0<bufh> then
        pcmReturn d.Capture d.CaptureBuffer d.CaptureOffset
        d.CaptureBuffer <- 0<bufh>
        d.CaptureOffset <- 0<bytes>

// Expand signed S16_LE samples to S24_3LE in place (moving backwards inside the
// same USB grant). Replicates the top 7 magnitude bits into the LSB (0x7FFF -> 0x7FFF7F,
// 0 -> 0x000000, -32768 -> 0x800000) so S16 -> S24_3LE -> S16 round-trips all 65,536
// values with 0 LSB error under round-to-nearest capture.
let uacExpand24 (data: KPtr) frames =
    let mutable i = frames * 2
    while i > 0 do
        i <- i - 1
        let raw = kRd16 data (i * 2<bytes>)
        let s = (raw ^^^ 0x8000) - 0x8000
        let lsb = if s >= 0 then (s >>> 8) &&& 0x7F else 0
        kWr8 data (i * 3<bytes>) lsb
        kWr16 data (i * 3<bytes> + 1<bytes>) raw

// Inbound S24_3LE -> S16_LE applies round-to-nearest (+0x80) with signed 16-bit
// saturation instead of truncating the LSB, eliminating -0.5 LSB DC bias.
let private uacRound24To16 (src: KPtr) (baseOfs: int<bytes>) : int =
    let b0 = kRd8 src baseOfs
    let hiRaw = kRd16 src (baseOfs + 1<bytes>)
    let hi = (hiRaw ^^^ 0x8000) - 0x8000
    let s24 = (hi <<< 8) ||| b0
    let rounded = (s24 + 128) >>> 8
    let clamped = if rounded > 32767 then 32767 elif rounded < -32768 then -32768 else rounded
    clamped &&& 0xFFFF

let uacCaptureFrames (dst: KPtr) (src: KPtr) channels (sample: int<bytes>) count =
    let width = channels * sample
    if width = uacFrame then kCopy dst src (count * uacFrame)
    elif sample = 3<bytes> then
        let mutable i = 0
        while i < count do
            let baseOfs = i * width
            let left = uacRound24To16 src baseOfs
            let right = if channels = 1 then left else uacRound24To16 src (baseOfs + 3<bytes>)
            kWr32 dst (i * uacFrame) (left ||| (right <<< 16))
            i <- i + 1
    else
        let mutable i = 0
        while i < count do
            let ofs = i * width + sample - 2<bytes>
            let left = kRd16 src ofs
            let right = if channels = 1 then left else kRd16 src (ofs + sample)
            kWr32 dst (i * uacFrame) (left ||| (right <<< 16))
            i <- i + 1

let private playPacket (d: UacState) (dst: KPtr) =
    let frames = pcmRender dst packetFrames d.Play d.Mix
    let width = 2 * d.StreamSample.[0]
    if width = 6<bytes> then uacExpand24 dst frames
    let n = frames * width
    if frames < packetFrames && d.StreamState.[0] = 1 then
        kZero (kAdd dst n) ((packetFrames - frames) * width)
        d.Underruns.[0] <- d.Underruns.[0] + packetFrames - frames
        packetFrames * width
    else n

let private capturePacket (d: UacState) (src: KPtr) (len: int<bytes>) =
    let width = d.StreamChannels.[1] * d.StreamSample.[1]
    let count = int (len / width)
    let mutable doneFrames = 0
    while doneFrames < count do
        if d.CaptureBuffer = 0<bufh> then d.CaptureBuffer <- pcmTake d.Capture uacPeriod false
        let b = d.CaptureBuffer
        if b = 0<bufh> then
            d.Overruns.[1] <- d.Overruns.[1] + count - doneFrames
            doneFrames <- count
        else
            let off = d.CaptureOffset
            let take = min (count - doneFrames) (int ((uacPeriod - off) / uacFrame))
            let dst = kAdd (bufAddrK b) off
            uacCaptureFrames dst (kAdd src (doneFrames * width)) d.StreamChannels.[1] d.StreamSample.[1] take
            doneFrames <- doneFrames + take
            d.CaptureOffset <- off + take * uacFrame
            if d.CaptureOffset = uacPeriod then finishCapture d

// Render before the shared presentation deadline. Mixing 32 ms of audio
// after wakeup would delay both the first USB post and other runnable sinks.
let private prepare (d: UacState) (s: int) (i: int) =
    let mutable count = packets
    let data = ownedHandle d.TransferData.[i]
    let results = ownedHandle d.TransferResult.[i]
    let stride = d.StreamPacket.[s]
    if s = 0 then
        let dst = bufAddrK data
        let r = bufAddrK results
        count <- 0
        let mutable more = true
        while count < packets && more do
            let n = playPacket d (kAdd dst (count * stride))
            if n = 0<bytes> then more <- false
            else
                kWr64 r (count * 8<bytes>) (int64 n)
                count <- count + 1
    d.TransferCount.[i] <- count
    if count <> 0 then
        let op = if s = 0 then isoOutOp else isoInOp
        makeRequest d d.TransferMsg.[i] op d.StreamDci.[s] (int64 count) stride data results d.Replies

let private submit (d: UacState) (s: int) (i: int) =
    if d.TransferCount.[i] = 0 then 0
    else
        if post d d.TransferMsg.[i] d.TransferData.[i] d.TransferResult.[i] then
            d.TransferActive.[i] <- true
            d.Pending.[s] <- d.Pending.[s] + 1
            0
        else -11

let private ack (d: UacState) (cmd: int) (status: int) =
    pcmAck d.Wiring.Audio.Ack (if status = 0 then cmd else status)

let private flushClient (d: UacState) (s: int) =
    if s = 0 then
        pcmResetPlayback d.Play
        pcmResetPlayback d.Mix
    else
        finishCapture d
        pcmCancel d.Capture

let private finishStream (d: UacState) (s: int) =
    let state = d.StreamState.[s]
    d.StreamState.[s] <- 0
    let altStatus = setIf d d.StreamIf.[s] 0
    let status = if d.StreamError.[s] <> 0 then d.StreamError.[s] else altStatus
    d.StreamError.[s] <- 0
    flushClient d s
    freeTransfers d s
    if state = 2 then ack d (uacDrainCmd ||| s) status
    elif state = 3 then ack d (uacStopCmd ||| s) status

let private failStream (d: UacState) (s: int) (status: int) =
    if status <> 0 && d.StreamError.[s] = 0 then d.StreamError.[s] <- status

let private startStream (d: UacState) (s: int) (epoch: Deadline option) =
    if not d.Online || not d.StreamReady.[s] then -19
    elif d.StreamState.[s] <> 0
         || (if s = 0 then d.Play.Queue.Cancel || d.Mix.Queue.Cancel else d.Capture.Cancel) then -16
    elif not (clockValid d d.TerminalClock.[d.StreamTerminal.[s]]) then -5
    elif not (allocTransfers d s) then
        freeTransfers d s
        -12
    else
        let st = setIf d d.StreamIf.[s] d.StreamAlt.[s]
        if st <> 0 then
            freeTransfers d s
            st
        else
            d.Frames.[s] <- 0
            d.Underruns.[s] <- 0
            d.Overruns.[s] <- 0
            d.StreamState.[s] <- 1
            for slot = s * depth to (s + 1) * depth - 1 do
                prepare d s slot
            let due = pcmAwaitEpoch epoch
            let mutable i = s * depth
            let mutable armed = 0L<us>
            let mutable status =
                if endpointSendRoom d.Wiring.Audio.Ack < 0 then -125
                elif not due then -110
                else 0
            while i < (s + 1) * depth && status = 0 do
                status <- submit d s i
                if i = s * depth && Option.isSome epoch then armed <- nowUs ()
                i <- i + 1
            if status = 0 && Option.isSome epoch then
                putS "[UAC] clock-start us="
                putd (int armed)
                nl ()
            if status <> 0 then
                d.Errors <- d.Errors + 1
                failStream d s status
                if d.Pending.[s] = 0 then finishStream d s
            status

let private stopStream (d: UacState) (s: int) =
    if d.StreamState.[s] = 2 then ack d (uacDrainCmd ||| s) -125
    d.StreamState.[s] <- 3
    if d.Pending.[s] = 0 then finishStream d s
    else
        let status = call d stopOp d.StreamDci.[s] 0L 0<bytes> None
        if status <> 0 then
            failStream d s status
            d.Errors <- d.Errors + 1

let private statusReply (d: UacState) (s: int) =
    match OwnedBuf.allocZeroed (32 * 8<bytes>) with
    | Error _ -> ()
    | Ok b ->
        let a = OwnedBuf.ptr b
        let field (i: int) (v: int) = kWr64 a (i * 8<bytes>) (int64 v)
        field uacOutField (if d.Online && d.StreamReady.[0] then 1 else 0)
        field uacInField (if d.Online && d.StreamReady.[1] then 1 else 0)
        field uacHeadphoneField d.Headphone
        field uacMicField d.Microphone
        field uacJackEventsField d.JackEvents
        field uacRateField (if d.Online && (d.StreamReady.[0] || d.StreamReady.[1]) then int sampleRate else 0)
        field uacFramesField d.Frames.[s]
        field uacUnderrunsField d.Underruns.[s]
        field uacOverrunsField d.Overruns.[s]
        field uacErrorsField d.Errors
        field uacBitsField (if d.Online && d.StreamReady.[s] then 8 * int d.StreamSample.[s] else 0)
        let serial = endpointReceiverForSend d.Wiring.Audio.Status
        if serial > 0 && endpointSendRoom d.Wiring.Audio.Status > 0 then
            match OwnedBuf.transfer serial b with
            | Ok h -> endpointTrySendTo d.Wiring.Audio.Status serial h |> ignore
            | Error _ -> ()
        else OwnedBuf.markBoundary ()

let private command (d: UacState) (c: int) =
    let s = c &&& 0xFF
    let op = c &&& 0xF00
    if c >= pcmTimedStart then
        if d.StreamState.[1] <> 0 then ack d uacStartCmd -16
        else
            match pcmStartDeadline c with
            | Some time -> ack d uacStartCmd (startStream d 0 (Some time))
            | None -> ack d uacStartCmd -22
    elif op = pcmMixRateCmd || op = pcmPlayRateCmd then
        let rate = pcmRateOfCode s
        if rate = 0<hz> then ack d c -22
        elif d.StreamState.[0] <> 0 then ack d c -16
        else
            let lane = if op = pcmMixRateCmd then d.Mix else d.Play
            lane.Rate <- rate
            ack d c 0
    elif s > 1 then ack d c -22
    elif op = uacStartCmd then ack d c (startStream d s None)
    elif op = uacStatusCmd then statusReply d s
    elif op = uacDrainCmd && s = 0 then
        if d.StreamState.[s] = 1 then d.StreamState.[s] <- 2
        else ack d c (if d.StreamState.[s] = 0 then 0 else -16)
    elif op = uacStopCmd then
        if d.StreamState.[s] <> 0 && d.StreamState.[s] <> 3 then stopStream d s
        elif d.StreamState.[s] = 0 then
            flushClient d s
            ack d c 0
        else ack d c -16
    else ack d c -22

let private freeJack (d: UacState) () =
    if d.IrqMsg <> 0<msgh> then dropMsg d.IrqMsg
    d.IrqBuf <- None
    d.IrqMsg <- 0<msgh>
    OwnedBuf.markBoundary ()

let private armJack (d: UacState) () =
    if d.Online && d.IrqDci <> 0 then
        if Option.isNone d.IrqBuf then d.IrqBuf <- allocOwned 6<bytes>
        if d.IrqMsg = 0<msgh> then d.IrqMsg <- newMsg ()
        if d.IrqMsg <> 0<msgh> && Option.isSome d.IrqBuf then
            makeRequest d d.IrqMsg intrOp d.IrqDci 6L 0<bytes> (ownedHandle d.IrqBuf) 0<bufh> d.Replies
            d.IrqActive <- post d d.IrqMsg d.IrqBuf None
        if not d.IrqActive then
            d.Errors <- d.Errors + 1
            freeJack d ()

let private jackDone (d: UacState) (m: MsgH) (status: int) =
    d.IrqActive <- false
    if status = 0 && d.Online then
        if wireInt m 24<bytes> = 6 then
            let a = ownedPtr d.IrqBuf
            let entity = kRd8 a 5<bytes>
            if kRd8 a 1<bytes> = 1 && kRd8 a 3<bytes> = 2 && kRd8 a 4<bytes> = d.ControlIf && d.Connector.[entity] <> 0 then
                let oldHp = d.Headphone
                let oldMic = d.Microphone
                if readConnector d entity then
                    d.JackEvents <- d.JackEvents + 1
                    if d.Headphone <> oldHp || d.Microphone <> oldMic then
                        endpointTrySend d.Wiring.Audio.Events (uacJackEvent ||| d.Headphone ||| (d.Microphone <<< 1)) |> ignore
        if d.Online then armJack d () else freeJack d ()
    else
        if status = -19 then d.Online <- false
        elif status <> 0 && status <> -125 then d.Errors <- d.Errors + 1
        freeJack d ()

let private transferDone (d: UacState) (i: int) (status: int) =
    let s = i / depth
    d.TransferActive.[i] <- false
    d.Pending.[s] <- d.Pending.[s] - 1
    if status = 0 then
        let r = ownedPtr d.TransferResult.[i]
        let data = ownedPtr d.TransferData.[i]
        let width = d.StreamChannels.[s] * d.StreamSample.[s]
        let stride = d.StreamPacket.[s]
        let mutable td = 0
        while td < d.TransferCount.[i] do
            let v = kRd64 r (td * 8<bytes>)
            let cc = int ((v >>> 32) &&& 255L)
            let len = int (v &&& 0xFFFFFFL) * 1<bytes>
            if (cc = 1 || cc = 13) && len <= stride && len % width = 0<bytes> then
                d.Frames.[s] <- d.Frames.[s] + int (len / width)
                if s = 1 && d.Online && d.StreamState.[s] <> 3 then capturePacket d (kAdd data (td * stride)) len
            else d.Errors <- d.Errors + 1
            td <- td + 1
    elif status <> -125 && status <> -19 then d.Errors <- d.Errors + 1
    if status = -19 then d.Online <- false
    if status <> -125 || d.StreamState.[s] <> 3 then failStream d s status
    let again = d.StreamState.[s] = 1 || (s = 0 && d.StreamState.[s] = 2)
    if again && d.Online && d.StreamError.[s] = 0 then
        prepare d s i
        let next = submit d s i
        if next <> 0 then
            d.Errors <- d.Errors + 1
            failStream d s next
    if d.Pending.[s] = 0 && d.StreamState.[s] <> 0 then finishStream d s

let private complete (d: UacState) (m: MsgH) =
    let status = wireInt m 48<bytes>
    if m = d.SyncPending then
        d.SyncPending <- 0<msgh>
        dropMsg m
    elif d.IrqActive && m = d.IrqMsg then jackDone d m status
    else
        let mutable i = 0
        while i < 2 * depth && (not d.TransferActive.[i] || d.TransferMsg.[i] <> m) do i <- i + 1
        if i < 2 * depth then transferDone d i status
        else dropMsg m

let private detach (d: UacState) () =
    d.Online <- false
    d.Slot <- 0
    d.Request <- 0<ringh>
    if not d.IrqActive then freeJack d ()
    if Option.isSome d.Io then
        d.Io <- None
        OwnedBuf.markBoundary ()
    let mutable s = 0
    while s < 2 do
        if d.StreamState.[s] <> 0 then
            failStream d s -19
            if d.Pending.[s] = 0 then finishStream d s else flushClient d s
        else flushClient d s
        s <- s + 1
    putS "[UAC] device gone\n"

let private closeReplies (d: UacState) =
    if d.Slot = 0 && d.Replies <> 0<ringh> && not d.IrqActive
       && d.Pending.[0] = 0 && d.Pending.[1] = 0 && d.SyncPending = 0<msgh> then
        ringFree (int d.Replies)
        ringFree (int d.SyncReplies)
        d.Replies <- 0<ringh>
        d.SyncReplies <- 0<ringh>
        d.Host <- 0L<procidentity>

let private bindReplies (d: UacState) (request: int) =
    let host = ringBoundReaderIdentity request
    let me = currentProcIdentity ()
    if host = 0L<procidentity> || ringBoundWriterIdentity request <> me
       || int (int64 host >>> 32) <> endpointSenderForRecv d.Wiring.Notices then false
    else
        let replies = ringCreateBoundMessages 32 host me
        let control = ringCreateBoundMessages 4 host me
        if replies = 0 || control = 0 then
            if replies <> 0 then ringFree replies
            if control <> 0 then ringFree control
            false
        else
            d.Request <- request * 1<ringh>
            d.Host <- host
            d.Replies <- replies * 1<ringh>
            d.SyncReplies <- control * 1<ringh>
            true

let private attach (d: UacState) (notice: UsbClassNotice) =
    let cfg = notice.Buffer
    if cfg <> 0<bufh> then
        if d.Slot = 0 && d.Replies = 0<ringh> then
            let length = notice.Length
            let p = bufAtK cfg 0 length
            if p <> kptrNull && length >= 9 && kRd8 p 0<bytes> = 9
               && kRd8 p 1<bytes> = 2 && kRd16 p 2<bytes> = length
               && bindReplies d notice.Request then
                d.Slot <- notice.Unit >>> 8
                d.ControlIf <- notice.Interface
                d.Io <- allocOwned 6<bytes>
                d.Online <- Option.isSome d.Io
                d.IrqDci <- 0
                d.Headphone <- 1
                d.Microphone <- 1
                d.JackEvents <- 0
                d.Errors <- 0
                let mutable t = 0
                while t < 256 do
                    d.TerminalType.[t] <- 0
                    d.TerminalClock.[t] <- 0
                    d.Connector.[t] <- 0
                    d.ClockControl.[t] <- 0
                    t <- t + 1
                let mutable s = 0
                while s < 2 do
                    d.StreamAlt.[s] <- 0
                    d.StreamReady.[s] <- false
                    d.Frames.[s] <- 0
                    d.Overruns.[s] <- 0
                    d.Underruns.[s] <- 0
                    s <- s + 1
                if d.Online && parseConfig d p (length * 1<bytes>) notice.Speed then
                    let outTerminal = d.StreamTerminal.[0]
                    let inTerminal = d.StreamTerminal.[1]
                    let outClock = d.TerminalClock.[outTerminal]
                    let inClock = d.TerminalClock.[inTerminal]
                    d.StreamReady.[0] <- d.StreamAlt.[0] <> 0 && d.TerminalType.[outTerminal] = 0x0101 && clockReady d outClock
                    d.StreamReady.[1] <- d.StreamAlt.[1] <> 0 && d.TerminalType.[inTerminal] = 0x0101 && (if d.StreamReady.[0] && outClock = inClock then true else clockReady d inClock)
                    t <- 1
                    while t < 256 && d.Online do
                        if d.Connector.[t] <> 0 then readConnector d t |> ignore
                        t <- t + 1
                    if d.Online then
                        putS "[UAC] ready out="
                        putd (if d.StreamReady.[0] then 1 else 0)
                        putS " in="
                        putd (if d.StreamReady.[1] then 1 else 0)
                        nl ()
                        armJack d ()
                        endpointTrySend d.Wiring.Audio.Events uacReadyEvent |> ignore
                else d.Online <- false
        OwnedBuf.markBoundary ()

// A stopping stream or a draining playback stream owes an asynchronous
// acknowledgement. Reserve those slots even if other commands arrive first.
let private ackSlots (d: UacState) =
    let play = if d.StreamState.[0] >= 2 then 1 else 0
    let capture = if d.StreamState.[1] = 3 then 1 else 0
    1 + play + capture

let private driver (wiring: UacWiring) =
    bufCapStrict ()
    let d = uacState wiring
    let notice = endpointRecvEvent wiring.Notices
    let control = EndpointReadable wiring.Audio.Control
    let mutable usb = notice
    let mutable wake = EndpointReadable wiring.Notices
    let mutable normal = Choose(wake, control)
    let mutable classConnected = true
    let mutable replies = 0<ringh>
    let mutable queuedAttach: UsbClassNotice option = None
    let mutable connected = true
    while true do
        // Keep client words separate from transport message references.
        let c = if connected then pcmTryCommand wiring.Audio (ackSlots d) 1 else NOT_READY
        if c = -2 then
            connected <- false
            let mutable s = 0
            while s < 2 do
                if d.StreamState.[s] = 0 then flushClient d s
                elif d.StreamState.[s] <> 3 then stopStream d s
                s <- s + 1
        elif (c >= 0 && c < 0x1000) || c >= pcmTimedStart then command d c
        if replies <> d.Replies then
            replies <- d.Replies
            let baseEvent = if classConnected then notice else Never
            usb <-
                if replies = 0<ringh> then baseEvent
                else Choose(Recv (int replies), Choose(Recv (int d.SyncReplies), baseEvent))
            let baseWake = if classConnected then EndpointReadable wiring.Notices else Never
            wake <-
                if replies = 0<ringh> then baseWake
                else Choose(RingReadable (int replies), Choose(RingReadable (int d.SyncReplies), baseWake))
            normal <- Choose(wake, control)
        // Service at most one command and one completion per turn. Readiness
        // events never consume or alias a USB message with a client word.
        let r = trySync usb
        if r >= 0 then
            match usbClassNotice wiring.Notices r with
            | Some n when n.Kind = 1 ->
                if d.Slot = 0 && d.Replies <> 0<ringh> && Option.isNone queuedAttach then queuedAttach <- Some n
                else attach d n
            | Some n when n.Kind = 2 ->
                if (n.Unit >>> 8) = d.Slot && n.Request = int d.Request then detach d ()
                else
                    match queuedAttach with
                    | Some q when q.Unit = n.Unit && q.Request = n.Request ->
                        queuedAttach <- None
                        OwnedBuf.markBoundary ()
                    | _ -> ()
            | _ -> ()
        elif r < -2 then
            let reply = usbClassDecode r
            if reply > 0 then complete d (reply * 1<msgh>)
        elif r = -2 then
            if classConnected && endpointSenderForRecv wiring.Notices = 0 then
                classConnected <- false
                replies <- -1<ringh>
                match queuedAttach with
                | Some _ ->
                    queuedAttach <- None
                    OwnedBuf.markBoundary ()
                | None -> ()
                if d.Slot <> 0 then detach d ()
            elif d.Host <> 0L<procidentity> then
                // Reply rings are owned here. Their producer can be gone
                // before the scheduler has left its stack and retired it.
                waitRetired d.Host deadlineNever |> ignore
            if d.Host <> 0L<procidentity> && rtProcRetired d.Host then
                // No xHCI worker can copy into these buffers after retirement.
                // Its scoped request capsules were retired with it.
                if d.Slot <> 0 then detach d ()
                if d.IrqActive then
                    d.IrqMsg <- 0<msgh>
                    d.IrqActive <- false
                    freeJack d ()
                d.SyncPending <- 0<msgh>
                let mutable i = 0
                while i < 2 * depth do
                    if d.TransferActive.[i] then
                        d.TransferMsg.[i] <- 0<msgh>
                        d.TransferActive.[i] <- false
                    i <- i + 1
                let mutable s = 0
                while s < 2 do
                    d.Pending.[s] <- 0
                    if d.StreamState.[s] <> 0 then finishStream d s
                    s <- s + 1
        closeReplies d
        if d.Replies = 0<ringh> then
            match queuedAttach with
            | Some q ->
                queuedAttach <- None
                attach d q
            | None -> ()
        pcmServiceQueue d.Play.Queue
        pcmServiceQueue d.Mix.Queue
        pcmServiceQueue d.Capture
        if c = NOT_READY && r = NOT_READY && replies = d.Replies then
            let events =
                if connected then pcmControlWait wiring.Audio normal wake (ackSlots d) 1
                else wake
            syncUntil (pcmWait d.Play.Queue d.Mix.Queue d.Capture events) deadlineNever |> ignore
        else procCheckpoint () |> ignore

// The composer delegates the duplex PCM service and the one class notice
// reader. Tiny 128 KiB Cheney heap + 24 KiB stack (instead of 1 MiB + 1 MiB).
let uacHeapBytes : int64<bytes> = 131072L<bytes>
let uacStackBytes : int64<bytes> = 24576L<bytes>

let uacBoot audio notices =
    let wire who =
        let rx = endpointMoveRecv notices who false
        let server = audioServerMove audio who
        if rx = 0L<recvendpoint> || not (audioServerWired server) then None
        else Some { Notices = rx; Audio = server }
    let proc = spawnWithEndpointWiring "usb-audio" 0 (heapSize uacHeapBytes) uacStackBytes wire driver
    if procIdentityPid proc = 0<pid> then failwith "uac: spawning driver"
