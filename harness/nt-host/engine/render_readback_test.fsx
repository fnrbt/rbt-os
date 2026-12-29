
// ---- render_readback_test.sh: the tests, after the production code -----------
let present, readWrite, readOnly = 1L, 7L, 5L
let supervisorPage = 3L
let token, delegation, ticket, hwnd = 7, 4242L, 99L, 0x10020L
let child = page ()
let engine = page ()
let state = page ()  // the stopped application's registers
let request = page () // the executive's own
let commandVa = 0x8001500000L + 4096L - 64L // crosses a page
let outputVa = 0x8100000000L + 4096L - 20L  // sparse range, and unaligned pages
let serviceVa = 0x80017ff000L
for i in 0L .. 1L do mapPage child (0x8001500000L + i * 4096L) readOnly |> ignore
for i in 0L .. 66L do mapPage child (0x8100000000L + i * 4096L) readWrite |> ignore
for i in -1L .. 1L do mapPage child (serviceVa + i * 4096L) readWrite |> ignore
let hostPage = mapPage child 0x8000100000L readWrite // executive's range

let byteAt va = int (int64 (kRd64 (umLeafSlot child (va * 1L<userva>)) 0<bytes>) &&& umPageAddressMask) + int (va &&& 4095L)
let peek va n = Array.init n (fun i -> memory.[byteAt (va + int64 i)])
let poke va (data: byte[]) = data |> Array.iteri (fun i b -> memory.[byteAt (va + int64 i)] <- b)
let outputPages () = peek 0x8100000000L (67 * 4096)

let words (values: int list) = values |> List.toArray |> Array.collect System.BitConverter.GetBytes
/// A canonical Render/1 frame: header, payload, then zero padding.
let envelope payload total =
    Array.concat [ words [0x31444e52; payload; 0; 0]; Array.create payload 0xA5uy; Array.zeroCreate (total - 16 - payload) ]
let pattern n = Array.init n (fun i -> byte (i * 7 + i / 251 + 1))
let result (data: byte[]) w h =
    let r = bufAllocTry data.Length
    data |> Array.iteri (fun i b -> memory.[int (buf r).Pages.[i / 4096] + i % 4096] <- b)
    (buf r).Meta.[0] <- w
    (buf r).Meta.[1] <- h
    r
let answering kind (data: byte[]) w h (_: byte[]) =
    Some (struct (kind, (if data.Length = 0 then 0 else result data w h)))

let execution : UserProcess.DelegatedThread = { State = state; Ticket = ticket; Served = false }
let childProcess : UserProcess.DelegatedChild = { Live = true; Serial = delegation }
let thread : EngineThread =
    { Execution = execution; ThreadSlot = 0; ThreadFrame = 0L; ThreadRecord = kptrNull; ThreadGs = 0L<userva> }
let app : EngineApp =
    { AppProcess = childProcess; AppChild = child; AppSource = kptrNull; AppRoot = kptrNull; AppDirectory = kptrNull
      AppEnd = 0; EngineEnd = 0; AppThreads = [| Some thread |]; AppMode = AppDesktop; AppOverlay = kptrNull
      AppTurn = 0L; AppExtended = 0L; AppClock = kptrNull; AppMetrics = None }
let mutable apps : EngineApps = { AppSupervisor = Some 1; AppTable = [| Some app |]; EngineMetrics = None }
let mutable lane = Lane()

let reset () =
    lane <- Lane()
    lane.Answer <- answering Render.readback (pattern 64) 0 0
    spaces.[1] <- Some { Token = token; Tables = child; Delegation = delegation }
    renders.[1] <- Some (Render.createDeferred (Render.create lane lane))
    exited.[1] <- 0
    active <- token
    UmSection.root <- child
    surface <- struct (token, 77, 32, 16)
    app.AppMode <- AppDesktop
    app.AppThreads.[0] <- Some thread
    apps.AppTable.[0] <- Some app
    childProcess.Live <- true
    // Not measuring, as in a new staging page and the host that finds it so.
    kWr64 renderPage metricsEnabledOff 0L
    apps <- { apps with EngineMetrics = None }
    timestamps <- 0
    lostReply <- false
    wire.Clear() |> ignore
    lostChunk <- -1
    submitted <- 0
    sentBytes <- 0L
    blocked <- 0
    blockedMs <- 0L
    shown <- 0
    copies <- 0
    for i in 0L .. 66L do
        protect child (0x8100000000L + i * 4096L) readWrite
        System.Array.Fill(memory, 0xCCuy, byteAt (0x8100000000L + i * 4096L), 4096)
    for i in 0L .. 1L do protect child (0x8001500000L + i * 4096L) readOnly
    poke commandVa (envelope 110 128)
    execution.Ticket <- ticket
    execution.Served <- false
    // What the executive resolved: ticket, surface, extent and window.
    kWr64 request 40<bytes> ticket
    kWr64 request 32<bytes> 77L
    kWr64 request 24<bytes> 32L
    kWr64 request 64<bytes> 16L
    kWr64 request 72<bytes> hwnd

let stop (nr: int64) window commands lengths output =
    kWr64 state 0<bytes> nr
    kWr64 state 80<bytes> window
    kWr64 state 24<bytes> commands
    kWr64 state 64<bytes> lengths
    kWr64 state 72<bytes> output
    execution.Served <- false
let lengths (commands: int) (output: int) = (int64 output <<< 32) ||| int64 commands
let readback commands output = stop 0x71000006L hwnd commandVa (lengths commands output) outputVa

pager <- submitRender
let call () = renderCall () apps child renderPage request

let expectAt status sent name =
    let before = outputPages ()
    let held = liveBuffers ()
    let got = call ()
    check (got = status) (sprintf "%s: status %d, not %d" name got status)
    check (submitted = sent) (sprintf "%s: %d submissions, not %d" name submitted sent)
    check (outputPages () = before) (name + ": wrote output")
    check (liveBuffers () = held) (name + ": leaked a buffer")
    check (shown = 0) (name + ": presented")
let badArgument, failedCall, noStop = -22L, -5L, -1L

/// Set up a good readback, spoil one thing, and expect a refusal without any output.
let refuse status sent name spoil =
    reset ()
    readback 128 64
    spoil ()
    expectAt status sent name

let succeed bytes output name =
    reset ()
    let data = pattern bytes
    let mutable seen = [||]
    lane.Answer <- fun commands ->
        seen <- commands
        answering Render.readback data 0 0 commands
    stop 0x71000006L hwnd commandVa (lengths 128 bytes) output
    let before = outputPages ()
    let start = int (output - 0x8100000000L)
    let held = liveBuffers ()
    check (call () = 0L) (name + ": refused")
    let expected = Array.copy before
    Array.blit data 0 expected start bytes
    check (outputPages () = expected) (name + ": wrong bytes, or bytes outside the output")
    check (seen = envelope 110 128) (name + ": wrong commands")
    check (shown = 0 && submitted = 1 && liveBuffers () = held) (name + ": presented, resubmitted or leaked")

succeed 4 0x8100000000L "smallest"
succeed 64 outputVa "across a page"
succeed 64 0x8100000001L "unaligned"
succeed 4096 0x8100001000L "one page"
succeed 262144 outputVa "largest"
succeed 262144 0x8100000000L "largest, aligned"
// The copy goes straight from the result to the guest: one piece per span.
succeed 8192 0x8100000000L "direct"
check (copies = 2 + 2) "an extra copy of the result"

// A window without a surface submits with all zeros.
reset ()
for off in [32<bytes>; 24<bytes>; 64<bytes>] do kWr64 request off 0L
readback 128 64
check (call () = 0L && peek outputVa 64 = pattern 64 && shown = 0) "readback without a surface"

// One stop is one submission.
expectAt noStop 1 "a spent stop"

// Lengths. Each is refused before anything is staged or sent.
for commands, output in [24, 64; 0, 64; 126, 64; 1028, 64; 4194304, 64; -4, 64
                         // An output of 1 is the deferred bit of a plain submission.
                         128, 0; 128, 1; 128, 2; 128, 66;128, 262148; 128, -4; 128, 0x40000000] do
    refuse badArgument 0 (sprintf "lengths %d %d" commands output) (fun () ->
        stop 0x71000006L hwnd commandVa ((int64 output <<< 32) ||| (int64 commands &&& 0xffffffffL)) outputVa)
reset ()
poke commandVa (envelope 1008 1024)
readback 1024 64
check (call () = 0L) "largest commands"

// The caller: its ticket, window, mode, root and surface.
refuse noStop 0 "wrong ticket" (fun () -> kWr64 request 40<bytes> (ticket + 1L))
refuse noStop 0 "no ticket" (fun () -> kWr64 request 40<bytes> 0L)
refuse noStop 0 "another syscall" (fun () -> kWr64 state 0<bytes> 0x71000005L)
refuse noStop 0 "a legacy application" (fun () -> app.AppMode <- AppLegacy)
refuse noStop 0 "a revoked child" (fun () -> childProcess.Live <- false)
refuse badArgument 0 "a window that was not checked" (fun () -> kWr64 state 80<bytes> (hwnd + 0x10000L))
refuse badArgument 0 "no window" (fun () ->
    kWr64 state 80<bytes> 0L
    kWr64 request 72<bytes> 0L)
refuse badArgument 0 "half a surface" (fun () -> kWr64 request 24<bytes> 0L)
refuse failedCall 0 "another surface" (fun () -> kWr64 request 32<bytes> 78L)
refuse failedCall 0 "a surface of another root" (fun () -> surface <- struct (token + 1, 77, 32, 16))
refuse failedCall 0 "another root is active" (fun () -> UmSection.root <- engine)
refuse failedCall 0 "another child is active" (fun () -> active <- token + 1)
refuse failedCall 0 "another delegation" (fun () ->
    spaces.[1] <- Some { Token = token; Tables = child; Delegation = delegation + 1L })
refuse failedCall 0 "no lane" (fun () -> renders.[1] <- None)

// Destination and source ranges.
let output name va bytes spoil =
    refuse failedCall 0 ("output " + name) (fun () ->
        stop 0x71000006L hwnd commandVa (lengths 128 bytes) va
        lane.Answer <- answering Render.readback (pattern bytes) 0 0
        spoil ())
output "null" 0L 64 ignore
output "negative" -4096L 64 ignore
output "wraps" 0x7fffffffffffffe0L 64 ignore
output "in the executive" 0x8000100000L 64 ignore
output "on the service page" serviceVa 64 ignore
output "ends on the service page" (serviceVa - 32L) 64 ignore
output "spans the service page" (serviceVa - 64L) 8192 ignore
output "runs off its mapping" (0x8100000000L + 66L * 4096L) 8192 ignore
for hole in [0L; 1L; 33L; 64L] do
    let va = 0x8100000000L + hole * 4096L
    output (sprintf "read-only page %d" hole) outputVa 262144 (fun () -> protect child va readOnly)
    output (sprintf "absent page %d" hole) outputVa 262144 (fun () -> protect child va 0L)
    output (sprintf "supervisor page %d" hole) outputVa 262144 (fun () -> protect child va supervisorPage)
let source name va spoil =
    refuse failedCall 0 ("commands " + name) (fun () ->
        stop 0x71000006L hwnd va (lengths 128 64) outputVa
        spoil ())
source "null" 0L ignore
source "in the executive" 0x8000100000L ignore
source "absent second page" commandVa (fun () -> protect child 0x8001501000L 0L)
poke (serviceVa - 64L) (envelope 112 128)
source "reach the service page" (serviceVa - 64L) ignore

// The envelope: no grants, nothing presented, and commands that fill it.
for name, header in [ "magic", [0x31444e53; 112; 0; 0]; "a grant", [0x31444e52; 112; 1; 0]
                      "a presented texture", [0x31444e52; 112; 0; 5]; "short commands", [0x31444e52; 108; 0; 0]
                      "long commands", [0x31444e52; 113; 0; 0]; "negative commands", [0x31444e52; -1; 0; 0]
                      "wrapping commands", [0x31444e52; 0x7fffffff; 0; 0] ] do
    refuse failedCall 0 ("envelope with " + name) (fun () -> poke commandVa (words header))

// Padding: any nonzero byte is refused before it can cost the lane. The payload's
// own last byte, always nonzero here, is not padding.
for payload, total in [109, 128; 110, 128; 111, 128; 112, 128; 1005, 1024; 1008, 1024; 9, 28] do
    let name = sprintf "%d command bytes in %d" payload total
    let frame = envelope payload total
    reset ()
    poke commandVa frame
    readback total 64
    check (call () = 0L && peek outputVa 64 = pattern 64) (name + ": refused")
    for at in 16 + payload .. total - 1 do
        for value in [1uy; 0x80uy; 0xA5uy] do
            let name = sprintf "%s, byte %d = %d" name at value
            refuse failedCall 0 name (fun () ->
                poke commandVa (Array.updateAt at value frame)
                readback total 64)
            // The lane still serves a good frame.
            poke commandVa frame
            readback total 64
            check (lane.Open && call () = 0L && submitted = 1) (name + ": cost the lane")

// The result: its kind, exact length and lack of an extent.
let answer name reply = refuse failedCall 1 ("result " + name) (fun () -> lane.Answer <- reply)
answer "failed" (answering Render.failed [||] 0 0)
answer "without output" (answering Render.completed [||] 0 0)
answer "an image" (answering Render.image (pattern 64) 0 0)
answer "short" (answering Render.readback (pattern 60) 0 0)
answer "long" (answering Render.readback (pattern 68) 0 0)
answer "framed pixels" (answering Render.readback (pattern 64) 4 4)
answer "half an extent" (answering Render.readback (pattern 64) 0 4)
answer "never" (fun _ -> None)
check (not lane.Open) "a silent worker kept its lane"

// What changes while the worker runs is seen before the first byte is written.
let during name change =
    refuse failedCall 1 ("during the batch, " + name) (fun () ->
        stop 0x71000006L hwnd commandVa (lengths 128 262144) outputVa
        lane.Answer <- fun commands ->
            change ()
            answering Render.readback (pattern 262144) 0 0 commands)
during "the last page became read-only" (fun () -> protect child (0x8100000000L + 64L * 4096L) readOnly)
during "the child exited" (fun () -> exited.[1] <- token)
during "another root became active" (fun () -> UmSection.root <- engine)
during "the delegation changed" (fun () ->
    spaces.[1] <- Some { Token = token; Tables = child; Delegation = delegation + 1L })
during "the last chunk was lost" (fun () -> lostChunk <- 63)

// Plain submissions, straight after a readback, with that readback's R9.
let plain name reply frames =
    reset ()
    readback 128 64
    check (call () = 0L) (name + ": readback before it")
    check (kRd64 renderPage 48<bytes> = outputVa && kRd64 renderPage 64<bytes> = 64L) (name + ": nothing was staged")
    let before = outputPages ()
    let held = liveBuffers ()
    lane.Answer <- reply
    // Grants and a presented texture are its own business.
    poke commandVa (words [0x31444e52; 100; 1; 5])
    stop 0x71000002L hwnd commandVa 128L outputVa
    check (call () = 0L) (name + ": refused")
    check (kRd64 renderPage 48<bytes> = 0L && kRd64 renderPage 64<bytes> = 0L) (name + ": stale output staged")
    check (outputPages () = before && shown = frames && liveBuffers () = held) (name + ": wrong effect")
plain "plain frame" (answering Render.readback (pattern (32 * 16 * 4)) 32 16) 1
plain "plain image" (answering Render.image (pattern 4) 0 0) 1
plain "plain submission without a frame" (answering Render.completed [||] 0 0) 0
// A generic readback is still no frame, and lengths in R8's high half no output.
refuse failedCall 1 "generic result of a plain submission" (fun () -> stop 0x71000002L hwnd commandVa 128L outputVa)
refuse badArgument 0 "output length in a plain submission" (fun () -> stop 0x71000002L hwnd commandVa (lengths 128 64) outputVa)

// ---- syscall metrics --------------------------------------------------------
let mutable engineCounts = metricsExecCreate ()
let mutable appCounts = metricsAppCreate engineCounts delegation
/// The next application takes the slot, with counts of its own.
let install id =
    appCounts <- metricsAppCreate engineCounts id
    apps.AppTable.[0] <- Some { app with AppMetrics = Some appCounts }
/// Set up as reset does, in a new engine that measures.
let measure () =
    reset ()
    kWr64 renderPage metricsEnabledOff 1L
    engineCounts <- metricsExecCreate ()
    apps <- { apps with EngineMetrics = Some engineCounts }
    install delegation
/// End the application and vacate its slot, as the host does.
let destroy () =
    appDestroy (Option.get apps.AppTable.[0])
    apps.AppTable.[0] <- None
/// The application's counts before it did anything, beside the engine's current ones.
let fresh () = metricsAppCreate engineCounts delegation

/// The metric records logged since the last call.
let reported () =
    let lines = wire.ToString().Split('\n') |> Array.filter (fun line -> line.Contains("[NT-METRIC]"))
    wire.Clear() |> ignore
    lines
let snapshot (owner: int64) (last: int) (presents: int) (total: int) appItems gpuItems execItems =
    let head kind (n: int) = sprintf "[NT-METRIC] %s pid=5 id=%d root=7 end=%d presents=%d " kind owner last n
    [| head "app" presents + appItems; head "gpu" presents + gpuItems; head "exec" total + execItems |]
let expectReport name expected =
    let lines = reported ()
    check (lines = expected) (sprintf "%s: reported %A, not %A" name lines expected)

let feedbackWords = [metricsRootOff; metricsQueuedOff; metricsWaitsOff; metricsCyclesOff]
let feedback () = feedbackWords |> List.map (fun off -> kRd64 renderPage off)
let staleFeedback () = for off in feedbackWords do kWr64 renderPage off 90L

let countStop nr reason =
    stop nr hwnd 0L 0L 0L
    appCountStop (Option.get apps.AppTable.[0]) thread reason
/// The stopped application's syscall, then the executive's to render for it.
let serve () =
    appCountStop (Option.get apps.AppTable.[0]) thread 1
    match apps.EngineMetrics with
    | Some counts -> metricsExecCall counts 0x71L 0L
    | None -> ()
    call ()
let pixels = answering Render.readback (pattern (32 * 16 * 4)) 32 16
let draw fast reply =
    lane.Fast <- fast
    lane.Answer <- reply
    stop 0x71000002L hwnd commandVa 128L 0L
    serve ()
let drawOutput fast delay =
    lane.Fast <- fast
    lane.Delay <- delay
    lane.Answer <- answering Render.readback (pattern 64) 0 0
    readback 128 64
    serve ()

// Not measuring: the feedback words stay untouched, no time is taken, nothing is logged.
reset ()
check (not (metricsEnabled kptrNull) && not (metricsEnabled renderPage)) "measuring by default"
staleFeedback ()
check (draw false pixels = 0L && shown = 1 && drawOutput false 1L = 0L) "disabled: refused"
check (draw false (fun _ -> None) = failedCall) "disabled: a silent worker"
countStop 1L 1
destroy ()
check (feedback () = [90L; 90L; 90L; 90L] && timestamps = 0) "disabled: measured"
expectReport "disabled" [||]

// Every number is in one class, which depends on the kind of application.
for name, desktop, numbers, expected in
    [ "NT", true, [0L; 0xfffL], { fresh () with MetricNt = 2L }
      "GUI", true, [0x1000L; 0x10b0L; 0x10b1L; 0x1fffL], { fresh () with MetricGui = 4L }
      "doorbell", true, [0x71000000L], { fresh () with MetricBell = 1L }
      "render", true, [0x71000002L], { fresh () with MetricSubmit = 1L }
      "readback", true, [0x71000006L], { fresh () with MetricReadback = 1L }
      "park", true, [0x71000005L], { fresh () with MetricPark = 1L }
      "TCP, resource and unknown", true, [0x71000003L; 0x71000004L; 0x2000L; -1L], { fresh () with MetricOther = 4L }
      "legacy NT", false, [0L; 0xfffL], { fresh () with MetricNt = 2L }
      "legacy doorbell", false, [0x10b1L], { fresh () with MetricBell = 1L } ] do
    let counts = fresh ()
    for nr in numbers do metricsAppCall counts desktop nr
    check (counts = expected) (sprintf "%s syscalls: %A" name counts)

let execCounts = metricsExecCreate ()
for nr, op in [0x70L, 4L; 0x70L, 5L; 0x70L, 9L; 0x70L, 1L; 0x70L, 10L; 0x70L, 12L
               0x71L, 4L; 0x72L, 4L; 0x73L, 4L; 0x66L, 4L; 0x60L, 5L] do
    metricsExecCall execCounts nr op
check (execCounts = { ExecPresents = 0L; ExecProbe = 1L; ExecReload = 2L; ExecControl = 3L
                      ExecRender = 1L; ExecTcp = 1L; ExecResource = 1L; ExecOther = 2L }) "executive syscalls"
check (metricsWaitUs 7L 3 = 2L && metricsWaitUs 7L 0 = 0L) "cycles to microseconds"

// Only a syscall stop counts, by the application's own mode.
measure ()
for reason in [2; 3; 1] do countStop 0x10b1L reason
(Option.get apps.AppTable.[0]).AppMode <- AppLegacy
countStop 0x10b1L 1
check (appCounts = { fresh () with MetricGui = 1L; MetricBell = 1L }) "stops counted by reason and mode"
// Parks that the worker served are added once.
let workerPage = page ()
kWr64 workerPage asyncParkCalls 5L
let worker : EngineAsync = { AsyncPage = workerPage; AsyncApp = apps.AppTable.[0]; AsyncParksSeen = 2L }
asyncCountParks worker
asyncCountParks worker
check (appCounts.MetricPark = 3L) "parks of the worker"

// One application's life. Reports come at its 1st and 60th present, and at its end.
measure ()
staleFeedback ()
for nr in [0x12L; 0x1000L; 0x10b0L; 0x10b1L; 0x71000000L; 0x71000005L; 0x71000003L] do countStop nr 1
for nr, op in [0x70L, 4L; 0x70L, 5L; 0x70L, 9L; 0x70L, 1L; 0x72L, 0L; 0x73L, 0L; 0x60L, 0L] do
    metricsExecCall engineCounts nr op
let life last presents submits queued waits waitUs =
    snapshot delegation last presents presents
        (sprintf "nt=1 gui=3 submit=%d readback=1 bell=1 park=1 other=1" submits)
        (sprintf "queued=%d waits=%d wait_us=%d" queued waits waitUs)
        (sprintf "probe=1 reload=2 control=1 render=%d tcp=1 resource=1 other=1" (submits + 1))
// Queued, but nothing presented: a failure, no frame, a frame of another size, a readback.
check (draw true (answering Render.failed [||] 0 0) = failedCall) "measured failure"
check (draw true (answering Render.completed [||] 0 0) = 0L) "measured batch without a frame"
check (draw true (answering Render.readback (pattern 64) 4 4) = failedCall) "measured misfit"
check (drawOutput true 0L = 0L) "measured readback"
check (shown = 0 && feedback () = [0L; 0L; 0L; 0L]) "feedback left behind"
expectReport "before the first present" [||]
check (draw true pixels = 0L) "first present"
check (timestamps = 0) "timed a result that was ready"
expectReport "first present" (life 0 1 4 5 0 0)
lane.Delay <- 2L
check (draw false pixels = 0L && timestamps = 2) "a present that waits"
for i in 3 .. 59 do check (draw true pixels = 0L) (sprintf "present %d" i)
expectReport "presents 2 to 59" [||]
check (draw true pixels = 0L) "present 60"
expectReport "present 60" (life 0 60 63 64 1 2000)
// A timeout is a wait of the whole 10 s. It costs the lane, which then queues nothing.
check (draw false (fun _ -> None) = failedCall && draw false pixels = failedCall) "measured timeout"
expectReport "after the timeout" [||]
destroy ()
expectReport "the end" (life 1 60 65 65 2 10002000)

// A readback that waits is timed too.
measure ()
check (drawOutput false 1L = 0L && timestamps = 2) "a readback that waits"
check (appCounts = { fresh () with MetricReadback = 1L; MetricQueued = 1L; MetricWaits = 1L; MetricWaitCycles = 3000L })
      "counts of a readback that waits"

// Without a reply nothing is collected, and no later call finds what was staged.
measure ()
lostReply <- true
check (draw false pixels = failedCall && shown = 1) "a lost reply"
check (kRd64 renderPage metricsRootOff = 7L && appCounts = { fresh () with MetricSubmit = 1L }) "collected without a reply"
lostReply <- false
kWr64 request 32<bytes> 78L
check (draw true pixels = failedCall) "another surface, measured"
check (appCounts = { fresh () with MetricSubmit = 2L }) "stale feedback collected"
expectReport "after a lost reply" [||]

// Applications of one engine share only the executive's counts; a new engine starts over.
measure ()
for _ in 1 .. 2 do check (draw true pixels = 0L) "first application"
let firstCounts = appCounts
reported () |> ignore
install 4243L
check (draw true pixels = 0L) "second application"
expectReport "second application"
    (snapshot 4243L 0 1 3 "nt=0 gui=0 submit=1 readback=0 bell=0 park=0 other=0" "queued=1 waits=0 wait_us=0"
              "probe=0 reload=0 control=0 render=3 tcp=0 resource=0 other=0")
check (firstCounts = { fresh () with MetricRoot = 7L; MetricPresents = 2L; MetricSubmit = 2L; MetricQueued = 2L })
      "one application's counts changed another's"
measure ()
check (draw true pixels = 0L) "new engine"
expectReport "new engine"
    (snapshot delegation 0 1 1 "nt=0 gui=0 submit=1 readback=0 bell=0 park=0 other=0" "queued=1 waits=0 wait_us=0"
              "probe=0 reload=0 control=0 render=1 tcp=0 resource=0 other=0")

// ---- deferred draws ---------------------------------------------------------
// The mark is bit 32 of a plain submission's length. The worker here runs beside the
// client, on the modeled clock, and only while the client computes or waits.
let deferredMark = 1L <<< 32
/// A Render/1 frame that presents and exports nothing, with a number to tell it apart.
let drawing (number: int) total =
    let frame = envelope (total - 16) total
    System.BitConverter.GetBytes(number).CopyTo(frame, 16)
    frame
/// The same with an exported texture to present.
let presenting number =
    let frame = drawing number 128
    (words [1; 5]).CopyTo(frame, 8)
    frame
let numberOf (commands: byte[]) = System.BitConverter.ToInt32(commands, 16)

/// What the worker ran, latest first.
let mutable batches : byte[] list = []
let ran () = batches |> List.rev |> List.map numberOf
let good (commands: byte[]) =
    if System.BitConverter.ToInt32(commands, 12) <> 0 then pixels commands
    else answering Render.completed [||] 0 0 commands
let serveWith (reply: byte[] -> struct (int * int) option) =
    batches <- []
    lane.Answer <- fun commands ->
        batches <- commands :: batches
        reply commands

let queued () = (Option.get renders.[1]).Queued
/// One plain submission of these commands, with R8 as given.
let send (commands: byte[]) lengths =
    poke commandVa commands
    stop 0x71000002L hwnd commandVa lengths 0L
    serve ()
let deferDraw number = send (drawing number 128) (deferredMark ||| 128L)
let publish number = send (presenting number) 128L
/// The smallest unmarked batch: it returns nothing, but the client waits for it.
let fence number = send (drawing number 28) 28L
let readBack number =
    poke commandVa (drawing number 128)
    readback 128 64
    serve ()

/// Run one case on a new lane, then detach the lane as the child's exit does. Once the
/// worker has noticed, nothing is allocated, whatever the case left behind.
let deferredCase (start: unit -> unit) (name: string) (body: unit -> unit) =
    start ()
    serveWith good
    let held = liveBuffers ()
    body ()
    detachRender 1
    check (Option.isNone renders.[1] && not lane.Open) (name + ": the lane outlived its child")
    produce lane 1000000L
    if lane.Hung then endWorker lane
    check (liveBuffers () = held) (sprintf "%s: leaked %d buffers" name (liveBuffers () - held))

for start in [reset; measure] do
    deferredCase start "order" (fun () ->
        lane.Delay <- 5L
        let begun = clock
        for number in 1 .. 3 do check (deferDraw number = 0L) "a deferred draw failed"
        check (submitted = 3 && queued () = 3 && ran () = [] && clock = begun) "a deferred draw waited"
        // The present comes last, and only after every draw has succeeded.
        check (publish 4 = 0L && shown = 1 && ran () = [1 .. 4]) "present after deferred draws"
        check (queued () = 0 && clock - begun = 20L) "time of a present after deferred draws"
        for number in 5 .. 6 do check (deferDraw number = 0L) "a deferred draw after a present"
        check (fence 7 = 0L && ran () = [1 .. 7] && queued () = 0) "a fence returned early"
        check (deferDraw 8 = 0L) "a deferred draw after a fence"
        lane.Answer <- fun commands ->
            batches <- commands :: batches
            if numberOf commands = 9 then answering Render.readback (pattern 64) 0 0 commands else good commands
        check (readBack 9 = 0L && peek outputVa 64 = pattern 64 && ran () = [1 .. 9]) "readback after a deferred draw"
        check (submitted = 9 && shown = 1) "a deferred draw presented")

// The worker sees what the child had at the call, whatever it does to its memory later.
deferredCase reset "snapshot" (fun () ->
    lane.Delay <- 5L
    let before = liveBuffers ()
    check (deferDraw 1 = 0L && deferDraw 2 = 0L) "snapshots refused"
    check (liveBuffers () = before + 2) "one snapshot is held for each queued draw"
    poke commandVa (Array.create 128 0xFFuy)
    for i in 0L .. 1L do protect child (0x8001500000L + i * 4096L) 0L
    // The worker gives a snapshot back once it has read it, before the draw ends.
    produce lane 5L
    check (List.length batches = 1 && liveBuffers () = before) "a snapshot outlived its use"
    produce lane 5L
    for i in 0L .. 1L do protect child (0x8001500000L + i * 4096L) readOnly
    check (publish 3 = 0L) "present after the snapshots"
    check (List.rev batches = [drawing 1 128; drawing 2 128; presenting 3]) "the worker saw later writes")

// Any result but plain success ends the lane, whichever draw it belongs to. Nothing
// after that is submitted, presented or read back, and it stays so.
let badResults =
    [ "failed", 0, answering Render.failed [||] 0 0
      "a readback", 0, answering Render.readback (pattern 64) 0 0
      "a frame", 0, pixels
      "an image", 0, answering Render.image (pattern 4) 0 0
      "success with a buffer", 0, answering Render.completed (pattern 4) 0 0
      "failure with a buffer", 0, answering Render.failed (pattern 4) 0 0
      "a readback without its buffer", 0, answering Render.readback [||] 0 0
      "an unknown kind", 0, answering 9 [||] 0 0
      "an unknown kind with a buffer", 0, answering 9 (pattern 4) 0 0
      "an earlier serial", -1, answering Render.completed [||] 0 0
      "a later serial", 1, answering Render.completed [||] 0 0
      "a later serial with a buffer", 1, answering Render.image (pattern 4) 0 0 ]
for name, skew, reply in badResults do
    for position in 1 .. 3 do
        for followName, follow in ["present", publish; "fence", fence; "readback", readBack] do
            let name = sprintf "%s for draw %d, then a %s" name position followName
            deferredCase reset name (fun () ->
                lane.Delay <- 2L
                serveWith (fun commands ->
                    let spoiled = numberOf commands = position
                    lane.Skew <- if spoiled then skew else 0
                    if spoiled then reply commands else good commands)
                for number in 1 .. 3 do check (deferDraw number = 0L) (name + ": draw refused")
                let untouched = peek outputVa 64
                check (follow 4 = failedCall) (name + ": succeeded")
                check (not lane.Open && queued () = 0) (name + ": kept the lane")
                serveWith good
                lane.Skew <- 0
                check (publish 5 = failedCall && deferDraw 6 = failedCall && readBack 7 = failedCall) (name + ": forgotten")
                check (submitted = 3 && shown = 0 && peek outputVa 64 = untouched) (name + ": had an effect"))

// A later deferred draw also reports the failure, once it is there to collect.
deferredCase reset "failure seen by a draw" (fun () ->
    lane.Delay <- 2L
    serveWith (answering Render.failed [||] 0 0)
    check (deferDraw 1 = 0L && deferDraw 2 = 0L) "failure collected before it happened"
    produce lane 3L
    check (deferDraw 3 = failedCall && blocked = 0 && submitted = 2) "failure not reported by the next draw")
deferredCase reset "end of the worker" (fun () ->
    lane.Delay <- 2L
    for number in 1 .. 3 do check (deferDraw number = 0L) "draw before the worker ended"
    produce lane 3L
    endWorker lane
    // The first result was sent before the end, and does not save the others.
    check (publish 4 = failedCall && shown = 0 && submitted = 3 && blocked = 0) "present after the worker ended")

// Refused before anything is sent. The draw queued earlier is unaffected.
let refusedDraw name status lengths change =
    deferredCase reset name (fun () ->
        lane.Delay <- 2L
        check (deferDraw 1 = 0L) (name + ": first draw")
        let commands : byte[] = drawing 2 128
        change commands
        let status' = send commands lengths
        check (status' = status) (sprintf "%s: status %d" name status')
        for i in 0L .. 1L do protect child (0x8001500000L + i * 4096L) readOnly
        check (submitted = 1 && queued () = 1 && lane.Open) (name + ": sent, or cost the lane")
        check (publish 3 = 0L && shown = 1 && ran () = [1; 3]) (name + ": later present"))
for bit in 33 .. 63 do
    for mark in [0L; deferredMark] do
        refusedDraw (sprintf "high bit %d with mark %x" bit mark) badArgument ((1L <<< bit) ||| mark ||| 128L) ignore
for length in [0L; 24L; 126L; 4194308L; 0xfffffffcL] do
    refusedDraw (sprintf "deferred length %d" length) badArgument (deferredMark ||| length) ignore
for name, at, value in ["a presented texture", 12, 5; "an export", 8, 0x80000000; "an export among grants", 8, 0x80000001
                        "another magic", 0, 0x31444e53] do
    refusedDraw ("deferred draw with " + name) failedCall (deferredMark ||| 128L)
        (fun commands -> System.BitConverter.GetBytes(value).CopyTo(commands, at))
refusedDraw "deferred draw from an absent page" failedCall (deferredMark ||| 128L) (fun _ -> protect child 0x8001501000L 0L)
// Grants alone are a draw's own business.
deferredCase reset "grants" (fun () ->
    let commands = drawing 1 128
    (words [2]).CopyTo(commands, 8)
    check (send commands (deferredMark ||| 128L) = 0L && publish 2 = 0L && ran () = [1; 2]) "deferred draw with grants")

// A client that computes between its draws never waits, however many it makes.
deferredCase reset "reaping" (fun () ->
    lane.Delay <- 2L
    for number in 1 .. 40 do
        check (deferDraw number = 0L && queued () = 1) (sprintf "reaping: draw %d" number)
        produce lane 3L
    check (blocked = 0 && submitted = 40 && ran () = [1 .. 40]) "reaping: waited or lost a draw")

// One that does not finds the queue full, and then waits for one draw at a time. The
// serials pass through every slot several times.
deferredCase measure "slots" (fun () ->
    lane.Delay <- 4L
    for number in 1 .. Render.maxOutstanding do check (deferDraw number = 0L) "slots: draw"
    check (blocked = 0 && queued () = 8) "slots: waited with room left"
    check (deferDraw 9 = 0L && blocked = 1 && blockedMs = 4L && queued () = 8) "slots: the ninth draw"
    check (appCounts = { fresh () with MetricSubmit = 9L; MetricQueued = 9L; MetricWaits = 1L; MetricWaitCycles = 12000L })
          "slots: the wait for an earlier draw is counted"
    for number in 10 .. 40 do
        check (deferDraw number = 0L && queued () = 8) (sprintf "slots: draw %d" number)
    check (publish 41 = 0L && shown = 1 && queued () = 0 && ran () = [1 .. 41]) "slots: order")
// The queue itself refuses what does not fit, without harm to the lane. Its requests
// share one grant, which outlives the caller's own reference.
deferredCase reset "full queue" (fun () ->
    let grant = bufFreeze (result (drawing 1 28) 0 0)
    let queue = Option.get renders.[1]
    let serials = [for _ in 1 .. 9 -> Render.defer queue grant]
    bufFrozenRelease grant
    check (serials = [1; 2; 3; 4; 5; 6; 7; 8; 0] && lane.Open) "full queue: serials"
    check (publish 2 = 0L && ran () = [1; 1; 1; 1; 1; 1; 1; 1; 2]) "full queue: a shared grant")

// Backpressure by size: 4 MiB in the allocator's runs, whole powers of two pages. Only the
// first page of the commands has a frame of its own; the snapshots are real.
let largeVa = 0x8200000000L
mapPage child largeVa readOnly |> ignore
let sharedFrame = page ()
for i in 1L .. 1023L do mapFrame child (largeVa + i * 4096L) sharedFrame readOnly
poke largeVa (drawing 100 4096)
let deferLarge (length: int) =
    stop 0x71000002L hwnd largeVa (deferredMark ||| int64 length) 0L
    serve ()
let mebibyte = 1048576
for last in [mebibyte; mebibyte - 4092] do
    deferredCase reset (sprintf "size with %d last" last) (fun () ->
        lane.Delay <- 7L
        let before = livePages ()
        for length in [mebibyte; mebibyte; mebibyte; last] do check (deferLarge length = 0L) "size: refused a batch that fits"
        check (blocked = 0 && queued () = 4) "size: waited for a batch that fits"
        check (livePages () - before = 1024) "size: pages held"
        // Even the smallest one needs a page, and finds it when the first is done.
        check (send (drawing 5 28) (deferredMark ||| 28L) = 0L && blocked = 1 && blockedMs = 7L && queued () = 4) "size: a full budget"
        check (publish 6 = 0L && ran () = [100; 100; 100; 100; 5; 6]) "size: order")
/// Pages that bufAllocTry takes for the live buffers, by its own order. The doubles only
/// store the pages that the bytes need.
let allocatedPages () =
    buffers |> Seq.sumBy (fun b -> if b.Refs > 0 then 1 <<< bufOrderOf b.Pages.Length else 0)
// One word over a power of two pages takes the next one. Counting bytes, whole pages, or
// the order of the full pages alone would each let in one batch more than fits.
for length, run in [mebibyte + 4, 512; mebibyte / 2 + 4, 256] do
    let name = sprintf "rounded size %d" length
    deferredCase reset name (fun () ->
        lane.Delay <- 7L
        let before, pagesBefore = allocatedPages (), livePages ()
        let held = ResizeArray<int>()
        serveWith (fun commands ->
            held.Add(allocatedPages () - before)
            good commands)
        let fit = 1024 / run
        for _ in 1 .. fit do check (deferLarge length = 0L) (name + ": refused a batch that fits")
        check (blocked = 0 && queued () = fit) (name + ": waited for a batch that fits")
        check (allocatedPages () - before = 1024) (name + ": pages allocated")
        check (livePages () - pagesBefore + run / 2 + 1 <= 1024) (name + ": page rounding alone would refuse one more")
        let queue = Option.get renders.[1]
        check (not (Render.admits queue length) && not (Render.admits queue 28)) (name + ": admitted beyond the budget")
        check (deferLarge length = 0L && blocked = 1 && blockedMs = 7L && queued () = fit) (name + ": a full budget")
        // While the client waited, only the batches queued earlier had snapshots.
        check (List.ofSeq held = [(fit - 1) * run]) (name + ": a snapshot was taken before there was room")
        check (publish 6 = 0L && ran () = List.replicate (fit + 1) 100 @ [6]) (name + ": order"))
// Two runs of 2 MiB fill the budget. One word more takes all of it.
deferredCase reset "half of the budget" (fun () ->
    lane.Delay <- 7L
    for _ in 1 .. 2 do check (deferLarge (2 * mebibyte) = 0L) "half: refused"
    check (blocked = 0 && queued () = 2) "half: waited for a batch that fits")
deferredCase reset "over half of the budget" (fun () ->
    lane.Delay <- 7L
    check (deferLarge (2 * mebibyte + 4) = 0L && blocked = 0) "over half: refused"
    check (deferDraw 2 = 0L && blocked = 1 && queued () = 1) "over half: left room"
    check (publish 3 = 0L && ran () = [100; 2; 3]) "over half: order")
deferredCase reset "largest" (fun () ->
    lane.Delay <- 7L
    check (deferDraw 1 = 0L && deferLarge (4 * mebibyte) = 0L) "largest: refused"
    check (blocked = 1 && queued () = 1) "largest: did not wait for all of the budget"
    check (deferDraw 2 = 0L && blocked = 2 && queued () = 1) "largest: left room"
    check (publish 3 = 0L && ran () = [1; 100; 2; 3]) "largest: order")

// One call has 10 s for all of its waits, whichever batches they are for.
let timed name delay draws status sent waits elapsed =
    deferredCase measure name (fun () ->
        lane.Delay <- delay
        for number in 1 .. draws do check (deferDraw number = 0L) (name + ": draw")
        let begun = clock
        check (publish 100 = status) (name + ": status")
        check (clock - begun = elapsed && blocked = waits) (sprintf "%s: %d ms in %d waits" name (clock - begun) blocked)
        check (appCounts.MetricWaits = int64 waits && metricsWaitUs appCounts.MetricWaitCycles tscPerUs = elapsed * 1000L)
              (name + ": charged time")
        check (submitted = sent && shown = (if status = 0L then 1 else 0)) (name + ": effect")
        if status <> 0L then
            // The lane is lost, so later calls fail at once.
            check (not lane.Open && publish 101 = failedCall && submitted = sent && blocked = waits) (name + ": later call"))
timed "in time" 3000L 2 0L 3 3 9000L
timed "timeout of the present" 4000L 2 failedCall 3 3 10000L
timed "timeout of a drain" 6000L 3 failedCall 3 2 10000L
// The last draw succeeds, but leaves the present no time: it is not even sent.
timed "a drain that ends at the deadline" 5000L 2 failedCall 2 2 10000L
for delay, status, sent in [9999L, 0L, 9; 10000L, failedCall, 8] do
    let name = sprintf "room after %d ms" delay
    deferredCase reset name (fun () ->
        lane.Delay <- delay
        for number in 1 .. 8 do check (deferDraw number = 0L) (name + ": draw")
        let begun = clock
        check (deferDraw 9 = status && clock - begun = delay && blocked = 1) (name + ": status")
        check (submitted = sent && lane.Open = (status = 0L) && queued () = (if status = 0L then 8 else 0)) (name + ": effect"))
deferredCase reset "silent worker" (fun () ->
    serveWith (fun _ -> None)
    for number in 1 .. 8 do check (deferDraw number = 0L) "silent worker: draw"
    let begun = clock
    check (deferDraw 9 = failedCall && clock - begun = 10000L && submitted = 8 && not lane.Open) "silent worker: full queue")

// Teardown at every stage: queued, running, sent and waiting for the reply ring, the
// last two with buffers. deferredCase checks that all of it is released.
for name, reply in ["results", good; "unexpected buffers", answering Render.image (pattern 4) 0 0] do
    for elapsed in [0L; 2L; 3L; 6L; 9L; 100L] do
        deferredCase reset (sprintf "teardown with %s after %d ms" name elapsed) (fun () ->
            lane.Delay <- 3L
            serveWith reply
            for number in 1 .. 4 do check (deferDraw number = 0L) "teardown: draw"
            produce lane elapsed
            detachRender 1
            check (deferDraw 5 = failedCall && publish 6 = failedCall && submitted = 4 && shown = 0) "a draw after teardown")

// Two applications, each with a lane, take turns.
let otherToken, otherDelegation, otherTicket = 8, 4343L, 101L
let otherChild = page ()
for i in 0L .. 1L do mapPage otherChild (0x8001500000L + i * 4096L) readOnly |> ignore
let otherExecution : UserProcess.DelegatedThread = { State = page (); Ticket = otherTicket; Served = false }
let otherProcess : UserProcess.DelegatedChild = { Live = true; Serial = otherDelegation }
let otherApp : EngineApp =
    { app with AppProcess = otherProcess; AppChild = otherChild
               AppThreads = [| Some { thread with Execution = otherExecution } |] }
let submitAs second (commands: byte[]) mark =
    let root = if second then otherChild else child
    let run = if second then otherExecution else execution
    active <- (if second then otherToken else token)
    UmSection.root <- root
    surface <- struct (active, 77, 32, 16)
    kWr64 request 40<bytes> run.Ticket
    commands |> Array.iteri (fun i b ->
        let va = commandVa + int64 i
        let frame = kRd64 (umLeafSlot root (va * 1L<userva>)) 0<bytes> &&& umPageAddressMask
        memory.[int frame + int (va &&& 4095L)] <- b)
    kWr64 run.State 0<bytes> 0x71000002L
    kWr64 run.State 80<bytes> hwnd
    kWr64 run.State 24<bytes> commandVa
    kWr64 run.State 64<bytes> (mark ||| int64 commands.Length)
    kWr64 run.State 72<bytes> 0L
    run.Served <- false
    renderCall () apps root renderPage request
reset ()
let isolatedFrom = liveBuffers ()
let otherLane = Lane()
let mutable otherRan : int list = []
lane.Delay <- 5L
otherLane.Delay <- 5L
serveWith (fun commands -> if numberOf commands = 1 then answering Render.failed [||] 0 0 commands else good commands)
otherLane.Answer <- fun commands ->
    otherRan <- numberOf commands :: otherRan
    good commands
spaces.[2] <- Some { Token = otherToken; Tables = otherChild; Delegation = otherDelegation }
renders.[2] <- Some (Render.createDeferred (Render.create otherLane otherLane))
apps <- { apps with AppTable = [| Some app; Some otherApp |] }
for number in 1 .. 8 do check (submitAs false (drawing number 128) deferredMark = 0L) "isolation: draws of the first"
// The first one's queue is full, which is nothing to the second.
check (submitAs true (drawing 21 128) deferredMark = 0L && blocked = 0) "isolation: the second waited for the first's room"
check (submitAs true (presenting 22) 0L = 0L && shown = 1) "isolation: present of the second"
check (blockedMs = 10L && queued () = 8 && lane.Open) "isolation: the second drained the first"
// The first one's failure is its own, and so is its end.
check (submitAs false (presenting 9) 0L = failedCall && shown = 1 && not lane.Open) "isolation: failure of the first"
check (submitAs true (drawing 23 128) deferredMark = 0L) "isolation: the second failed too"
detachRender 1
check (submitAs true (presenting 24) 0L = 0L && shown = 2 && List.rev otherRan = [21 .. 24]) "isolation: the second ended too"
detachRender 2
for ended in [lane; otherLane] do produce ended 1000L
check (liveBuffers () = isolatedFrom) "isolation: leaked a buffer"
spaces.[2] <- None
apps <- { apps with AppTable = [| Some app |] }

// ---- modeled overlap --------------------------------------------------------
// The same frames, with their draws marked or not. Everything is counted from what the
// client, the production code and the worker did; only the times of the client's work
// and of a batch are chosen. They model overlap, and measure no real machine.
type Cost =
    { Requests: int; Payload: int64; Waits: int; Elapsed: int64; Blocked: int64; ChargedUs: int64; Peak: int; Ran: byte[] list }
let framesOf mark draws think service =
    measure ()
    serveWith good
    lane.Delay <- service
    let mutable peak = 0
    let frame number =
        for i in 1 .. draws do
            produce lane think
            check (send (drawing (number * 100 + i) 128) (mark ||| 128L) = 0L) "modeled draw"
            peak <- max peak (queued ())
        produce lane think
        check (publish (number * 100) = 0L) "modeled present"
    // The first frame warms up, and is not counted.
    frame 0
    peak <- 0
    let requests, payload, waits, begun, slept = submitted, sentBytes, blocked, clock, blockedMs
    let chargedWaits, chargedCycles = appCounts.MetricWaits, appCounts.MetricWaitCycles
    batches <- []
    let frames = 3
    for number in 1 .. frames do frame number
    check (shown = frames + 1) "modeled frames were not all presented"
    let cost =
        { Requests = submitted - requests; Payload = sentBytes - payload; Waits = blocked - waits
          Elapsed = clock - begun; Blocked = blockedMs - slept
          ChargedUs = metricsWaitUs (appCounts.MetricWaitCycles - chargedCycles) tscPerUs
          Peak = peak; Ran = List.rev batches }
    // The production metrics charge the client with exactly the waits it had.
    check (appCounts.MetricWaits - chargedWaits = int64 cost.Waits && cost.ChargedUs = cost.Blocked * 1000L) "modeled waits charged"
    check (cost.Elapsed = cost.Blocked + int64 (frames * (draws + 1)) * think) "modeled time unaccounted for"
    cost
let compareCosts name draws think service =
    let plain = framesOf 0L draws think service
    let marked = framesOf deferredMark draws think service
    for kind, cost in ["synchronous", plain; "deferred", marked] do
        printfn "MODELED %s, %s: requests=%d payload_bytes=%d blocking_waits=%d elapsed_ms=%d blocked_ms=%d charged_us=%d peak_queued=%d"
                name kind cost.Requests cost.Payload cost.Waits cost.Elapsed cost.Blocked cost.ChargedUs cost.Peak
    check (marked.Requests = plain.Requests && marked.Payload = plain.Payload && marked.Ran = plain.Ran)
          (name + ": deferring changed the work")
    check (plain.Peak = 0 && marked.Waits < plain.Waits && marked.Blocked < plain.Blocked && marked.Elapsed < plain.Elapsed)
          (name + ": deferring saved nothing")
    marked
let light = compareCosts "warm frames" 6 3L 2L
check (light.Peak < Render.maxOutstanding) "warm frames: the queue filled up"
// Batches slower than the client: the queue fills, and the client waits for the worker.
let pressed = compareCosts "warm frames under pressure" 20 1L 8L
check (pressed.Peak = Render.maxOutstanding && pressed.Waits > light.Waits && pressed.Blocked > light.Blocked)
      "warm frames under pressure: no backpressure"

printfn "PASS: readback publishes exact bytes or none; ownership, ranges, envelopes, results and stale registers"
printfn "PASS: syscall metrics count, time and report only while measuring"
printfn "PASS: deferred draws keep order, snapshots, bounds and isolation; any failure ends the lane unpublished"
