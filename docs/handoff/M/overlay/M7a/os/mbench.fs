[<AutoOpen>]
module MBench

// ============================================================================
// Track M: process-model benchmark (small GC heaps + bufs + rings).
// Runs only with  -fw_cfg name=opt/fsc/mbench,string=1  (QEMU).
//   1. pause vs live set: structure-only workers, "bulk data in the heap"
//      worker (old style, 256 KiB heap) vs the same work with bufs
//   2. dozens of concurrent small-heap procs ping-ponged over rings
//   3. pause budgets: a latency-critical proc collects at idle
//   4. zero-copy pipeline (blk -> fs -> net) vs a copying one
//   5. churn: spawn/exit waves holding/dropping bufs -> counts back to baseline
//   6. map-user  7. dropped BufRefs vs buf pool  8. gcBoundary hints
//   9. cross-heap pointer check (xheapCheck)
// Every worker prints its own [HEAP] line (pause p50/p99/max in TSC ticks).
// ============================================================================

type Chain =
    | CNil
    | CCons of int * int * Chain

type Pkt =
    | PNone
    | PArr of int[]

type BSlot =
    | BNone
    | BSome of BufRef

let rec chainMake (n: int) (acc: Chain) : Chain =
    if n = 0 then acc else chainMake (n - 1) (CCons(n, n * 3, acc))

let rec chainSum (c: Chain) (acc: int) : int =
    match c with
    | CNil -> acc
    | CCons(a, b, r) -> chainSum r (acc + a + b)

let mbReport (tag: string) =
    putS "[MB] "
    putS tag
    putS " "
    procHeapLine (getMyPid ())

let mbSendSpin (ring: int) (v: int) =
    while ringTryWriteWake ring v = 0 do
        yield_ ()

// A buf to the ring's reader (capability transfer), retrying while full
let mbSendBufSpin (ring: int) (h: int) =
    while ringSendBuf ring h = 0 do
        yield_ ()

// ---------------------------------------------------------------- workers

// Structure-only worker: a rolling window of 16 lists, `nodes` cells each
// (32 B per cell -> live set ~ 16 * nodes * 32 B). Blocks on inRing per step.
let mbStructWorker (nodes: int) (steps: int) (inRing: int) (outRing: int) (tag: string) =
    let win : Chain[] = Array.create 16 CNil
    let mutable i = 0
    while i < steps do
        let _ = sync (Recv inRing) 0
        win.[i &&& 15] <- chainMake nodes CNil
        let s = chainSum win.[(i + 9) &&& 15] 0
        mbSendSpin outRing ((s &&& 0xFFFF) + 1)
        i <- i + 1
    mbReport tag

let mbFillArr (a: int[]) (seed: int) =
    let mutable k = 0
    while k < 512 do
        a.[k] <- seed + k
        k <- k + 1

let mbFillBuf (h: int) (seed: int) =
    let a = bufAddr h
    let mutable k = 0
    while k < 512 do
        ptrWrite64 (a + k * 8) (seed + k)
        k <- k + 1

// Old style: each 4 KiB "packet" is an int[] in the GC heap (window of 16).
let mbHeapPktWorker (steps: int) (inRing: int) (outRing: int) =
    let win : Pkt[] = Array.create 16 PNone
    let mutable i = 0
    while i < steps do
        let _ = sync (Recv inRing) 0
        let a : int[] = Array.zeroCreate 512
        mbFillArr a i
        win.[i &&& 15] <- PArr a
        let _ = chainMake 40 CNil
        mbSendSpin outRing (i + 1)
        i <- i + 1
    mbReport "pkt-in-heap"

// Same work with bufs: the heap only holds 16 BufRefs.
let mbBufPktWorker (steps: int) (inRing: int) (outRing: int) =
    let win : BSlot[] = Array.create 16 BNone
    let mutable i = 0
    while i < steps do
        let _ = sync (Recv inRing) 0
        let r = bufOwn 4096
        mbFillBuf r.BufH i
        win.[i &&& 15] <- BSome r
        let _ = chainMake 40 CNil
        mbSendSpin outRing (i + 1)
        i <- i + 1
    mbReport "pkt-in-bufs"

// Garbage only: pause = fixed cost (root scan + stack-map lookup).
let mbGarbageWorker (steps: int) (inRing: int) (outRing: int) =
    let mutable i = 0
    while i < steps do
        let _ = sync (Recv inRing) 0
        let _ = chainMake 200 CNil
        mbSendSpin outRing (i + 1)
        i <- i + 1
    mbReport "garbage-only"

// ---------------------------------------------------------------- driver

let mbMaxW = 48
let mutable mbIn = 0       // page: per-worker in rings
let mutable mbOut = 0      // page: per-worker out rings
let mutable mbN = 0

let mbRingsInit () =
    if mbIn = 0 then
        mbIn <- pageAllocContiguous 1
        mbOut <- pageAllocContiguous 1
        let mutable i = 0
        while i < mbMaxW do
            ptrWrite64 (mbIn + i * 8) (ringCreate 16)
            ptrWrite64 (mbOut + i * 8) (ringCreate 16)
            i <- i + 1

let mbInR (i: int) = ptrRead64 (mbIn + i * 8)
let mbOutR (i: int) = ptrRead64 (mbOut + i * 8)

let mbDrain (i: int) =
    let mutable v = ringTryRead (mbOutR i)
    while v <> -1 do v <- ringTryRead (mbOutR i)

// Feed `steps` tokens to workers 0..n-1, one at a time each, waiting for
// every answer (so each worker blocks between steps: idle GC can run).
let mbPump (n: int) (steps: int) =
    let mutable s = 0
    while s < steps do
        let mutable i = 0
        while i < n do
            mbSendSpin (mbInR i) 1
            i <- i + 1
        let mutable j = 0
        while j < n do
            let _ = sync (Recv (mbOutR j)) 0
            j <- j + 1
        s <- s + 1

let mbSpawnStruct (i: int) (nodes: int) (steps: int) (heap: int) (budget: int) (tag: string) =
    let ir = mbInR i
    let orr = mbOutR i
    spawnWith heap 64 budget (fun () -> mbStructWorker nodes steps ir orr tag)

let mbWaitExit (pid: int) =
    while ptrRead64 (procDesc pid + procState) <> PROC_DEAD && ptrRead64 (procDesc pid + procState) <> PROC_FREE do
        yield_ ()

// 1. pause vs live set and bulk-in-heap vs bufs
let mbPhase1 () =
    putS "[MB] phase 1: pause vs live set (old 256K heap vs small growable)\n"
    let steps = 64
    let p0 = mbSpawnStruct 0 16 steps 262144 0 "old256K-live8K"
    let p1 = mbSpawnStruct 1 16 steps 0 0 "small-live8K"
    let p2 = mbSpawnStruct 2 128 steps 262144 0 "old256K-live64K"
    let p3 = mbSpawnStruct 3 128 steps 0 0 "small-live64K"
    let i4 = mbInR 4
    let o4 = mbOutR 4
    let p4 = spawnWith 262144 64 0 (fun () -> mbHeapPktWorker steps i4 o4)
    let i5 = mbInR 5
    let o5 = mbOutR 5
    let p5 = spawnWith 0 64 0 (fun () -> mbBufPktWorker steps i5 o5)
    let i6 = mbInR 6
    let o6 = mbOutR 6
    let p6 = spawnWith 0 64 0 (fun () -> mbGarbageWorker steps i6 o6)
    mbPump 7 steps
    mbWaitExit p0
    mbWaitExit p1
    mbWaitExit p2
    mbWaitExit p3
    mbWaitExit p4
    mbWaitExit p5
    mbWaitExit p6
    procReapDead ()

// 2. dozens of small-heap procs
let mbPhase2 () =
    let n0 = maxProcs - 8
    let n = if n0 > mbMaxW then mbMaxW else n0
    putS "[MB] phase 2: "
    putd n
    putS " concurrent procs, 16K heaps\n"
    let mutable i = 0
    let mutable got = 0
    while i < n do
        let p = mbSpawnStruct i (8 + (i &&& 7) * 8) 48 0 0 "many"
        if p > 0 then got <- got + 1
        i <- i + 1
    mbN <- got
    putS "[MB] spawned "
    putd got
    putS " (free pages "
    putd freePages
    putS ")\n"
    let t0 = cpuRdtsc ()
    mbPump got 48
    let t1 = cpuRdtsc ()
    putS "[MB] phase 2 round-trips="
    putd (got * 48)
    putS " tsc/rt="
    putd ((t1 - t0) / (got * 48))
    nl ()
    let mutable w = 0
    while w < 400 do
        yield_ ()
        w <- w + 1
    procReapDead ()

// 3. pause budget: same latency-critical work with and without a budget
let mbPhase3 () =
    putS "[MB] phase 3: 50us budget (idle GC) vs none\n"
    let pa = mbSpawnStruct 0 48 96 0 50 "budget50us"
    let pb = mbSpawnStruct 1 48 96 0 0 "nobudget"
    mbPump 2 96
    mbWaitExit pa
    mbWaitExit pb
    procReapDead ()
    putS "[MB] cyc/livebyte x256="
    putd (gcCyclesPerLiveByteX256 ())
    putS " budget->maxlive: 20us="
    putd (gcMaxLiveFor (20 * tscPerUs))
    putS " 50us="
    putd (gcMaxLiveFor (50 * tscPerUs))
    putS " 200us="
    putd (gcMaxLiveFor (200 * tscPerUs))
    putS " 1ms="
    putd (gcMaxLiveFor (1000 * tscPerUs))
    putS " bytes\n"

// 4. zero-copy pipeline vs copying pipeline (4 KiB blocks, 3 procs)
let mutable mbCopied = 0

let mbProduce (n: int) (r1: int) (mode: int) =
    let mutable i = 0
    while i < n do
        if mode = 0 then
            let h = bufAlloc 4096
            mbFillBuf h i
            bufSetLen h 4096
            mbSendBufSpin r1 h
        else
            let m = msgAlloc 4096
            let a = msgPayload m
            let mutable k = 0
            while k < 512 do
                ptrWrite64 (a + k * 8) (i + k)
                k <- k + 1
            mbSendSpin r1 m
        i <- i + 1

let mbCopyMsg (m: int) : int =
    let m2 = msgAlloc 4096
    kCopy (msgPayloadK m2) (msgPayloadK m) 4096<bytes>
    mbCopied <- mbCopied + 4096
    msgRelease m
    m2

let mbFsStage (n: int) (r1: int) (r2: int) (mode: int) =
    ringSetReader r1
    bufCapStrict ()
    let mutable i = 0
    while i < n do
        let v = sync (Recv r1) 0
        if mode = 0 then
            let _ = bufTake v
            mbSendBufSpin r2 v
        else mbSendSpin r2 (mbCopyMsg v)
        i <- i + 1

let mbSum (a: int) =
    let mutable s = 0
    let mutable k = 0
    while k < 512 do
        s <- s + ptrRead64 (a + k * 8)
        k <- k + 1
    s

let mbNetStage (n: int) (r2: int) (mode: int) (done_: int) =
    ringSetReader r2
    bufCapStrict ()
    let mutable sum = 0
    let mutable i = 0
    while i < n do
        let v = sync (Recv r2) 0
        if mode = 0 then
            let _ = bufTake v
            sum <- sum + mbSum (bufAddr v)
            bufRelease v
        else
            let tx = mbCopyMsg v
            sum <- sum + mbSum (msgPayload tx)
            msgRelease tx
        i <- i + 1
    mbSendSpin done_ (sum &&& 0xFFFFFFF)

let mbPipeline (mode: int) (n: int) =
    let r1 = mbInR 10
    let r2 = mbInR 11
    let dn = mbOutR 10
    let copied0 = bufCopiedBytes + mbCopied
    let t0 = cpuRdtsc ()
    let _ = spawnWith 0 64 0 (fun () -> mbNetStage n r2 mode dn)
    let _ = spawnWith 0 64 0 (fun () -> mbFsStage n r1 r2 mode)
    let _ = spawnWith 0 64 0 (fun () -> mbProduce n r1 mode)
    let sum = sync (Recv dn) 0
    let t1 = cpuRdtsc ()
    putS "[MB] pipeline "
    putS (if mode = 0 then "zero-copy(bufs)" else "copying(msgs)")
    putS " blocks="
    putd n
    putS " bytes="
    putd (n * 4096)
    putS " tsc="
    putd (t1 - t0)
    putS " bytes/ktsc="
    putd ((n * 4096 * 1000) / (t1 - t0))
    putS " copied-bytes="
    putd (bufCopiedBytes + mbCopied - copied0)
    putS " copies/block="
    putd ((bufCopiedBytes + mbCopied - copied0) / (n * 4096))
    putS " sum="
    putd sum
    nl ()

let mbPhase4 () =
    putS "[MB] phase 4: block -> fs -> net pipeline, 4 KiB blocks\n"
    mbPipeline 0 512
    procReapDead ()
    mbPipeline 1 512
    procReapDead ()

// 5. churn: no leaks
let mbChurnChild (k: int) (pr: BufRef) (dn: int) =
    bufCapStrict ()      // its captured BufRef must have been adopted for it
    let keep = bufOwn 8192
    bufWr64 keep.BufH 0 k
    let mutable j = 0
    while j < 6 do
        let x = bufOwn 4096
        bufWr64 x.BufH 0 j
        let _ = chainMake 200 CNil
        j <- j + 1
    let ok = if bufValid pr.BufH = 1 && bufRd64 pr.BufH 0 = 777 then 1 else 0
    if ok = 0 then
        putS "[MB] churn child "
        putd k
        putS " captured buf h="
        putx pr.BufH
        putS " valid="
        putd (bufValid pr.BufH)
        nl ()
    mbSendSpin dn ok

let mbChurnWave (n: int) : int =
    let dn = mbOutR 12
    let pr = bufOwn 8192
    bufWr64 pr.BufH 0 777
    let mutable i = 0
    let mutable spawned = 0
    while i < n do
        let p = spawnWith 0 32 0 (fun () -> mbChurnChild i pr dn)
        if p > 0 then spawned <- spawned + 1
        i <- i + 1
    let mutable oks = 0
    let mutable j = 0
    while j < spawned do
        oks <- oks + sync (Recv dn) 0
        j <- j + 1
    oks

let mbLiveProcs () =
    let mutable c = 0
    let mutable i = 1
    while i < maxProcs do
        if ptrRead64 (procDesc i + procState) <> PROC_FREE then c <- c + 1
        i <- i + 1
    c

let mbPhase5 () =
    putS "[MB] phase 5: churn (spawn/exit waves holding and dropping bufs)\n"
    procReapDead ()
    gcIdleCollect ()
    bufPoolDrain ()
    let b0 = bufLive
    let c0 = gcCleanersLiveAll ()
    let f0 = freePages
    let h0 = ctxRead64 ctxYoungSize
    let p0 = mbLiveProcs ()
    let mutable w = 0
    let mutable oks = 0
    let n0 = maxProcs - p0 - 2
    let n = if n0 > 12 then 12 else n0
    while w < 6 do
        oks <- oks + mbChurnWave n
        let mutable y = 0
        while y < 50 do
            yield_ ()
            y <- y + 1
        procReapDead ()
        w <- w + 1
    gcIdleCollect ()
    procReapDead ()
    bufPoolDrain ()
    let dh = (ctxRead64 ctxYoungSize - h0) * 2 / 4096
    putS "[MB] churn procs="
    putd (6 * n)
    putS " captured-buf-ok="
    putd oks
    putS " bufs live "
    putd b0
    putS "->"
    putd bufLive
    putS " cells "
    putd c0
    putS "->"
    putd (gcCleanersLiveAll ())
    putS " procs "
    putd p0
    putS "->"
    putd (mbLiveProcs ())
    putS " free pages "
    putd f0
    putS "->"
    putd freePages
    putS " (own heap delta "
    putd dh
    putS " pages)"
    putS (if bufLive = b0 && gcCleanersLiveAll () = c0 then " LEAKS=0\n" else " LEAK!\n")

// 6. ring-3 mapping: map a buf read-only into a fresh user PML4, check PTEs
let mbPhase6 () =
    let pml4 = pageAllocK ()
    kZero pml4 pageBytes
    let h = bufAlloc 8192
    let va = (1L <<< 39) + 0x200000L
    let n = bufMapUser pml4 h va 0
    let e = kRd64 (bufPtePtr pml4 va) 0<bytes>
    putS "[MB] map-user pages="
    putd n
    putS " pte-phys-ok="
    putd (if ((e >>> 12) <<< 12) &&& ((1L <<< 52) - 1L) = int64 (paddrOfKva (bufAddrPtr h)) then 1 else 0)
    putS " flags="
    putx (int (e &&& 0xFFFL))
    putS " (P|U, no RW)\n"
    bufUnmapUser pml4 va n
    bufRelease h


// 7. finalizer pressure: a proc drops BufRefs without releasing them and
// allocates almost nothing else. 4096 x 256 KiB = 1 GiB of bufs (more than
// the machine has): only buf-pressure GCs (gstBufPress / bufGcEpoch /
// bufAlloc retry) keep the pool from running dry.
let mutable mbDropFails = 0
let mutable mbDropMaxPages = 0
let mbDropper (n: int) (dn: int) =
    let mutable i = 0
    while i < n do
        let r = bufOwn 262144
        if r.BufH = 0 then mbDropFails <- mbDropFails + 1
        else bufWr64 r.BufH 0 i
        if bufPagesLive > mbDropMaxPages then mbDropMaxPages <- bufPagesLive
        yield_ ()
        i <- i + 1
    mbSendSpin dn 1

let mbPhase7 () =
    putS "[MB] phase 7: dropped BufRefs, little heap (finalizer pressure)\n"
    procReapDead ()
    let dn = mbOutR 13
    let g0 = bufPressGcs
    let p = spawnWith 0 0 0 (fun () -> mbDropper 4096 dn)
    if p > 0 then
        let _ = sync (Recv dn) 0
        ()
    mbWaitExit p
    procReapDead ()
    putS "[MB] drop allocs=4096x256K fails="
    putd mbDropFails
    putS " max-live-pages="
    putd mbDropMaxPages
    putS " press-gcs="
    putd (bufPressGcs - g0)
    putS " bufs-live-after="
    putd bufLive
    putS (if mbDropFails = 0 then " OK\n" else " POOL-EXHAUSTED\n")


// 8. boundary hints: a request-processing stage (small persistent state, an
// ~8 KiB working set per request, one mid-request safe point standing in
// for a sub-request to another proc) with and without gcBoundary () after
// each reply. Same 64 KiB heap; compare gcs, pauses, live per collection
// (bndlive vs otherlive) and total GC time (gctime).
let mbReqStage (steps: int) (inRing: int) (outRing: int) (useBoundary: int) (tag: string) =
    let state = chainMake 32 CNil
    let mutable i = 0
    while i < steps do
        let _ = sync (Recv inRing) 0
        let work = chainMake 256 CNil
        yield_ ()
        let s = chainSum work 0 + chainSum state 0
        mbSendSpin outRing ((s &&& 0xFFFF) + 1)
        if useBoundary = 1 then gcBoundary ()
        i <- i + 1
    mbReport tag

// (a helper, like mbSpawnStruct: a lambda capturing ints next to an int
// and a string literal got the string where the out ring belonged)
let mbSpawnReq (i: int) (steps: int) (useBoundary: int) (tag: string) =
    let ir = mbInR i
    let orr = mbOutR i
    spawnWith 65536 64 0 (fun () -> mbReqStage steps ir orr useBoundary tag)

let mbPhase8 () =
    putS "[MB] phase 8: request stage with vs without gcBoundary hints\n"
    let steps = 256
    let i0 = mbInR 0
    let o0 = mbOutR 0
    let i1 = mbInR 1
    let o1 = mbOutR 1
    let pa = mbSpawnReq 0 steps 0 "req-noboundary"
    let pb = mbSpawnReq 1 steps 1 "req-boundary"
    mbPump 2 steps
    mbWaitExit pa
    mbWaitExit pb
    procReapDead ()


// 9. no cross-proc calls: storing a proc-heap closure in shared state and a
// proc calling a kernel boot-heap closure are reported; a buf handle, a
// kernel page and calling its own closure are not.
let mutable mbXSlot = 0
let mutable mbKernelFn : int -> int = fun (x: int) -> x + 1   // made at boot: kernel heap
let mbXChild (dn: int) =
    let k = getMyPid ()
    let f = fun (x: int) -> x + k
    let e0 = xheapErrors
    xheapCheck (objAddr f) "mbench.mbXSlot(proc closure)"
    let h = bufAlloc 4096
    xheapCheck h "mbench(buf handle)"
    bufRelease h
    xheapCheck mbIn "mbench(kernel page)"
    xheapCheckCall (objAddr f) "mbench(own closure)"
    xheapCheckCall (objAddr mbKernelFn) "mbench(kernel closure from a proc)"
    mbXSlot <- xheapErrors - e0
    mbSendSpin dn 1

let mbPhase9 () =
    putS "[MB] phase 9: cross-heap pointer check\n"
    let dn = mbOutR 14
    let p = spawnWith 0 0 0 (fun () -> mbXChild dn)
    if p > 0 then
        let _ = sync (Recv dn) 0
        ()
    mbWaitExit p
    procReapDead ()
    putS "[MB] xheap reports="
    putd mbXSlot
    putS (if mbXSlot = 2 then " OK (2 expected: proc closure stored, kernel closure called)\n" else " WRONG (2 expected)\n")

// 10. buf capabilities: a handle that was not given is useless (enforced
// for the test child), an explicit give works, a freed handle stays dead
// when its slot is reused, and a grant to a proc that exits is swept.
let mbCapDenied () = ipcCapDeniedOf (int (selfPid ()))

let mbCapChild (inR: int) (dn: int) =
    bufCapEnforceTest ()
    let h = sync (Recv inR) 0          // a handle number nobody gave us
    let d0 = mbCapDenied ()
    let r1 = bufRd64 h 0               // denied -> 0
    bufRelease h                       // denied: refcount untouched
    let t1 = bufTake h                 // no grant -> 0
    let a1 = bufAddr h                 // denied -> 0
    let d1 = mbCapDenied () - d0
    let s1 = if r1 = 0 && t1 = 0 && a1 = 0 && d1 = 4 then 1 else 0
    mbSendSpin dn (s1 + 10)
    let _ = sync (Recv inR) 0          // now the parent has given it
    let t2 = bufTake h
    let r2 = bufRd64 h 0
    bufRelease h                       // the only reference: frees it
    let s2 = if t2 = 1 && r2 = 4242 then 1 else 0
    putS "[MB] cap child: forged r="
    putd r1
    putS " take="
    putd t1
    putS " denied="
    putd d1
    putS " | given take="
    putd t2
    putS " read="
    putd r2
    nl ()
    mbSendSpin dn (s2 + 10)

let mbCapIdle (inR: int) =
    let _ = sync (Recv inR) 0          // exits without taking its grant
    ()

let mbPhase10 () =
    putS "[MB] phase 10: buf capabilities\n"
    procReapDead ()
    let inR = mbInR 15
    let dn = mbOutR 15
    let live0 = bufLive
    let h = bufAlloc 4096
    bufWr64 h 0 4242
    let p = spawnWith 0 0 0 (fun () -> mbCapChild inR dn)
    mbSendSpin inR h
    let s1 = sync (Recv dn) 0 - 10
    let g = bufGive h p
    mbSendSpin inR 1
    let s2 = sync (Recv dn) 0 - 10
    mbWaitExit p
    let gone = 1 - bufValid h
    // slot reuse: the old handle must not name the new buf
    let h2 = bufAlloc 4096
    let stale = if h2 <> h && bufValid h = 0 then 1 else 0
    bufRelease h2
    // a grant the receiver never takes is swept when it exits
    let h3 = bufAlloc 4096
    let p2 = spawnWith 0 0 0 (fun () -> mbCapIdle inR)
    let g3 = bufGive h3 p2
    mbSendSpin inR 1
    mbWaitExit p2
    procReapDead ()
    let swept = 1 - bufValid h3
    let leak = bufLive - live0
    let ok = if s1 = 1 && s2 = 1 && g = 1 && gone = 1 && stale = 1 && g3 = 1 && swept = 1 && leak = 0 then 1 else 0
    putS "[MB] cap forged-denied="
    putd s1
    putS " give+take="
    putd s2
    putS " freed="
    putd gone
    putS " stale-handle-dead="
    putd stale
    putS " untaken-grant-swept="
    putd swept
    putS " leak="
    putd leak
    putS (if ok = 1 then " OK\n" else " FAIL\n")

// 11. large bufs: one handle for 8 / 32 MiB frames (contiguous when the
// page allocator has a run, else 2 MiB chunks); fill, copy across chunk
// ends, page walk, and all pages back afterwards.
let mbChunkSum (h: int) : int =
    let mutable t = 0
    let mutable i = 0
    while i < bufChunks h do
        if not (kIsNull (bufChunkPtr h i)) then t <- t + bufChunkBytes h i
        i <- i + 1
    t

let mbBigOne (bytes: int) : int =
    let pages0 = bufPagesLive
    let h = bufAlloc bytes
    if h = 0 then 0
    else
        let n = bufChunks h
        bufFill h 0 bytes 0x5A
        let src = bufAlloc 8192
        bufWr64 src 0 0x11223344
        bufWr64 src 4096 0x99
        // across the first chunk end (2 MiB) when there are chunks
        let at = 2097152 - 4096
        let c = bufCopy h at src 0 8192
        let okc = if c = 8192 && bufRd64 h at = 0x11223344 && bufRd64 h (at + 4096) = 0x99 then 1 else 0
        let okf = if bufRd8 h (bytes - 1) = 0x5A && bufRd8 h 12345 = 0x5A then 1 else 0
        let lastPg = bufPagePtr h (bytes - 4096)
        let sumB = mbChunkSum h
        let okw = if not (kIsNull lastPg) && sumB >= bytes then 1 else 0
        let okaddr = if n > 1 then (if kIsNull (bufAddrPtr h) then 1 else 0) else (if kIsNull (bufAddrPtr h) then 0 else 1)
        bufRelease src
        bufRelease h
        let back = if bufPagesLive = pages0 then 1 else 0
        putS "[MB] big "
        putd (bytes / 1048576)
        putS " MiB chunks="
        putd n
        putS " fill="
        putd okf
        putS " copy-across="
        putd okc
        putS " walk="
        putd okw
        putS " addr="
        putd okaddr
        putS " pages-back="
        putd back
        nl ()
        okc * okf * okw * okaddr * back

let mbPhase11 () =
    putS "[MB] phase 11: large bufs\n"
    let a = mbBigOne (8 * 1048576)
    let b = mbBigOne (32 * 1048576)
    let c = mbBigOne (100 * 1048576 + 12345)
    putS "[MB] big bufs "
    putS (if a = 1 && b = 1 && c = 1 then "OK\n" else "FAIL\n")

let mbMain () =
    mbRingsInit ()
    putS "[MB] start tscPerUs="
    putd tscPerUs
    putS " maxProcs="
    putd maxProcs
    nl ()
    bufStatsPrint ()
    mbPhase1 ()
    mbPhase2 ()
    mbPhase3 ()
    mbPhase4 ()
    mbPhase5 ()
    mbPhase6 ()
    mbPhase7 ()
    mbPhase8 ()
    mbPhase9 ()
    mbPhase10 ()
    mbPhase11 ()
    bufStatsPrint ()
    procHeapDump ()
    putS "[MB] done\n"

let mbRunIfAsked () =
    if fwcfgFind "opt/fsc/mbench" <> 0 then
        let p = spawnWith 0 0 0 (fun () -> mbMain ())
        putS "[MB] bench pid="
        putd p
        nl ()

