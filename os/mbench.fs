module MBench

// Native process-model benchmark: small GC heaps, rings and off-heap buffers.
let private send ring value =
    while ringTryWriteWake ring value = 0 do syncUntil (RingWritable ring) deadlineNever |> ignore

let private sendBuf ring h =
    while ringSendBuf ring h = 0 do syncUntil (RingWritable ring) deadlineNever |> ignore

let private recv ring = sync (Recv ring) 0

let private makeRing capacity =
    let ring = ringCreate capacity
    if ring = 0 then kernelPanic "mbench ring allocation"
    ring

let private alloc bytes =
    let h = bufAlloc bytes
    if h = 0 then kernelPanic "mbench buffer allocation"
    h

let private spawn name window root ([<HeapEntry>] entry: 'T -> unit) =
    let pid = spawnWith name 0 (heapSize window) 65536L<bytes> root entry
    if int pid = 0 then kernelPanic "mbench worker spawn"
    procSerialOf (int pid)

let private join serial =
    let mutable pid = 1
    while pid < maxProcs && procSerialOf pid <> serial do pid <- pid + 1
    if pid < maxProcs then waitRetired (procIdentityOf (pid * 1<pid>) serial) deadlineNever |> ignore
    procReapDead ()

// 1–3. Structure vs bulk data, many concurrent small heaps, and GC at idle.
type private Chain = Nil | Link of int * Chain

let rec private chain n acc =
    if n = 0 then acc else chain (n - 1) (Link(n, acc))

let rec private chainTotal c acc =
    match c with
    | Nil -> acc
    | Link(n, tail) -> chainTotal tail (acc + n)

let private heapWorker (steps, incoming, outgoing, nodes, idle, report) =
    if not idle then gcDisableIdle ()
    let window = Array.create 16 Nil
    for i in 0 .. steps - 1 do
        let token = recv incoming
        window.[i &&& 15] <- chain nodes Nil
        let total = chainTotal window.[i &&& 15] 0
        send outgoing (token + total)
    if report then rtHeapReport (getMyPid ()) |> ignore

let private packetWorker (steps, incoming, outgoing, offHeap) =
    let heapPackets : int64[][] = Array.zeroCreate 16
    let bufPackets : BufRef[] = Array.zeroCreate 16
    for i in 0 .. steps - 1 do
        let token = recv incoming
        let slot = i &&& 15
        if offHeap then
            let owner = bufOwn 4096
            if owner.BufH = 0 then kernelPanic "mbench packet buffer allocation"
            let p = bufAddrPtr owner.BufH
            for j in 0 .. 511 do kWr64 p (j * 8<bytes>) (int64 (token + j))
            bufPackets.[slot] <- owner
            send outgoing (int (kRd64 (bufAddrPtr bufPackets.[slot].BufH) 4088<bytes>))
        else
            let packet : int64[] = Array.zeroCreate 512
            for j in 0 .. 511 do packet.[j] <- int64 (token + j)
            heapPackets.[slot] <- packet
            send outgoing (int heapPackets.[slot].[511])
    rtHeapReport (getMyPid ()) |> ignore

let private exchange steps (rings: (int * int * int)[]) =
    for token in 1 .. steps do
        for i in 0 .. rings.Length - 1 do
            let incoming, _, _ = rings.[i]
            send incoming token
        for i in 0 .. rings.Length - 1 do
            let _, outgoing, offset = rings.[i]
            if recv outgoing <> token + offset then kernelPanic "mbench round-trip result"

let private freeRings (rings: (int * int * int)[]) =
    for i in 0 .. rings.Length - 1 do
        let incoming, outgoing, _ = rings.[i]
        ringFree incoming
        ringFree outgoing

let private startHeap name window steps nodes idle report =
    let incoming = makeRing 16
    let outgoing = makeRing 16
    let serial = spawn name window (steps, incoming, outgoing, nodes, idle, report) heapWorker
    (incoming, outgoing, nodes * (nodes + 1) / 2), serial

let private startPackets offHeap =
    let incoming = makeRing 16
    let outgoing = makeRing 16
    let serial = spawn "heap-packets" 1048576L<bytes> (64, incoming, outgoing, offHeap) packetWorker
    (incoming, outgoing, 511), serial

let private runHeaps steps (started: ((int * int * int) * int)[]) =
    let rings = Array.map fst started
    exchange steps rings
    for i in 0 .. started.Length - 1 do join (snd started.[i])
    freeRings rings

let private phase1 () =
    putS "[MB] phase 1: structure-only heaps and 4 KiB packets in heap vs bufs\n"
    runHeaps 64 [|
        startHeap "large-struct" 1048576L<bytes> 64 128 true true
        startHeap "small-struct" 262144L<bytes> 64 32 true true
        startHeap "garbage-only" 262144L<bytes> 64 0 true true
        startPackets false
        startPackets true
    |]

let private phase2 () =
    let workers = 48
    let steps = 48
    let started = Array.init workers (fun i -> startHeap "roundtrip" 262144L<bytes> steps (8 + i % 8 * 8) true false)
    let t0 = cycles ()
    runHeaps steps started
    putS "[MB] phase 2 round-trips="; putd (workers * steps)
    putS " tsc/rt="; putdU (int64 (cycles () - t0) / int64 (workers * steps)); nl ()

let private phase3 () =
    putS "[MB] phase 3: latency-sensitive worker with idle collection enabled vs disabled\n"
    runHeaps 96 [|
        startHeap "idle-gc" 262144L<bytes> 96 48 true true
        startHeap "no-idle-gc" 262144L<bytes> 96 48 false true
    |]

// 4. Pass the same blocks through block -> filesystem -> network, first
// by buffer-capability transfer, then by copying the message at each hop.
let private blockBytes = 4096
let private blocks = 512
let mutable private messageCopies = 0

let private allocBlockMsg () =
    let m = msgAlloc blockBytes
    if m = 0 then kernelPanic "mbench pipeline message allocation"
    m

let private fillBlock p seed =
    if kIsNull p then kernelPanic "mbench pipeline address"
    for j in 0 .. blockBytes / 8 - 1 do kWr64 p (j * 8<bytes>) (int64 (seed + j))

let private verifyBlock p seed =
    if kIsNull p then kernelPanic "mbench pipeline address"
    for j in 0 .. blockBytes / 8 - 1 do
        if kRd64 p (j * 8<bytes>) <> int64 (seed + j) then kernelPanic "mbench pipeline payload"

let private copyMsg m =
    let copy = allocBlockMsg ()
    kCopy (msgPayloadK copy) (msgPayloadK m) (blockBytes * 1<bytes>)
    messageCopies <- messageCopies + blockBytes
    msgRelease m
    copy

let private produce (ring, zeroCopy) =
    for i in 0 .. blocks - 1 do
        if zeroCopy then
            let h = alloc blockBytes
            fillBlock (bufAddrPtr h) i
            bufSetLen h blockBytes
            sendBuf ring h
        else
            let m = allocBlockMsg ()
            fillBlock (msgPayloadK m) i
            send ring m

let private forward (incoming, outgoing, zeroCopy) =
    ringSetReader incoming
    bufCapStrict ()
    for _ in 1 .. blocks do
        let value = recv incoming
        if zeroCopy then
            if bufTake value <> 1 then kernelPanic "mbench pipeline capability"
            sendBuf outgoing value
        else send outgoing (copyMsg value)

let private consume (ring, zeroCopy) =
    ringSetReader ring
    bufCapStrict ()
    for i in 0 .. blocks - 1 do
        let value = recv ring
        if zeroCopy then
            if bufTake value <> 1 then kernelPanic "mbench pipeline capability"
            verifyBlock (bufAddrPtr value) i
            bufRelease value
        else
            let copy = copyMsg value
            verifyBlock (msgPayloadK copy) i
            msgRelease copy

let private pipeline zeroCopy =
    let incoming = makeRing 16
    let outgoing = makeRing 16
    let copied = bufCopiedBytes + messageCopies
    let t0 = cycles ()
    let sink = spawn "pipeline-sink" 0L<bytes> (outgoing, zeroCopy) consume
    let middle = spawn "pipeline-fs" 0L<bytes> (incoming, outgoing, zeroCopy) forward
    let source = spawn "pipeline-block" 0L<bytes> (incoming, zeroCopy) produce
    join sink
    join middle
    join source
    ringFree incoming
    ringFree outgoing
    putS (if zeroCopy then "[MB] pipeline zero-copy(bufs)" else "[MB] pipeline copying(msgs)")
    putS " blocks="; putd blocks
    putS " copied-bytes="; putd (bufCopiedBytes + messageCopies - copied)
    putS " tsc="; putdU (int64 (cycles () - t0)); nl ()

// 5. The closure graph carries an adopted BufRef into each child. Drop the
// parent's owner before allowing the children to run, then check reclamation.
let private churnChild (i, captured: BufRef, doneRing) =
    bufCapStrict ()
    let keep = bufOwn 8192
    if keep.BufH = 0 then kernelPanic "mbench churn buffer allocation"
    bufWr64 keep.BufH 0 i
    for j in 0 .. 5 do
        let discarded = bufOwn 4096
        if discarded.BufH = 0 then kernelPanic "mbench churn buffer allocation"
        bufWr64 discarded.BufH 0 j
    let ok = bufRd64 captured.BufH 0 = 777 && bufRd64 keep.BufH 0 = i
    send doneRing (if ok then 1 else 0)

let private startChurn doneRing =
    let owner = bufOwn 8192
    if owner.BufH = 0 then kernelPanic "mbench churn buffer allocation"
    bufWr64 owner.BufH 0 777
    let workers = Array.init 12 (fun i -> spawn "churn" 262144L<bytes> (i, owner, doneRing) churnChild)
    workers, owner.BufH

let private phase5 () =
    let doneRing = makeRing 16
    gcCollect ()
    bufPoolDrain ()
    let live = bufLive
    let cleaners = gcCleanersLiveAll ()
    let mutable passed = 0
    let mutable released = true
    for _ in 1 .. 6 do
        let workers, handle = startChurn doneRing
        gcCollect ()
        for i in 0 .. workers.Length - 1 do passed <- passed + recv doneRing
        for i in 0 .. workers.Length - 1 do join workers.[i]
        released <- released && bufValid handle = 0
    bufPoolDrain ()
    ringFree doneRing
    putS "[MB] churn procs=72 captured-buf-ok="; putd passed
    putS (if released && bufLive = live && gcCleanersLiveAll () = cleaners then " LEAKS=0\n" else " LEAK!\n")

// 6. Check the read-only user mapping and then retire the private page tables.
let private phase6 () =
    let root = pageAllocK ()
    if kIsNull root then kernelPanic "mbench mapping root"
    kZero root pageBytes
    let h = alloc 8192
    let va = (1L <<< 39) + 0x200000L
    let pages = bufMapUser root h va 0
    let e = kRd64 (bufPtePtr root va) 0<bytes>
    if pages <> 2 || e <> (int64 (paddrOfKva (bufAddrPtr h)) ||| 5L) then kernelPanic "mbench read-only mapping"
    bufUnmapUser root va pages
    let pdpt = bufPtEnsure (bufPtSlot root va 39)
    let pd = bufPtEnsure (bufPtSlot pdpt va 30)
    let pt = bufPtEnsure (bufPtSlot pd va 21)
    pageFreeK pt; pageFreeK pd; pageFreeK pdpt; pageFreeK root
    bufRelease h
    putS "[MB] map-user pages=2 read-only OK\n"

// 7. 1 GiB total allocation, notably larger than a guest's available RAM.
// This worker keeps almost no GC data and never releases owners explicitly.
let private dropWorker doneRing =
    let misses = bufHoldFails
    let idle = gcIdleCollections ()
    let mutable failed = 0
    for i in 0 .. 4095 do
        let r = bufOwn 262144
        if r.BufH = 0 then failed <- failed + 1
        else bufWr64 r.BufH 0 i
        yield_ ()
    putS "[MB] drop allocs=4096x256K fails="; putd failed
    putS " pressure-gcs="; putd (gcIdleCollections () - idle)
    let ok = failed = 0 && gcIdleCollections () > idle && bufHoldFails = misses
    send doneRing (if ok then 1 else 0)
    putS (if ok then " OK\n" else " POOL-EXHAUSTED\n")

let private phase7 () =
    let ring = makeRing 4
    let live = bufLive
    let worker = spawn "drop-bufs" 262144L<bytes> ring dropWorker
    let ok = recv ring
    join worker
    ringFree ring
    if ok <> 1 || bufLive <> live then kernelPanic "mbench dropped buffer cleanup"

// 8. Measure the same collection load at mid-request vs after the working
// set becomes unreachable. Only the GC call is timed in each sample.
let private collectSample () =
    let t0 = cycles ()
    gcCollect ()
    int64 (gcLiveBytes ()), int64 (cycles () - t0)

let private request (state: int[]) seed midRequest =
    let work = Array.create 8192 seed
    let live, ticks = if midRequest then collectSample () else 0L, 0L
    let mutable sum = state.[seed % state.Length]
    for j in 0 .. work.Length - 1 do sum <- sum + work.[j]
    if sum <> 131 + 8192 * seed then kernelPanic "mbench request data"
    live, ticks

let private requestWorker midRequest =
    let state = Array.create 32 131
    let before = gcMeasuredCollections ()
    let mutable live = 0L
    let mutable ticks = 0L
    for i in 0 .. 255 do
        let l, t = request state i midRequest
        let sampleLive, sampleTicks = if midRequest then l, t else collectSample ()
        live <- live + sampleLive
        ticks <- ticks + sampleTicks
    if gcMeasuredCollections () - before <> 256 then kernelPanic "mbench GC sample count"
    putS (if midRequest then "[MB] req-noboundary otherlive=" else "[MB] req-boundary bndlive=")
    putdU (live / 256L); putS " gctime="; putdU ticks; nl ()

let private phase8 () =
    join (spawn "mid-request" 262144L<bytes> true requestWorker)
    join (spawn "boundary" 262144L<bytes> false requestWorker)

// 9. The companion compiler check rejects the two forbidden cross-heap
// operations. Check at runtime that legal copied closures work independently
// and that passing a raw ring handle does not make heap state shared.
[<PerProc>]
let mutable private localClosure : unit -> int = fun () -> 0

let private isolationChild (answer, captured: int[], delta) =
    if localClosure () <> 100 then kernelPanic "mbench copied boot closure"
    captured.[0] <- captured.[0] + delta
    if localClosure () <> 100 + delta then kernelPanic "mbench copied closure alias"
    localClosure <- fun () -> captured.[0]
    gcCollect ()
    send answer (localClosure ())

let private phase9 () =
    let answer = makeRing 4
    let owner = [| 100 |]
    localClosure <- fun () -> owner.[0]
    let a = spawn "isolate-a" 262144L<bytes> (answer, owner, 11) isolationChild
    let b = spawn "isolate-b" 262144L<bytes> (answer, owner, 22) isolationChild
    let first = recv answer
    let second = recv answer
    join a
    join b
    ringFree answer
    let ok = localClosure () = 100 && ((first = 111 && second = 122) || (first = 122 && second = 111))
    putS (if ok then "[MB] xheap isolation OK\n" else "[MB] xheap isolation FAIL\n")

// 10. Forging a handle, explicit give/take, slot reuse and exit sweeping.
let private capChild (incoming, doneRing) =
    bufCapEnforceTest ()
    let h = recv incoming
    let self = int (selfPid ())
    let denied = ipcCapDeniedOf self
    let read = bufRd64 h 0
    bufRelease h
    let take = bufTake h
    let addr = bufAddrPtr h
    let forgeryBlocked = read = 0 && take = 0 && kIsNull addr && ipcCapDeniedOf self - denied = 4
    send doneRing (if forgeryBlocked then 1 else 0)
    recv incoming |> ignore
    let taken = bufTake h = 1 && bufRd64 h 0 = 4242
    bufRelease h
    send doneRing (if taken then 1 else 0)

let private capIdle incoming = recv incoming |> ignore

let private phase10 () =
    let incoming = makeRing 4
    let doneRing = makeRing 4
    let h = alloc 4096
    bufWr64 h 0 4242
    let p = spawnWith "cap-child" 0 (heapSize 0L<bytes>) 65536L<bytes> (incoming, doneRing) capChild
    if int p = 0 then kernelPanic "mbench capability worker spawn"
    let serial = procSerialOf (int p)
    send incoming h
    let forged = recv doneRing
    let given = bufGive h (int p)
    send incoming 1
    let taken = recv doneRing
    join serial
    let gone = bufValid h = 0
    let h2 = alloc 4096
    let stale = h2 <> h && bufValid h2 = 1 && bufValid h = 0
    bufRelease h2
    let h3 = alloc 4096
    let p3 = spawnWith "cap-idle" 0 (heapSize 0L<bytes>) 65536L<bytes> incoming capIdle
    if int p3 = 0 then kernelPanic "mbench capability worker spawn"
    let serial3 = procSerialOf (int p3)
    let given3 = bufGive h3 (int p3)
    send incoming 1
    join serial3
    let leak = bufValid h + bufValid h2 + bufValid h3
    ringFree incoming
    ringFree doneRing
    putS "[MB] cap forged-denied="; putd forged
    putS " give+take="; putd taken
    putS " freed="; putd (if gone then 1 else 0)
    putS " stale-handle-dead="; putd (if stale then 1 else 0)
    putS " leak="; putd leak
    let ok = forged = 1 && given = 1 && taken = 1 && gone && stale && given3 = 1 && leak = 0
    putS (if ok then " OK\n" else " FAIL\n")

// 11. A single handle covers the entire frame, including scatter/gather
// chunks. Copy across the first chunk end and validate reclamation.
let private bigFrame bytes =
    let pages0 = bufPagesLive
    let h = alloc bytes
    let chunks = bufChunks h
    bufFill h 0 bytes 0x5A
    let src = alloc 8192
    bufWr64 src 0 0x11223344
    bufWr64 src 4096 0x99
    let at = (if chunks > 1 then bufChunkBytes h 0 else 2097152) - 4096
    let copied = bufCopy h at src 0 8192
    let copyOk = copied = 8192 && bufRd64 h at = 0x11223344 && bufRd64 h (at + 4096) = 0x99
    let fillOk = bufRd8 h (bytes - 1) = 0x5A && bufRd8 h 12345 = 0x5A
    let mutable walked = 0
    for i in 0 .. chunks - 1 do
        if not (kIsNull (bufChunkPtr h i)) then walked <- walked + bufChunkBytes h i
    let walkOk = walked >= bytes && not (kIsNull (bufPagePtr h (bytes - 4096)))
    let addrOk = kIsNull (bufAddrPtr h) = (chunks > 1)
    bufRelease src
    bufRelease h
    let pagesBack = bufPagesLive = pages0
    let ok = copyOk && fillOk && walkOk && addrOk && pagesBack
    putS "[MB] big "; putd (bytes / 1048576)
    putS " MiB chunks="; putd chunks
    putS " fill="; putd (if fillOk then 1 else 0)
    putS " copy-across="; putd (if copyOk then 1 else 0)
    putS " walk="; putd (if walkOk then 1 else 0)
    putS " addr="; putd (if addrOk then 1 else 0)
    putS " pages-back="; putd (if pagesBack then 1 else 0); nl ()
    ok

let private epCheck result failure = if not result then kernelPanic failure

let private epNew cap =
    let struct (ctl, tx, rx) = endpointCreate cap
    epCheck (ctl <> 0L<endpointctl>) "endpoint allocation"
    struct (ctl, tx, rx)

let private epWait evt = syncUntil evt (deadlineInUs 2000000L<us>)
let private epPush tx word = epCheck (epWait (endpointSendEvent tx word) = word) "endpoint send"
let private epPop rx = epWait (endpointRecvEvent rx)

let private epJoin id =
    let deadline = deadlineInUs 2000000L<us>
    epCheck (waitRetired id deadline) "endpoint peer did not retire"

let private epRawDenied rb =
    ringSetReaderSerial rb 0
    ringSetWaiterWord rb 1
    ringSetWriter rb 1
    ringFree rb
    epCheck (ringTryWrite rb 3000 = 0 && ringTryWrite4 rb 3000 1 2 3 = 0 &&
             ringTryRead rb = -1 && ringUsed rb = 0 && ringCapacity rb = 0 &&
             ringReaderSerial rb = -1 && ringWaiter rb = 0) "endpoint raw access bypass"

let private endpointWorker (inbox: RecvEndpoint, reply: SendEndpoint, foreignRx: RecvEndpoint,
                            foreignTx: SendEndpoint, foreignCtl: EndpointCtl) =
    let self = procIdentityOf (selfPid ()) (procSerialOf (getMyPid ()))
    epRawDenied (int inbox)
    epRawDenied (int reply)
    epCheck (endpointTryRecv foreignRx = ENDPOINT_CLOSED &&
             endpointTrySend foreignTx 3000 = ENDPOINT_CLOSED &&
             endpointSendRoom foreignTx = ENDPOINT_CLOSED &&
             endpointRecvChannel foreignRx = 0L && endpointSendChannel foreignTx = 0L &&
             endpointSenderForRecv foreignRx = 0 && endpointReceiverForSend foreignTx = 0 &&
             endpointMoveRecv foreignRx self true = 0L<recvendpoint> &&
             endpointMoveSend foreignTx self true = 0L<sendendpoint> &&
             not (endpointCloseRecv foreignRx) && not (endpointCloseSend foreignTx) &&
             not (endpointRevoke foreignCtl)) "endpoint foreign access bypass"
    epCheck (endpointMoveRecv inbox self true = 0L<recvendpoint> &&
             endpointMoveSend reply self true = 0L<sendendpoint>) "endpoint attenuation bypass"
    epCheck (endpointTrySend (int64 inbox * 1L<sendendpoint>) 3000 = ENDPOINT_CLOSED &&
             endpointTryRecv (int64 reply * 1L<recvendpoint>) = ENDPOINT_CLOSED) "endpoint direction bypass"
    let mutable serving = true
    while serving do
        let word = epPop inbox
        if word = ENDPOINT_CLOSED then serving <- false
        elif word = 0 then
            epPush reply 900
            serving <- false
        else
            epCheck (word > 0) "endpoint worker timed out"
            epPush reply (word + 100)

let private endpointStart inbox reply foreignRx foreignTx foreignCtl =
    let id =
        spawnWithEndpointWiring "endpoint-worker" 0 (heapSize 0L<bytes>) 65536L<bytes> (fun id ->
            let rx = endpointMoveRecv inbox id false
            let tx = endpointMoveSend reply id false
            if rx = 0L<recvendpoint> || tx = 0L<sendendpoint> then None
            else Some (rx, tx, foreignRx, foreignTx, foreignCtl)) endpointWorker
    epCheck (id <> 0L<procidentity>) "endpoint worker spawn"
    id

let private endpointRun () =
    let struct (ctl, tx, rx) = epNew 4
    let struct (other, tx2, rx2) = epNew 4
    epPush tx 41
    let events = Array.create 64 Never
    events.[0] <- EndpointRecv rx
    events.[63] <- EndpointRecv rx2
    let ready = sourcesCreate events
    epPush tx 42
    epPush tx2 43
    let next () = sourcesWait ready Never (deadlineInMs 100L<ms>)
    epCheck (next () = 41 && next () = 43 && next () = 42) "indexed batch or fairness"
    epCheck (endpointCloseSend tx2 && next () = ENDPOINT_CLOSED) "indexed EOF"
    sourcesClose ready
    endpointRevoke ctl |> ignore
    endpointRevoke other |> ignore
    let struct (probeCtl, probeTx, probeRx) = epNew 4
    let struct (aIn, aTx, aRxOld) = epNew 4
    let struct (aOut, aTxOld, aRx) = epNew 4
    let struct (bIn, bTx, bRxOld) = epNew 4
    let struct (bOut, bTxOld, bRx) = epNew 4
    let a = endpointStart aRxOld aTxOld probeRx probeTx probeCtl
    let b = endpointStart bRxOld bTxOld probeRx probeTx probeCtl
    let serialA = int (int64 a >>> 32)
    let serialB = int (int64 b >>> 32)
    epCheck (endpointTryRecv aRxOld = ENDPOINT_CLOSED &&
             endpointTrySend aTxOld 3000 = ENDPOINT_CLOSED) "endpoint moved ticket revived"
    epCheck (endpointReceiverForSend aTx = serialA && endpointReceiverForSend bTx = serialB &&
             endpointTrySendTo aTx serialB 3000 = ENDPOINT_CLOSED) "endpoint changed recipient"
    epPush aTx 10
    epPush bTx 20
    epCheck (epPop aRx = 110 && epPop bRx = 120) "endpoint crossed sessions"
    epCheck (endpointTryRecv probeRx = NOT_READY && endpointTrySend probeTx 71 = 1 &&
             endpointTryRecv probeRx = 71) "endpoint foreign operation changed queue"

    epCheck (endpointTrySend aTx 0 = 1 && endpointTrySend aTx 99 = 1) "endpoint pending requests"
    epJoin a
    epCheck (endpointTrySend aTx 100 = ENDPOINT_CLOSED && not (endpointRevoke aIn)) "endpoint dead reader still bound"
    epCheck (endpointTryRecv aRx = 900 && endpointSenderForRecv aRx = serialA &&
             endpointTryRecv aRx = ENDPOINT_CLOSED && not (endpointRevoke aOut)) "endpoint final reply lost"
    epCheck (endpointTrySend bTx 30 = 1 && endpointTrySend bTx 31 = 1 &&
             endpointTrySend bTx 32 = 1 && endpointTrySend bTx 33 = 0) "endpoint write backpressure"
    epPush bTx 33
    epCheck (epPop bRx = 130 && epPop bRx = 131 && epPop bRx = 132 &&
             epPop bRx = 133) "endpoint surviving session interrupted"
    yield_ ()
    epCheck (endpointRevoke bIn && not (endpointRevoke bIn) &&
             endpointTrySend bTx 40 = ENDPOINT_CLOSED) "endpoint revoke did not invalidate"
    epJoin b
    epCheck (epPop bRx = ENDPOINT_CLOSED && not (endpointRevoke bOut)) "endpoint revoke did not wake peer"

    let struct (abortCtl, abortTx, abortRx) = epNew 4
    let aborted =
        spawnWithEndpointWiring "endpoint-abort" 0 (heapSize 0L<bytes>) 65536L<bytes> (fun id ->
            epCheck (endpointMoveRecv abortRx id false <> 0L<recvendpoint> &&
                     endpointTrySend abortTx 55 = 1) "endpoint setup was not staged"
            None) (fun (_: unit) -> kernelPanic "uncommitted endpoint process ran")
    epCheck (aborted = 0L<procidentity> && not (endpointRevoke abortCtl) &&
             endpointTrySend abortTx 56 = ENDPOINT_CLOSED) "endpoint aborted spawn leaked a channel"

    let struct (recordCtl, recordTx, recordRx) = epNew 8
    let self = procIdentityOf (selfPid ()) (procSerialOf (getMyPid ()))
    epCheck (endpointMoveSend recordTx a true = 0L<sendendpoint>) "endpoint accepted retired spawn identity"
    let transferable = endpointMoveSend recordTx self true
    let tx = endpointMoveSend transferable self false
    epCheck (tx <> 0L<sendendpoint> && endpointTrySend recordTx 81 = ENDPOINT_CLOSED &&
             endpointTrySend transferable 81 = ENDPOINT_CLOSED &&
             endpointMoveSend tx self true = 0L<sendendpoint>) "endpoint returned stale transfer authority"
    epCheck (endpointTrySend4 tx 42 -101 -1 44 = 1 && endpointTrySend4 tx 43 1 2 3 = 0 &&
             endpointTrySend tx -1 = ENDPOINT_CLOSED && epPop recordRx = 42) "endpoint record publication"
    let struct (status, x, y, z) = endpointTryRead3 recordRx
    epCheck (status = 1 && x = -101 && y = -1 && z = 44 &&
             endpointTryRecv recordRx = NOT_READY) "endpoint signed body or partial write"
    epCheck (endpointTrySend4To tx serialA 99 1 2 3 = ENDPOINT_CLOSED &&
             endpointTrySend4To tx (procSerialOf (getMyPid ())) 43 1 2 3 = 1) "endpoint checked record publication"
    let struct (header, u, v, w) = endpointTryRecv4 recordRx
    epCheck (header = 43 && u = 1 && v = 2 && w = 3 && endpointCloseSend tx &&
             endpointSenderForRecv recordRx = procSerialOf (getMyPid ()) &&
             endpointTryRecv recordRx = ENDPOINT_CLOSED && not (endpointRevoke recordCtl)) "endpoint close lost final sender"
    epCheck (endpointRevoke probeCtl) "endpoint creator lost control"
    let struct (_, freshTx, freshRx) = epNew 4
    epCheck (endpointTrySend probeTx 99 = ENDPOINT_CLOSED && endpointTryRecv probeRx = ENDPOINT_CLOSED &&
             endpointTrySend freshTx 72 = 1 && endpointTryRecv freshRx = 72 &&
             endpointCloseRecv freshRx && endpointTrySend freshTx 73 = ENDPOINT_CLOSED) "endpoint slot reuse or receiver close"
    let raw = makeRing 4
    epCheck (ringTryWrite raw 41 = 1 && ringTryRead raw = 41) "endpoint changed legacy ring"
    events.[0] <- Never
    events.[63] <- Recv raw
    let indexed = sourcesCreate events
    epCheck (ringTryWriteWake raw 65 = 1 && sourcesWait indexed Never (deadlineInMs 100L<ms>) = 65) "indexed raw ring"
    sourcesClose indexed
    for i = 1 to 3 do epCheck (ringTryWrite raw i = 1) "fill raw ring"
    epCheck (trySync (MultiRingWritable raw) = NOT_READY && trySync (RingWritable raw) = NOT_READY) "full writer"
    epCheck (trySync (Readable (Recv raw)) = 1 && ringTryRead raw = 1 && trySync (MultiRingWritable raw) = 1) "readiness consumed word"
    epCheck (trySync (RingWritable raw) = 1 && ringTryRead raw = 2 && ringTryRead raw = 3) "writer not released"
    let msg = msgAlloc 16
    let released = MessagesChanged (msgGeneration ())
    epCheck (msg > 0 && trySync released = NOT_READY) "message generation"
    msgRelease msg
    epCheck (trySync released = 1) "lost message release"
    let buf = bufAllocTry 4096
    let returned = BuffersChanged (bufGeneration ())
    epCheck (buf > 0 && trySync returned = NOT_READY) "buffer generation"
    bufRelease buf
    epCheck (trySync returned = 1) "lost buffer return"
    epCheck (trySync (ReceiverClosed freshTx) = ENDPOINT_CLOSED) "closed receiver"
    ringFree raw
    putS "[MB] endpoints OK\n"

let private run () =
    phase1 ()
    phase2 ()
    phase3 ()
    pipeline true
    pipeline false
    phase5 ()
    phase6 ()
    phase7 ()
    phase8 ()
    phase9 ()
    phase10 ()
    let a = bigFrame (8 * 1048576)
    let b = bigFrame (32 * 1048576)
    let c = bigFrame (100 * 1048576 + 12345)
    putS (if a && b && c then "[MB] big bufs OK\n" else "[MB] big bufs FAIL\n")
    putS "[MB] done\n"

let start () =
    if fwcfgFind "opt/fsc/mbench-endpoints" <> 0 then
        let pid = spawnProc "endpoint-check" 0 (heapSize 0L<bytes>) 65536L<bytes> endpointRun
        if int pid = 0 then kernelPanic "endpoint harness spawn"
    elif fwcfgFind "opt/fsc/mbench-full" <> 0 then
        let pid = spawnProc "mbench" 0 (heapSize 1048576L<bytes>) 0L<bytes> run
        if int pid = 0 then kernelPanic "mbench spawn"
