[<AutoOpen>]
module HdaTest

// ============================================================================
// Audio test client: talks to the HDA driver ONLY through the audio interface
// (rings audCtl/audAck/audStat/audEvents, audFill/audDone bufs), from its own
// proc with its own small GC heap.  Prints "[HDA] ..." lines for the multi harness
// (fakegpu/multi/audio, OS mode); the codec model checks every played frame
// on its side and logs where it went.
//   play spk   94 periods of the pcmpat pattern while the client churns its
//              GC heap: no underrun allowed
//   record     48 periods from the internal mic, every frame checked here
//   jack       "@@audio-jack headphone" (the host plugs a headphone over
//              QMP): the driver sees the unsolicited response, auto-mutes the
//              speaker; play hp
//   xrun       the client stalls 600 ms mid-stream: the driver must count
//              underruns, keep the DMA running and play silence
//   overrun    capture with no empty bufs for 400 ms: overruns counted
// Pattern (shared with fakegpu/multi/audio/pcmpat.c and the codec model):
//   frame n: L = n*3 + 0x1234, R = L ^ 0x5a5a (16 bit)
// ============================================================================

let atFramesPerBuf = 1024
let mutable atFail = 0
let mutable atPhase = 0          // pattern frame counter (playback)
let mutable atGarbage = 0

// timed waits in microseconds (a TSC tick count overflows int32 within ~1 s)
let atWait (evt: Event) (ms: int) = syncUs evt (ms * 1000)
let atSleep (ms: int) = atWait Never ms |> ignore

let atFailMsg (m: string) =
    putS "[HDA] FAIL: "
    putS m
    nl ()
    atFail <- 1

let atPatL (n: int) = (n * 3 + 0x1234) &&& 0xFFFF

let atFillBuf (b: int) =
    let a = bufAddrK (bufH b)
    let mutable i = 0
    while i < atFramesPerBuf do
        let l = atPatL (atPhase + i)
        kWr16 a (i * 4<bytes>) l
        kWr16 a (i * 4<bytes> + 2<bytes>) (l ^^^ 0x5A5A)
        i <- i + 1
    bufSetLen b audPeriodBytes
    atPhase <- atPhase + atFramesPerBuf

// GC churn: short-lived lists in this proc's heap, one batch per period
let atChurn () =
    let mutable l : int list = []
    let mutable i = 0
    while i < 200 do
        l <- i :: l
        i <- i + 1
    atGarbage <- atGarbage + List.length l

let atCmd (c: int) =
    ringTryWriteWake audCtl c |> ignore
    atWait (Recv audAck) 3000

// Status of stream s (a buf from the driver; 0 if it did not answer)
let atStatusWait (s: int) (ms: int) =
    ringTryWriteWake audCtl (audCmdStatus ||| s) |> ignore
    let h = atWait (Recv audStat) ms
    if h > 0 then
        bufTake h |> ignore
        h
    else 0
let atStatus (s: int) = atStatusWait s 3000

let atGet (s: int) (field: int) =
    let h = atStatus s
    if h = 0 then -1
    else
        let v = audStatGet h field
        bufRelease h
        v

// Play `periods` periods; stallAt > 0: stop feeding for 600 ms after that many
let atPlay (periods: int) (stallAt: int) (churn: int) =
    atPhase <- 0
    let mutable sent = 0
    // prime the DMA ring (the driver copies these at start)
    while sent < audPeriods do
        let b = bufAlloc audPeriodBytes
        atFillBuf b
        if ringSendBuf (audFillRing 0) b = 0 then bufRelease b
        sent <- sent + 1
    atCmd (audCmdStart ||| 0) |> ignore
    while sent < periods do
        // a buf comes back once its data is in the DMA ring: refill, resend
        let b = atWait (Recv (audDoneRing 0)) 1000
        if b <= 0 then
            atFailMsg "playback: no buf back from the driver in 1 s"
            sent <- periods
        else
            bufTake b |> ignore
            if stallAt > 0 && sent = stallAt then atSleep 600
            if churn = 1 then atChurn ()
            atFillBuf b
            if ringSendBuf (audFillRing 0) b = 0 then bufRelease b
            sent <- sent + 1
    atCmd (audCmdDrain ||| 0) |> ignore
    // collect the returned bufs
    let mutable b = ringTryRead (audDoneRing 0)
    while b > 0 do
        bufTake b |> ignore
        bufRelease b
        b <- ringTryRead (audDoneRing 0)

// one status snapshot of the playback stream, printed; kept for the checks
let mutable atStFrames = 0
let mutable atStUnder = 0
let mutable atStDelay = 0
let mutable atStAhead = 0
let atPutPlay (name: string) =
    let h = atStatus 0
    if h = 0 then atFailMsg "no status from the driver"
    else
    atStFrames <- audStatGet h AS_FRAMES
    atStUnder <- audStatGet h AS_UNDERRUNS
    atStDelay <- audStatGet h AS_DELAY_MAX
    atStAhead <- audStatGet h AS_LPIB_AHEAD
    putS "[HDA] play "
    putS name
    putS ": frames "
    putd atStFrames
    putS " underruns "
    putd atStUnder
    putS " fifo-errors "
    putd (audStatGet h AS_FIFO_ERR)
    putS " delay-max "
    putd atStDelay
    putS " lpib-ahead "
    putd atStAhead
    putS " behind-max "
    putd (audStatGet h AS_BEHIND_MAX)
    putS " late "
    putd (audStatGet h AS_LATE)
    putS " hp "
    putd (audStatGet h AS_HP)
    nl ()
    bufRelease h

// Record `periods` periods; checks the pattern frame by frame (phase found
// from the first non-silent frame).  stall > 0: no empty bufs for 400 ms.
let mutable atRecOk = 0
let mutable atRecBad = 0
let mutable atRecPhase = -1

let atCheckBuf (b: int) =
    let a = bufAddrK (bufH b)
    let mutable i = 0
    while i < atFramesPerBuf do
        let l = kRd16 a (i * 4<bytes>) &&& 0xFFFF
        let r = kRd16 a (i * 4<bytes> + 2<bytes>) &&& 0xFFFF
        if atRecPhase < 0 && (l <> 0 || r <> 0) then
            atRecPhase <- (((l - 0x1234) &&& 0xFFFF) * 0xAAAB) &&& 0xFFFF
        if atRecPhase >= 0 then
            if l = atPatL atRecPhase && r = (atPatL atRecPhase ^^^ 0x5A5A) then atRecOk <- atRecOk + 1
            else atRecBad <- atRecBad + 1
            atRecPhase <- atRecPhase + 1
        i <- i + 1

let atRecord (periods: int) (stall: int) =
    atRecOk <- 0
    atRecBad <- 0
    atRecPhase <- -1
    let mutable i = 0
    while i < 8 do
        let e = bufAlloc audPeriodBytes
        if e > 0 && ringSendBuf (audFillRing 1) e = 0 then bufRelease e
        i <- i + 1
    atCmd (audCmdStart ||| 1) |> ignore
    let mutable got = 0
    while got < periods do
        let b = atWait (Recv (audDoneRing 1)) 1000
        if b <= 0 then
            atFailMsg "capture: no data in 1 s"
            got <- periods
        else
            bufTake b |> ignore
            if stall > 0 && got = 8 then atSleep 400
            if stall = 0 then atCheckBuf b
            if ringSendBuf (audFillRing 1) b = 0 then bufRelease b
            got <- got + 1
    // the driver lets go of the empty bufs still queued when it stops
    atCmd (audCmdStop ||| 1) |> ignore
    let mutable b = ringTryRead (audDoneRing 1)
    while b > 0 do
        bufTake b |> ignore
        bufRelease b
        b <- ringTryRead (audDoneRing 1)

// Ask the host to plug STATE; the driver reports the change on audEvents
let atJack (st: string) (want: int) =
    putS "@@audio-jack "
    putS st
    nl ()
    let mutable got = -1
    let mutable i = 0
    while i < 10 && got <> want do
        let e = atWait (Recv audEvents) 500
        if e >= audEvJack then got <- e &&& 1
        i <- i + 1
    putS "[HDA] jack "
    putS st
    putS ": event hp "
    putd got
    putS ", status hp "
    putd (atGet 0 AS_HP)
    putS " events "
    putd (atGet 0 AS_JACK_EVENTS)
    nl ()
    if got <> want then atFailMsg "jack state did not follow"

let atPlayCheck (name: string) (periods: int) =
    atPutPlay name
    if atStFrames < periods * atFramesPerBuf then atFailMsg "playback: DMA moved too few frames"
    if atStUnder <> 0 then atFailMsg "playback underrun"
    if atStAhead <> 0 then atFailMsg "LPIB ahead of the DMA position"
    if atStDelay >= atFramesPerBuf then atFailMsg "LPIB lags posbuf by a period or more"

// GC pauses: "[HDA] gc NAME: collections N idle I max U us p99 U us"
let atGcPut (name: string) (n: int) (idle: int) (mx: int) (p99: int) =
    putS "[HDA] gc "
    putS name
    putS ": collections "
    putd n
    putS " idle "
    putd idle
    putS " max "
    putd mx
    putS " us p99 "
    putd p99
    putS " us\n"

// this proc's own stats (accumulators are owner-only), the driver's by message
let atGcLines () =
    let ctx = kRaw (ctxSelfK ())
    gcAccount ctx
    let us = if tscPerUs > 0 then tscPerUs else 1
    atGcPut "client" (gcStatAt ctx gstCount) (gcStatAt ctx gstIdle) (gcStatAt ctx gstMax / us) (gcPausePct ctx 99 / us)
    let h = atStatus 0
    if h <> 0 then
        atGcPut "driver" (audStatGet h AS_GC_COUNT) (audStatGet h AS_GC_IDLE) (audStatGet h AS_GC_MAX_US) (audStatGet h AS_GC_P99_US)
        bufRelease h

// Display sink: wait (5 s) for the display driver's ELD to reach the driver,
// then play the pattern to it; the iDisp codec model checks every frame.
let atDisplay () =
    let mutable port = -1
    let mutable i = 0
    while i < 50 && port < 0 do
        port <- atGet 0 AS_DISP_PORT
        if port < 0 then atSleep 100
        i <- i + 1
    if port < 0 then
        putS "[HDA] display: no sink with audio\n"
        0
    else
    putS "[HDA] display: port "
    putd port
    putS " eld "
    putd (atGet 0 AS_DISP_ELD)
    putS " bytes, sads "
    putd (atGet 0 AS_DISP_SADS)
    nl ()
    let a = atCmd (audCmdSink ||| 1)
    if a <> (audCmdSink ||| 1) then atFailMsg "display sink not selected"
    putS "@@audio-phase play-hdmi\n"
    atPlay 94 0 0
    putS "[HDA] hdmi-pattern frames "
    putd (94 * atFramesPerBuf)
    nl ()
    atPlayCheck "hdmi" 94
    atCmd (audCmdSink ||| 0) |> ignore
    1

let atAnalog () =
    // 1. speaker, with GC churn in this client
    putS "@@audio-phase play-spk\n"
    atPlay 94 0 1
    atPlayCheck "spk" 94
    procHeapLine (getMyPid ())
    atGcLines ()
    // 2. capture
    putS "@@audio-phase rec-int\n"
    atRecord 48 0
    putS "[HDA] record int: ok "
    putd atRecOk
    putS " bad "
    putd atRecBad
    let ov0 = atGet 1 AS_OVERRUNS
    putS " overruns "
    putd ov0
    nl ()
    if atRecBad <> 0 || atRecOk < 47 * atFramesPerBuf then atFailMsg "capture pattern"
    if ov0 <> 0 then atFailMsg "capture overrun"
    // 3. headphone
    atJack "headphone" 1
    putS "@@audio-phase play-hp\n"
    atPlay 94 0 0
    atPlayCheck "hp" 94
    atJack "none" 0
    // 4. underrun: the client stalls 600 ms (more than ring + queued bufs)
    putS "@@audio-phase play-xrun\n"
    atPlay 40 20 0
    atPutPlay "xrun"
    if atStUnder < 1 then atFailMsg "stall without an underrun"
    if atStFrames < 40 * atFramesPerBuf then atFailMsg "DMA stopped on underrun"
    // 5. overrun: no empty bufs for 400 ms
    putS "@@audio-phase rec-overrun\n"
    atRecord 24 1
    let ov1 = atGet 1 AS_OVERRUNS - ov0
    putS "[HDA] record overrun: overruns "
    putd ov1
    nl ()
    if ov1 < 1 then atFailMsg "capture stall without an overrun"

let hdaTestProc () =
    // bufs from the driver (status records, played / captured periods) are
    // given to this proc; capability rules enforced for it
    ringSetReader audStat
    ringSetReader audDone0
    ringSetReader audDone1
    bufCapStrict ()
    // the driver probes the controller and codecs first
    let h = atStatusWait 0 15000
    if h = 0 then putS "[HDA] test: no driver answer (no controller?), not run\n"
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
    let disp = atDisplay ()
    if outP = 1 && inP = 1 then atAnalog ()
    elif disp = 0 then atFailMsg "no analog endpoints and no display sink"
    putS "@@audio-phase end\n"
    let vt = atGet 0 AS_VERB_TIMEOUTS
    putS "[HDA] irqs "
    putd (atGet 0 AS_IRQS)
    putS " verb-timeouts "
    putd vt
    nl ()
    atGcLines ()
    if vt <> 0 then atFailMsg "verb timeouts"
    if atFail = 0 then putS "[HDA] TEST PASS\n" else putS "[HDA] TEST FAIL\n"

let hdaBootAll () =
    let drv = hdaBoot ()
    if drv > 0 then
        let tst = spawnWith 65536 0 0 (fun () -> hdaTestProc ())
        putS "[HDA] test pid="
        putd tst
        nl ()
