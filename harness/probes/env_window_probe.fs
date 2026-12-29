/// Adversarial probe for WindowProvider and WindowGuest over real endpoints. It
/// holds the native half of a wireWindow pair but only observes it: nothing here
/// answers as a compositor. The provider first contacts the native lane for a
/// valid Open, so that greeting separates accepted requests from refused ones,
/// and an accepted request then stays pending until cancelled or withdrawn.
/// One check instead plays a hostile provider towards the guest adapter.
module EnvWindowProbe

// Guest modes.
[<Literal>]
let private CancelPending = 0
[<Literal>]
let private WithdrawPending = 1

// Guest reports. Anything from GuestFailed up is a numbered failure.
[<Literal>]
let private Blocking = 1
[<Literal>]
let private GuestPassed = 2
[<Literal>]
let private GuestFailed = 10

[<Literal>]
let private ImageBytes = 16384 // 64 x 64 XRGB

let private step name ok =
    if not ok then putS ("[ENV-WINDOW] FAIL " + name + "\n")
    ok

// ---- host side ---------------------------------------------------------------

type private Session =
    { Native: GpuServerPort
      Server: WindowProvider.Server
      Port: Launch.Port
      Tx: SendEndpoint
      Rx: RecvEndpoint
      mutable Greetings: int
      mutable Records: int
      mutable Answer: int option
      mutable Garbled: bool }

/// Drain the native request lane without answering. True once it has closed.
let private observe (s: Session) =
    let rx = gpuServerReq s.Native
    let mutable word = endpointTryRecv rx
    while word >= 0 do
        if word = 0 then s.Greetings <- s.Greetings + 1
        else
            s.Records <- s.Records + 1
            // A null destination skips the body and drops its attachment.
            endpointReadRecordBuf rx kptrNull (word * 1<bytes>) |> ignore
        word <- endpointTryRecv rx
    word = ENDPOINT_CLOSED

let private nativeSaw (s: Session) greetings =
    observe s |> ignore
    s.Greetings = greetings && s.Records = 0

/// Serve the provider, plus an extra event, until ready or out of time.
let private pumpWith (s: Session) (extra: Event) (ready: unit -> bool) (budget: int64<ms>) =
    let deadline = deadlineInMs budget
    let mutable finished = ready ()
    while not finished && not (deadlinePassed deadline) do
        let events = ResizeArray<Event>()
        WindowProvider.addRequests s.Server events // adds nothing once closed
        let mutable next = Never
        for i = events.Count - 1 downto 0 do next <- Choose (events.[i], next)
        syncUntil (Choose (extra, next)) (deadlineEarliest deadline (deadlineInMs 10L<ms>)) |> ignore
        finished <- ready ()
    finished

let private pump s ready budget = pumpWith s Never ready budget

let private closes (s: Session) =
    pump s (fun () -> WindowProvider.closed s.Server) 2000L<ms>

let private readAnswer (s: Session) =
    let length = endpointTryRecv s.Rx
    if length >= 0 then
        match WireIpc.receive s.Rx length with
        | None -> s.Garbled <- true
        | Some frame ->
            match EnvWindow.ResponseCodec.tryDecode frame with
            | Some (EnvWindow.Response.Reply value) -> s.Answer <- Some value
            | _ ->
                // There is no surface, so even a valid event is wrong here.
                WireIpc.discard frame
                s.Garbled <- true

// The provider answered, or gave up on the connection.
let private decided (s: Session) () =
    readAnswer s
    s.Garbled || s.Answer.IsSome || WindowProvider.closed s.Server

/// Exactly this reply arrives, on a connection that stays open.
let private answers (s: Session) (value: int) =
    pump s (decided s) 2000L<ms> |> ignore
    let answer = s.Answer
    s.Answer <- None
    not s.Garbled && answer = Some value && not (WindowProvider.closed s.Server)

let private send (s: Session) (frame: Wire.Frame) =
    WireIpc.trySend s.Tx (endpointReceiverForSend s.Tx) frame

let private request (s: Session) (message: Graphics.Request) =
    send s (Graphics.RequestCodec.encode message)

let private window width height placement : Graphics.OpenWindow =
    { W = width; H = height; Flags = COMP_F_OPAQUE; X = 0; Y = 0; Placement = placement }

/// A valid Open passes: the provider greets the native lane once, and holds the
/// request itself back until that greeting is answered.
let private opens (s: Session) =
    request s (Graphics.Open (window 320 200 0))
    && pump s (fun () -> observe s |> ignore; s.Greetings > 0) 2000L<ms>
    && nativeSaw s 1

let private isOpen (s: Session) =
    not (WindowProvider.closed s.Server)
    && endpointSendRoom s.Tx > 0
    && endpointSendRoom (gpuServerResp s.Native) > 0
    && endpointSendRoom (gpuServerOutput s.Native) > 0

/// Every lane is gone, on the guest side and on the native side.
let private isTornDown (s: Session) =
    WindowProvider.closed s.Server
    && endpointSendRoom s.Tx = ENDPOINT_CLOSED
    && endpointTryRecv s.Rx = ENDPOINT_CLOSED
    && observe s
    && endpointSendRoom (gpuServerResp s.Native) = ENDPOINT_CLOSED
    && endpointSendRoom (gpuServerOutput s.Native) = ENDPOINT_CLOSED

/// Run one check on a fresh connection. Its withdrawal is always checked too.
let private session name (check: Session -> bool) =
    let struct (client, native) = wireWindow "env-window-probe" 0 0 true
    if not (gpuPortAvailable client) then step (name + ": native pair") false
    else
        match WindowProvider.openPort client with
        | None ->
            gpuClosePort client
            gpuCloseServerPort native
            step (name + ": openPort") false
        | Some server ->
            let port : Launch.Port = WindowProvider.port server
            let struct (tx, rx) = WireIpc.endpoints port.Channel
            let s =
                { Native = native; Server = server; Port = port; Tx = tx; Rx = rx
                  Greetings = 0; Records = 0; Answer = None; Garbled = false }
            let passed = step (name + ": lanes not open") (isOpen s) && step name (check s)
            port.Withdraw ()
            let gone = step (name + ": teardown") (isTornDown s)
            port.Withdraw () // idempotent
            gpuCloseServerPort native
            passed && gone

// ---- hostile requests --------------------------------------------------------

/// Refused with this reply before the native lane hears anything. The same
/// connection then still accepts a valid Open, so the refusal was specific.
let private refuses (s: Session) message value =
    request s message && answers s value && nativeSaw s 0 && opens s

let private refused name message value = session name (fun s -> refuses s message value)

/// Not a request at all: the whole connection is retired, without an answer.
let private poisons name (inject: Session -> bool) =
    session name (fun s ->
        inject s && closes s && nativeSaw s 0 && endpointTryRecv s.Rx = ENDPOINT_CLOSED)

let private malformed () =
    let good = Graphics.RequestCodec.encode (Graphics.Open (window 320 200 0))
    // The words of a valid Open under another header or length.
    let altered abi id words =
        let frame = Wire.create abi id words
        for i = 0 to words - 1 do Wire.put frame i (Wire.word good i)
        frame
    let abi = Wire.abi good
    let id = Wire.id good
    let words = Wire.count good
    // A bare zero is the native greeting, which a guest must not relay.
    poisons "raw greeting" (fun s -> endpointTrySend s.Tx 0 = 1)
    && poisons "oversized record" (fun s -> endpointTrySend s.Tx 68 = 1)
    && poisons "truncated open" (fun s -> send s (altered abi id (words - 1)))
    && poisons "wrong ABI" (fun s -> send s (altered (abi ^^^ 1L) id words))
    && poisons "unknown operation" (fun s -> send s (altered abi 0x7FFF words))

let private badOpen name width height placement =
    refused name (Graphics.Open (window width height placement)) -1

let private badGeometry () =
    badOpen "zero size" 0 0 0
    && badOpen "negative size" -1 200 0
    // width * height * 4 wraps to 0 in 32 bits.
    && badOpen "wrapping size" 65536 65536 0
    && badOpen "largest size" 0x7FFFFFFF 0x7FFFFFFF 0
    // Exactly 61440 bytes: the largest image that is still too small.
    && badOpen "small-lane size" 128 120 0
    && badOpen "popup placement" 320 200 1

// ---- buffers and authority ---------------------------------------------------

let private withBuffer (f: int -> bool) =
    let h = bufAlloc ImageBytes
    if h = 0 then step "buffer allocation" false
    else
        bufFill h 0 ImageBytes 0x5A
        let ok = f h
        // Only our own reference may be left, whatever happened to the lane.
        let sole = step "buffer reference leaked" (bufRefs h = 1)
        bufRelease h
        ok && sole

let private present h =
    let frame : Graphics.Frame =
        { Sid = 0; Serial = 1; Stride = 256; Dx = 0; Dy = 0; Dw = 0; Dh = 0; Image = WireIpc.share h }
    Graphics.Present frame

let private candidate h =
    let frame : Graphics.CandidateFrame =
        { Sid = 0; Serial = 1; Lease = 1L; Caret = 0L; Width = 64; Height = 64; Image = WireIpc.share h }
    Graphics.Candidate frame

// The reference must be back before teardown could have dropped it.
let private refusedImage name message =
    withBuffer (fun h ->
        session name (fun s -> refuses s (message h) 0 && step "refused image kept" (bufRefs h = 1)))

let private forbidden () =
    refused "window factory" (Graphics.Create (window 320 200 -1)) -1
    && refused "popup" (Graphics.Create (window 320 200 1)) -1
    && refused "brightness" (Graphics.Brightness 50) -1
    && refused "relative pointer" (Graphics.RelativePointer (0, 1, 1)) 0
    && refusedImage "candidate" candidate
    && refusedImage "present without a window" present

/// A frame queued behind a pending Open is dropped by the withdrawal, with its
/// reference, and never published. The dead connection takes no other frame.
let private withdrawnFrame () =
    withBuffer (fun h ->
        session "withdrawn frame" (fun s ->
            let queued = opens s && request s (present h) && bufRefs h = 2
            s.Port.Withdraw ()
            step "frame not queued" queued
            && step "queued reference kept" (bufRefs h = 1)
            && step "send after withdrawal" (not (request s (present h)) && bufRefs h = 1)
            && nativeSaw s 1))

/// The kernel refuses a released handle without disturbing the lane, which then
/// still carries a live buffer to the provider.
let private staleFrame () =
    withBuffer (fun live ->
        session "stale frame" (fun s ->
            let stale = bufAlloc 4096
            if stale <> 0 then bufRelease stale
            step "stale handle still valid" (stale <> 0 && bufValid stale = 0)
            && step "stale handle sent" (not (request s (present stale)))
            && step "lane lost after stale handle" (request s (present live) && bufRefs live = 2)
            && answers s 0
            && bufRefs live = 1
            && nativeSaw s 0))

/// The native window goes away while the guest's Open is pending.
let private nativeClose () =
    session "native close" (fun s ->
        let pending = opens s && not (pump s (decided s) 200L<ms>) && isOpen s
        gpuCloseServerPort s.Native
        step "open not pending" pending && closes s && endpointSendRoom s.Tx = ENDPOINT_CLOSED)

// ---- guest process -----------------------------------------------------------

// Scalars only: this record is copied to another heap.
type private Wiring =
    { GuestTx: SendEndpoint
      GuestRx: RecvEndpoint
      Report: SendEndpoint
      Mode: int }

let private retires (instance: Launch.Instance) =
    let deadline = deadlineInMs 3000L<ms>
    let mutable retired = instance.Retired ()
    while not retired && not (deadlinePassed deadline) do
        syncUntil Never (deadlineInMs 10L<ms>) |> ignore
        retired <- instance.Retired ()
    retired

/// Cancel the adapter while a request is outstanding: its waiter must wake.
let private cancelPending (port: GpuPort) width height (instance: Launch.Instance) =
    let struct (sendToken, replyToken, _) = gpuPortTokens port
    let tx = sendToken * 1L<sendendpoint>
    let reply = endpointRecvEvent (replyToken * 1L<recvendpoint>)
    let frame = Graphics.RequestCodec.encode (Graphics.Open (window width height 0))
    if not (WireIpc.trySend tx (endpointReceiverForSend tx) frame) then GuestFailed + 3
    elif syncUntil reply (deadlineInMs 500L<ms>) <> NOT_READY then GuestFailed + 4
    else
        instance.Cancel ()
        if syncUntil reply (deadlineInMs 3000L<ms>) <> ENDPOINT_CLOSED then GuestFailed + 5
        elif not (retires instance) then GuestFailed + 6
        else GuestPassed

/// The host withdraws the port during a blocking call. The call must fail well
/// before its own 12 s timeout, and the adapter must end without a Cancel.
let private withdrawPending (client: GpuClient) width height (instance: Launch.Instance) report =
    let limit = deadlineInMs 8000L<ms>
    endpointTrySend report Blocking |> ignore
    let sid = createWindow client width height COMP_F_OPAQUE 0 0 false
    if sid <> -1 then GuestFailed + 7
    elif deadlinePassed limit then GuestFailed + 8
    elif gpuClientAvailable client then GuestFailed + 9
    elif not (retires instance) then GuestFailed + 10
    else GuestPassed

let private exercise (w: Wiring) =
    match WindowGuest.connect WindowGuest.role (WireIpc.pair<unit> w.GuestTx w.GuestRx) with
    | None -> GuestFailed
    | Some (port, width, height, (instance: Launch.Instance)) ->
        let client = gpuOpen port // answered by the local adapter
        let result =
            if width <= 0 || height <= 0 then GuestFailed + 1
            elif not (gpuClientAvailable client) then GuestFailed + 2
            elif w.Mode = CancelPending then cancelPending port width height instance
            else withdrawPending client width height instance w.Report
        gpuClose client
        instance.Cancel ()
        result

let private guest (w: Wiring) =
    endpointTrySend w.Report (exercise w) |> ignore
    endpointCloseSend w.Report |> ignore

type private Inbox = { mutable Last: int }

let private converse (s: Session) (reports: RecvEndpoint) mode =
    let inbox : Inbox = { Last = NOT_READY }
    let arrival = Wrap (endpointRecvEvent reports, fun word -> inbox.Last <- word; 1)
    let next () =
        inbox.Last <- NOT_READY
        pumpWith s arrival (fun () -> inbox.Last <> NOT_READY) 20000L<ms> |> ignore
        inbox.Last
    let first = next ()
    let last =
        if mode = WithdrawPending && first = Blocking then
            // The greeting proves that the guest's Open is in and unanswered.
            let pending = pump s (fun () -> observe s |> ignore; s.Greetings > 0) 2000L<ms>
            s.Port.Withdraw ()
            let report = next ()
            if step "guest request not pending" pending then report else GuestFailed
        else first
    if last <> GuestPassed then
        putS "[ENV-WINDOW] guest report "; putd last; nl ()
    last = GuestPassed

/// A provider that sends input before any Open. The key event is well formed, so
/// only the missing window makes it wrong. The adapter must end by itself, with
/// every lane closed and nothing delivered to the local client.
let private forgedInput () =
    // Sizes of the provider's own command and response lanes.
    let struct (commandCtl, request, commands) = endpointCreate 32
    let struct (responseCtl, responses, response) = endpointCreate 512
    let passed =
        // Consumes the guest halves, also on None.
        match WindowGuest.connect WindowGuest.role (WireIpc.pair<unit> request response) with
        | None -> step "forged input: connect" false
        | Some (port, _, _, (instance: Launch.Instance)) ->
            let client = gpuOpen port // answered by the local adapter
            let key =
                EnvWindow.Response.Event (COMP_EV_KEY_SIZE, int COMP_EV_KEY_HDR, int (COMP_EV_KEY_HDR >>> 32),
                                          0, 30, 1, 0, 1, 0, 0, 0) // surface 0, KEY_A down
            let ended =
                step "forged input: handshake"
                    (gpuClientAvailable client && endpointTryRecv commands = NOT_READY)
                && step "forged input: send"
                    (WireIpc.trySend responses (endpointReceiverForSend responses)
                        (EnvWindow.ResponseCodec.encode key))
                // A delivered event would yield its length here.
                && step "forged input: delivered or still open"
                    (syncUntil (endpointRecvEvent (windowEvents port)) (deadlineInMs 3000L<ms>) = ENDPOINT_CLOSED)
                && step "forged input: lanes"
                    (endpointTryRecv (windowReplies port) = ENDPOINT_CLOSED
                     && endpointTryRecv commands = ENDPOINT_CLOSED
                     && endpointSendRoom responses = ENDPOINT_CLOSED)
            // After a failure the adapter may still need the Cancel to end.
            if not ended then instance.Cancel ()
            let retired = step "forged input: adapter not retired" (retires instance)
            instance.Cancel () // idempotent; also frees the cancel lane
            gpuClose client
            ended && retired
    endpointRevoke commandCtl |> ignore
    endpointRevoke responseCtl |> ignore
    passed

let private connected name mode =
    session name (fun s ->
        let struct (ctl, report, reports) = endpointCreate 8
        let wire id =
            // connect moves the channel on to its adapter, so keep that right.
            let w =
                { GuestTx = endpointMoveSend s.Tx id true
                  GuestRx = endpointMoveRecv s.Rx id true
                  Report = endpointMoveSend report id false
                  Mode = mode }
            if w.GuestTx = 0L<sendendpoint> || w.GuestRx = 0L<recvendpoint> || w.Report = 0L<sendendpoint> then None
            else Some w
        let id = spawnWithEndpointWiring "env-window-guest" 0 (heapSize 8388608L<bytes>) 262144L<bytes> wire guest
        let started = step (name + ": spawn") (int64 id <> 0L)
        // A cancelled guest closes the provider without help from the host. Its
        // Open must have come through both adapters, and gone no further.
        let passed =
            started && converse s reports mode
            && step (name + ": provider still open") (closes s)
            && step (name + ": native lane") (nativeSaw s 1)
        s.Port.Withdraw () // releases a guest that is still waiting
        let retired = not started || step (name + ": guest not retired") (waitRetired id (deadlineInMs 20000L<ms>))
        endpointRevoke ctl |> ignore
        passed && retired)

/// False on any failure, which is logged. Needs a process with a positive serial.
let run () : bool =
    if bufMe () <= 0 then step "needs a process" false
    else
        malformed ()
        && badGeometry ()
        && forbidden ()
        && withdrawnFrame ()
        && staleFrame ()
        && nativeClose ()
        && forgedInput ()
        && connected "cancel while blocked" CancelPending
        && connected "withdraw while blocked" WithdrawPending
