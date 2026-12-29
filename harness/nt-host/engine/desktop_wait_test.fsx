
// The tests of desktop_wait_test.sh, which places this after its doubles and the
// production code.

let mutable passed = 0
let mutable failed = 0
let check name condition =
    if condition then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name
let equal name expected actual =
    if expected <> actual then printfn "  %s: expected %A, got %A" name expected actual
    check name (expected = actual)

let state : KPtr = 8192L<kva>
let gate : Ring3Gate = { Ring3State = kptrNull }
let port : UmCall = { Port = 1 }
let app : EngineApp = { Name = "app" }
let soon = 1L <<< 60

/// A desktop application stops in an ordinary syscall.
let stop trace =
    kWr64 state 0<bytes> 0x1234L
    waitBegin trace AppDesktop 1 state
/// The host enters an application after some last work of its own.
let enter trace rest =
    waitSample trace (soon * 1L<tsc>)
    spend rest
    waitClose trace
let exec trace cost reason =
    execCost <- cost
    execReason <- reason
    waitResume trace gate state 0L<userva> 0L<userva> 1500L<tsc>
let call trace cost word =
    callCost <- cost
    waitCall trace port word
let probe trace cost =
    let began = waitClock trace
    spend cost
    waitCharge trace waitProbe began
let away' trace cost =
    yieldCost <- cost
    waitYieldTurn trace
let sync trace cost =
    syncCost <- cost
    waitSyncRoot trace kptrNull
let prepare trace cost =
    prepCost <- cost
    waitPrepareApp trace app 1L

/// Report one trace on an idle console.
let report trace =
    wire.Clear() |> ignore
    queued <- 0
    peak <- 0
    splits <- 0
    yields <- 0
    dropping <- false
    waitReport trace
    wire.ToString()
let lines (text: string) = text.Split("\r\n", System.StringSplitOptions.RemoveEmptyEntries)
let field (item: string) =
    let parts = item.Split('=')
    parts.[0], int64 parts.[1]
let fields (line: string) = line.Split(' ') |> Array.skip 2 |> Array.map field |> Map.ofArray
/// The columns of a span, in order.
let columns =
    ("pid seq start end switches run yield_n yield_t exec_n exec_t timers " +
     "probe_n probe_t prep_n prep_t rpc_n rpc_t poll_n poll_t qpc_n").Split(' ')
let row (line: string) =
    let values = line.Split(' ') |> Array.skip 2 |> Array.map int64
    if values.Length <> columns.Length then failwithf "not a span: %s" line
    Array.zip columns values |> Map.ofArray
let spans text = lines text |> Array.filter (fun line -> line.StartsWith "[NT-WAIT] span ") |> Array.map row

/// Two spans of a host that also ran an application before, between and after them.
let example () =
    let trace = waitCreate true
    now <- 1100L
    stop trace
    exec trace 40L 1 |> ignore
    waitCount trace waitQpc
    call trace 50L 0x39000100L |> ignore
    exec trace 10L 2 |> ignore
    away' trace 20L
    sync trace 5L
    probe trace 5L
    prepare trace 10L
    enter trace 10L
    now <- 1400L
    stop trace
    exec trace 60L 1 |> ignore
    call trace 30L 0x18000001L |> ignore
    call trace 70L 0x39000000L |> ignore
    prepare trace 10L
    enter trace 30L
    trace

let testRecords () =
    let expected =
        [| "[NT-WAIT] begin pid=5 per_us=3 kept=2 dropped=0 unfinished=0"
           "[NT-WAIT] span 5 1 1100 1250 1 120 1 20 2 50 1 1 5 2 15 1 50 1 50 1"
           "[NT-WAIT] span 5 2 1400 1600 0 170 0 0 1 60 0 0 0 1 10 2 100 1 70 0"
           "[NT-WAIT] end pid=5 kept=2 dropped=0" |]
    // Every byte, so that spacing and line endings count.
    equal "records" (expected |> Array.map (fun line -> line + "\r\n") |> String.concat "") (report (example ()))

/// Everything a host does. Returns what its callers see.
let everything trace =
    stop trace
    let reason = exec trace 7L 2
    let reply = call trace 7L 0x39000000L
    waitCount trace waitQpc
    away' trace 7L
    sync trace 7L
    probe trace 7L
    prepare trace 7L
    enter trace 7L
    reason, reply

let testDisabled () =
    reads <- 0
    snapshots <- 0
    let before = now
    equal "off: the host's own results" (2, 0x39000001L) (everything (waitCreate false))
    equal "off: all the work was done" 49L (now - before)
    equal "off: no clock and no snapshot" (0, 0) (reads, snapshots)
    equal "off: no output" "" (report None)
    equal "off: the report does not yield" 0 yields

let testEligible () =
    let opens name expected mode reason number =
        let trace = waitCreate true
        kWr64 state 0<bytes> number
        waitBegin trace mode reason state
        equal name expected trace.Value.WaitOpen
    opens "syscall" true AppDesktop 1 0x71000005L
    opens "debug output" false AppDesktop 1 0x71000001L
    opens "timer" false AppDesktop 2 0x1234L
    opens "fault" false AppDesktop 3 0x1234L
    opens "legacy" false AppLegacy 1 0x1234L

    // Outside a span nothing is measured, and the next one starts from zero.
    let trace = waitCreate true
    reads <- 0
    snapshots <- 0
    exec trace 9L 2 |> ignore
    call trace 9L 0x39000000L |> ignore
    waitCount trace waitQpc
    away' trace 9L
    sync trace 9L
    probe trace 9L
    prepare trace 9L
    enter trace 9L
    equal "closed: no clock and no snapshot" (0, 0) (reads, snapshots)
    stop trace
    enter trace 4L
    match spans (report trace) with
    | [| only |] ->
        for name in [ "switches"; "yield_n"; "exec_n"; "timers"; "probe_n"; "prep_n"; "rpc_n"; "poll_n"; "qpc_n" ] do
            equal ("nothing from outside: " + name) 0L only.[name]
    | other -> equal "one span" 1 other.Length

/// Every clock read takes time as well, so any overlap or gap in the wrong place shows.
let testCategories () =
    step <- 1L
    let trace = waitCreate true
    for i in 1L .. 50L do
        stop trace
        for j in 0L .. i % 4L do
            exec trace (i * 3L) (if j = 0L then 2 else 1) |> ignore
            call trace (i * 5L) (if j % 2L = 0L then 0x39000105L else 0x390002FFL) |> ignore
            probe trace i
            away' trace (i * 2L)
            sync trace 3L
        prepare trace (i % 3L)
        enter trace 1L
        spend 1000L
    step <- 0L
    let found = spans (report trace)
    equal "all spans" 50 found.Length
    for s in found do
        let i, rounds = s.["seq"], s.["seq"] % 4L + 1L
        let wall = s.["end"] - s.["start"]
        let sum = s.["yield_t"] + s.["exec_t"] + s.["probe_t"] + s.["prep_t"] + s.["rpc_t"]
        check "categories fit" (sum <= wall && sum >= wall - 40L)
        check "run fits" (s.["run"] > 0L && s.["run"] <= wall)
        check "polls are a subset" (s.["poll_n"] <= s.["rpc_n"] && s.["poll_t"] <= s.["rpc_t"])
        equal "counts" (rounds, 1L, rounds, rounds + 1L, rounds, (rounds + 1L) / 2L, rounds)
            (s.["exec_n"], s.["timers"], s.["probe_n"], s.["prep_n"], s.["rpc_n"], s.["poll_n"], s.["yield_n"])
        equal "switches" rounds s.["switches"]
        // Each interval includes its closing clock read.
        equal "ticks" (rounds * (i * 3L + 1L), rounds * (i * 5L + 1L), rounds * (i * 2L + 1L))
            (s.["exec_t"], s.["rpc_t"], s.["yield_t"])

let testExpiredTurn () =
    let trace = waitCreate true
    now <- 5000L
    stop trace
    snapshots <- 0
    waitSample trace 5000L<tsc>
    equal "no snapshot once the turn is over" 0 snapshots
    waitSample trace 5001L<tsc>
    // The turn ends before the entry after all.
    away' trace 100L
    enter trace 0L
    waitClose trace
    match spans (report trace) with
    | [| only |] ->
        equal "closed at the real entry" 5100L only.["end"]
        equal "the last sample counts" (1L, 0L) (only.["switches"], only.["run"])
    | other -> equal "closed once" 1 other.Length

let testRing () =
    let first, second = waitCreate true, waitCreate true
    let turn trace host count =
        pid <- host
        stop trace
        for _ in 1 .. count do waitCount trace waitQpc
        spend (int64 count)
        enter trace 1L
        spend 1L
    for i in 1 .. 600 do
        turn first 5 (i % 7)
        if i <= 512 then turn second 6 (i % 5)
    let read host trace =
        pid <- host
        let text = report trace
        let all = lines text
        fields all.[0], spans text, fields all.[all.Length - 1]
    let head, found, tail = read 5 first
    equal "dropped" (512L, 88L) (head.["kept"], head.["dropped"])
    equal "the end agrees" (5L, 512L, 88L) (tail.["pid"], tail.["kept"], tail.["dropped"])
    equal "oldest first" [| 89L .. 600L |] (found |> Array.map (fun s -> s.["seq"]))
    for s in found do
        let count = s.["seq"] % 7L
        equal "each its own" (5L, count, count + 1L) (s.["pid"], s.["qpc_n"], s.["end"] - s.["start"])
    check "in order of time" (found |> Array.pairwise |> Array.forall (fun (a, b) -> a.["end"] <= b.["start"]))
    let head, found, _ = read 6 second
    equal "a full ring drops nothing" (512L, 0L) (head.["kept"], head.["dropped"])
    check "nothing from the other host" (found |> Array.forall (fun s -> s.["pid"] = 6L && s.["qpc_n"] = s.["seq"] % 5L))
    pid <- 5

let testShutdown () =
    let trace = waitCreate true
    stop trace
    enter trace 5L
    stop trace
    exec trace 5L 1 |> ignore
    let text = report trace
    let head = fields (lines text).[0]
    equal "unfinished" (1L, 1L) (head.["kept"], head.["unfinished"])
    equal "only the complete span" 1 (spans text).Length
    equal "no spans at all" 2 (lines (report (waitCreate true))).Length

/// Realistic records must reach the serial port whole, without overrunning its 64 KiB queue.
let testConsole () =
    now <- 9000000000000000L
    let trace = waitCreate true
    for _ in 1 .. 512 do
        stop trace
        for _ in 1 .. 12 do
            exec trace 1000000L 2 |> ignore
            call trace 1000000L 0x39000100L |> ignore
            away' trace 1000000L
            sync trace 1000000L
            probe trace 1000000L
        enter trace 0L
    drained <- 100 // Slower than the records arrive.
    let text = report trace
    check "representative" (spans text |> Array.forall (fun s -> s.["start"] >= 9000000000000000L && s.["rpc_t"] = 12000000L))
    check "shorter than a line buffer" (lines text |> Array.forall (fun line -> line.Length + 2 < lineCap))
    equal "never split" 0 splits
    check "larger than the queue" (text.Length > queueCap)
    check "never overran it" (peak < queueCap - 1024)
    equal "complete" 514 (lines text).Length
    equal "one yield per span" 512 yields
    // A port that sends nothing does not keep the host from its end, and the loss shows.
    drained <- 0
    let text = report trace
    equal "still one yield per span" 512 yields
    check "the loss is marked" (text.Contains "[UART] dropped output")
    drained <- 512

if fsi.CommandLineArgs |> Array.contains "--trace" then printf "%s" (report (example ()))
else
    testRecords ()
    testDisabled ()
    testEligible ()
    testCategories ()
    testExpiredTurn ()
    testRing ()
    testShutdown ()
    testConsole ()
    printfn "desktop_wait_test: PASS=%d FAIL=%d" passed failed
    if failed > 0 then exit 1
