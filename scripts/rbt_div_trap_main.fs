// Claim kernel for scripts/test_rbt_div_trap.sh (track RB2): the real OS exception path under rbt.
// The kernel uses the OS console and UEFI page allocator for an IDT and an executable
// stub arena; stubsInit + lidt; excStubsInstall (rt.fs: vectors 0..31 -> onCpuException on this,
// the kernel's heap). Then two native procs through spawnWith: the control "ctlproc" divides
// 1000 by 1 and must return its quotient; "divproc" divides 1000 by 0 (both operands read from
// memory the kernel wrote: nothing to fold). Under the F# front end that throws
// DivideByZeroException; nothing catches it, the AOT throw path is a ud2, and rt's
// onCpuException prints "[PANIC] #UD (vector 6) err=... rip=... in proc divproc (pid N)".
module DivTrapMain

// Enter the actual IDT through INT imm8 with interrupts still disabled.
let deliver (w: IrqWait) =
    let c = stubInstall "irq probe" [| 0xCDuy; byte (int (irqWaitVector w)); 0xC3uy |] []
    callCode0 c |> ignore
    stubFree c

let testIrq () =
    let a = irqWaitAlloc ()
    let b = irqWaitAlloc ()
    let c = irqWaitAlloc ()
    let mask = pageAllocK ()
    if mask = kptrNull then kernelPanic "no IRQ test page"
    kZero mask 32<bytes> // synthetic waiter, no scheduler doorbell
    irqWaitMask b (mmioOf (int64 mask)) 12<regoff> 0x12345678
    kWr64 mask 0<bytes> 3L
    irqSetWaiter a mask
    deliver a
    if kRd64 mask 0<bytes> <> 1L || not (irqPending a) then kernelPanic "IRQ missed sleeper"
    kWr64 mask 0<bytes> 2L
    deliver a
    irqSetWaiter a kptrNull
    if kRd64 mask 0<bytes> <> 2L || not (irqConsume a) || irqConsume a then kernelPanic "IRQ stale wake"
    if irqWaitCount a <> 2 || irqWaitCount b <> 0 || kRd32 mask 12<bytes> <> 0 then kernelPanic "IRQ counter isolation"
    deliver b
    if irqWaitCount b <> 1 || irqWaitCount a <> 2 || kRd32 mask 12<bytes> <> 0x12345678 then kernelPanic "IRQ mask"
    if not (irqConsume b) || irqPending b then kernelPanic "IRQ consumption"
    let lock = kAdd mask 64<bytes>
    let window = kAdd mask 128<bytes>
    kWr64 lock 0<bytes> 0L
    kWr32 window 0<bytes> 3
    kWr32 window 16<bytes> 0
    irqWaitMaskIoapic c (mmioOf (int64 window)) lock 0x12<regoff> 0x1A5B0
    deliver c
    if kRd32 window 0<bytes> <> 3 || kRd32 window 16<bytes> <> 0x1A5B0 then kernelPanic "indexed IRQ mask"
    if kRd64 lock 0<bytes> <> 0L || not (irqConsume c) then kernelPanic "indexed IRQ completion"
    pageFreeK mask
    putS "[DIVTRAP] IRQ: independent counts and mask OK\n"

/// A proc's body: x / z from args, the quotient back at +24, +32 = returned.
let divWorker (args: int64) : unit =
    let x = int (Raw.rd64 args)
    let z = int (Raw.rd64 (args + 8L))
    Raw.wr64 (args + 16L) 1L
    let q = x / z
    Raw.wr64 (args + 24L) (int64 q)
    Raw.wr64 (args + 32L) 1L

let runProc (name: string) (x: int64) (z: int64) : int64 =
    let args = int64 (pageAllocK ())
    if args = 0L then kernelPanic "no argument page"
    kZero (kptrOf args) 40<bytes>
    Raw.wr64 args x
    Raw.wr64 (args + 8L) z
    let pid = spawnWith name 0 (heapSize 1048576L<bytes>) 0L<bytes> args divWorker
    if int pid = 0 then
        putS "[DIVTRAP] FAIL: spawnWith "
        putS name
        nl ()
        Raw.cli ()
        while true do Raw.hlt ()
    putS "[DIVTRAP] spawned "
    putS name
    putS " (pid "
    putd (int pid)
    putS "): x / z with x = "
    putd (int x)
    putS ", z = "
    putd (int z)
    nl ()
    switchFromIdle 0 pid
    args

// The kernel owns the observation page. Each child receives a distinct copy
// of the same cleaner-owned array and must preserve it across GC and yield.
let lifeWorker (args: KPtr * int[] * int) =
    let (out, owner, seed) = args
    let slot = rootAlloc<int[]> ()
    rootSet slot owner
    let before = gcCollections ()
    let mutable i = 0
    while i < 4 do
        let a = rootGet<int[]> slot
        a.[0] <- a.[0] + seed
        gcCollect ()
        yieldProc ()
        i <- i + 1
    let result = rootGet<int[]> slot
    if gcCollections () - before >= 4 then kWr32 out (seed * 4<bytes>) result.[0]
    // Leave one fired cookie pending and the original owner rooted at exit.
    let local = cleanerKind (fun token -> kWr64 out (seed * 8<bytes> + 32<bytes>) token)
    // Same-frame dead owner: symbolic gc_collect must use a precise live map.
    if not (cleanerAdd [| seed |] local (int64 seed)) then kernelPanic "cleaner registration"
    Raw.gcCollect () |> ignore
    if gcCleanersFired () <> 1 then
        putS "[DIVTRAP] FAIL: pending="
        putd (gcCleanersFired ())
        putS " live="
        putd (gcCleanersLive ())
        nl ()
        kernelPanic "expected pending release"

let lifeRound (out: KPtr) (owner: int[]) =
    kZero out 64<bytes>
    let a = spawnWith "lifeA" 0 (heapSize 1048576L<bytes>) 0L<bytes> (out, owner, 1) lifeWorker
    let b = spawnWith "lifeB" 0 (heapSize 1048576L<bytes>) 0L<bytes> (out, owner, 2) lifeWorker
    if int a = 0 || int b = 0 || a = b then kernelPanic "worker spawn"
    if kRd64 out 16<bytes> <> 2L then kernelPanic "adoption before entry"
    let mutable i = 0
    while i < 5 do
        if not (rtProcRunnable a && rtProcRunnable b) then kernelPanic "premature exit"
        switchFromIdle 0 a
        switchFromIdle 0 b
        i <- i + 1
    if rtProcRunnable a || rtProcRunnable b then kernelPanic "workers still running"
    if owner.[0] <> 10 || kRd32 out 4<bytes> <> 14 || kRd32 out 8<bytes> <> 18 then kernelPanic "heap isolation"
    if kRd64 out 24<bytes> <> 2L || kRd64 out 40<bytes> <> 1L || kRd64 out 48<bytes> <> 2L then kernelPanic "exit cleaners"
    procReapDead ()

let lifeTest () =
    let out = pageAllocK ()
    if out = kptrNull then kernelPanic "no lifecycle page"
    let kind = cleanerKindWithAdopt
                   (fun n -> kWr64 out 24<bytes> (kRd64 out 24<bytes> + n))
                   (fun n pid -> if int pid > 0 then kWr64 out 16<bytes> (kRd64 out 16<bytes> + n))
    let owner = [| 10 |]
    if not (cleanerAdd owner kind 1L) then kernelPanic "parent cleaner"
    lifeRound out owner
    let pages = pageFreeCount () + pageGuardTablePages
    lifeRound out owner
    if pageFreeCount () + pageGuardTablePages <> pages then kernelPanic "worker page leak"
    // Release the parent's cookie before returning the observation page.
    rtExitCleaners ()
    if kRd64 out 24<bytes> <> 3L then kernelPanic "parent release"
    pageFreeK out
    putS "[DIVTRAP] lifecycle: GC resume isolation adoption exit reclaim OK\n"

let receiveWorker (args: int * IrqWait * KPtr) =
    let rb, irq, out = args
    let ser = bufMe ()
    if ser <= 0 then kernelPanic "missing native IPC identity"
    kWr32 out 0<bytes> ser
    let m = sync (Choose(Recv rb, WaitIrq irq)) 0
    if msgReadI32 m 0 <> 12345 then kernelPanic "ring payload"
    msgRelease m
    if sync (WaitIrq irq) 0 <> 1 then kernelPanic "IRQ delivery"
    let until = deadlineInMs 2L<ms>
    if syncUntil Never until <> NOT_READY || not (deadlinePassed until) then kernelPanic "early timeout"
    kWr32 out 4<bytes> 1

let timerWorker (args: int * int * Deadline) =
    let rb, value, d = args
    if syncUntil (Recv rb) d <> value then kernelPanic "timer event lost"

let senderWorker (rb: int) =
    if sync (Send(rb, 37)) 0 <> 37 then kernelPanic "send result"

let timerQueueTest () =
    let a = ringCreate 2
    let b = ringCreate 2
    let head = procTimerHead 0
    let d = deadlineInMs 30000L<ms>
    for round in 1 .. 65 do
        let x = spawnWith "later" 0 (heapSize 0L<bytes>) 0L<bytes> (a, 1, deadlineNext d 1000L<us>) timerWorker
        let y = spawnWith "sooner" -1 (heapSize 0L<bytes>) 0L<bytes> (b, 2, d) timerWorker
        if not (procDispatch 0 x) || not (procDispatch 0 y) then kernelPanic "deadline arm"
        if kRd32 head 0<bytes> <> int y then kernelPanic "deadline order"
        if trySync (Send(a, 1)) <> 1 || not (procDispatch 0 x) then kernelPanic "non-head cancellation"
        if kRd32 head 0<bytes> <> int y || ringTryWrite b 2 <> 1 || not (procDispatch 0 y) then kernelPanic "head cancellation"
        if kRd32 head 0<bytes> <> 0 then kernelPanic "stale deadline after exit"
    if ringTryWrite a 29 <> 1 then kernelPanic "fill ring"
    let sender = spawnWith "blocked-send" 0 (heapSize 0L<bytes>) 0L<bytes> a senderWorker
    if not (procDispatch 0 sender) || procDispatch 0 sender then kernelPanic "sender not blocked"
    if ringTryRead a <> 29 || not (procDispatch 0 sender) || ringTryRead a <> 37 then kernelPanic "sender wake"
    ringFree a
    ringFree b
    procReapDead ()
    putS "[DIVTRAP] timer queue and backpressure OK\n"

let schedulerTest () =
    procInit (int (procPitTicks () / 10000L<tsc>))
    procTimerArm 9223372036854775807L<tsc>
    if regRd32 lapicMmio 0x380<regoff> <> 2147483647 then kernelPanic "timer range"
    procTimerStop ()
    if regRd32 lapicMmio 0x380<regoff> <> 0 then kernelPanic "timer disarm"
    ioWr8 (ioPortOf 0x21) 0<regoff> 0xFF
    ioWr8 (ioPortOf 0xA1) 0<regoff> 0xFF
    Raw.sti ()
    procTimerArm 0L<tsc>
    let timerLimit = deadlineInMs 100L<ms>
    while kRd64 procTimerCounter 0<bytes> = 0L && not (deadlinePassed timerLimit) do Raw.pause ()
    Raw.cli ()
    if kRd64 procTimerCounter 0<bytes> <> 1L then kernelPanic "one-shot delivery"
    timerQueueTest ()
    let rb = ringCreate 8
    let irq = irqWaitAlloc ()
    let out = pageAllocK ()
    if out = kptrNull || rb = 0 then kernelPanic "IPC allocation"
    let mutable last = 0
    for round in 1 .. 2 do
        kZero out 8<bytes>
        let p = Rt.spawnWith "worker" 0 (heapSize 0L<bytes>) 0L<bytes> (rb, irq, out) receiveWorker
        if int p = 0 || not (procDispatch 0 p) || procDispatch 0 p then kernelPanic "ring sleep"
        if not (rtHeapReport (int p)) then kernelPanic "sleeping heap missing"
        let serial = kRd32 out 0<bytes>
        if serial = last || procSerialOf (int p) <> serial then kernelPanic "stale serial"
        last <- serial
        let m = msgAlloc 4
        msgWriteI32 m 0 12345
        if ringTryWriteWake rb m <> 1 || not (procDispatch 0 p) || procDispatch 0 p then kernelPanic "ring wake"
        if msgValid m <> 0 then kernelPanic "message leak"
        deliver irq
        if not (procDispatch 0 p) || irqPending irq then kernelPanic "IRQ wake"
        let limit = deadlineInMs 100L<ms>
        while not (deadlinePassed limit) && kRd32 out 4<bytes> = 0 do procDispatch 0 p |> ignore
        if kRd32 out 4<bytes> <> 1 || ipcSerialOfPid (int p) <> 0 then kernelPanic "reap"
        deliver irq
        if procDispatch 0 p || not (irqConsume irq) then kernelPanic "dead waiter"
        if rtHeapReport (int p) then kernelPanic "retired heap visible"
        let beforeReap = pageFreeCount ()
        procReapDead ()
        let reclaimed = pageFreeCount ()
        procReapDead ()
        if reclaimed <= beforeReap || pageFreeCount () <> reclaimed then kernelPanic "reap accounting"
    ringFree rb
    pageFreeK out
    putS "[DIVTRAP] IPC: ring IRQ deadline serial reuse OK\n"

let pressureWorker (v: int) =
    if v <> 7 then kernelPanic "pressure worker payload"

let private abandonRun () =
    let owner = bufOwn 8192
    if owner.BufH = 0 then kernelPanic "pressure cleaner setup"
    bufWr32 owner.BufH 0 17

let private pressureObserver () =
    abandonRun ()
    yieldProc ()
    let before = gcIdleCollections ()
    rtGcSafePoint ()
    rtGcSafePoint ()
    if rtGcPressure () <> 0L || gcIdleCollections () <> before + 1 then
        kernelPanic "pressure epoch not observed exactly once"

let private pressureBuffers (pool: PagePool) =
    let baseline = pageFreeCount ()
    let buffers = bufLive
    let holders = bufHLive
    let cached = bufAlloc 16384
    if cached = 0 then kernelPanic "pressure cache setup"
    bufRelease cached
    let held = RbtLayerTest.holdPages pool
    // A four-page cache entry must be available to the two-page class.
    let small = bufAllocTry 8192
    if small = 0 || pageFreeCount () <> 2 then kernelPanic "pressure cache unavailable"
    bufRelease small
    if pageFreeCount () <> 4 then kernelPanic "low-memory pages recached"
    abandonRun ()
    let pinned = bufAllocTry 8192
    let before = gcCollections ()
    if pinned = 0 || pageFreeCount () <> 0 || bufAllocTry 4096 <> 0 ||
       gcCollections () <> before then kernelPanic "pressure try-only contract"
    let replacement = bufAlloc 8192
    if replacement = 0 || gcCollections () <= before || bufValid pinned <> 1 then
        kernelPanic "pressure cleaner retry"
    bufRelease replacement
    bufRelease pinned
    RbtLayerTest.releasePages pool held
    if pageFreeCount () <> baseline || bufLive <> buffers || bufHLive <> holders then
        kernelPanic "pressure buffer leak"
    // Force the scatter allocator to obtain a list and at least one
    // contiguous 2 MiB chunk, then fail without caching the partial run.
    let reserve = pageAllocContiguousK 514
    let rest = RbtLayerTest.holdPages pool
    pageFreeContiguousK reserve 514<pages>
    if reserve = kptrNull || bufAllocTry 16781312 <> 0 || pageFreeCount () <> 514 ||
       bufLive <> buffers || bufHLive <> holders then kernelPanic "partial scatter allocation leaked"
    if msgAlloc -1 <> 0 || msgAlloc 2147483647 <> 0 || msgAllocScoped 2147483647 <> 0 then
        kernelPanic "message size overflow"
    RbtLayerTest.releasePages pool rest
    if pageFreeCount () <> baseline then kernelPanic "message pressure page accounting"
    putS "[DIVTRAP] pressure: cache reclaim, cleaner retry, scatter rollback and size bounds OK\n"

// Constrain the working set independently of the firmware's memory map.
// Model the desktop's 20 MiB adapter heap and 512 KiB stack, a compositor
// window (two 12 MiB semispaces plus metadata) and smaller, longer-lived
// buffers. A buffer left between retired windows must not strand the arena.
let private pressureWindows pool =
    let before = pagePoolFreeCount pool + pageGuardTablePages
    let guards = pageGuardTablePages
    let arena = pageAllocContiguousK 14336
    if arena = kptrNull then kernelPanic "window pressure setup"
    let held = RbtLayerTest.holdPages pool
    pageFreeContiguousK arena 14336<pages>
    let mutable buffers = kptrNull
    for round in 1 .. 32 do
        let p = spawnWith "adapter" 0 (heapSize 20971520L<bytes>) 524288L<bytes> 7 pressureWorker
        if int p = 0 then kernelPanic "adapter relaunch"
        let buf = pageAllocContiguousK 16
        if buf = kptrNull then kernelPanic "window buffer"
        kWrPtr buf 0<bytes> buffers
        kWr32 buf 8<bytes> round
        buffers <- buf
        let window = pageAllocContiguousK 6146
        if window = kptrNull then kernelPanic "compositor relaunch"
        kWr32 window 0<bytes> round
        kWr32 window (6146 * 4096<bytes> - 4<bytes>) round
        if not (procDispatch 0 p) then kernelPanic "adapter dispatch"
        if kRd32 window 0<bytes> <> round || kRd32 window (6146 * 4096<bytes> - 4<bytes>) <> round then
            kernelPanic "compositor window overlap"
        pageFreeContiguousK window 6146<pages>
        procReapDead ()
        if pagePoolFreeCount pool + pageGuardTablePages - guards <> 14336 - round * 16 then
            kernelPanic "window retirement accounting"
    putS "[DIVTRAP] pressure: 32 window cycles, free pages "
    putd (pagePoolFreeCount pool)
    putS ", new guard tables "
    putd (pageGuardTablePages - guards)
    nl ()
    let large = pageAllocContiguousK 12288
    if large = kptrNull then kernelPanic "stranded contiguous window"
    pageFreeContiguousK large 12288<pages>
    for i = 1 to 32 do
        if kRd32 buffers 8<bytes> <> 33 - i then kernelPanic "window buffer damaged"
        let next = kRdPtr buffers 0<bytes>
        pageFreeContiguousK buffers 16<pages>
        buffers <- next
    // Two holes, only one of which can support a 4 MiB stack. The heap is
    // virtual and takes single frames from either. Keep a live page
    // separating them until after exit.
    let split = pageAllocContiguousK 2049
    if split = kptrNull then kernelPanic "split window setup"
    let rest = RbtLayerTest.holdPages pool
    let separator = kAdd split (768 * 4096<bytes>)
    kWr32 separator 0<bytes> 123
    pageFreeContiguousK split 768<pages>
    pageFreeContiguousK (kAdd separator 4096<bytes>) 1280<pages>
    // The stack fits the larger hole, but too few frames remain for the
    // heap's guarantee.
    let low = pageAllocContiguousK 768
    let denied = spawnWith "split-denied" 0 (heapSize 4194304L<bytes>) 4915200L<bytes> 7 pressureWorker
    if low = kptrNull || int denied <> 0 || pagePoolFreeCount pool <> 1280 then kernelPanic "second extent rollback"
    pageFreeContiguousK low 768<pages>
    let p = spawnWith "deep-stack" 0 (heapSize 2097152L<bytes>) 4194304L<bytes> 7 pressureWorker
    if int p = 0 || not (procDispatch 0 p) then kernelPanic "split window admission"
    procReapDead ()
    if kRd32 separator 0<bytes> <> 123 then kernelPanic "split window overlap"
    pageFreeK separator
    RbtLayerTest.releasePages pool rest
    RbtLayerTest.releasePages pool held
    if pagePoolFreeCount pool + pageGuardTablePages <> before then kernelPanic "window pressure leak"
    putS "[DIVTRAP] pressure: 48 MiB contiguous window after mixed retirement OK\n"

let pressureTest pool =
    procReapDead ()
    let before = pagePoolFreeCount pool + pageGuardTablePages
    let small = heapSize 1048576L<bytes>
    let large = heapSize 4194304L<bytes>
    let largeStack = 4194304L<bytes>
    let a = spawnWith "small-retired" 0 small 0L<bytes> 7 pressureWorker
    let b = spawnWith "large-retired" 0 large largeStack 7 pressureWorker
    if int a = 0 || int b = 0 then kernelPanic "pressure setup spawn"
    switchFromIdle 0 a
    switchFromIdle 0 b
    let held = RbtLayerTest.holdPages pool
    if pagePoolFreeCount pool <> 0 || pageAllocK () <> kptrNull then kernelPanic "pressure did not exhaust RAM"
    // Initial slot reservation reaps a, but its entire allocation is smaller
    // than the requested stack. Backing memory for b must be reclaimed on demand.
    let c = spawnWith "recovered" 0 large largeStack 7 pressureWorker
    if int c = 0 then kernelPanic "spawn failed with reclaimable memory"
    let available = pagePoolFreeCount pool
    let denied = spawnWith "stack-denied" 0 small largeStack 7 pressureWorker
    if int denied <> 0 || pagePoolFreeCount pool <> available || not (rtProcRunnable c) then
        kernelPanic "failed stack allocation leaked heap or disturbed live proc"
    switchFromIdle 0 c
    procReapDead ()
    RbtLayerTest.releasePages pool held
    if pagePoolFreeCount pool + pageGuardTablePages <> before then kernelPanic "pressure page accounting"
    putS "[DIVTRAP] pressure: native exhaustion, retired stack reclaim and rollback OK\n"
    bufPoolDrain ()
    let worker = spawnWith "pressure-bufs" 0 small 65536L<bytes> pool pressureBuffers
    if worker = 0<pid> || not (procDispatch 0 worker) then kernelPanic "pressure worker"
    procReapDead ()
    let observer = spawnProc "pressure-watch" 0 small 65536L<bytes> pressureObserver
    if observer = 0<pid> || not (procDispatch 0 observer) then kernelPanic "pressure observer"
    let held = RbtLayerTest.holdPages pool
    if bufAllocTry 4096 <> 0 || not (procDispatch 0 observer) || pageFreeCount () <> 2 then
        kernelPanic "pressure epoch failed to release another heap's pages"
    RbtLayerTest.releasePages pool held
    procReapDead ()
    if pagePoolFreeCount pool + pageGuardTablePages <> before then kernelPanic "pressure worker accounting"
    putS "[DIVTRAP] pressure: cross-heap low-memory collection OK\n"
    pressureWindows pool

let main () : int64 =
    uartInit ()
    putS "[DIVTRAP] rbt kernel up (layer: stubs.fs excStubsInstall, rt.fs onCpuException)\n"
    if pageMapCount () = 0 then
        putS "[DIVTRAP] FAIL: no UEFI memory map\n"
        kernelPanic "no memory map"
    let pool = pageInit ()
    rtMemoryInit pool
    nativeExceptionsInit ()
    if kRd16 nativeIdtr 0<bytes> <> 4095 then kernelPanic "IDTR limit"
    let bsp = rtLapicId ()
    let ap = bsp ^^^ 1
    if cpuIndex () <> 0 || cpuIndexFor ap <> 1 || cpuIndexFor ap <> 1 || cpuIndex () <> 0 then
        kernelPanic "AP index registration"
    testIrq ()
    putS "[DIVTRAP] exception stubs installed (vectors 0..31)\n"
    lifeTest ()
    schedulerTest ()
    pressureTest pool
    let c = runProc "ctlproc" 1000L 1L
    if Raw.rd64 (c + 32L) = 1L then
        putS "[DIVTRAP] control: ctlproc 1000 / 1 = "
        putd (int (Raw.rd64 (c + 24L)))
        nl ()
    else
        putS "[DIVTRAP] FAIL: ctlproc did not return its quotient\n"
    pageFreeK (kptrOf c)
    let d = runProc "divproc" 1000L 0L
    putS "[DIVTRAP] FAIL: x / 0 returned "
    putd (int (Raw.rd64 (d + 24L)))
    putS " in divproc (started="
    putd (int (Raw.rd64 (d + 16L)))
    putS "): no exception, no trap\n"
    Raw.cli ()
    while true do Raw.hlt ()
    0L
