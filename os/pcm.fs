[<AutoOpen>]
module Pcm

// Stereo S16_LE periods. The hardware clock advances in 48 kHz frames; each
// playback connection has its own source clock and interpolation history.
let pcmFrameSize = 4<bytes>
let pcmPeriodFrames = 1024
let pcmNativeRate = 48000<hz>
let pcmPeriodSize = pcmPeriodFrames * pcmFrameSize

[<Struct>]
type PcmServerPipe = { Fill: RecvEndpoint; Done: SendEndpoint }

[<Struct>]
type PcmClientPipe = { Submit: SendEndpoint; Complete: RecvEndpoint }

[<Struct>]
type AudioServer =
    { Control: RecvEndpoint
      Ack: SendEndpoint
      Status: SendEndpoint
      Events: SendEndpoint
      Play: PcmServerPipe
      Mix: PcmServerPipe
      Capture: PcmServerPipe }

[<Struct>]
type AudioClient =
    { Control: SendEndpoint
      Ack: RecvEndpoint
      Status: RecvEndpoint
      Events: RecvEndpoint
      Play: PcmClientPipe
      Mix: PcmClientPipe
      Capture: PcmClientPipe }

let private audioQueueSlots = 16
let private audioChannel () =
    let struct (_, tx, rx) = endpointCreate audioQueueSlots
    if tx = 0L<sendendpoint> then failwith "audio: allocating connection"
    struct (tx, rx)

let private audioPipe () =
    let struct (fillTx, fillRx) = audioChannel ()
    let struct (doneTx, doneRx) = audioChannel ()
    struct ({ Fill = fillRx; Done = doneTx }, { Submit = fillTx; Complete = doneRx })

// Composition-time only. The producer's pipe can be delegated separately;
// a PCM producer cannot issue device commands or consume another input.
let audioConnectionCreate () =
    let struct (ctlTx, ctlRx) = audioChannel ()
    let struct (ackTx, ackRx) = audioChannel ()
    let struct (statusTx, statusRx) = audioChannel ()
    let struct (eventsTx, eventsRx) = audioChannel ()
    let struct (play, playClient) = audioPipe ()
    let struct (mix, mixClient) = audioPipe ()
    let struct (cap, capClient) = audioPipe ()
    let server: AudioServer =
        { Control = ctlRx; Ack = ackTx; Status = statusTx; Events = eventsTx
          Play = play; Mix = mix; Capture = cap }
    let client: AudioClient =
        { Control = ctlTx; Ack = ackRx; Status = statusRx; Events = eventsRx
          Play = playClient; Mix = mixClient; Capture = capClient }
    struct (server, client)

let audioServerMove (server: AudioServer) (who: ProcIdentity) : AudioServer =
    let tx t = endpointMoveSend t who false
    let rx r = endpointMoveRecv r who false
    let move (q: PcmServerPipe) = { Fill = rx q.Fill; Done = tx q.Done }
    { Control = rx server.Control; Ack = tx server.Ack
      Status = tx server.Status; Events = tx server.Events
      Play = move server.Play; Mix = move server.Mix; Capture = move server.Capture }

let audioServerWired (s: AudioServer) =
    let pipe (p: PcmServerPipe) = p.Fill <> 0L<recvendpoint> && p.Done <> 0L<sendendpoint>
    s.Control <> 0L<recvendpoint> && s.Ack <> 0L<sendendpoint>
    && s.Status <> 0L<sendendpoint> && s.Events <> 0L<sendendpoint>
    && pipe s.Play && pipe s.Mix && pipe s.Capture

let pcmClientMove (q: PcmClientPipe) (who: ProcIdentity) =
    { Submit = endpointMoveSend q.Submit who false; Complete = endpointMoveRecv q.Complete who false }

let audioClientMove (client: AudioClient) (who: ProcIdentity) : AudioClient =
    { Control = endpointMoveSend client.Control who false
      Ack = endpointMoveRecv client.Ack who false
      Status = endpointMoveRecv client.Status who false
      Events = endpointMoveRecv client.Events who false
      Play = pcmClientMove client.Play who; Mix = pcmClientMove client.Mix who
      Capture = pcmClientMove client.Capture who }

let audioClientWired (q: AudioClient) =
    let pipe (p: PcmClientPipe) = p.Submit <> 0L<sendendpoint> && p.Complete <> 0L<recvendpoint>
    q.Control <> 0L<sendendpoint> && q.Ack <> 0L<recvendpoint>
    && q.Status <> 0L<recvendpoint> && q.Events <> 0L<recvendpoint>
    && pipe q.Play && pipe q.Mix && pipe q.Capture

// Failure never consumes the caller's reference. Bind the buffer grant and
// publication to the same authenticated receiver, even when wiring moves.
let pcmSendBuf (tx: SendEndpoint) (h: int) =
    let serial = endpointReceiverForSend tx
    if serial <= 0 then -2
    elif bufShareTo h serial <> 1 then -2
    else
        let sent = endpointTrySendTo tx serial h
        if sent = 1 then bufRelease h else bufCancelGrant h serial
        sent

let pcmTakeBuf rx h =
    if h > 0 && bufTakeFrom h (endpointSenderForRecv rx) = 1 then h else 0

let pcmAck tx value = endpointTrySend tx (value + 32768) |> ignore

// Shared monotonic presentation epoch. Each output prepares its engine
// independently, then starts its hardware frame zero on this timebase.
// The compact timestamp wraps; at most 250 ms may be armed.
let pcmTimedStart = 0x40000000
let private pcmEpochMask = pcmTimedStart - 1

let pcmStartWord (epoch: int64<ms>) = pcmTimedStart ||| (int epoch &&& pcmEpochMask)

let pcmStartDeadline command =
    let now = nowUs ()
    let wholeMs = int64 now / 1000L
    let ahead = ((command &&& pcmEpochMask) - int wholeMs) &&& pcmEpochMask
    if ahead = 0 || ahead > 250 then None
    else Some (deadlineAtUs ((wholeMs + int64 ahead) * 1000L * 1L<us>))

let pcmAwaitEpoch epoch =
    match epoch with
    | None -> true
    | Some time ->
        syncUntil Never time |> ignore
        deadlineBeforeOrEqual (deadlineAtUs (nowUs () - 5000L<us>)) time

let pcmReportStart label =
    let armed = nowUs ()
    putS label
    putd (int armed)
    nl ()

// A returned buffer that hits backpressure is retained, never dropped or
// overwritten. The driver stops taking inputs until it can return this one.
type PcmQueue =
    { Pipe: PcmServerPipe
      mutable Returned: BufH
      mutable Cancel: bool }

let pcmQueue pipe = { Pipe = pipe; Returned = 0<bufh>; Cancel = false }

let private pcmTryReturn (q: PcmQueue) =
    if q.Returned <> 0<bufh> then
        let h = bufRaw q.Returned
        let sent = pcmSendBuf q.Pipe.Done h
        if sent <> 0 then
            if sent <> 1 then bufRelease h
            q.Returned <- 0<bufh>

let pcmReturn (q: PcmQueue) (h: BufH) (used: int<bytes>) =
    bufSetLen (bufRaw h) (int used)
    q.Returned <- h
    pcmTryReturn q

let private pcmPop (q: PcmQueue) =
    let rx = q.Pipe.Fill
    let mutable n = 0
    let mutable more = true
    let mutable taken = 0
    while n < audioQueueSlots && more && taken = 0 do
        let h = endpointTryRecv rx
        if h < 0 then more <- false
        else taken <- pcmTakeBuf rx h
        n <- n + 1
    struct (bufH taken, not more)

let pcmServiceQueue (q: PcmQueue) =
    if q.Returned <> 0<bufh> && endpointSendRoom q.Pipe.Done <> 0 then pcmTryReturn q
    let mutable n = 0
    while q.Cancel && q.Returned = 0<bufh> && n < audioQueueSlots do
        let struct (h, empty) = pcmPop q
        q.Cancel <- not empty
        if h <> 0<bufh> then pcmReturn q h 0<bytes>
        n <- n + 1

// Commands may produce both a cancelled drain and a stop acknowledgement.
// Wait for the missing capacity instead of waking on an unserviceable command.
// A deferred status (playback progress) also reserves one response slot.
let pcmTryCommand (server: AudioServer) ackSlots statusSlots =
    let ack = endpointSendRoom server.Ack
    let status = endpointSendRoom server.Status
    if ack < 0 || status < 0 then ENDPOINT_CLOSED
    elif ack >= ackSlots && status >= statusSlots then endpointTryRecv server.Control
    else NOT_READY

// Reuse the normal, combined event tree on the hot path. Only construct an
// alternate wait when a response queue is actually blocked.
let pcmControlWait (server: AudioServer) normal hardware ackSlots statusSlots =
    let ack = endpointSendRoom server.Ack
    let status = endpointSendRoom server.Status
    if ack < 0 || status < 0 then Always ENDPOINT_CLOSED
    elif ack < ackSlots then Choose(hardware, EndpointWritable(server.Ack, ackSlots))
    elif status < statusSlots then Choose(hardware, EndpointWritable(server.Status, statusSlots))
    else normal

// Fill is demand-driven by the hardware: a pre-filled stopped stream must
// not keep the owner awake. Cancellation may have exhausted a batch without
// blocking, in which case continue draining before sleeping.
let private pcmReturnWait (q: PcmQueue) other =
    if q.Returned <> 0<bufh> then Choose(EndpointWritable(q.Pipe.Done, 1), other)
    elif q.Cancel then Always 1
    else other

let pcmWait play mix capture other =
    pcmReturnWait play (pcmReturnWait mix (pcmReturnWait capture other))

let pcmCancel (q: PcmQueue) =
    q.Cancel <- true
    pcmServiceQueue q

let pcmTake (q: PcmQueue) (maxLength: int<bytes>) (output: bool) =
    pcmServiceQueue q
    if q.Cancel || q.Returned <> 0<bufh> then 0<bufh>
    else
        let struct (h, _) = pcmPop q
        if h = 0<bufh> then h
        else
            let len = bufLen (bufRaw h) * 1<bytes>
            let check = if output then len else maxLength
            if check <= 0<bytes> || check > maxLength || check % pcmFrameSize <> 0<bytes>
               || bufAtK h 0 (int check) = kptrNull then
                pcmReturn q h 0<bytes>
                0<bufh>
            else h

// Rates are selected by the stream controller while stopped. Consecutive
// buffers are a continuous source: client buffer boundaries and the USB
// packet/HDA DMA boundaries do not reset the rational phase accumulator.
let pcmMixRateCmd = 0x600
let pcmPlayRateCmd = 0x800
let pcmRateOfCode code =
    if code = 0 then 48000<hz>
    elif code = 1 then 24000<hz>
    elif code = 2 then 44100<hz>
    elif code = 3 then 32000<hz>
    else 0<hz>

type PcmPlayback =
    { Queue: PcmQueue
      mutable Rate: int<hz>
      mutable Phase: int<hz>
      mutable Buffer: BufH
      mutable Data: KPtr
      mutable Offset: int<bytes>
      mutable Size: int<bytes>
      mutable Previous: int
      mutable Current: int
      mutable Primed: bool
      mutable NeedSample: bool }

let pcmPlayback q =
    { Queue = q; Rate = pcmNativeRate; Phase = 0<hz>; Buffer = 0<bufh>; Data = kptrNull
      Offset = 0<bytes>; Size = 0<bytes>; Previous = 0; Current = 0
      Primed = false; NeedSample = true }

let pcmResetPlayback (p: PcmPlayback) =
    if p.Buffer <> 0<bufh> then
        pcmReturn p.Queue p.Buffer p.Offset
        p.Buffer <- 0<bufh>
    p.Data <- kptrNull
    p.Offset <- 0<bytes>
    p.Size <- 0<bytes>
    p.Phase <- 0<hz>
    p.Primed <- false
    p.NeedSample <- true
    pcmCancel p.Queue

let private pcmNext (p: PcmPlayback) =
    if p.Buffer = 0<bufh> then
        let h = pcmTake p.Queue pcmPeriodSize true
        if h <> 0<bufh> then
            p.Buffer <- h
            p.Data <- bufAddrK h
            p.Offset <- 0<bytes>
            p.Size <- bufLen (bufRaw h) * 1<bytes>
    if p.Buffer = 0<bufh> then false
    else
        let sample = kRd32 p.Data p.Offset
        p.Previous <- if p.Primed then p.Current else sample
        p.Current <- sample
        p.Primed <- true
        p.Offset <- p.Offset + pcmFrameSize
        if p.Offset = p.Size then
            pcmReturn p.Queue p.Buffer p.Size
            p.Buffer <- 0<bufh>
            p.Data <- kptrNull
        true

let private pcmSample (p: PcmPlayback) =
    let available = not p.NeedSample || pcmNext p
    if available then
        let phase = p.Phase + p.Rate
        p.NeedSample <- phase >= pcmNativeRate
        p.Phase <- if p.NeedSample then phase - pcmNativeRate else phase
    else
        // Discontinuity: no interpolation across an underrun or disconnect.
        p.Primed <- false
        p.Phase <- 0<hz>
    available

let private pcmSigned word = (word ^^^ 0x8000) - 0x8000

let private pcmChannel (p: PcmPlayback) phase shift =
    let curr = pcmSigned ((p.Current >>> shift) &&& 0xFFFF)
    if p.Rate = pcmNativeRate then curr
    else
        let prev = pcmSigned ((p.Previous >>> shift) &&& 0xFFFF)
        // Use i64: the full-scale difference times 48 kHz exceeds i32.
        prev + int (int64 (curr - prev) * int64 phase / int64 pcmNativeRate)

let private pcmClip x = max -32768 (min 32767 x)

// Return the number of consecutive hardware frames rendered. The consumer
// fills the suffix with silence while running, or stops queuing on drain.
let pcmRender dst (frames: int) (a: PcmPlayback) (b: PcmPlayback) =
    let mutable i = 0
    let mutable av = true
    let mutable bv = true
    while i < frames && (av || bv) do
        let ap = a.Phase
        let bp = b.Phase
        av <- av && pcmSample a
        bv <- bv && pcmSample b
        if av || bv then
            let word =
                if av && not bv && a.Rate = pcmNativeRate then a.Current
                elif bv && not av && b.Rate = pcmNativeRate then b.Current
                else
                    let al = if av then pcmChannel a ap 0 else 0
                    let ar = if av then pcmChannel a ap 16 else 0
                    let bl = if bv then pcmChannel b bp 0 else 0
                    let br = if bv then pcmChannel b bp 16 else 0
                    let left = pcmClip (al + bl) &&& 0xFFFF
                    let right = pcmClip (ar + br)
                    left ||| (right <<< 16)
            kWr32 dst (i * pcmFrameSize) word
            i <- i + 1
    i
