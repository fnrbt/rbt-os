/// Boot claim for virtual process heaps on real page tables and four CPUs:
/// demand faults in ring 0, collection and refund, teardown while other CPUs
/// run, and a guard page that still panics. The windows of one round reserve
/// more memory than the machine has. Built by build_rbt_kernel.sh OUT vheap.
module RbtVheapSmpMain

let private workers = 8
let private rounds = 4
let private batches = 4
let private semispace = 41943040L<bytes>

let private vheapWorker (args: KPtr * int) =
    let (out, id) = args
    // Collections must come from allocation, not from an idle safe point.
    gcDisableIdle ()
    let keep : int[][] = Array.zeroCreate 32
    let mutable n = 0
    let mutable batch = 0
    while batch < batches do
        let before = gcCollections ()
        while gcCollections () = before do
            let length = 1024 + (n &&& 127)
            let data = Array.zeroCreate<int> length
            // A demand-committed frame must arrive zeroed.
            if data.[length / 2] <> 0 then kernelPanic "vheap: dirty frame"
            data.[0] <- n + id
            data.[length - 1] <- ~~~n
            keep.[n &&& 31] <- data
            n <- n + 1
            if (n &&& 255) = 0 then syncUntil Never (deadlineInUs 100L<us>) |> ignore
            elif (n &&& 31) = 0 then yield_ ()
        for age in 1 .. keep.Length do
            let stamp = n - age
            let data = keep.[stamp &&& 31]
            if data.[0] <> stamp + id || data.[1023 + (stamp &&& 127)] <> ~~~stamp then
                kernelPanic "vheap: survivor corrupted"
        batch <- batch + 1
    kWr32 out (id * 8<bytes>) (cpuIndex () + 1)
    kWr32 out (id * 8<bytes> + 4<bytes>) n

let private guardWorker (_: int) =
    let window = Raw.rd64 (rtProcRec (int (getMyPid ())) + 56L)
    putS "[VHEAP] reading the guard page below the heap\n"
    let value = Raw.rd64 (window - 8L)
    putS "[VHEAP] FAIL: guard page read "; putxL value; nl ()

let private coordinator (out: KPtr) =
    let mutable settled = 0
    for round in 1 .. rounds do
        kZero out 4096<bytes>
        let pids = Array.zeroCreate<Pid> workers
        for id in 0 .. workers - 1 do
            pids.[id] <- spawnWith "vheap" (id % 4) (heapSize semispace) 0L<bytes> (out, id) vheapWorker
            if int pids.[id] = 0 then kernelPanic "vheap: spawn"
        let limit = deadlineInMs 60000L<ms>
        let mutable lowest = pageFreeCount ()
        let mutable running = true
        while running do
            running <- false
            for pid in pids do if rtProcRunnable pid then running <- true
            lowest <- min lowest (pageFreeCount ())
            if deadlinePassed limit then kernelPanic "vheap: workers did not finish"
            syncUntil Never (deadlineInUs 2000L<us>) |> ignore
        for id in 0 .. workers - 1 do
            if kRd32 out (id * 8<bytes>) <> id % 4 + 1 then kernelPanic "vheap: worker result"
        // An exited heap returns once its CPU has left it.
        syncUntil Never (deadlineInUs 100000L<us>) |> ignore
        procReapDead ()
        let free = pageFreeCount () + pageGuardTablePages
        putS "[VHEAP] round="; putd round
        putS " free="; putd free
        putS " lowest="; putd lowest; nl ()
        // The first round may still grow the runtime's own tables.
        if round = 2 then settled <- free
        elif round > 2 && free <> settled then kernelPanic "vheap: pages leaked"
    putS "[VHEAP] demand paging, collection and reclaim on 4 CPUs OK\n"
    if int (spawnWith "guardproc" 1 (heapSize 1048576L<bytes>) 0L<bytes> 0 guardWorker) = 0 then
        kernelPanic "vheap: guard spawn"

let main () : int64 =
    uartInit ()
    picDisable ()
    acpiInit () |> ignore
    rtMemoryInit (pageInit ())
    let interruptStack = pageAllocContiguousK 32
    if interruptStack = kptrNull then kernelPanic "no interrupt stack"
    umBspCpuSetup (kAdd interruptStack (32 * pageBytes))
    nativeExceptionsInit ()
    let apicMsr = hwReadMsr 0x1B
    if apicMsr &&& 0x400L <> 0L then hwWriteMsr 0x1B (apicMsr &&& ~~~0xC00L)
    hwWriteMsr 0x1B (int64 lapicMmio ||| (apicMsr &&& 0x100L) ||| 0x800L)
    idtSetEntry 255<vector> (stubInstall "spurious" [| 0x48uy; 0xCFuy |] [])
    ioapicInit ()
    procInit (int (procPitTicks () / 10000L<tsc>))
    rtConsoleInit ()
    hwEnableInterrupts ()
    pageGuardShootdownInit 0xF1<vector>
    bootAPs ()
    if smpCpusOnline <> 4 then kernelPanic "vheap: needs four CPUs"
    let free = pageFreeCount ()
    let reserved = int (2L * int64 semispace / 4096L) * workers
    putS "[VHEAP] free="; putd free
    putS " reserved per round="; putd reserved; nl ()
    if reserved <= free then kernelPanic "vheap: reservations must exceed memory"
    let out = pageAllocK ()
    if out = kptrNull || int (spawnWith "vheapmain" 0 (heapSize 1048576L<bytes>) 0L<bytes> out coordinator) = 0 then
        kernelPanic "vheap: coordinator"
    apSignalReady ()
    procSchedule 0
    0L
