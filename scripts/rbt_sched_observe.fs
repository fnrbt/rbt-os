module RbtSchedObserve

let private require ok message =
    if not ok then kernelPanic message

let private signal rb value =
    require (ringTryWrite rb value = 1) "scheduler test ring full"

let private receive rb =
    let value = syncUntil (Recv rb) (deadlineInMs 3000L<ms>)
    require (value <> NOT_READY) "scheduler test message timeout"
    value

let private waitBlocked (pid: Pid) (cpu: int) =
    let limit = deadlineInMs 3000L<ms>
    let mutable blocked = false
    while not blocked && not (deadlinePassed limit) do
        let s = rtProcSchedSnapshot pid
        blocked <- s.Serial > 0 && s.Dispatches > 0L && not s.Runnable &&
                   (rtCpuSchedSnapshot cpu).RunningPid <> pid
        if not blocked then yield_ ()
    require blocked "scheduler test worker did not block"

let private hog (inbox, outbox) =
    signal outbox (cpuIndex ())
    let limit = deadlineInMs 5000L<ms>
    // Deliberately never yield on this AP until the BSP has observed the backlog.
    while ringTryRead inbox < 0 && not (deadlinePassed limit) do cpuRelax ()
    require (not (deadlinePassed limit)) "scheduler test hog release timeout"

let private sleeper (inbox, outbox) =
    require (syncUntil Never (deadlineInMs 100L<ms>) = NOT_READY) "scheduler test timer outcome"
    signal outbox (cpuIndex ())
    require (receive inbox = 11) "scheduler test cross-core wake payload"
    signal outbox 11
    require (receive inbox = 12) "scheduler test sleeper exit payload"

let private rounds = 8

let private fair (mine, peer, finished, exit) =
    let mutable other = 0
    for i in 1 .. rounds do
        let mutable n = ringTryRead peer
        while n >= 0 do
            other <- n
            n <- ringTryRead peer
        require (i - other <= 2) "scheduler test runnable peer starved"
        spinUs 200L<us>
        signal mine i
        yield_ ()
    signal finished (cpuIndex ())
    require (receive exit = 1) "scheduler test fairness worker exit payload"

let private noWork () = ()

let private waitRetired identity =
    let limit = deadlineInMs 3000L<ms>
    while not (rtProcRetired identity) && not (deadlinePassed limit) do yield_ ()
    require (rtProcRetired identity) "scheduler test worker did not retire"

let private checkRetired pid serial =
    // IPC revocation can precede stack retirement. Another boot client can
    // also have reused this slot by the time the observer runs.
    waitRetired (procIdentityOf pid serial)
    require (procSerialAlive serial = 0) "scheduler test retired serial still live"
    let s = rtProcSchedSnapshot pid
    require (s.Serial <> serial) "scheduler test retired identity still visible"
    if s.Serial = 0 then
        require (s.Dispatches = 0L && not s.Runnable && s.RunTicks = 0L<tsc>)
            "scheduler test stale counters on empty slot"

let private admitted (inbox, outbox) =
    signal outbox (cpuIndex ())
    require (receive inbox = 1) "scheduler test admission worker exit payload"

let private budgetPeer (requests, replies) =
    for phase in 1 .. 3 do
        require (receive requests = phase) "scheduler test budget peer request"
        signal replies phase

let private budgeted (slice: int64<us>, requests, replies, finished) =
    for phase in 1 .. 3 do
        signal requests phase
        spinUs (slice * 2L)
        require (ringTryRead replies = -1) "scheduler test unexpectedly preempted native work"
        if phase = 1 then
            require (procCheckpoint ()) "scheduler test missed elapsed budget"
        elif phase = 2 then
            require (syncUntil (Always 17) deadlineNever = 17) "scheduler test lost ready result"
        else
            require (syncUntil Never (deadlineInUs 0L<us>) = NOT_READY) "scheduler test expired poll result"
        require (ringTryRead replies = phase) "scheduler test budget failed to give peer a turn"
    signal finished (cpuIndex ())

let private timedPeer reply =
    let d = deadlineInMs 10L<ms>
    require (syncUntil Never d = NOT_READY) "scheduler test local timer outcome"
    signal reply 1

let private checkTimerCheckpoint heap stack =
    let reply = ringCreate 2
    let id = spawnPlacedWithIdentity "sched-timer" (cpuPinned 0) procMaxSlice heap stack reply timedPeer
    require (id <> 0L<procidentity>) "scheduler test local timer spawn"
    waitBlocked (procIdentityPid id) 0
    // Without a service point for overdue timers the controller's full
    // one-second slice would win, even when it explicitly cooperates.
    spinUs 12000L<us>
    require (ringTryRead reply = -1 && procCheckpoint () && ringTryRead reply = 1)
        "scheduler test long slice delayed a local deadline"
    waitRetired id
    ringFree reply

let private checkBudget heap stack =
    let requests = ringCreate 4
    let replies = ringCreate 4
    let finished = ringCreate 4
    let local = cpuPinned 0
    let slice = 1000L<us>
    let victim = spawnPlacedWithIdentity "sched-budget-peer" local procMaxSlice heap stack (requests, replies) budgetPeer
    let worker = spawnPlacedWithIdentity "sched-budget" local slice heap stack (slice, requests, replies, finished) budgeted
    require (victim <> 0L<procidentity> && worker <> 0L<procidentity>) "scheduler test budget spawn"
    require (receive finished = 0) "scheduler test budget affinity"
    waitRetired worker
    waitRetired victim
    ringFree requests
    ringFree replies
    ringFree finished

let private controller (cpu: int) =
    require (cpu > 1 && cpuIndex () = 0) "scheduler test needs BSP and two APs"
    let hogIn = ringCreate 4
    let hogOut = ringCreate 4
    let sleepIn = ringCreate 4
    let sleepOut = ringCreate 4
    let roundA = ringCreate 16
    let roundB = ringCreate 16
    let doneA = ringCreate 4
    let doneB = ringCreate 4
    let exitA = ringCreate 4
    let exitB = ringCreate 4
    let heap = heapSize 0L<bytes>
    let stack = 65536L<bytes>
    let pinned = cpuPinned cpu
    let sleeping = spawnPlacedWithIdentity "sched-sleeper" pinned procMaxSlice heap stack (sleepIn, sleepOut) sleeper |> procIdentityPid
    require (sleeping <> 0<pid> && receive sleepOut = cpu) "scheduler test sleeper affinity"
    waitBlocked sleeping cpu
    let slept = rtProcSchedSnapshot sleeping
    let sleeperId = procIdentityOf sleeping slept.Serial
    require (rtProcWindowPages sleeperId >= 274 && (rtProcScopedStats sleeperId).Cpu = cpu)
        "scheduler test missing scoped worker"
    require (slept.Dispatches = 2L && slept.ReadySamples = 2L) "scheduler test missed timer wake latency"
    let spinning = spawnPlacedWithIdentity "sched-hog" pinned 1000L<us> heap stack (hogIn, hogOut) hog |> procIdentityPid
    require (spinning <> 0<pid> && receive hogOut = cpu) "scheduler test hog affinity"
    let busy0 = rtCpuSchedSnapshot cpu
    let hog0 = rtProcSchedSnapshot spinning
    let a = spawnPlacedWithIdentity "sched-fair-a" pinned procMaxSlice heap stack (roundA, roundB, doneA, exitA) fair |> procIdentityPid
    let b = spawnPlacedWithIdentity "sched-fair-b" pinned procMaxSlice heap stack (roundB, roundA, doneB, exitB) fair |> procIdentityPid
    require (a <> 0<pid> && b <> 0<pid>) "scheduler test fairness spawn"

    // CPU 0 is not in the placement set. CPU `cpu` is pinned and backlogged;
    // two live admissions should both go to its less loaded allowed neighbor.
    let peerCpu = cpu - 1
    let either = cpuPlacementOr pinned (cpuPinned peerCpu)
    let admittedInA = ringCreate 4
    let admittedOutA = ringCreate 4
    let admittedInB = ringCreate 4
    let admittedOutB = ringCreate 4
    let deniedArgs = admittedInA, admittedOutA
    let offline = spawnPlacedWithIdentity "sched-denied" (cpuPinned (rtMaxCpus - 1)) procMaxSlice heap stack deniedArgs admitted
    let zero = spawnPlacedWithIdentity "sched-denied" either 0L<us> heap stack deniedArgs admitted
    let over = spawnPlacedWithIdentity "sched-denied" either (procMaxSlice + 1L<us>) heap stack deniedArgs admitted
    require (offline = 0L<procidentity> && zero = 0L<procidentity> && over = 0L<procidentity>)
        "scheduler test accepted offline CPU or invalid slice"
    let tooSmall = heapSize 1L<bytes>
    for _ in 1 .. 5 do
        let rejected = spawnPlacedWithIdentity "sched-tiny-heap" (cpuPinned peerCpu) procMaxSlice tooSmall stack deniedArgs admitted
        require (rejected = 0L<procidentity>) "scheduler test accepted an unusable heap"
    let admittedA = spawnPlacedWithIdentity "sched-admit-a" either procMaxSlice heap stack (admittedInA, admittedOutA) admitted
    let admittedB = spawnPlacedWithIdentity "sched-admit-b" either procMaxSlice heap stack (admittedInB, admittedOutB) admitted
    require (admittedA <> 0L<procidentity> && admittedB <> 0L<procidentity> &&
             receive admittedOutA = peerCpu && receive admittedOutB = peerCpu)
        "scheduler test did not balance within allowed CPUs"
    require (ringTryRead admittedOutA = -1) "scheduler test denied worker executed"
    let limit = deadlineInMs 2000L<ms>
    let mutable waitingA = rtProcSchedSnapshot a
    let mutable waitingB = rtProcSchedSnapshot b
    while not (procSchedStarved 20000L<us> waitingA && procSchedStarved 20000L<us> waitingB) &&
          not (deadlinePassed limit) do
        delayUs 1000
        waitingA <- rtProcSchedSnapshot a
        waitingB <- rtProcSchedSnapshot b
    let busy1 = rtCpuSchedSnapshot cpu
    let hog1 = rtProcSchedSnapshot spinning
    let stillSleeping = rtProcSchedSnapshot sleeping
    let starved (s: ProcSchedStats) =
        s.Cpu = cpu && s.Dispatches = 0L && s.RunTicks = 0L<tsc> && procSchedStarved 20000L<us> s
    require (starved waitingA && starved waitingB) "scheduler test undetected ready starvation"
    require (busy0.RunningPid = spinning && busy1.RunningPid = spinning &&
             busy1.BusyTicks > busy0.BusyTicks && busy1.Dispatches = busy0.Dispatches &&
             busy1.BusyTicks - busy0.BusyTicks = busy1.OnlineTicks - busy0.OnlineTicks &&
             hog1.RunTicks > hog0.RunTicks && hog1.MaxSliceTicks = hog1.RunTicks &&
             not (procSchedStarved 20000L<us> hog1)) "scheduler test running CPU load accounting"
    require (stillSleeping.Dispatches = slept.Dispatches && stillSleeping.RunTicks = slept.RunTicks &&
             not (procSchedStarved 20000L<us> stillSleeping)) "scheduler test charged blocked time"

    signal sleepIn 11
    // The AP cannot run the signaled worker until its hog returns. Its
    // wait had no expired deadline and must accrue ready time now, not
    // from the start of the preceding sleep.
    delayUs 3000
    let signaled = rtProcScopedStats sleeperId
    require (procSchedStarved 1000L<us> signaled && signaled.Dispatches = slept.Dispatches &&
             signaled.PendingTicks < (rtProcSchedSnapshot a).PendingTicks) "scheduler test untimed signal starvation"
    signal hogIn 1
    require (receive doneA = cpu && receive doneB = cpu) "scheduler test fairness affinity"
    require (receive sleepOut = 11) "scheduler test sleeper wake acknowledgement"
    waitBlocked a cpu
    waitBlocked b cpu
    waitBlocked sleeping cpu
    let ranA = rtProcSchedSnapshot a
    let ranB = rtProcSchedSnapshot b
    let woke = rtProcSchedSnapshot sleeping
    let productive (s: ProcSchedStats) (waiting: ProcSchedStats) =
        s.Dispatches = int64 (rounds + 1) && s.ReadySamples = s.Dispatches &&
        s.RunTicks > s.MaxSliceTicks && s.MaxSliceTicks > 0L<tsc> &&
        s.ReadyTicks >= s.MaxReadyTicks && s.MaxReadyTicks >= waiting.PendingTicks
    require (productive ranA waitingA && productive ranB waitingB) "scheduler test lost fairness samples"
    require (woke.Dispatches = slept.Dispatches + 1L && woke.ReadySamples = slept.ReadySamples + 1L &&
             woke.RunTicks > slept.RunTicks && woke.ReadyTicks - slept.ReadyTicks >= signaled.PendingTicks)
        "scheduler test missed ring wake latency"

    signal exitA 1
    signal exitB 1
    signal sleepIn 12
    checkRetired a ranA.Serial
    checkRetired b ranB.Serial
    checkRetired sleeping woke.Serial
    checkRetired spinning hog1.Serial

    // With both admissions still live on peerCpu, the retired workers no
    // longer count against the original CPU, even before explicit reaping.
    let admittedInC = ringCreate 4
    let admittedOutC = ringCreate 4
    let admittedC = spawnPlacedWithIdentity "sched-admit-c" either procMaxSlice heap stack (admittedInC, admittedOutC) admitted
    require (admittedC <> 0L<procidentity> && receive admittedOutC = cpu)
        "scheduler test retired slots still counted at admission"
    for rb in [|admittedInA; admittedInB; admittedInC|] do signal rb 1
    waitRetired admittedA
    waitRetired admittedB
    waitRetired admittedC
    for rb in [|admittedInA; admittedOutA; admittedInB; admittedOutB; admittedInC; admittedOutC|] do
        ringFree rb
    procReapDead ()
    let post = rtCpuSchedSnapshot cpu
    require (post.BusyTicks > busy1.BusyTicks && post.OnlineTicks >= post.BusyTicks &&
             post.Dispatches >= busy1.Dispatches + ranA.Dispatches + ranB.Dispatches)
        "scheduler test retired CPU time lost"

    // Fill any lower free slots without yielding on CPU 0, so A is reused even
    // if unrelated boot procs finished while the AP workers were running.
    let retired = Array.zeroCreate<int> maxProcs
    let mutable n = 0
    let mutable p = 0<pid>
    while p <> a && n < maxProcs do
        p <- spawnProc "sched-reuse" 0 heap stack noWork
        require (p <> 0<pid>) "scheduler test replacement spawn"
        let fresh = rtProcSchedSnapshot p
        require (fresh.Serial > 0 && fresh.Serial <> ranA.Serial && fresh.Cpu = 0 &&
                 fresh.Runnable && fresh.Dispatches = 0L && fresh.RunTicks = 0L<tsc> &&
                 fresh.MaxReadyTicks = 0L<tsc>) "scheduler test stale counters on slot reuse"
        retired.[int p] <- fresh.Serial
        n <- n + 1
    require (p = a) "scheduler test did not reuse AP process slot"
    // Keep every replacement on this CPU without yielding. Fill through
    // the last slot, check admission failure, then retire the whole group.
    while p <> 0<pid> && n < maxProcs do
        p <- spawnProc "sched-fill" 0 heap stack noWork
        if p <> 0<pid> then
            let s = rtProcSchedSnapshot p
            require (s.Runnable && s.Serial > 0 && retired.[int p] = 0)
                "scheduler test duplicate or unwired process slot"
            retired.[int p] <- s.Serial
            n <- n + 1
    require (p = 0<pid> && retired.[maxProcs - 1] > 0)
        "scheduler test process table bounds"
    require ((rtProcScopedStats sleeperId).Serial = 0 && rtProcWindowPages sleeperId = 0)
        "scheduler test leaked replacement stats"
    for i in 1 .. maxProcs - 1 do
        if retired.[i] <> 0 then checkRetired (i * 1<pid>) retired.[i]
    procReapDead ()
    for rb in [|hogIn; hogOut; sleepIn; sleepOut; roundA; roundB; doneA; doneB; exitA; exitB|] do
        ringFree rb
    checkBudget heap stack
    checkTimerCheckpoint heap stack
    putS "[SCHED-TEST] PASS affinity, admission, budget, fairness, and slot reuse\n"

let start cpu =
    let p = spawnPlacedWithIdentity "sched-test" (cpuPinned 0) procMaxSlice (heapSize 0L<bytes>) 0L<bytes> cpu controller
    require (p <> 0L<procidentity>) "scheduler test controller spawn"
