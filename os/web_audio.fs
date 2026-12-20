module WebAudio

// Only this process holds the HDA control endpoint. The launch capability
// introduces a fresh, playback-only pair for each browser. A retired browser
// cannot leave stale samples for its successor or issue device commands.
type Factory = private { Introduce: SendEndpoint }
type Port = private { Submit: SendEndpoint; Clock: RecvEndpoint; mutable Serial: int }
type private Lane = { Input: RecvEndpoint; Progress: SendEndpoint }

let private reclaim (audio: AudioClient) =
    let rx = audio.Play.Complete
    let mutable h = endpointTryRecv rx
    while h > 0 do
        let taken = pcmTakeBuf rx h
        if taken > 0 then bufRelease taken
        h <- endpointTryRecv rx

let private command (audio: AudioClient) cmd =
    if endpointTrySend audio.Control cmd <> 1 then false
    else
        let ack = syncUntil (endpointRecvEvent audio.Ack) (deadlineInMs 500L<ms>)
        if ack < 0 then endpointCloseSend audio.Control |> ignore
        ack = cmd + 32768

// Completion of a PCM buffer means it is *queued* for DMA, not audible.
// Report the driver's measured playback cursor rather than buffer returns.
let private report (audio: AudioClient) lane serial =
    if endpointTrySend audio.Control audCmdStatus <> 1 then false
    else
        let rx = audio.Status
        let raw = syncUntil (endpointRecvEvent rx) (deadlineInMs 250L<ms>)
        let h = if raw > 0 then pcmTakeBuf rx raw else 0
        if h = 0 then false
        else
            let p = bufAddrPtr h
            let frames = kRd64 p (AS_FRAMES * 8<bytes>)
            let gaps = int (kRd64 p (AS_UNDERRUNS * 8<bytes>))
            bufRelease h
            endpointTrySend4 lane.Progress serial (int frames) (int (frames >>> 32)) gaps >= 0

let private serve (audio: AudioClient, inbox) =
    bufCapStrict ()
    let lanes = Array.create 16 { Input = 0L<recvendpoint>; Progress = 0L<sendendpoint> }
    let mutable selected = -1
    let mutable active = -1
    let mutable serial = 0
    let mutable periods = 0
    let mutable factory = true
    let mutable due = deadlineNever
    let mutable live = 0
    let listen () =
        let mutable events = if factory then Wrap(endpointRecvEvent inbox, fun v -> selected <- -1; v) else Never
        let watch i = Wrap(endpointRecvEvent lanes.[i].Input, fun v -> selected <- i; v)
        for i = 0 to lanes.Length - 1 do
            if lanes.[i].Input <> 0L<recvendpoint> then events <- Choose(events, watch i)
        events
    let mutable wait = listen ()
    let stop failed =
        if active >= 0 then
            if failed then endpointTrySend4 lanes.[active].Progress serial 0 0 -1 |> ignore
            command audio audCmdStop |> ignore
            reclaim audio
            active <- -1
            due <- deadlineNever
    while factory || live > 0 do
        let word = syncUntil wait due
        if word <> NOT_READY then
            if selected < 0 then
                if word = ENDPOINT_CLOSED then factory <- false
                else
                    let struct (ok, _, req, rep) = endpointTryRead3 inbox
                    if ok = 1 then
                        let struct (tx, rx) = endpointAccept inbox req rep
                        if tx <> 0L<sendendpoint> then
                            let mutable slot = 0
                            while slot < lanes.Length && lanes.[slot].Input <> 0L<recvendpoint> do slot <- slot + 1
                            // Do not let the producer publish grants to a
                            // still-revocable, pending introduction.
                            if slot < lanes.Length && endpointTrySend tx 1 = 1 then
                                lanes.[slot] <- { Input = rx; Progress = tx }
                                live <- live + 1
                            else
                                endpointCloseRecv rx |> ignore
                                endpointCloseSend tx |> ignore
                wait <- listen ()
            elif word = ENDPOINT_CLOSED then
                if active = selected then stop false
                endpointCloseSend lanes.[selected].Progress |> ignore
                lanes.[selected] <- { Input = 0L<recvendpoint>; Progress = 0L<sendendpoint> }
                live <- live - 1
                wait <- listen ()
            elif word = 0 then
                if active = selected then stop false
            elif word < bufMax then
                // A new playback epoch supersedes all old pre-roll and DMA.
                stop (active <> selected)
                active <- selected
                serial <- word
                periods <- 0
            else
                let h = pcmTakeBuf lanes.[selected].Input word
                if h > 0 then
                    if active <> selected then bufRelease h
                    elif bufLen h <> audPeriodBytes || pcmSendBuf audio.Play.Submit h <> 1 then
                        bufRelease h
                        stop true
                    elif periods < audPeriods then
                        periods <- periods + 1
                        if periods = audPeriods then
                            if command audio audCmdStart then due <- deadlineInMs 0L<ms>
                            else stop true
        if deadlinePassed due then
            reclaim audio
            if report audio lanes.[active] serial then due <- deadlineInMs 15L<ms>
            else stop true

let grant client =
    let struct (ctl, tx, rx) = endpointCreate 64
    let service =
        spawnWithEndpointWiring "web-audio" 0 (heapSize 1048576L<bytes>) 0L<bytes>
            (fun who ->
                let port = audioClientMove client who
                let incoming = endpointMoveRecv rx who false
                if audioClientWired port && incoming <> 0L<recvendpoint> then Some (port, incoming)
                else None) serve
    if service = 0L<procidentity> then
        endpointRevoke ctl |> ignore
        { Introduce = 0L<sendendpoint> }
    else { Introduce = tx }

let move factory who =
    let tx = endpointMoveSend factory.Introduce who true
    if tx = 0L<sendendpoint> then None else Some { Introduce = tx }

let delegatePort factory who =
    let struct (a, progress, clock) = endpointCreate 64
    let struct (b, submit, input) = endpointCreate 32
    let target = endpointMoveRecv clock who false
    let source = endpointMoveSend submit who false
    if target <> 0L<recvendpoint> && source <> 0L<sendendpoint> &&
       endpointIntroduce factory.Introduce 1 0 progress input then
        Some { Submit = source; Clock = target; Serial = 0 }
    else
        endpointRevoke a |> ignore
        endpointRevoke b |> ignore
        None

// Per-tab cursors share one delegated output. All calls on this side are
// nonblocking; an old tab cannot flush its replacement's epoch.
type Output = private {
    Port: Port; Serial: int; mutable Sent: int64; mutable Played: int64
    mutable Deadline: Deadline }

let stop output =
    if output.Port.Serial = output.Serial then endpointTrySend output.Port.Submit 0 |> ignore

let start (port: Port) =
    let serial = port.Serial % (bufMax - 1) + 1
    if port.Serial = 0 && endpointTryRecv port.Clock <> 1 then None
    elif endpointSendRoom port.Submit < 2 || endpointTrySend port.Submit serial <> 1 then None
    else
        port.Serial <- serial
        Some { Port = port; Serial = serial; Sent = 0L; Played = 0L; Deadline = deadlineInMs 1000L<ms> }

let sent output = output.Sent
let played output = output.Played
let hungry output = output.Sent - output.Played < int64 ((audPeriods + 4) * pcmPeriodFrames)

let submit output h =
    let port = output.Port
    if output.Serial <> port.Serial || endpointSendRoom port.Submit < 2 || pcmSendBuf port.Submit h <> 1 then
        bufRelease h
        false
    else
        output.Sent <- output.Sent + int64 pcmPeriodFrames
        if output.Sent = int64 (audPeriods * pcmPeriodFrames) then output.Deadline <- deadlineInMs 1000L<ms>
        true

// Negative = output lost, positive = discontinuity (restart from playhead).
let poll output =
    let mutable result = 0
    let mutable more = output.Serial = output.Port.Serial
    while more do
        let struct (serial, lo, hi, gaps) = endpointTryRecv4 output.Port.Clock
        if serial < 0 then
            more <- false
            if serial = ENDPOINT_CLOSED then result <- -1
        elif serial = output.Serial then
            if gaps < 0 then result <- -1
            else
                let n = (int64 hi <<< 32) ||| (int64 lo &&& 0xFFFFFFFFL)
                if n > output.Played then
                    output.Played <- min n output.Sent
                    output.Deadline <- deadlineInMs 1000L<ms>
                if gaps > 0 then result <- 1
    if output.Serial <> output.Port.Serial || deadlinePassed output.Deadline then -1 else result
