[<AutoOpen>]
module HvSound

// A VM audio session gets only the selected data lanes and a private stream
// controller connection. The HDA owner mixes Play/Mix on the same 48 kHz
// timeline. Its command endpoint stays in the trusted virtio worker, never
// in the guest ABI. The kernel composer gives this whole connection to one
// VMM; no other VMM, HDA test or native client shares its controller.
[<Struct>]
type HvSoundPort = private {
      Control: SendEndpoint
      Ack: RecvEndpoint
      Status: RecvEndpoint
      Play: PcmClientPipe option
      Mix: PcmClientPipe option
      Capture: PcmClientPipe option }

let hvSoundGrant (client: AudioClient) playback mix capture =
    { Control = client.Control; Ack = client.Ack; Status = client.Status
      Play = if playback then Some client.Play else None
      Mix = if mix then Some client.Mix else None
      Capture = if capture then Some client.Capture else None }

let hvSoundMove (port: HvSoundPort) who keepTransfer =
    let tx t = endpointMoveSend t who keepTransfer
    let rx r = endpointMoveRecv r who keepTransfer
    let mutable ok = true
    let move (pipe: PcmClientPipe option) =
        match pipe with
        | None -> None
        | Some p ->
            let send = tx p.Submit
            let receive = rx p.Complete
            if send = 0L<sendendpoint> || receive = 0L<recvendpoint> then ok <- false
            Some { Submit = send; Complete = receive }
    let moved =
        { Control = tx port.Control; Ack = rx port.Ack; Status = rx port.Status
          Play = move port.Play; Mix = move port.Mix; Capture = move port.Capture }
    if ok && moved.Control <> 0L<sendendpoint> && moved.Ack <> 0L<recvendpoint> && moved.Status <> 0L<recvendpoint>
    then Some moved else None

let hvSoundStreams (port: HvSoundPort) =
    (if Option.isSome port.Play then 1 else 0) + (if Option.isSome port.Mix then 1 else 0) +
    (if Option.isSome port.Capture then 1 else 0)

let hvSoundSlot = 7 // PCI slot 6 is xHCI; composition excludes virtio-IOMMU.
let hvSoundId = 25
let hvSoundIrq = 9 // MMIO profile has no ACPI SCI.

let private sndOk = 0x8000
let private sndBad = 0x8001
let private sndUnsupported = 0x8002
let private sndIo = 0x8003
let private playQueue = 2
let private captureQueue = 3
let private prepared = 2
let private running = 3
let private credit = 8
let private batch = 32
// HDA returns a buffer when it renders it into its future DMA periods, not
// when it plays. Spread the initial credits to avoid advancing a full
// guest buffer in one interrupt, then maintain a small refill lead over
// the playback clock so host scheduling jitter doesn't insert silence.
let private playPeriod = (int64 pcmPeriodFrames * 1000000L / int64 pcmNativeRate) * 1L<us>
let private readDma = GuestDmaDirection.GuestDmaRead
let private writeDma = GuestDmaDirection.GuestDmaWrite

// Linux uses a header, a page-split SG body and a status trailer. Snapshot
// a bounded direct chain, validating direction ordering and total bytes.
// In particular, no guest-supplied length controls allocation or an unbounded
// table walk. Indirect descriptors are not advertised by the transport.
let private segment (chain: KPtr) i = kAdd chain (i * 16<bytes>)

let private soundChain bq chain head =
    let mutable index = head
    let mutable count = 0
    let mutable outbound = 0<bytes>
    let mutable inbound = 0<bytes>
    let mutable writable = false
    let mutable valid = true
    let mutable more = true
    while valid && more && count < 16 do
        let struct (ok, addr, len, flags, next) = bqDesc bq index
        let write = flags &&& 2 <> 0
        let total = if write then inbound else outbound
        if not ok || flags &&& ~~~3 <> 0 || len <= 0<bytes> ||
           len > pcmPeriodSize + 8<bytes> - total || (writable && not write) then valid <- false
        else
            let p = segment chain count
            kWr64 p 0<bytes> (int64 addr)
            kWr32 p 8<bytes> (if write then -(int len) else int len)
            if write then inbound <- inbound + len else outbound <- outbound + len
            writable <- write
            index <- next
            more <- flags &&& 1 <> 0
            count <- count + 1
    if valid && not more then struct (count, outbound, inbound)
    else struct (0, 0<bytes>, 0<bytes>)

// Copy a logical byte range in one direction across the snapshot. bqCopy
// rechecks each DMA translation under the worker's scoped mapping ticket.
let private soundCopy bq chain count direction (start: int<bytes>) ptr (size: int<bytes>) =
    let mutable offset = start
    let mutable copied = 0<bytes>
    let mutable valid = true
    let mutable i = 0
    while valid && copied < size && i < count do
        let p = segment chain i
        let raw = kRd32 p 8<bytes>
        if (direction = writeDma) = (raw < 0) then
            let len = abs raw * 1<bytes>
            if offset >= len then offset <- offset - len
            else
                let addr = guestIOVA (kRd64 p 0<bytes> + int64 offset)
                let n = min (size - copied) (len - offset)
                valid <- bqCopy bq addr (kAdd ptr copied) n direction
                offset <- 0<bytes>
                copied <- copied + n
        i <- i + 1
    valid && copied = size

type private SoundPending =
    { mutable Head: int
      mutable Handle: int
      mutable Sent: bool }

type private SoundStream =
    { Input: bool
      Pipe: PcmClientPipe
      Pending: SoundPending[]
      mutable Phase: int
      mutable Periods: int
      mutable ReturnAt: Deadline
      mutable Priming: int
      mutable First: int
      mutable Count: int }

let private soundStream input pipe =
    { Input = input; Pipe = pipe
      Pending = Array.init credit (fun _ -> { Head = -1; Handle = 0; Sent = false })
      Phase = 0; Periods = 0
      ReturnAt = deadlineNever
      Priming = 0; First = 0; Count = 0 }

let private soundArm (s: SoundStream) =
    s.Priming <- min 6 (s.Periods - 1)
    s.ReturnAt <- deadlineInUs 0L<us>

type private SoundController =
    { Port: HvSoundPort
      mutable Draining: bool }

let private soundAck (port: HvSoundPort) cmd =
    let result = syncUntil (endpointRecvEvent port.Ack) (deadlineInMs 500L<ms>)
    if result < 0 then
        // A late acknowledgement must not satisfy a subsequent request.
        endpointCloseSend port.Control |> ignore
        endpointCloseRecv port.Ack |> ignore
    let ok = result = cmd + 32768
    if not ok then
        putS "[HV-SND] controller command "
        putx cmd
        putS " reply "
        putd (if result >= 0 then result - 32768 else result)
        nl ()
    ok

let private soundAwaitDrain (controller: SoundController) =
    if not controller.Draining then true
    else
        controller.Draining <- false
        soundAck controller.Port audCmdDrain

let private soundCommand (controller: SoundController) cmd =
    soundAwaitDrain controller && endpointTrySend controller.Port.Control cmd = 1 &&
    soundAck controller.Port cmd

let private soundBeginDrain (controller: SoundController) =
    if not (soundAwaitDrain controller) || endpointTrySend controller.Port.Control audCmdDrain <> 1 then false
    else
        controller.Draining <- true
        true

let private soundComplete bq chain scratch count outSize inSize head input h result =
    let dataSize = if input then pcmPeriodSize else 0<bytes>
    let shape = count > 0 && outSize >= 4<bytes> && inSize = dataSize + 8<bytes>
    let received =
        shape && result = sndOk &&
        (not input || (h > 0 && soundCopy bq chain count writeDma 0<bytes> (bufAddrK (bufH h)) dataSize))
    // An absent or denied stream still consumes a valid status descriptor,
    // without writing its capture area or releasing any audio bytes to it.
    kWr32 scratch 0<bytes> (if received || result <> sndOk then result else sndIo)
    kWr32 scratch 4<bytes> 0   // no latency estimate in the device ABI
    let used =
        if shape && soundCopy bq chain count writeDma dataSize scratch 8<bytes> then
            if received then int (dataSize + 8<bytes>) else 8
        else 0
    bqPush bq head used

let private soundFinish bq chain scratch (s: SoundStream) dma =
    let paced = dma && s.Phase = running && not s.Input
    let mutable irq = false
    let mutable more = not paced || deadlinePassed s.ReturnAt
    while s.Count > 0 && more do
        let p = s.Pending.[s.First]
        let raw = if p.Sent then endpointTryRecv s.Pipe.Complete else NOT_READY
        let h = if raw > 0 then pcmTakeBuf s.Pipe.Complete raw else 0
        if p.Handle <> 0 && h = 0 && raw <> ENDPOINT_CLOSED then more <- false
        else
            if dma && p.Head >= 0 then
                let struct (n, outs, ins) = soundChain bq chain p.Head
                let ok = h > 0 && h = p.Handle && bufLen h = int pcmPeriodSize
                irq <- soundComplete bq chain scratch n outs ins p.Head s.Input h (if ok then sndOk else sndIo) || irq
            if h > 0 then bufRelease h
            s.First <- (s.First + 1) % credit
            s.Count <- s.Count - 1
            if paced then
                // Keep an absolute cadence, with bounded catch-up after a
                // scheduler delay rather than another burst of used entries.
                let half = playPeriod / 2L
                let step = if s.Priming > 0 then half else playPeriod
                if s.Priming > 0 then s.Priming <- s.Priming - 1
                let next = deadlineNext s.ReturnAt step
                let minimum = deadlineInUs half
                s.ReturnAt <- if deadlineBeforeOrEqual minimum next then next else minimum
                more <- false
    irq

let private soundDispatch (s: SoundStream) =
    for i = 0 to s.Count - 1 do
        let pos = (s.First + i) % credit
        let p = s.Pending.[pos]
        if not p.Sent && p.Handle > 0 then
            if pcmSendBuf s.Pipe.Submit p.Handle = 1 then p.Sent <- true
            else
                bufRelease p.Handle
                p.Handle <- 0

let private soundCancel (s: SoundStream) forgetHeads =
    for i = 0 to s.Count - 1 do
        let pos = (s.First + i) % credit
        let p = s.Pending.[pos]
        if not p.Sent && p.Handle > 0 then
            bufRelease p.Handle
            p.Handle <- 0
        if forgetHeads then p.Head <- -1

let private soundData bq chain scratch (streams: SoundStream[]) input =
    let mutable irq = false
    let mutable left = batch
    let mutable head = bqPop bq
    while head >= 0 && left > 0 do
        let struct (n, outs, ins) = soundChain bq chain head
        let read = outs >= 4<bytes> && soundCopy bq chain n readDma 0<bytes> scratch 4<bytes>
        let id = if read then kRd32 scratch 0<bytes> else -1
        let shape = outs = (if input then 4<bytes> else 4<bytes> + pcmPeriodSize) &&
                    ins = (if input then pcmPeriodSize + 8<bytes> else 8<bytes>)
        let mutable result = sndBad
        if shape && id >= 0 && id < streams.Length then
            let s = streams.[id]
            if s.Input <> input then result <- sndUnsupported
            elif (s.Phase = prepared || s.Phase = running) && s.Count < s.Periods then
                let h = bufAllocTry (int pcmPeriodSize)
                if h = 0 then result <- sndIo
                else
                    if input || soundCopy bq chain n readDma 4<bytes> (bufAddrK (bufH h)) pcmPeriodSize then
                        let p = s.Pending.[(s.First + s.Count) % credit]
                        p.Head <- head
                        p.Handle <- h
                        p.Sent <- false
                        s.Count <- s.Count + 1
                        result <- sndOk
                    else
                        bufRelease h
                        result <- sndIo
        if result <> sndOk then irq <- soundComplete bq chain scratch n outs ins head input 0 result || irq
        left <- left - 1
        head <- if left > 0 then bqPop bq else -1
    irq

let private soundQueue page q = kAdd page (q * BQ_SIZE * 1<bytes>)

let private soundInfo (streams: SoundStream[]) scratch outs ins =
    let first = kRd32 scratch 4<bytes>
    let count = kRd32 scratch 8<bytes>
    if outs = 16<bytes> && first >= 0 && first <= streams.Length && count > 0 &&
       count <= streams.Length - first && kRd32 scratch 12<bytes> = 32 && ins = 4<bytes> + count * 32<bytes> then
        kZero scratch ins
        for i = 0 to count - 1 do
            let p = kAdd scratch (4<bytes> + i * 32<bytes>)
            kWr32 p 0<bytes> (first + i) // HDA function ID: one ALSA PCM per stream
            kWr64 p 8<bytes> (1L <<< 5) // S16_LE
            kWr64 p 16<bytes> (1L <<< 7) // 48 kHz
            kWr8 p 24<bytes> (if streams.[first + i].Input then 1 else 0)
            kWr8 p 25<bytes> 2
            kWr8 p 26<bytes> 2
        int ins
    else 0

let private soundParameters (s: SoundStream) scratch =
    let size = kRd32 scratch 8<bytes> * 1<bytes>
    let period = kRd32 scratch 12<bytes> * 1<bytes>
    if s.Phase >= running || s.Count <> 0 || period <> pcmPeriodSize ||
       size < 2 * period || size > credit * period || size % period <> 0<bytes> ||
       kRd32 scratch 16<bytes> <> 0 || kRd32 scratch 20<bytes> <> 0x00070502 then sndBad
    else
        s.Periods <- size / period
        s.Phase <- 1
        sndOk

let private soundOtherRunning (streams: SoundStream[]) id input =
    let mutable active = false
    for i = 0 to streams.Length - 1 do
        if i <> id && streams.[i].Input = input && streams.[i].Phase = running then active <- true
    active

let private soundStop controller (streams: SoundStream[]) id drain =
    let s = streams.[id]
    let active = s.Phase = running
    s.Phase <- prepared
    soundCancel s false
    if active && not (soundOtherRunning streams id s.Input) then
        if drain && not s.Input then soundBeginDrain controller
        else soundCommand controller (audCmdStop ||| (if s.Input then 1 else 0))
    else true

let private soundControl controller page chain scratch (streams: SoundStream[]) =
    let ctl = soundQueue page 0
    let mutable queues = 0
    let mutable left = batch
    let mutable head = bqPop ctl
    while head >= 0 && left > 0 do
        let struct (n, outs, ins) = soundChain ctl chain head
        let mutable used = 0
        if outs >= 4<bytes> && outs <= 24<bytes> && ins >= 4<bytes> && soundCopy ctl chain n readDma 0<bytes> scratch outs then
            let op = kRd32 scratch 0<bytes>
            let mutable count = 4
            let status =
                if op = 0x100 && outs = 16<bytes> then
                    let bytes = soundInfo streams scratch outs ins
                    if bytes = 0 then sndBad else
                        count <- bytes
                        sndOk
                elif op < 0x101 || op > 0x105 then sndUnsupported
                elif outs < 8<bytes> || ins <> 4<bytes> then sndBad
                else
                    let id = kRd32 scratch 4<bytes>
                    if id < 0 || id >= streams.Length then sndBad
                    else
                        let s = streams.[id]
                        let q = if s.Input then captureQueue else playQueue
                        let bq = soundQueue page q
                        if op = 0x101 && outs = 24<bytes> then soundParameters s scratch
                        elif outs <> 8<bytes> then sndBad
                        elif op = 0x102 && s.Phase > 0 && s.Phase < running then
                            s.Phase <- prepared
                            sndOk
                        elif op = 0x104 && s.Phase = prepared then
                            // A restart must not feed a new period into the
                            // previous run while the host is draining it.
                            if not (soundAwaitDrain controller) then sndIo
                            else
                                // ALSA publishes its initial periods before START.
                                if soundData bq chain scratch streams s.Input then queues <- queues ||| (1 <<< q)
                                s.Phase <- running
                                soundDispatch s
                                if soundOtherRunning streams id s.Input || soundCommand controller (audCmdStart ||| (if s.Input then 1 else 0)) then
                                    soundArm s
                                    sndOk
                                else
                                    soundStop controller streams id false |> ignore
                                    sndIo
                        elif (op = 0x103 && s.Phase > 0) || (op = 0x105 && s.Phase = running) then
                            let release = op = 0x103
                            let ok = soundStop controller streams id (not release)
                            if not release then
                                // The guest STOP fences I/O, not the samples
                                // already copied into the host's DMA ring.
                                // RELEASE, restart or retirement settles that
                                // tail. Never wait on it in ALSA's STOP path.
                                if ok then sndOk else sndIo
                            else
                                s.Phase <- 1
                                let drained = s.Input || soundAwaitDrain controller
                                let limit = deadlineInMs 250L<ms>
                                let complete = EndpointReadable s.Pipe.Complete
                                while s.Count > 0 && not (deadlinePassed limit) do
                                    if soundFinish bq chain scratch s true then queues <- queues ||| (1 <<< q)
                                    if s.Count > 0 then syncUntil complete limit |> ignore
                                if s.Count <> 0 then
                                    putS "[HV-SND] outstanding periods after release: "
                                    putd s.Count
                                    nl ()
                                if ok && drained && s.Count = 0 then sndOk else sndIo
                        else sndBad
            // A transfer nested in START/RELEASE uses the same scratch
            // chain, so snapshot this control buffer again before replying.
            kWr32 scratch 0<bytes> status
            let struct (reply, _, room) = soundChain ctl chain head
            if int room >= count && soundCopy ctl chain reply writeDma 0<bytes> scratch (count * 1<bytes>) then used <- count
        if bqPush ctl head used then queues <- queues ||| 1
        left <- left - 1
        head <- if left > 0 then bqPop ctl else -1
    queues

let hvSoundProc ring up slot (port: HvSoundPort) =
    bufCapStrict ()
    let page = pageAllocK ()
    if kIsNull page || hvSoundStreams port = 0 then
        if not (kIsNull page) then pageFreeK page
        vioBackendSend up slot VIO_CODE_FAILED
    else
        kZero page 4096<bytes>
        let chain = kAdd page 256<bytes>
        let scratch = kAdd page 512<bytes>
        let streams = [| for pipe in [port.Play; port.Mix] do
                             match pipe with Some p -> yield soundStream false p | None -> ()
                         match port.Capture with Some p -> yield soundStream true p | None -> () |]
        let command = Recv ring
        let controller = { Port = port; Draining = false }
        let mutable paused = 0
        let mutable live = true
        let mutable deadline = deadlineNever
        let mutable events = command
        let stop input forget =
            let mutable active = false
            for s in streams do
                if s.Input = input then
                    active <- active || s.Phase = running
                    if forget && s.Phase = running then s.Phase <- prepared
                    soundCancel s forget
            not active || soundCommand controller (audCmdStop ||| (if input then 1 else 0))
        let stopAll forget =
            let drained = soundAwaitDrain controller
            let playback = stop false forget
            let capture = stop true forget
            drained && playback && capture
        vioBackendSend up slot VIO_CODE_READY
        while live do
            let x = syncUntil events deadline
            events <- command
            let m = hvRingUnpack x
            if m <> 0 then
                let q = msgReadI64 m 0
                if q >= 0 && q < 4 then bqSetup (soundQueue page q) m
                msgRelease m
            elif vioIsPauseControl x then
                // Stop the physical stream before acknowledging a hold.
                // Cancel incomplete host periods, but keep the logical
                // stream running so thaw can accept the guest's next period.
                let wasPaused = paused <> 0
                if not wasPaused && x &&& 0xF000 = VIO_CODE_FREEZE then live <- stopAll false
                if live then paused <- vioBackendPause up slot paused x
                if live && wasPaused && paused = 0 then
                    for direction = 0 to 1 do
                        let input = direction = 1
                        if soundOtherRunning streams -1 input then
                            let restarted = soundCommand controller (audCmdStart ||| direction)
                            for s in streams do
                                if s.Input = input && s.Phase = running then
                                    if restarted then soundArm s
                                    else s.Phase <- prepared
            elif x = VIO_CODE_RESET then
                live <- stopAll true
                if live then
                    for s in streams do s.Phase <- 0
                    kZero page 4096<bytes>
                    paused <- paused &&& ~~~VIO_PAUSE_VM
                    vioBackendSend up slot VIO_CODE_RESET_DONE
            elif x &&& 0xF000 = VIO_CODE_DISABLE then
                let q = x &&& 0xFF
                if q = playQueue || q = captureQueue then live <- stop (q = captureQueue) true
                if live then
                    if q >= 0 && q < 4 then kZero (soundQueue page q) (BQ_SIZE * 1<bytes>)
                    vioBackendSend up slot (VIO_CODE_DISABLED ||| (q <<< 4))
            elif x = RING_CLOSED || x = VIO_CODE_EXIT then live <- false
            deadline <- deadlineNever
            if live then
                let mutable irqs = 0
                if paused = 0 then
                    for q = playQueue to captureQueue do
                        if soundData (soundQueue page q) chain scratch streams (q = captureQueue) then irqs <- irqs ||| (1 <<< q)
                    irqs <- irqs ||| soundControl controller page chain scratch streams
                for s in streams do
                    let q = if s.Input then captureQueue else playQueue
                    if paused = 0 && s.Phase = running then soundDispatch s
                    if paused = 0 then
                        if soundFinish (soundQueue page q) chain scratch s true then irqs <- irqs ||| (1 <<< q)
                        if s.Count > 0 && (s.Pending.[s.First].Sent || s.Pending.[s.First].Handle = 0) then
                            if s.Phase = running && not s.Input && not (deadlinePassed s.ReturnAt) then
                                deadline <- deadlineEarliest deadline s.ReturnAt
                            elif s.Pending.[s.First].Sent then
                                events <- Choose(events, EndpointReadable s.Pipe.Complete)
                            else deadline <- deadlineInUs 0L<us>
                if paused = 0 then
                    for q = 0 to captureQueue do
                        if q <> 1 && bqHasWork (soundQueue page q) = 1 then deadline <- deadlineInUs 0L<us>
                    vioBackendQueuesUsed up slot irqs
        stopAll true |> ignore
        for s in streams do soundFinish (soundQueue page (if s.Input then captureQueue else playQueue)) chain scratch s false |> ignore
        pageFreeK page
        vioBackendSend up slot VIO_CODE_GONE
