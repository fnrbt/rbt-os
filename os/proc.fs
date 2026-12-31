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
    let arena = pageAllocContiguousK 16
    let idtr = pageAllocK ()
    if idt = kptrNull || arena = kptrNull || idtr = kptrNull then
        kernelPanic "out of pages"
    kZero idt 4096<bytes>
    stubsInit idt (cpuReadCS ()) (mmioOf 0xFEE000B0L) arena 65536<bytes>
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
    ClockPage.init (int64 rate * 1000000L) lyrTimeTsc0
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

// ---- ring-3 gates private to APs (opt/fsc/supervision-ap) ----
// All state is in raw pages that never move, so every heap sees the same.
//   procTimerCounter +256: the BSP gate's state page, or 0 while disabled. The
//     BSP writes it once, before any AP starts.
//   BSP gate state +2048: 64 bytes per CPU index: +0 the AP gate's state page,
//     +8 its entry, +16 phase. The AP writes its own row while the BSP waits
//     for it; only the BSP then marks the row ready, on admitting that AP.
//   AP gate state +3104: the BSP gate's state page.
let private supervisionBootOff = 256<bytes>
let private supervisionRowsOff = 2048
let private supervisionRowBytes = 64
let private supervisionOwnerOff = 3104<bytes>
let private supervisionPrepared = 1L
let private supervisionReady = 2L
// Handlers that interrupt user code are short native stubs; a panic moves to
// its own stack.
let private supervisionStackPages = 4

let private supervisionRow (owner: KPtr) (cpu: int) =
    kAdd owner ((supervisionRowsOff + cpu * supervisionRowBytes) * 1<bytes>)

/// Opt in: BSP, once, right after creating its gate and before starting APs.
let internal supervisionApEnable (bsp: Ring3Gate) : unit =
    kWrPtr procTimerCounter supervisionBootOff bsp.Ring3State

// This CPU's timer is programmed as procTimerArm expects, and it counts. The
// LVT is still masked, so the test cannot leave an interrupt pending.
let private supervisionTimerReady () =
    let configured =
        tscPerLapicX256 > 0 &&
        regRd32 lapicMmio 0xF0<regoff> &&& 0x100 <> 0 &&
        regRd32 lapicMmio 0x3E0<regoff> &&& 0x0B = 0x0B &&
        regRd32 lapicMmio 0x320<regoff> &&& 0x700FF = (0x10000 ||| 48)
    if not configured then false
    else
        regWr32 lapicMmio 0x380<regoff> 0x7FFFFFFF
        let first = regRd32 lapicMmio 0x390<regoff>
        spinUs 20L<us>
        let counting = regRd32 lapicMmio 0x390<regoff> < first
        procTimerStop ()
        counting

/// On an AP with interrupts masked, after its descriptor tables and LAPIC are
/// set up and before it reports to the BSP. Builds this CPU's gate, or changes
/// nothing if the option is off or the CPU or memory does not allow it.
let internal supervisionApPrepare (cpu: int) (tss: KPtr) : unit =
    let owner = kRdPtr procTimerCounter supervisionBootOff
    if owner <> kptrNull && cpu > 0 && cpu < rtMaxCpus && supervisionTimerReady () then
        // Interrupt stack, state, IDT and code, in this order.
        let count = supervisionStackPages + 2 + ring3LocalCodePages
        let block = pageAllocContiguousK count
        if block <> kptrNull then
            kZero block (count * pageBytes)
            let state = kAdd block (supervisionStackPages * pageBytes)
            let idt = kAdd state pageBytes
            let code = kAdd idt pageBytes
            if not (ring3LocalSupported code) then pageFreeContiguousK block (count * 1<pages>)
            else
                let gate = ring3InstallLocal state procTimerCounter idt code
                // TSS RSP0: the stack ends where the state page begins.
                kWrPtr tss 4<bytes> state
                kWrPtr state supervisionOwnerOff owner
                let row = supervisionRow owner cpu
                kWrPtr row 0<bytes> state
                kWr64 row 8<bytes> (int64 gate.Ring3Entry)
                kXchg64 row 16<bytes> supervisionPrepared |> ignore

/// On the BSP, when it admits an AP. False if that AP has no gate.
let internal supervisionApAdmit (cpu: int) : bool =
    let owner = kRdPtr procTimerCounter supervisionBootOff
    if owner = kptrNull || cpu <= 0 || cpu >= rtMaxCpus then false
    else
        let row = supervisionRow owner cpu
        if kRd64 row 16<bytes> <> supervisionPrepared then false
        else
            kXchg64 row 16<bytes> supervisionReady |> ignore
            true

/// The gate of an admitted AP that belongs to this BSP gate. None unless
/// opt/fsc/supervision-ap was given and that AP could build one: the caller
/// then stays on the BSP gate. Any CPU may ask; only `cpu` may use the result.
let internal trySupervisionGate (bsp: Ring3Gate) (cpu: int) : Ring3Gate option =
    if cpu <= 0 || cpu >= rtMaxCpus || bsp.Ring3State = kptrNull then None
    else
        let row = supervisionRow bsp.Ring3State cpu
        if kRd64 row 16<bytes> <> supervisionReady then None
        else Some { Ring3Entry = codeOf (kRd64 row 8<bytes>); Ring3State = kRdPtr row 0<bytes> }

/// Whether `gate` is the ready private gate of the CPU this runs on, with its
/// SYSCALL target still in place. False for the BSP gate, on any CPU.
let internal supervisionGateLocal (gate: Ring3Gate) : bool =
    let owner = if gate.Ring3State = kptrNull then kptrNull else kRdPtr gate.Ring3State supervisionOwnerOff
    if owner = kptrNull then false
    else
        let cpu = cpuIndex ()
        let row = supervisionRow owner cpu
        cpu > 0 && kRd64 row 16<bytes> = supervisionReady &&
        kRdPtr row 0<bytes> = gate.Ring3State && kRd64 row 8<bytes> = int64 gate.Ring3Entry &&
        hwReadMsr 0xC0000082 = ring3LocalSyscall gate

/// Enable per-AP private ring-3 gates for SMP user threads.
let smpRing3Enable (bsp: Ring3Gate) : unit =
    supervisionApEnable bsp

/// Resolve the Ring3Gate for logical CPU `cpu`: `Some bsp` on CPU 0, or the
/// admitted AP's private gate on CPU > 0.
let ring3GateForCpu (bsp: Ring3Gate) (cpu: int) : Ring3Gate option =
    if bsp.Ring3State = kptrNull || cpu < 0 || cpu >= rtMaxCpus then None
    elif cpu = 0 then Some bsp
    else trySupervisionGate bsp cpu

/// Resolve and verify the calling CPU's own Ring3Gate (BSP or admitted AP).
let ring3GateForCurrentCpu (bsp: Ring3Gate) : Ring3Gate option =
    let cpu = cpuIndex ()
    if cpu = 0 then
        if bsp.Ring3State = kptrNull then None else Some bsp
    else
        match trySupervisionGate bsp cpu with
        | Some apGate when supervisionGateLocal apGate -> Some apGate
        | _ -> None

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
    if idleHalt = codeOf 0L then
        rtEnableIdleWake ()
        idleHalt <- stubInstall "sched-idle" [| 0xFBuy; 0xF4uy; 0xFAuy; 0xC3uy |] []

// Every producer publishes the work before exchanging the doorbell to 1.
// If it won the race with this exchange we must scan again; otherwise the
// first notifier sees 2 and sends an IPI. CLI keeps that interrupt pending
// through the timer setup and STI;HLT. Disarm with a full barrier before
// looking for work, including after a spurious interrupt or aborted sleep.
let private procIdleWait (doorbell: KPtr) (first: int) =
    if irqSaveDisable () then
        if kXchg64 doorbell 0<bytes> 2L = 0L then
            if first = 0 then
                // Dispatch stopped the previous one-shot. No periodic tick.
                callCode0 idleHalt |> ignore
            else
                let delay = remainingUs (procDeadline first)
                if delay > 0L<us> then
                    // Saturate before converting even a near-half-range
                    // deadline. procTimerArm chunks at the hardware limit.
                    let limit = 9223372036854775807L / lyrTimeRate ()
                    procTimerArm (usToCycles (min delay (limit * 1L<us>)))
                    callCode0 idleHalt |> ignore
                    procTimerStop ()
        kXchg64 doorbell 0<bytes> 0L |> ignore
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
    let doorbell = rtIdleDoorbell cpu
    let mutable cursor = 1
    while true do
        atBoundary ()
        if cpu = 0 then ClockPage.refresh procTimerCounter
        let first = kRd32 head 0<bytes>
        let urgent = first <> 0 && deadlinePassed (procDeadline first) && procDispatchResident cpu (first * 1<pid>) true
        let skip = if urgent then first else 0
        let next = procDispatchRange cpu residents cursor maxProcs skip
        let ran = if next <> 0 then next else procDispatchRange cpu residents 1 cursor skip
        if ran <> 0 then cursor <- if ran + 1 = maxProcs then 1 else ran + 1
        if ran = 0 && not urgent then
            if idleHalt = codeOf 0L then cpuRelax ()
            else procIdleWait doorbell first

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
    | Recv rb | RingReadable rb -> ringSetWaiterWord rb pid
    | Send(rb, _) | RingWritable rb -> ringSetWriter rb pid
    | MultiRingWritable rb -> ringWatchWriters rb (pid <> 0)
    | LogChanged pos -> logWatch (rtWaitCell (selfPid ())) pos (pid <> 0)
    | WatchChanged (row, _) -> rtWatchArm row (pid <> 0)
    | MessagesChanged _ -> rtWatchArm (rtWatchSet rtMaxPids) (pid <> 0)
    | BuffersChanged _ -> rtWatchArm (rtWatchSet (rtMaxPids + 1)) (pid <> 0)
    | Retired id ->
        let target = int (procIdentityPid id)
        if target > 0 && target < rtMaxPids then rtWatchArm (rtWatchSet target) (pid <> 0)
    | EndpointReceiverInstalled tx | ReceiverClosed tx -> endpointArmSend tx (pid <> 0)
    | Readable inner -> procArm inner pid state
    | Signaled _ -> ()
    | EndpointRecv rx | EndpointReadable rx -> endpointArmRecv rx (pid <> 0)
    | EndpointSend(tx, _) | EndpointWritable(tx, _) -> endpointArmSend tx (pid <> 0)
    | PendingSources -> ()
    | ConsoleOutput -> logArmReader state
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
            // Compiler polls must not yield between publishing SLEEPING and
            // disarming, nor inside the timer queue. The deliberate yields
            // below still switch; a deferred preemption lands after the guard.
            // A Signaled callback may raise, so the finally undoes all of it.
            kWr64 cell rtSyncGuardOff 1L
            try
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
            finally
                procArm evt 0 kptrNull
                kWr64 cell 0<bytes> 2L
                kWr64 cell rtSyncGuardOff 0L // before trySync: Wrap callbacks may block
            result <- trySync evt
            waiting <- result = NOT_READY && not (deadlinePassed deadline)
            if waiting then syncCheckpoint ()
        // A blocking receive already gave up its turn. Don't charge the
        // wake itself as the first immediate success of the next budget.
        procCheckpoint () |> ignore
    else
        // A ready event or an already expired poll must be cooperative.
        syncCheckpoint ()
    result

let logChangeEvent pos = LogChanged pos
let waitRetired id deadline = syncUntil (Retired id) deadline = 1

let waitBoxRefs image expected deadline =
    let mutable epoch = bufGeneration ()
    while boxRefs image <> expected && syncUntil (BuffersChanged epoch) deadline = 1 && not (deadlinePassed deadline) do
        epoch <- bufGeneration ()
    boxRefs image = expected
// The owner publishes its waiter ID before calling this; the predicate
// must be level-triggered, nonblocking and must not consume the signal.
let waitUntil ready deadline = syncUntil (Signaled ready) deadline = 1

// A long-lived actor owns one set. Producers post bits before waking the
// wait cell; xchg claims a batch without losing concurrent notifications.
// Re-probe a successful lane on its next turn (one bit may mean many records).
// IRQ and composite sources keep their usual arm/disarm protocol.
type SourceSet = private {
    Events: Event[]
    Cell: KPtr
    mutable Cursor: int
    mutable OtherFirst: bool
    mutable IndexedFirst: Event
    mutable FallbackFirst: Event
}

let rec private watchSource evt index =
    match evt with
    | Wrap(inner, _) -> watchSource inner index
    | EndpointRecv rx | EndpointReadable rx when int64 rx <> 0L ->
        if index < 0 then endpointArmRecv rx false else endpointWatch rx index
        true
    | Recv rb | RingReadable rb when rb <> 0 ->
        if index < 0 then ringSetWaiterWord rb 0
        else
            let pid = selfPid ()
            ringSetWaiterWord rb (int pid ||| ((index + 1) <<< 16))
            cpuMfence ()
            if evtReady evt then kAtomicOr64 (rtWaitCell pid) sourceBits (1L <<< index)
        true
    | _ -> false

let private takeSource (set: SourceSet) =
    let cell = set.Cell
    let batch = kAdd cell 40<bytes>
    let mutable bits = kXchg64 cell sourceBits 0L
    let mutable result = NOT_READY
    while bits <> 0L && result = NOT_READY do
        kWr64 batch 0<bytes> bits
        let next = bitmapNextSet batch set.Cursor 64
        let i = if next < 64 then next else bitmapNextSet batch 0 set.Cursor
        bits <- bits &&& ~~~(1L <<< i)
        if i < set.Events.Length then
            result <- trySync set.Events.[i]
            if result <> NOT_READY then
                set.Cursor <- (i + 1) &&& 63
                if result <> ENDPOINT_CLOSED then bits <- bits ||| (1L <<< i)
    if bits <> 0L then kAtomicOr64 cell sourceBits bits
    result

// Rebuild only when membership changes, not on each message. A stale bit
// is only a hint, never authority to read a replaced endpoint.
let sourcesRefresh (set: SourceSet) =
    let mutable rest = Never
    for i = set.Events.Length - 1 downto 0 do
        let ev = set.Events.[i]
        if i >= 64 || not (watchSource ev i) then
            match ev with
            | Never | Wrap(Never, _) -> ()
            | _ -> rest <- Choose(ev, rest)
    let indexed = Wrap(PendingSources, fun _ -> takeSource set)
    set.IndexedFirst <- Choose(indexed, rest)
    set.FallbackFirst <- Choose(rest, indexed)

let sourcesCreate events =
    let set = { Events = events; Cell = rtWaitCell (selfPid ()); Cursor = 0; OtherFirst = false
                IndexedFirst = Never; FallbackFirst = Never }
    kWr64 set.Cell sourceBits 0L
    sourcesRefresh set
    set

let sourcesClose (set: SourceSet) =
    for i = 0 to min 64 set.Events.Length - 1 do
        watchSource set.Events.[i] -1 |> ignore

let sourcesWait (set: SourceSet) extra deadline =
    let next = if set.OtherFirst then set.FallbackFirst else set.IndexedFirst
    set.OtherFirst <- not set.OtherFirst
    match extra with
    | Never -> syncUntil next deadline
    | _ ->
        let both = if set.OtherFirst then Choose(next, extra) else Choose(extra, next)
        syncUntil both deadline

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

