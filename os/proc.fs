[<AutoOpen>]
module Proc

// PIT channel 2 in mode 0: 11932 input clocks are approximately 10 ms.
let procPitTicks () =
    let gatePort = ioPortOf 0x61
    let data = ioPortOf 0x42
    let gate = ioRd8 gatePort 0<regoff>
    ioWr8 gatePort 0<regoff> ((gate &&& 0xFD) ||| 1)
    ioWr8 (ioPortOf 0x43) 0<regoff> 0xB0
    ioWr8 data 0<regoff> (11932 &&& 255)
    ioWr8 data 0<regoff> (11932 >>> 8)
    let t0 = cycles ()
    let mutable guard = 0
    while (ioRd8 gatePort 0<regoff> &&& 0x20) = 0 && guard < 100000000 do
        guard <- guard + 1
    let elapsed = cycles () - t0
    ioWr8 gatePort 0<regoff> gate
    if guard < 100000000 then elapsed else 0L<tsc>
// Native process lifetime lives in Rt. Never point the ISR at rtProcRec:
// the ISR's SLEEPING (3) means DEAD in the runtime lifecycle. The wait
// cell is separate and the scheduler cannot resume a still-switching stack.
let mutable nativeIdtr = kptrNull

let nativeExceptionsInit () =
    let idt = pageAllocK ()
    let arena = pageAllocContiguousK 4
    let idtr = pageAllocK ()
    if idt = kptrNull || arena = kptrNull || idtr = kptrNull then
        kernelPanic "out of pages"
    kZero idt 4096<bytes>
    stubsInit idt (cpuReadCS ()) (mmioOf 0xFEE000B0L) arena 16384<bytes>
    excStubsInstall ()
    kWr16 idtr 0<bytes> (256 * 16 - 1)
    kWrPtr idtr 2<bytes> idt
    nativeIdtr <- idtr
    hwLoadIdtr idtr

let maxProcs = rtMaxPids
let procReapDead () = rtReapDead ()
let procHeapDump () =
    for pid in 1 .. maxProcs - 1 do rtHeapReport pid |> ignore
let getMyPid () = int (selfPid ())
let getLapicId () = rtLapicId ()
let mutable bspLapicId = 0
let mutable tscPerUs = 0
let mutable tscPerLapicX256 = 0
let mutable procTimerCounter = kptrNull

let procTimerInit () =
    // The first CPU installs the shared EOI gate before any one-shot can fire.
    procTimerCounter <- pageAllocK ()
    if procTimerCounter = kptrNull then kernelPanic "no LAPIC timer counter"
    kZero procTimerCounter pageBytes
    hwSetCf8Lock (kAdd procTimerCounter 128<bytes>)
    ipcInitLock <- kAdd procTimerCounter 192<bytes>
    isrPreemptTimerStub 48<vector> procTimerCounter (rtAreaGet ())
    regWr32 lapicMmio 0xF0<regoff> 0x1FF
    regWr32 lapicMmio 0x3E0<regoff> 0x0B
    regWr32 lapicMmio 0x320<regoff> (0x10000 ||| 48)
    regWr32 lapicMmio 0x380<regoff> 0x7FFFFFFF
    let t0 = cycles ()
    let initial = regRd32 lapicMmio 0x390<regoff>
    spinUs 2000L<us>
    let elapsed = initial - regRd32 lapicMmio 0x390<regoff>
    let ticks = cycles () - t0
    regWr32 lapicMmio 0x380<regoff> 0
    if elapsed <= 0 then kernelPanic "LAPIC timer stopped"
    tscPerLapicX256 <- int (int64 ticks * 256L / int64 elapsed)
    if tscPerLapicX256 <= 0 then kernelPanic "LAPIC calibration"

let procInit (rate: int) =
    if rate <= 0 then kernelPanic "TSC rate"
    timeSetTscPerUs (int64 rate)
    tscPerUs <- rate
    bspLapicId <- getLapicId ()
    cpuIndex () |> ignore
    ipcInit ()
    procTimerInit ()

/// The composer moves selected endpoints into a reserved identity and
/// returns only the child's root. No child code runs on failure; every
/// endpoint moved into an unpublished identity is retired before pid reuse.
let spawnWithEndpointWiring name cpu hs stackBytes (wire: ProcIdentity -> 'R option)
                            ([<HeapEntry>] entry: 'R -> unit) : ProcIdentity =
    spawnWithWiring name cpu hs stackBytes wire entry endpointAbort

let procSerialOf (pid: int) =
    if pid = 0 then 0
    elif pid < 0 || pid >= maxProcs then -2
    else
        let ser = ipcSerialOfPid pid
        if ser = 0 then -2 else ser

let procSerialAlive (serial: int) =
    let mutable pid = 1
    while pid < maxProcs && ipcSerialOfPid pid <> serial do pid <- pid + 1
    if serial > 0 && pid < maxProcs then 1 else 0

let ringOwnerAlive (rb: int) =
    let serial = ringOwnerSerial rb
    if serial = 0 then 1 else procSerialAlive serial

// One sorted intrusive deadline queue per CPU. Only that CPU links/unlinks
// its own processes; other CPUs and ISRs may only signal the wait word.
let procWait (pid: int) = rtWaitCell (pid * 1<pid>)
let ringWakeReader (rb: int) = ringSignal (ringWaiter rb)
let ringTryWriteWake (rb: int) (value: int) = ringTryWrite rb value

let procTimerHead (cpu: int) = rtTimerQueueHead cpu
let procTimerLink (pid: int) = kAdd (procWait pid) 16<bytes>
let procDeadline (pid: int) = rtWaitDeadline (procWait pid)

let procTimerInsert (cpu: int) (pid: int) (d: Deadline) =
    let mutable link = procTimerHead cpu
    let mutable next = kRd32 link 0<bytes>
    while next <> 0 && deadlineBeforeOrEqual (procDeadline next) d do
        link <- procTimerLink next
        next <- kRd32 link 0<bytes>
    kWr32 (procTimerLink pid) 0<bytes> next
    kWr32 link 0<bytes> pid

let procTimerRemove (cpu: int) (pid: int) =
    let mutable link = procTimerHead cpu
    let mutable next = kRd32 link 0<bytes>
    while next <> pid && next <> 0 do
        link <- procTimerLink next
        next <- kRd32 link 0<bytes>
    if next = 0 then kernelPanic "missing process timer"
    kWr32 link 0<bytes> (kRd32 (procTimerLink pid) 0<bytes>)

// One-shot preemption while a guest is running or the CPU is halted.
// Saturate before multiplying so a long deadline cannot wrap to 1 tick.
let procTimerArm (delta: int64<tsc>) =
    let ratio = int64 tscPerLapicX256
    if ratio <= 0L then kernelPanic "uncalibrated LAPIC timer"
    let ticks = int64 delta
    let count =
        if ticks <= 0L then 1
        elif ticks >= 2147483647L * ratio / 256L then 2147483647
        else
            let n = int (ticks * 256L / ratio)
            if n < 1 then 1 else n
    regWr32 lapicMmio 0x320<regoff> 48
    regWr32 lapicMmio 0x380<regoff> count

let procTimerStop () = regWr32 lapicMmio 0x380<regoff> 0

// Only the assigned CPU dispatches the process. Sleep is published before
// arming events; checking again afterwards closes the lost-wakeup window.
let private procDispatchResident (cpu: int) (pid: Pid) reclaim =
    let cell = rtWaitCell pid
    let wait = kRd64 cell 0<bytes>
    if wait = 3L && not (deadlinePassed (rtWaitDeadline cell)) then false
    else
        procTimerArm (usToCycles 4000L<us>)
        let exited = rtDispatch cpu pid wait
        procTimerStop ()
        if exited then
            let serial = ipcSerialOfPid (int pid)
            let enforced = ipcCapStrictOf (int pid) <> 0
            endpointRetire (int pid) serial
            bufCapSweep serial enforced
            rtFinishExit pid reclaim
        true

let procDispatch (cpu: int) (pid: Pid) =
    let p = int pid
    cpu >= 0 && cpu < rtMaxCpus && p > 0 && p < maxProcs &&
    bitmapNextSet (rtResidents cpu) p (p + 1) = p && rtProcRunnable pid &&
    procDispatchResident cpu pid false

let private procDispatchRange cpu residents start stop skip =
    let mutable i = start
    let mutable ran = 0
    while i < stop && ran = 0 do
        let p = bitmapNextSet residents i stop
        if p < stop && p <> skip && procDispatchResident cpu (p * 1<pid>) true then ran <- p
        i <- p + 1
    ran

// Opt in before AP startup so every scheduler inherits the same entry.
let mutable private idleHalt = codeOf 0L
let procEnableHaltIdle () =
    idleHalt <- stubInstall "sched-idle" [| 0xFBuy; 0xF4uy; 0xFAuy; 0xC3uy |] []

let private procIdleWait (first: int) =
    // Ring signals and remote spawns publish in memory, not via IPIs. Even
    // without local timers, recheck them within one short LAPIC interval.
    let delay = if first = 0 then 250L<us> else min 250L<us> (remainingUs (procDeadline first))
    if delay < 10L<us> then cpuRelax ()
    elif irqSaveDisable () then
        procTimerArm (usToCycles delay)
        // STI; HLT is indivisible with respect to maskable interrupts, so
        // a one-shot that expires before HLT cannot strand this CPU.
        callCode0 idleHalt |> ignore
        procTimerStop ()
        irqRestore true
    else cpuRelax ()

// Interleave at most one expired deadline with one ordinary round-robin
// dispatch. Neither a timer backlog nor a newly ready low PID resets the
// cursor. The timer winner cannot take both turns in the same iteration.
let procScheduleWith (cpu: int) (atBoundary: unit -> unit) =
    rtSchedStart cpu
    rtHeapFaultCpu ()
    let head = procTimerHead cpu
    let residents = rtResidents cpu
    let mutable cursor = 1
    let mutable polls = 0
    while true do
        atBoundary ()
        let first = kRd32 head 0<bytes>
        let urgent = first <> 0 && deadlinePassed (procDeadline first) && procDispatchResident cpu (first * 1<pid>) true
        let skip = if urgent then first else 0
        let next = procDispatchRange cpu residents cursor maxProcs skip
        let ran = if next <> 0 then next else procDispatchRange cpu residents 1 cursor skip
        if ran <> 0 then cursor <- if ran + 1 = maxProcs then 1 else ran + 1
        if ran <> 0 || urgent then polls <- 0
        elif idleHalt = codeOf 0L then cpuRelax ()
        elif polls < 32 then
            // Keep a burst of short cross-CPU handoffs off the LAPIC path.
            polls <- polls + 1
            cpuRelax ()
        else procIdleWait first

let procSchedule (cpu: int) = procScheduleWith cpu (fun () -> ())

/// A proc that has continuously been eligible for at least the caller's
/// positive starvation threshold; running and blocked procs are excluded.
/// Compare MaxReadyTicks separately to detect delayed dispatches after the fact.
let procSchedStarved (limit: int64<us>) (stats: ProcSchedStats) =
    stats.Runnable && int64 stats.PendingTicks / int64 tscPerUs >= int64 limit

let yield_ () =
    rtGcSafePoint ()
    yieldProc ()

/// Yield for an elapsed budget or overdue local timer at a safe point.
/// Code that never yields, blocks or checks can still monopolize its CPU.
let procCheckpoint () =
    let due = rtCheckpointDue false
    if due then yield_ ()
    due

let private syncCheckpoint () =
    if rtCheckpointDue true then yield_ ()

let rec procArm (evt: Event) (pid: int) (state: KPtr) =
    match evt with
    | Recv rb -> ringSetWaiterWord rb pid
    | Send(rb, _) -> ringSetWriter rb pid
    | EndpointRecv rx -> endpointArmRecv rx (pid <> 0)
    | EndpointSend(tx, _) -> endpointArmSend tx (pid <> 0)
    | Choose(a, b) -> procArm a pid state; procArm b pid state
    | Wrap(inner, _) -> procArm inner pid state
    | WaitIrq w -> irqSetWaiter w state
    | Always _ | Never -> ()

let syncUntil (evt: Event) (deadline: Deadline) : int =
    let mutable result = trySync evt
    if result = NOT_READY && not (deadlinePassed deadline) then
        let pid = getMyPid ()
        if pid = 0 then kernelPanic "idle cannot block"
        let cell = procWait pid
        let mutable waiting = true
        while waiting do
            rtGcSafePoint ()
            rtWaitSetDeadline cell deadline
            kWr64 cell 0<bytes> 3L
            procArm evt pid cell
            dmaRmb ()
            if not (evtReady evt) && not (deadlinePassed deadline) then
                if deadlineIsNever deadline then yieldProc ()
                else
                    let cpu = cpuIndex ()
                    procTimerInsert cpu pid deadline
                    yieldProc ()
                    procTimerRemove cpu pid
            procArm evt 0 kptrNull
            kWr64 cell 0<bytes> 2L
            result <- trySync evt
            waiting <- result = NOT_READY && not (deadlinePassed deadline)
            if waiting then syncCheckpoint ()
    // Even a ready event or an already expired poll must be cooperative.
    syncCheckpoint ()
    result

let sync (evt: Event) (ticks: int) =
    let d =
        if ticks <= 0 then deadlineNever
        else deadlineAfterTicks (cycles ()) ticks
    syncUntil evt d

let delayUs (us: int) =
    let dt = int64 us * 1L<us>
    if us > 50 && getMyPid () <> 0 then syncUntil Never (deadlineInUs dt) |> ignore
    elif us > 0 then spinUs dt

// Send a buf through a ring: given to the ring's reader (ringSetReader).
// No reader registered: a bearer grant (audit) / refused (enforce).
// Ring full: the grant is taken back. 1 = sent.
let ringSendBuf (rb: int) (h: int) : int =
    let bound = ringTrySendBoundBuf rb h
    if bound >= 0 then bound
    else
        let rs0 = ringReaderSerial rb
        let rs = if rs0 > 0 && procSerialAlive rs0 = 0 then -1 else rs0
        let dest = if rs >= 0 then rs else bufBearer
        if rs < 0 then bufCapBearer <- bufCapBearer + 1
        if rs < 0 && bufCapMode = 2 then
            bufCapDenied <- bufCapDenied + 1
            bufCapLog "denied (ring has no reader)" 7 h kptrNull
            0
        elif bufGiveTo h dest = 0 then 0
        elif ringTryWriteWake rb h = 1 then 1
        else
            bufReclaim h dest
            0


// Capability transfer by pid (see bufGiveTo / bufShareTo in ipc.fs).
let bufGive (h: int) (pid: int) : int = bufGiveTo h (procSerialOf pid)
let bufShare (h: int) (pid: int) : int = bufShareTo h (procSerialOf pid)

// Receive a buf sent with ringSendBuf (blocking) and take it. 0 = not ours.
let ringRecvBuf (rb: int) : int =
    let h = sync (Recv rb) 0
    if bufTake h = 1 then h else 0

