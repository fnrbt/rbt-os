
// The tests of desktop_slice_test.sh, which places this after its doubles and the
// production code. All offsets here are literal: the guest's assembly and C rely on them.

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
let ok (result: Result<'a, UserProcess.UserProcessError>) =
    match result with
    | Ok value -> value
    | Error e -> failwithf "unexpected %A" e

let gate : Ring3Gate = { Ring3State = page () }
let host : UmHost = { State = page (); Gate = gate }
let ticks (time: int64) : int64<tsc> = time * lyrTimeTscPerUs * 1L<tsc>
let pass (time: int64) = counter <- counter + int64 (ticks time)
let hostUs () = (counter - lyrTimeTsc0) / lyrTimeTscPerUs

/// Clients: one that computes for ever, and one that stops by itself after some time.
let compute (left: int64<tsc>) =
    counter <- counter + int64 left
    2
let stopAfter time reason (left: int64<tsc>) =
    if ticks time > left then compute left
    else
        pass time
        reason

type Session =
    { Owner: UserProcess.SupervisionOwner; Serial: int64; Child: UserProcess.DelegatedChild
      App: EngineApp; Thread: EngineThread; Saved: KPtr; Record: KPtr }

let recordVa = int64 umUserWindowBase + 0x100040L
let session mode : Session =
    let owner = (UserProcess.createSupervisionOwner 1 1).Value
    let holder = UserProcess.openDelegatedSupervisor (UserProcess.leaseSupervision owner).Value
    let serial = UserProcess.delegateChild owner 0x1000L 1
    let child = ok (UserProcess.spawnDelegatedChild holder 0x1000L)
    let execution = ok (UserProcess.spawnDelegatedThread child)
    let saved = page ()
    for i = 0 to 85 do kWr64 saved (i * 8<bytes>) (0x1000L + int64 i)
    // What an earlier page fault left behind.
    kWr64 saved 1232<bytes> 14L
    kWr64 saved 1248<bytes> 0xdead000L
    kWr64 saved 1256<bytes> 6L
    states.[execution] <- saved
    let space, root = page (), page ()
    let frame = page ()
    mapFrame space recordVa frame (umNx ||| 7L)
    mapFrame root (int64 appLinkVa + 0x2000L) (page ()) (umNx ||| umLoan ||| 0x25L)
    let record = kAdd frame 0x40<bytes>
    let thread = { Execution = execution; ThreadSlot = 0; ThreadFrame = recordVa; ThreadRecord = record
                   ThreadGs = 0x8001234000L<userva> }
    let app = { AppProcess = child; AppChild = space; AppSource = kptrNull; AppRoot = root
                AppDirectory = kptrNull; AppClock = appClockAt root; AppEnd = 0; EngineEnd = 0
                AppThreads = [| Some thread |]; AppMode = mode; AppOverlay = kptrNull
                AppTurn = 0L; AppExtended = 0L; AppMetrics = None }
    { Owner = owner; Serial = serial; Child = child; App = app; Thread = thread; Saved = saved; Record = record }

let submit (s: Session) run op budget =
    kWr64 s.Record 152<bytes> 0L
    kWr64 host.State 0<bytes> 99L
    slices <- 0
    appRunBegin run s.App op budget
let turn (s: Session) run =
    appRunSettle host run s.App s.Thread (appRunSlice gate run s.App s.Thread s.Saved s.App.AppRoot (ticks 500L))
/// Host turns of 500 us, with some time for others in between, until the run is over.
let play (s: Session) run gap limit =
    let mutable over = false
    let mutable turns = 0
    while not over && turns < limit do
        turns <- turns + 1
        over <- turn s run
        if not over then pass gap
    over
let result () = kRd64 host.State 0<bytes>
let field (s: Session) offset = kRd64 s.Record (offset * 1<bytes>)
let ticketOf s = field s 152
let resume (s: Session) = check "reload" (UserProcess.reloadDelegatedThread s.Thread.Execution (ticketOf s))

// ---- the clock page -----------------------------------------------------------

let testClockMapping () =
    let good = umNx ||| umLoan ||| 5L
    let lookup flags =
        let root, frame = page (), page ()
        mapFrame root (int64 appLinkVa + 0x2000L) frame flags
        appClockAt root = frame, appClockAt root = kptrNull
    equal "the link's leaf" (true, false) (lookup good)
    equal "once accessed" (true, false) (lookup (good ||| 0x20L))
    for name, flags in
        [ "writable", good ||| 2L; "executable", good &&& ~~~umNx; "not a loan", good &&& ~~~umLoan
          "supervisor", good &&& ~~~4L; "not present", good &&& ~~~1L ] do
        equal name (false, true) (lookup flags)
    equal "no leaf" kptrNull (appClockAt (page ()))

/// What probe_fast.S computes from the page, or None if it would make a system call.
let guestCount (clock: KPtr) =
    let word offset = kRd64 clock (offset * 1<bytes>)
    let rate, now = word 80, counter
    if word 64 = 0L || kRd32 clock 96<bytes> <> 0x31435051 || now < word 88 || now > word 88 + 5000L * rate then None
    else Some (max ((now - word 72) / rate) (word 104))

let testClock () =
    let s, run = session AppDesktop, appRunCreate ()
    let clock = s.App.AppClock
    equal "before the first slice" None (guestCount clock)
    pass 100L
    let seen = ResizeArray<int64 * int64 option * int64>()
    client <- fun left ->
        let start = counter
        equal "slice start" start (kRd64 clock 88<bytes>)
        pass 7L
        seen.Add((kRd64 clock 64<bytes>, guestCount clock, hostUs ()))
        compute (left - ticks 7L)
    submit s run 7L 0L
    check "keeps running" (not (play s run 40L 3))
    for sequence, count, time in seen do
        check "a used sequence" (sequence <> 0L)
        equal "the guest agrees with the host" (Some time) count
    equal "one sequence per slice" 3 (seen |> Seq.distinctBy (fun (sequence, _, _) -> sequence) |> Seq.length)
    kWr64 clock 64<bytes> -1L
    appClockOpen clock 0L
    equal "the sequence skips zero" 1L (kRd64 clock 64<bytes>)

    // Each of these must also withdraw what an earlier slice published.
    let refused name prepare restore =
        appClockOpen clock 0L
        check (name + ": published before") (Option.isSome (guestCount clock))
        prepare ()
        appClockOpen clock 0L
        restore ()
        equal name None (guestCount clock)
    refused "another CPU" (fun () -> cpu <- 1) (fun () -> cpu <- 0)
    refused "RDTSC is privileged" (fun () -> cr4 <- 4L) (fun () -> cr4 <- 0L)
    refused "no rate" (fun () -> lyrTimeTscPerUs <- 0L) (fun () -> lyrTimeTscPerUs <- 3L)
    appClockOpen clock 0L
    appClockClose clock
    equal "closed for a worker" None (guestCount clock)
    // Without a page there is nothing to write, and the client still runs.
    client <- stopAfter 5L 1
    check "no clock page" (turn { s with App = { s.App with AppClock = kptrNull } } run)

let testMonotonic () =
    let s, run = session AppDesktop, appRunCreate ()
    pass 1000L
    client <- stopAfter 200L 2
    submit s run 7L 0L
    turn s run |> ignore
    let reached = run.QpcFloorUs
    equal "a slice advances the count" (hostUs ()) reached
    counter <- counter - int64 (ticks 700L)
    equal "the executive never sees less" reached (qpcAdvance run)
    let count = ref None
    client <- fun left ->
        count.Value <- guestCount s.App.AppClock
        compute left
    turn s run |> ignore
    equal "nor does the next client" (Some reached) count.Value
    pass 1000L
    let later = qpcAdvance run
    equal "the count goes on" (hostUs ()) later
    counter <- counter - int64 (ticks 300L)
    turn s run |> ignore
    equal "a client starts from what the executive saw" (Some later) count.Value

// ---- the budget ----------------------------------------------------------------

let testDeadline () =
    let s, run = session AppDesktop, appRunCreate ()
    client <- compute
    for op in [ 7L; 5L ] do
        let start = hostUs ()
        submit s run op 1200L
        check "stopped by its budget" (play s run 50L 10)
        equal "at its deadline, over several turns" (1200L, 3) (hostUs () - start, slices)
        equal "delivered" 0L (result ())
        equal "reason" 2L (field s 160)
        resume s

    submit s run 5L 0L
    check "no budget, no stop" (not (play s run 50L 20))
    equal "every turn ran" 20 slices
    equal "no ticket" 0L (ticketOf s)

    // The client's own stop wins, even in the deadline's last tick.
    for reason in [ 1; 3 ] do
        submit s run 5L 300L
        client <- fun left ->
            compute left |> ignore
            reason
        check "stopped by itself" (play s run 0L 1)
        equal "its own reason" (int64 reason) (field s 160)
        check "the budget was spent" (deadlinePassed run.RunUntil)
        resume s

    // Time that passes before the first slice ends no run by itself.
    submit s run 5L 10L
    pass 400L
    client <- stopAfter 20L 1
    check "a late client still runs" (play s run 0L 1)
    equal "up to its syscall" (1L, 1) (field s 160, slices)
    resume s

let testImageRetry () =
    let s, run = session AppDesktop, appRunCreate ()
    let faultThenCompute left = if slices = 1 then stopAfter 100L 3 left else compute left
    client <- faultThenCompute
    pager <- fun () ->
        pass 300L
        true
    let start = hostUs ()
    submit s run 7L 800L
    check "a supplied page ends no run" (not (turn s run))
    equal "and issues no ticket" (0L, 99L) (ticketOf s, result ())
    check "stopped" (play s run 0L 10)
    equal "by the first deadline" (800L, 2L) (hostUs () - start, field s 160)
    resume s

    pager <- fun () ->
        pass 2000L
        true
    submit s run 5L 800L
    check "the page outlasts the budget" (not (turn s run))
    check "the client runs again first" (play s run 0L 1)
    equal "and is then interrupted" (2, 2L) (slices, field s 160)
    resume s

    pager <- fun () -> false
    submit s run 5L 800L
    check "a refused page is a fault" (turn s run)
    equal "delivered as one" (3L, 14L) (field s 160, field s 168)

let testOtherRuns () =
    // A legacy caller's RDX is not a budget, and its client has no clock.
    let s, run = session AppLegacy, appRunCreate ()
    pass 5000L
    let granted = ResizeArray<int64<tsc>>()
    client <- fun left ->
        granted.Add left
        compute left
    submit s run 5L 1L
    check "legacy: no budget" (not (play s run 0L 3))
    equal "legacy: whole turns" [ ticks 500L; ticks 500L; ticks 500L ] (List.ofSeq granted)
    equal "legacy: no clock" (0L, 0) (kRd64 s.App.AppClock 64<bytes>, kRd32 s.App.AppClock 96<bytes>)
    client <- stopAfter 10L 1
    check "legacy: syscall" (turn s run)
    equal "legacy: no stamp" (1L, 0L) (field s 160, field s 168)

    // A desktop thread resumed in another way.
    let s, run = session AppDesktop, appRunCreate ()
    for op in [ 1L; 3L ] do
        submit s run op 1L
        client <- compute
        check "no budget" (not (play s run 0L 3))
        client <- stopAfter 10L 1
        check "syscall" (turn s run)
        equal "no stamp" 0L (field s 168)
        resume s

// ---- the record ----------------------------------------------------------------

let testStamp () =
    let s = session AppDesktop
    // Millisecond 14 is not a page fault, though the saved state remembers one.
    for reason, budget, time in [ 1, 0L, 200L; 2, 200L, 1000L ] do
        let run = appRunCreate ()
        counter <- lyrTimeTsc0 + int64 (ticks 13900L)
        client <- stopAfter time reason
        submit s run 5L budget
        check "stopped" (turn s run)
        equal "reason and stamp" (int64 reason, 14L) (field s 160, field s 168)
        equal "no fault details" (0L, 0L) (field s 176, field s 184)
        resume s

    let fault vector =
        let run = appRunCreate ()
        client <- stopAfter 10L 3
        kWr64 s.Saved 1232<bytes> vector
        submit s run 5L 0L
        check "faulted" (turn s run)
        let record = field s 160, field s 168, field s 176, field s 184
        resume s
        record
    equal "page fault" (3L, 14L, 0xdead000L, 6L) (fault 14L)
    equal "protection fault" (3L, 13L, 0L, 0L) (fault 13L)

    counter <- lyrTimeTsc0 + int64 (ticks (((1L <<< 30) + 5L) * 1000L))
    client <- stopAfter 10L 1
    let run = appRunCreate ()
    submit s run 5L 0L
    check "stopped" (turn s run)
    equal "the stamp has 30 bits" 5L (field s 168)
    counter <- lyrTimeTsc0 + int64 (ticks 20000L)

// ---- the interruption's ticket ---------------------------------------------------

let refused name (s: Session) ticket =
    let thread = s.Thread.Execution
    check (name + ": no service") (not (UserProcess.takeDelegatedService thread ticket))
    check (name + ": no reply") (not (UserProcess.replyDelegatedTrap thread ticket 7L))
    check (name + ": no retry") (not (UserProcess.retryDelegatedFault thread ticket))

let testInterrupt () =
    let s, run = session AppDesktop, appRunCreate ()
    client <- compute
    let interrupt () =
        submit s run 5L 100L
        check "interrupted" (turn s run)
        ticketOf s
    let first = interrupt ()
    check "a ticket" (first <> 0L && UserProcess.delegatedTrapOpen s.Thread.Execution first)
    for i = 0 to 17 do equal "register" (kRd64 s.Saved (i * 8<bytes>)) (field s (i * 8))
    equal "GS" 0x8001234000L (field s 144)
    for i = 0 to 63 do equal "FX state" (kRd64 s.Saved (176<bytes> + i * 8<bytes>)) (field s (192 + i * 8))
    refused "interruption" s first
    check "still stopped" (not (UserProcess.delegatedThreadRunnable s.Thread.Execution))
    resume s
    let second = interrupt ()
    check "a new ticket" (second > first)
    refused "stale" s first
    check "stale: no reload" (not (UserProcess.reloadDelegatedThread s.Thread.Execution first))
    check "still open" (UserProcess.delegatedTrapOpen s.Thread.Execution second)
    resume s
    check "used once" (not (UserProcess.reloadDelegatedThread s.Thread.Execution second))

/// The client loses its authority or its record during the slice that spends its budget.
let testLostClient () =
    for name, expected, lose in
        [ "withdrawn", -1L, (fun (s: Session) -> check "withdraw" (UserProcess.withdrawChild s.Owner s.Serial))
          "torn down", -1L, (fun (s: Session) -> UserProcess.revokeDelegatedChild s.Child)
          "record replaced", -14L, (fun (s: Session) -> mapFrame s.App.AppChild recordVa (page ()) (umNx ||| 7L))
          "record shared", -14L, (fun (s: Session) -> mapFrame s.App.AppChild recordVa (s.Record - 0x40L<kva>) (umNx ||| umLoan ||| 7L)) ] do
        let s, run = session AppDesktop, appRunCreate ()
        client <- fun left ->
            lose s
            compute left
        submit s run 7L 100L
        check (name + ": over") (turn s run)
        equal (name + ": result") expected (result ())
        equal (name + ": no ticket") 0L (ticketOf s)
        check (name + ": retired")
            (Option.isNone s.App.AppThreads.[0] && not (UserProcess.delegatedThreadRunnable s.Thread.Execution))

testClockMapping ()
testClock ()
testMonotonic ()
testDeadline ()
testImageRetry ()
testOtherRuns ()
testStamp ()
testInterrupt ()
testLostClient ()

printfn "desktop_slice_test: PASS=%d FAIL=%d" passed failed
if failed > 0 then exit 1
