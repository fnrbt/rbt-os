[<AutoOpen>]
module HdaTest

// ============================================================================
// Audio test client: talks to HDA through its delegated PCM, command and
// event endpoints, from its own process. Prints "[HDA] ..." lines for the multi harness
// (models/gpu/multi/audio, OS mode); the codec model checks every played frame
// on its side and logs where it went.
//   duplex     two playback inputs mix into 94 periods of the pcmpat pattern
//              while 48 internal-mic periods are checked in the client
//   jack       "@@audio-jack headphone" (the host plugs a headphone over
//              QMP): the driver auto-mutes the speaker; play hp during GC churn
//   xrun       the client stalls 600 ms mid-stream: the driver must count
//              underruns, keep the DMA running and play silence
//   overrun    capture with no empty bufs for 400 ms: overruns counted
// Pattern (shared with models/gpu/multi/audio/pcmpat.c and the codec model):
//   frame n: L = n*3 + 0x1234, R = L ^ 0x5a5a (16 bit)
// ============================================================================

let atFramesPerBuf = pcmPeriodFrames

[<Struct>]
type AudioTestGate = { Signal: SendEndpoint; Wait: RecvEndpoint; Offer: bool }

let audioTestGateAbsent =
    { Signal = 0L<sendendpoint>; Wait = 0L<recvendpoint>; Offer = false }

let audioTestGateCreate () =
    let struct (_, hdaReady, uacReady) = endpointCreate 2
    let struct (_, uacEpoch, hdaEpoch) = endpointCreate 2
    if hdaReady = 0L<sendendpoint> || uacEpoch = 0L<sendendpoint> then failwith "audio: synchronization test wiring"
    struct ({ Signal = hdaReady; Wait = hdaEpoch; Offer = false },
            { Signal = uacEpoch; Wait = uacReady; Offer = true })

let audioTestClientRoot audio (gate: AudioTestGate) who =
    let client = audioClientMove audio who
    let sync =
        if gate.Signal = 0L<sendendpoint> then gate
        else
            { Signal = endpointMoveSend gate.Signal who false
              Wait = endpointMoveRecv gate.Wait who false
              Offer = gate.Offer }
    if not (audioClientWired client)
       || (gate.Signal <> 0L<sendendpoint> && (sync.Signal = 0L<sendendpoint> || sync.Wait = 0L<recvendpoint>)) then None
    else Some (client, sync)

type private HdaTestState =
    { Audio: AudioClient
      Gate: AudioTestGate
      mutable Failed: bool
      mutable Frames: int
      mutable Under: int
      mutable Delay: int
      mutable Ahead: int }

// Keep test timeouts on the scheduler's monotonic clock.
let atWait (evt: Event) (duration: int64<ms>) = syncUntil evt (deadlineInMs duration)
let atSleep (duration: int64<ms>) = atWait Never duration |> ignore

let private atFailMsg (t: HdaTestState) (m: string) =
    putS "[HDA] FAIL: "
    putS m
    nl ()
    t.Failed <- true

let atPatL (n: int) = (n * 3 + 0x1234) &&& 0xFFFF

// Pulses straddle client-buffer boundaries. Generate the output reference
// by evaluating source time at each absolute output frame (independent of
// the driver's incremental accumulator and hardware buffer boundaries).
[<Struct>]
type private TestRate = { N: int; D: int; Last: int }

let private signed word = (word ^^^ 0x8000) - 0x8000
let private refSample n ch = signed (atPatL n ^^^ ch)

let private source rate n ch =
    let slot = n &&& 31
    if n < 0 || n >= rate.Last - 2 || (slot <> 1 && slot <> 12 && slot <> 31) then 0
    else
        let first = (n * rate.D + rate.N - 1) / rate.N
        let last = ((n + 2) * rate.D + rate.N - 1) / rate.N
        let mutable floor = 32767
        let mutable ceiling = -32768
        for frame in first .. last - 1 do
            let sample = refSample frame ch
            floor <- min floor sample
            ceiling <- max ceiling sample
        if floor > -31000 then 1200
        elif ceiling < 31000 then -1200
        else 0

let private mixedSource rate i ch =
    let position = i * rate.N
    let n = position / rate.D
    let a = source rate (n - 1) ch
    let b = source rate n ch
    a + (b - a) * (position % rate.D) / rate.D

let private testPcmSend tx (h: int) =
    if h <= 0 then false
    elif pcmSendBuf tx h = 1 then true
    else
        bufRelease h
        false

let private testWaitBuf rx duration = pcmTakeBuf rx (atWait (endpointRecvEvent rx) duration)

let atPcmCmd (q: AudioClient) cmd timeout =
    if endpointTrySend q.Control cmd <> 1 then -11
    else
        let r = atWait (endpointRecvEvent q.Ack) timeout
        if r < 0 then r else r - 32768

let private testPcmCmd q cmd = atPcmCmd q cmd 5000L<ms> = cmd

let private foreignAudioClient (control, answer) =
    let denied = endpointTrySend control audCmdStop = ENDPOINT_CLOSED
    endpointTrySend answer (if denied then 1 else 0) |> ignore

let private atRejectForeign (q: AudioClient) =
    let struct (owner, tx, rx) = endpointCreate 2
    let wire who = Some (q.Control, endpointMoveSend tx who false)
    let p = spawnWithEndpointWiring "audio-other-client" 0 (heapSize 0L<bytes>) 0L<bytes> wire foreignAudioClient
    let denied = p <> 0L<procidentity> && atWait (endpointRecvEvent rx) 1000L<ms> = 1
    endpointRevoke owner |> ignore
    denied

let private testStartPlayback gate q =
    if gate.Signal = 0L<sendendpoint> then testPcmCmd q audCmdStart
    else
        let word =
            if gate.Offer then
                if atWait (endpointRecvEvent gate.Wait) 15000L<ms> <> 1 then 0
                else
                    let c = pcmStartWord (nowMs () + 100L<ms>)
                    if endpointTrySend gate.Signal c = 1 then c else 0
            elif endpointTrySend gate.Signal 1 <> 1 then 0
            else atWait (endpointRecvEvent gate.Wait) 15000L<ms>
        word >= pcmTimedStart && atPcmCmd q word 5000L<ms> = audCmdStart

let private sourcePeriodFrames rate period =
    let start = period * atFramesPerBuf
    (start + atFramesPerBuf) * rate.N / rate.D - start * rate.N / rate.D

let private testPcmWrite rate (lane: int) (q: PcmClientPipe) (h: int) (period: int) =
    if h <= 0 then false
    else
        let dst = bufAddrK (bufH h)
        let start = period * atFramesPerBuf
        let first = if lane = 0 then start else start * rate.N / rate.D
        let frames = if lane = 0 then atFramesPerBuf else sourcePeriodFrames rate period
        let mutable i = 0
        while i < frames do
            let n = first + i
            let ch x =
                if lane = 1 then source rate n x
                else
                    let want = refSample n x
                    let mix = mixedSource rate n x
                    if (want = 32767 && mix > 0) || (want = -32768 && mix < 0) then want
                    else want - mix
            kWr16 dst (i * pcmFrameSize) (ch 0)
            kWr16 dst (i * pcmFrameSize + 2<bytes>) (ch 0x5A5A)
            i <- i + 1
        bufSetLen h (int (frames * pcmFrameSize))
        testPcmSend q.Submit h

let private testReleaseDoneSized ring sizeAt =
    let mutable count = 0
    let mutable lengths = true
    let mutable h = endpointTryRecv ring
    while h > 0 do
        if pcmTakeBuf ring h <> 0 then
            let size = sizeAt count
            if bufRefs h <> 1 || (size >= 0 && bufLen h <> size) then lengths <- false
            bufRelease h
            count <- count + 1
        else lengths <- false
        h <- endpointTryRecv ring
    if lengths then count else -1

let private testReleaseDone ring size = testReleaseDoneSized ring (fun _ -> size)

// Run one full-duplex stream with two playback inputs and capture. The
// caller's transport verdict independently checks the mixed output on the
// model side; here we check every delivered capture frame and ownership at
// both stops. Keep recycling capture while the playback lanes are refilled.
let atDuplex gate rateCode (q: AudioClient) (label: string) (playPeriods: int) (capPeriods: int) (mono: bool) =
    let pool = 8
    let rate =
        if rateCode = 2 then { N = 147; D = 160; Last = playPeriods * atFramesPerBuf * 147 / 160 }
        else { N = 1; D = 2; Last = playPeriods * atFramesPerBuf / 2 }
    let mutable good = testPcmCmd q pcmPlayRateCmd && testPcmCmd q (pcmMixRateCmd ||| rateCode)
    let mutable sent = 0
    let mutable cap = 0
    let mutable phase = -1
    let mutable checkedFrames = 0
    let mutable bad = 0
    while sent < pool && good do
        let a = testPcmWrite rate 0 q.Play (bufAlloc audPeriodBytes) sent
        let b = testPcmWrite rate 1 q.Mix (bufAlloc audPeriodBytes) sent
        let c = testPcmSend q.Capture.Submit (bufAlloc audPeriodBytes)
        good <- a && b && c
        sent <- sent + 1
    // A foreign stop would cancel these primed buffers. Do not spawn or
    // configure capture before recycling the first playback completions:
    // HDA needs its first replacement period one IRQ after it starts.
    good <- good && atRejectForeign q && testStartPlayback gate q
    let refill () =
        let a = testWaitBuf q.Play.Complete 2000L<ms>
        let b = testWaitBuf q.Mix.Complete 2000L<ms>
        let returned = sent - pool
        let sizes = a > 0 && b > 0 && bufLen a = audPeriodBytes
                    && bufLen b = int (sourcePeriodFrames rate returned * pcmFrameSize)
        let queuedA = testPcmWrite rate 0 q.Play a sent
        let queuedB = testPcmWrite rate 1 q.Mix b sent
        good <- sizes && queuedA && queuedB
        sent <- sent + 1
    while sent < min playPeriods (pool + 4) && good do refill ()
    let mutable capturing = good && testPcmCmd q (audCmdStart ||| 1)
    let mutable captureStopped = false
    good <- capturing
    while sent < playPeriods && good do
        refill ()
        let mutable h = if capturing then endpointTryRecv q.Capture.Complete else -1
        while h > 0 && good do
            if pcmTakeBuf q.Capture.Complete h = 0 then good <- false
            elif bufLen h <> audPeriodBytes then
                bufRelease h
                good <- false
            else
                let src = bufAddrK (bufH h)
                let mutable i = 0
                while i < atFramesPerBuf do
                    let l = kRd16 src (i * pcmFrameSize)
                    let r = kRd16 src (i * pcmFrameSize + 2<bytes>)
                    if phase < 0 && (l <> 0 || r <> 0) then
                        phase <- (((l - 0x1234) &&& 0xFFFF) * 0xAAAB) &&& 0xFFFF
                    if phase >= 0 then
                        let want = atPatL phase
                        if l <> want || r <> (if mono then want else want ^^^ 0x5A5A) then bad <- bad + 1
                        phase <- phase + 1
                        checkedFrames <- checkedFrames + 1
                    i <- i + 1
                cap <- cap + 1
                good <- testPcmSend q.Capture.Submit h
                if cap = capPeriods then
                    captureStopped <- testPcmCmd q (audCmdStop ||| 1)
                    let returned = testReleaseDone q.Capture.Complete -1
                    good <- good && captureStopped && returned = pool
                    capturing <- false
            h <- if capturing && good then endpointTryRecv q.Capture.Complete else -1
    // Stop also cancels capture buffers primed before a failed rendezvous
    // or start. Do not leave them queued for the next stream.
    if not captureStopped then
        testPcmCmd q (audCmdStop ||| 1) |> ignore
        testReleaseDone q.Capture.Complete -1 |> ignore
    let drained = testPcmCmd q (if good then audCmdDrain else audCmdStop)
    let out = testReleaseDone q.Play.Complete audPeriodBytes
    let mix =
        testReleaseDoneSized q.Mix.Complete (fun i -> int (sourcePeriodFrames rate (sent - pool + i) * pcmFrameSize))
    putS label
    putS " capture checked="
    putd checkedFrames
    putS " bad="
    putd bad
    putS " periods="
    putd cap
    putS " returned="
    putd out
    putc 47
    putd mix
    putS " src="
    putd (int (pcmRateOfCode rateCode))
    nl ()
    good && drained && out = pool && mix = pool && cap = capPeriods
    && checkedFrames >= (capPeriods - 1) * atFramesPerBuf && bad = 0

// Stopping an idle stream cancels periods still queued for its next run.
// Check the exact handles and lengths, not a global allocator watermark.
let atCancelQueued (q: AudioClient) =
    let check ring want =
        let got = pcmTakeBuf ring (endpointTryRecv ring)
        if got <= 0 then false
        else
            let ok = got = want && bufLen got = 0 && bufRefs got = 1
            bufRelease got
            ok && endpointTryRecv ring = -1
    let a = bufAlloc audPeriodBytes
    let b = bufAlloc audPeriodBytes
    let c = bufAlloc audPeriodBytes
    let qa = testPcmSend q.Play.Submit a
    let qb = testPcmSend q.Mix.Submit b
    let qc = testPcmSend q.Capture.Submit c
    let out = testPcmCmd q audCmdStop
    let input = testPcmCmd q (audCmdStop ||| 1)
    let ra = check q.Play.Complete a
    let rb = check q.Mix.Complete b
    let rc = check q.Capture.Complete c
    qa && qb && qc && out && input && ra && rb && rc

// Stop with a saturated completion queue. Both batches must reach the
// submitting client once and in order; another send at quota keeps its grant.
let atBackpressure (q: AudioClient) =
    let credits = endpointSendRoom q.Play.Submit
    let pool = Array.zeroCreate<int> (2 * max 0 credits)
    let mutable ok = credits > 0
    for i in 0 .. pool.Length - 1 do
        let h = bufAlloc audPeriodBytes
        pool.[i] <- h
        if not (testPcmSend q.Play.Submit h) then ok <- false
        if (i + 1) % credits = 0 then
            let extra = bufAlloc audPeriodBytes
            if extra <= 0 then ok <- false
            elif pcmSendBuf q.Play.Submit extra <> 0 || bufRefs extra <> 1 then ok <- false
            else bufRelease extra
            if not (testPcmCmd q audCmdStop) then ok <- false
    for i in 0 .. pool.Length - 1 do
        let h = testWaitBuf q.Play.Complete 1000L<ms>
        if h <= 0 then ok <- false
        else
            if h <> pool.[i] || bufLen h <> 0 || bufRefs h <> 1 then ok <- false
            bufRelease h
    ok && endpointTryRecv q.Play.Complete = -1

let private atFillBuf (b: int) phase =
    let a = bufAddrK (bufH b)
    let mutable i = 0
    while i < atFramesPerBuf do
        let l = atPatL (phase + i)
        kWr16 a (i * 4<bytes>) l
        kWr16 a (i * 4<bytes> + 2<bytes>) (l ^^^ 0x5A5A)
        i <- i + 1
    bufSetLen b audPeriodBytes

// GC churn: short-lived lists in this proc's heap, one batch per period
let private atChurn () =
    let mutable l : int list = []
    let mutable i = 0
    while i < 200 do
        l <- i :: l
        i <- i + 1
    List.length l |> ignore

let private atCmd (t: HdaTestState) c = atPcmCmd t.Audio c 3000L<ms>

// Status of stream s (a buf from the driver; 0 if it did not answer)
let private atStatusWait (t: HdaTestState) (s: int) (duration: int64<ms>) =
    if endpointTrySend t.Audio.Control (audCmdStatus ||| s) = 1 then
        testWaitBuf t.Audio.Status duration
    else 0

let private atStatus t s = atStatusWait t s 3000L<ms>

let private atGet t (s: int) (field: int) =
    let h = atStatus t s
    if h = 0 then -1
    else
        let v = audStatGet h field
        bufRelease h
        v

// Play `periods` periods; stallAt > 0: stop feeding for 600 ms after that many
let private atPlay (t: HdaTestState) (periods: int) (stallAt: int) (churn: int) =
    let mutable sent = 0
    while sent < audPeriods do
        let b = bufAlloc audPeriodBytes
        atFillBuf b (sent * atFramesPerBuf)
        if not (testPcmSend t.Audio.Play.Submit b) then atFailMsg t "playback enqueue"
        sent <- sent + 1
    atCmd t audCmdStart |> ignore
    while sent < periods do
        let b = testWaitBuf t.Audio.Play.Complete 1000L<ms>
        if b <= 0 then
            atFailMsg t "playback: no buf back from the driver in 1 s"
            sent <- periods
        else
            if stallAt > 0 && sent = stallAt then atSleep 600L<ms>
            if churn = 1 then atChurn ()
            atFillBuf b (sent * atFramesPerBuf)
            if not (testPcmSend t.Audio.Play.Submit b) then atFailMsg t "playback enqueue"
            sent <- sent + 1
    atCmd t audCmdDrain |> ignore
    testReleaseDone t.Audio.Play.Complete audPeriodBytes |> ignore

// one status snapshot of the playback stream, printed; kept for the checks
let private atPutPlay t (name: string) =
    let h = atStatus t 0
    if h = 0 then atFailMsg t "no status from the driver"
    else
        t.Frames <- audStatGet h AS_FRAMES
        t.Under <- audStatGet h AS_UNDERRUNS
        t.Delay <- audStatGet h AS_DELAY_MAX
        t.Ahead <- audStatGet h AS_LPIB_AHEAD
    putS "[HDA] play "
    putS name
    putS ": frames "
    putd t.Frames
    putS " underruns "
    putd t.Under
    putS " fifo-errors "
    putd (audStatGet h AS_FIFO_ERR)
    putS " delay-max "
    putd t.Delay
    putS " lpib-ahead "
    putd t.Ahead
    putS " behind-max "
    putd (audStatGet h AS_BEHIND_MAX)
    putS " late "
    putd (audStatGet h AS_LATE)
    putS " hp "
    putd (audStatGet h AS_HP)
    nl ()
    bufRelease h

// Repeat capture after teardown and deliberately starve the capture queue.
let private atCaptureOverrun t (periods: int) =
    for _ in 1 .. 8 do
        if not (testPcmSend t.Audio.Capture.Submit (bufAlloc audPeriodBytes)) then atFailMsg t "capture enqueue"
    atCmd t (audCmdStart ||| 1) |> ignore
    let mutable got = 0
    while got < periods do
        let b = testWaitBuf t.Audio.Capture.Complete 1000L<ms>
        if b <= 0 then
            atFailMsg t "capture: no data in 1 s"
            got <- periods
        else
            if got = 8 then atSleep 400L<ms>
            if not (testPcmSend t.Audio.Capture.Submit b) then atFailMsg t "capture enqueue"
            got <- got + 1
    atCmd t (audCmdStop ||| 1) |> ignore
    testReleaseDone t.Audio.Capture.Complete -1 |> ignore

let private atJack t (st: string) (want: int) =
    putS "@@audio-jack "
    putS st
    nl ()
    let mutable got = -1
    let deadline = deadlineInMs 5000L<ms>
    let events = endpointRecvEvent t.Audio.Events
    let mutable waiting = true
    while waiting && got <> want do
        let e = syncUntil events deadline
        if e < 0 then waiting <- false
        elif (e &&& ~~~1) = audEvJack then got <- e &&& 1
    putS "[HDA] jack "
    putS st
    putS ": event hp "
    putd got
    putS ", status hp "
    putd (atGet t 0 AS_HP)
    putS " events "
    putd (atGet t 0 AS_JACK_EVENTS)
    nl ()
    if got <> want then atFailMsg t "jack state did not follow"

let private atPlayCheck t (name: string) (periods: int) =
    atPutPlay t name
    if t.Frames < periods * atFramesPerBuf then atFailMsg t "playback: DMA moved too few frames"
    if t.Under <> 0 then atFailMsg t "playback underrun"
    if t.Ahead <> 0 then atFailMsg t "LPIB ahead of the DMA position"
    if t.Delay >= atFramesPerBuf then atFailMsg t "LPIB lags posbuf by a period or more"

// Read the client's GC statistics locally and the driver's snapshot over IPC.
let private atGcHeader (name: string) (n: int) =
    putS "[HDA] gc "
    putS name
    putS ": collections "
    putd n

let private atGcPut (name: string) (n: int) (idle: int) (measured: int) (mx: int) (p99: int) =
    atGcHeader name n
    putS " idle "
    putd idle
    putS " measured "
    putd measured
    putS " max "
    putd mx
    putS " us p99 "
    putd p99
    putS " us\n"

let private atGcLines t =
    let rate = if tscPerUs > 0 then int64 tscPerUs else 1L
    atGcPut "client" (gcCollections ()) (gcIdleCollections ()) (gcMeasuredCollections ()) (int (gcMeasuredMaxTicks () / rate)) (int (gcMeasuredPausePct 99 / rate))
    let h = atStatus t 0
    if h <> 0 then
        atGcPut "driver" (audStatGet h AS_GC_COUNT) (audStatGet h AS_GC_IDLE) (audStatGet h AS_GC_MEASURED) (audStatGet h AS_GC_MAX_US) (audStatGet h AS_GC_P99_US)
        bufRelease h

// Display sink: wait (5 s) for the display driver's ELD to reach the driver,
// then play the pattern to it; the iDisp codec model checks every frame.
let private atDisplay t =
    let deadline = deadlineInMs 5000L<ms>
    let events = endpointRecvEvent t.Audio.Events
    let mutable port = atGet t 0 AS_DISP_PORT
    let mutable waiting = true
    while waiting && port < 0 do
        let e = syncUntil events deadline
        if e < 0 then waiting <- false
        elif e = audEvDisplay then port <- atGet t 0 AS_DISP_PORT
    if port < 0 then
        putS "[HDA] display: no sink with audio\n"
        0
    else
        putS "[HDA] display: port "
        putd port
        putS " eld "
        putd (atGet t 0 AS_DISP_ELD)
        putS " bytes, sads "
        putd (atGet t 0 AS_DISP_SADS)
        nl ()
        let a = atCmd t (audCmdSink ||| 1)
        if a <> (audCmdSink ||| 1) then atFailMsg t "display sink not selected"
        putS "@@audio-phase play-hdmi\n"
        atPlay t 94 0 0
        putS "[HDA] hdmi-pattern frames "
        putd (94 * atFramesPerBuf)
        nl ()
        atPlayCheck t "hdmi" 94
        atCmd t audCmdSink |> ignore
        1

let private atAnalog t =
    putS "@@audio-phase play-spk\n@@audio-phase rec-int\n"
    if not (atDuplex t.Gate 1 t.Audio "[HDA] duplex" 94 48 false) then atFailMsg t "duplex PCM or buffer return"
    atPlayCheck t "spk" 94
    putS "[HEAP] pid="
    putd (int (selfPid ()))
    putS " used="
    putd (int (gcUsedBytes ()))
    putS " semispace="
    putd (int (gcSemispaceBytes ()))
    nl ()
    atGcLines t
    if atGet t 1 AS_OVERRUNS <> 0 then atFailMsg t "capture overrun"
    if not (atCancelQueued t.Audio) then atFailMsg t "idle stop did not return all queued periods"
    if not (atBackpressure t.Audio) then atFailMsg t "stalled completion queue lost or reordered PCM"
    atJack t "headphone" 1
    putS "@@audio-phase play-hp\n"
    atPlay t 94 0 1
    atPlayCheck t "hp" 94
    atJack t "none" 0
    putS "@@audio-phase play-xrun\n"
    atPlay t 40 20 0
    atPutPlay t "xrun"
    if t.Under < 1 then atFailMsg t "stall without an underrun"
    if t.Frames < 40 * atFramesPerBuf then atFailMsg t "DMA stopped on underrun"
    putS "@@audio-phase rec-overrun\n"
    atCaptureOverrun t 24
    let ov1 = atGet t 1 AS_OVERRUNS
    putS "[HDA] record overrun: overruns "
    putd ov1
    nl ()
    if ov1 < 1 then atFailMsg t "capture stall without an overrun"

// Hardware indices after a range (including one spanning two verb
// responses) must count the intervening NIDs, not just the encoded bytes.
let private atConnections () =
    let conn = Array.zeroCreate<int> 8
    let n = hdaDecodeConnections conn 0 0x12108602 8 4
    let short = n = 7 && conn.[0] = 2 && conn.[3] = 5 && conn.[5] = 16 && conn.[6] = 18
    let first = hdaDecodeConnections conn 0 0x01000004 16 2
    let last = hdaDecodeConnections conn first 0x00128103 16 2
    short && last = 6 && conn.[1] = 0x100 && conn.[2] = 0x101 && conn.[4] = 0x103 && conn.[5] = 0x12
    && hdaDecodeConnections conn 0 0x8103 8 2 = -1
    && hdaDecodeConnections conn 0 0x81000001 16 2 = -1

let private hdaTestProc (audio: AudioClient, gate) =
    bufCapStrict ()
    putS "[HDA] test pid="
    putd (int (selfPid ()))
    nl ()
    let t = { Audio = audio; Gate = gate; Failed = false; Frames = 0; Under = 0; Delay = 0; Ahead = 0 }
    if not (atConnections ()) then atFailMsg t "codec connection list indices"
    let h = atStatusWait t 0 15000L<ms>
    if h = 0 then putS "[HDA] TEST FAIL: no driver answer\n"
    else
    let outP = if h = 0 then 0 else audStatGet h AS_OUT
    let inP = if h = 0 then 0 else audStatGet h AS_IN
    putS "[HDA] test: out "
    putd outP
    putS " in "
    putd inP
    putS " hdmi pins "
    putd (if h = 0 then 0 else audStatGet h AS_HDMI_PINS)
    putS " present "
    putd (if h = 0 then 0 else audStatGet h AS_HDMI_PRESENT)
    nl ()
    if h <> 0 then bufRelease h
    let disp = atDisplay t
    if outP = 1 && inP = 1 then atAnalog t
    elif disp = 0 then atFailMsg t "no analog endpoints and no display sink"
    putS "@@audio-phase end\n"
    let vt = atGet t 0 AS_VERB_TIMEOUTS
    putS "[HDA] irqs "
    putd (atGet t 0 AS_IRQS)
    putS " verb-timeouts "
    putd vt
    nl ()
    atGcLines t
    if vt <> 0 then atFailMsg t "verb timeouts"
    if not t.Failed then putS "[HDA] TEST PASS\n" else putS "[HDA] TEST FAIL\n"

let hdaTestStart audio gate =
    let test = spawnWithEndpointWiring "hda-test" 0 (heapSize 0L<bytes>) 0L<bytes> (audioTestClientRoot audio gate) hdaTestProc
    if procIdentityPid test = 0<pid> then putS "[HDA] TEST FAIL spawning test process\n"
