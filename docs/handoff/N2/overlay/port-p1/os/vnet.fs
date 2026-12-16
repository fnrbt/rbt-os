[<AutoOpen>]
module Vnet

// ============================================================================
// virtio-net (legacy / transitional 1af4:1000) as a netdev driver proc
// (track N2).  The proc owns the device, its two virtqueues (RX = queue 0,
// TX = queue 1, vqCtx slots 1 and 2) and its MSI-X vector, and talks to the
// stack only through the netdev rings (os/netdev.fs).
//
// Frames: the 10-byte virtio-net header (no MRG_RXBUF, no offloads
// negotiated) sits in the netdev driver area just in front of the frame
// (ndFrame h - 10), so a netdev buf goes to the device as one descriptor.
// Link: VIRTIO_NET_F_STATUS when offered (QEMU set_link), polled on the
// 100 ms tick; without it the link is always up.
//
// int32-clean (os/addr.fs): the buf maps and the flag/stub page are KPtr,
// virtqueue ring memory is read through KPtr, TSC values are int64.  The
// legacy device is in I/O space, so vnBar is a port number (int).  Core APIs
// that still take a raw int address (vqSetDesc, vqCtxGet, idtSetEntry,
// isrEmitWakeStub, WaitFlag, ndFrame) are converted at the call.
// ============================================================================

let vnQRx = 1                 // vqCtx slots (as the old net.fs driver)
let vnQTx = 2
let vnVec = 49
let vnHdr = 10
let vnRxLen = 1514 + 4 + vnHdr
let vnFeatMac = 0x20
let vnFeatStatus = 0x10000

let mutable vnFound = 0
let mutable vnBar = 0
let mutable vnBus = 0
let mutable vnDevN = 0
let mutable vnFn = 0
let mutable vnFeat = 0
let mutable vnMsix = 0
let mutable vnCfg = 0x14      // device config offset (0x18 with MSI-X on)
let mutable vnFlag = kptrNull
let mutable vnStub = kptrNull
let mutable vnRxMap = kptrNull // desc index -> buf handle (raw page, 32-bit slots)
let mutable vnTxMap = kptrNull
let vnMapGet (map: KPtr) (i: int) = kRd32 map (i * 4)
let vnMapSet (map: KPtr) (i: int) (h: int) = kWr32 map (i * 4) h
// virtqueue memory and frame addresses still come from int-typed core APIs
let vnK (raw: int) = kptrOf (int64 raw)
let mutable vnRxQ = 0         // queue sizes
let mutable vnTxQ = 0
let mutable vnTxRing = 0
let mutable vnRxRing = 0
let mutable vnCtlRing = 0
let mutable vnEvtRing = 0
let mutable vnLink = -1
let mutable vnRxCount = 0
let mutable vnTxCount = 0
let mutable vnRxDrops = 0
let mutable vnTxDrops = 0
let mutable vnIrqs = 0
let mutable vnIrqPend = 0
let mutable vnLost = 0
let mutable vnWdPend = 0
let mutable vnWdIrq = 0
let mutable vnTxPending = 0   // a TX buf taken while the queue was full
let mutable vnUsedLen = 0

let vnTag () = putS "[VNET] "

// ---------------------------------------------------------------- discovery
let vnFind () =
    let mutable dev = 0
    while dev < 32 do
        let mutable fn = 0
        while fn < 8 do
            if vnFound = 0 then
                let id = pciRead32 0 dev fn 0x00
                if (id &&& 0xFFFF) = 0x1AF4 && ((id >>> 16) &&& 0xFFFF) = 0x1000 then
                    vnBar <- pciRead32 0 dev fn 0x10 &&& ~~~3
                    vnBus <- 0
                    vnDevN <- dev
                    vnFn <- fn
                    vnFound <- 1
            fn <- fn + 1
        dev <- dev + 1
    vnFound

let vnMacB (i: int) = portIn8 (vnBar + vnCfg + i) &&& 0xFF
let vnMacLo () = vnMacB 0 ||| (vnMacB 1 <<< 8) ||| (vnMacB 2 <<< 16) ||| (vnMacB 3 <<< 24)
let vnMacHi () = vnMacB 4 ||| (vnMacB 5 <<< 8)

let vnLinkNow () =
    if vnFeat &&& vnFeatStatus <> 0 then portIn16 (vnBar + vnCfg + 6) &&& 1 else 1

// ---------------------------------------------------------------- interrupt
// MSI-X stub: L's isrEmitWakeStub (flag, CAS wake, cross-CPU kick, EOI, iretq).
let vnWriteStub (stub: KPtr) (flagAddr: KPtr) =
    // the shared ISR wake path (proc.fs, track L): flag + wake + kick + EOI + iretq
    isrEmitWakeStub (kRaw stub) (kRaw flagAddr) |> ignore

// ---------------------------------------------------------------- queues
// Used-ring poll for one queue (local length, no shared global).
let vnPollUsed (qi: int) =
    let usedBase = vnK (vqCtxGet qi vqfUsedBase)
    let lastUsed = vqCtxGet qi vqfLastUsed
    cpuMfence ()
    let usedIdx = kRd16 usedBase 2 &&& 0xFFFF
    if usedIdx = (lastUsed &&& 0xFFFF) then -1
    else
        let size = vqCtxGet qi vqfSize
        let off = 4 + (lastUsed &&& (size - 1)) * 8
        let di = kRd32 usedBase off &&& 0xFFFF
        vnUsedLen <- kRd32 usedBase (off + 4)
        vqCtxSet qi vqfLastUsed (lastUsed + 1)
        di

let vnUsedPending (qi: int) =
    let usedBase = vnK (vqCtxGet qi vqfUsedBase)
    let lastUsed = vqCtxGet qi vqfLastUsed
    if (kRd16 usedBase 2 &&& 0xFFFF) <> (lastUsed &&& 0xFFFF) then 1 else 0

let vnKick (queueIdx: int) = portOut16 (vnBar + 0x10) queueIdx

// One RX buffer onto the RX queue.  1 = posted.
let vnRxPost () =
    let h = ndBufAlloc ()
    if h <= 0 then 0
    else
        let di = vqAllocDescQ vnQRx
        if di < 0 then
            bufRelease h
            0
        else
            vnMapSet vnRxMap di h
            vqSetDesc vnQRx di (kRaw (kAdd (vnK (ndFrame h)) (0 - vnHdr))) vnRxLen 2
            vqPushAvail vnQRx di
            1

let vnRxFill () =
    let mutable n = 0
    while vnRxPost () = 1 do n <- n + 1
    if n > 0 then vnKick 0
    n

let vnRxOne (di: int) =
    let h = vnMapGet vnRxMap di
    vnMapSet vnRxMap di 0
    vqFreeDescQ vnQRx di
    if h > 0 then
        let n = vnUsedLen - vnHdr
        if n < 14 then
            vnRxDrops <- vnRxDrops + 1
            bufRelease h
        else
            ndSetLen h n
            ndSetFlags h 0
            if ndDrvDeliver vnRxRing h = 1 then vnRxCount <- vnRxCount + 1
            else vnRxDrops <- vnRxDrops + 1

let vnRxPoll () =
    let mutable n = 0
    let mutable di = vnPollUsed vnQRx
    while di >= 0 do
        vnRxOne di
        n <- n + 1
        di <- vnPollUsed vnQRx
    if n > 0 then vnRxFill () |> ignore
    n

let vnTxReclaim () =
    let mutable di = vnPollUsed vnQTx
    while di >= 0 do
        let h = vnMapGet vnTxMap di
        vnMapSet vnTxMap di 0
        vqFreeDescQ vnQTx di
        if h > 0 then bufRelease h
        di <- vnPollUsed vnQTx

// Put one netdev TX buf on the TX queue.  1 = queued, 0 = queue full.
let vnTxOne (h: int) =
    let di = vqAllocDescQ vnQTx
    if di < 0 then 0
    else
        // no offload negotiated: finish checksums in software, drop the rest
        ndSwCsum h
        let hdr = kAdd (vnK (ndFrame h)) (0 - vnHdr)
        let mutable i = 0
        while i < vnHdr do
            kWr8 hdr i 0
            i <- i + 1
        vnMapSet vnTxMap di h
        vqSetDesc vnQTx di (kRaw hdr) (ndLen h + vnHdr) 0
        vqPushAvail vnQTx di
        vnTxCount <- vnTxCount + 1
        1

let vnTxPump () =
    vnTxReclaim ()
    let mutable sent = 0
    let mutable go = 1
    if vnTxPending <> 0 then
        if vnTxOne vnTxPending = 1 then
            vnTxPending <- 0
            sent <- sent + 1
        else go <- 0
    while go = 1 do
        let h = ringTryRead vnTxRing
        if h <= 0 then go <- 0
        elif vnTxOne h = 1 then sent <- sent + 1
        else
            vnTxPending <- h
            go <- 0
    if sent > 0 then vnKick 1

// ---------------------------------------------------------------- device init
let vnInitDevice () =
    let bar = vnBar
    pciEnableBusMaster vnBus vnDevN vnFn
    portOut8 (bar + 0x12) 0             // reset
    portOut8 (bar + 0x12) 1             // ACKNOWLEDGE
    portOut8 (bar + 0x12) 3             // + DRIVER
    let offered = portIn32 (bar + 0x00)
    vnFeat <- offered &&& (vnFeatMac ||| vnFeatStatus)
    portOut32 (bar + 0x04) vnFeat
    vnMsix <- pciFindCap vnBus vnDevN vnFn 0x11
    if vnMsix <> 0 then
        msixEnable vnBus vnDevN vnFn vnMsix
        msixSetEntry msixLastTableBase 0 vnVec
        vnCfg <- 0x18
        portOut16 (bar + 0x14) 0xFFFF   // no config-change vector: link is polled
    vnRxQ <- vqInitQueue vnQRx bar 0
    if vnMsix <> 0 then portOut16 (bar + 0x16) 0
    vnTxQ <- vqInitQueue vnQTx bar 1
    if vnMsix <> 0 then
        portOut16 (bar + 0x16) 0        // both queues on MSI-X entry 0
        msixUnmask vnBus vnDevN vnFn vnMsix
    portOut8 (bar + 0x12) 7             // + DRIVER_OK
    if vnRxQ > 0 && vnTxQ > 0 then 1 else 0

let vnCheckLink () =
    let up = vnLinkNow ()
    if up <> vnLink then
        vnLink <- up
        vnTag ()
        if up = 1 then putS "link up\n" else putS "link down\n"
        ndDrvLink vnEvtRing up (if up = 1 then 10000 else 0) |> ignore

let vnSendStats () =
    ndDrvStats vnEvtRing vnRxCount vnTxCount vnRxDrops vnTxDrops vnIrqs vnLost |> ignore

let vnControl (c: int) =
    let op = (c >>> 24) &&& 0xFF
    if op = ndCtlStats then vnSendStats ()
    // promisc / multicast / MTU: the legacy device without CTRL_VQ receives everything

let vnService () =
    vnRxPoll () |> ignore
    vnTxPump ()
    vnCheckLink ()

// Completed work nobody has looked at (used entries on either queue).
let vnWorkPending () =
    if vnUsedPending vnQRx = 1 || vnUsedPending vnQTx = 1 then 1 else 0

let vnWatchdog () =
    let p = vnWorkPending ()
    if p = 1 && vnWdPend = 1 && vnIrqs = vnWdIrq then
        vnLost <- vnLost + 1
        vnTag ()
        putS "warn: lost interrupt (work pending 100 ms, no irq) lost="
        putd vnLost
        nl ()
        vnService ()
    vnWdPend <- vnWorkPending ()
    vnWdIrq <- vnIrqs

let vnSetup () =
    vnTxRing <- ringCreate 256
    vnRxRing <- ringCreate 256
    vnCtlRing <- ringCreate 16
    vnEvtRing <- ringCreate 16
    vnRxMap <- pageAllocContiguousK 1
    vnTxMap <- pageAllocContiguousK 1
    let page = pageAllocContiguousK 1
    if vnTxRing = 0 || vnRxRing = 0 || vnCtlRing = 0 || vnEvtRing = 0 || vnRxMap = kptrNull || vnTxMap = kptrNull || page = kptrNull then 0
    else
        kZero vnRxMap 4096
        kZero vnTxMap 4096
        kZero page 4096
        vnFlag <- page
        vnStub <- kAdd page 2048
        vnWriteStub vnStub vnFlag
        idtSetEntry vnVec (kRaw vnStub)
        vnInitDevice ()

// Wrap functions must be PURE (tag the value only): syncBlock re-runs the
// event's Wraps while holding schedLock, so a Wrap that wakes a proc (any
// ringTryWriteWake) deadlocks the CPU on schedLock.  Handlers run after sync.
// sync returns a 32-bit int: the Wrap returns the kind and stashes the value
// (a buf handle or ctl word) in vnEvVal.
let vnEvVal : int[] = Array.zeroCreate 4
let vnEv (kind: int) (v: int) =
    vnEvVal.[kind] <- v
    kind
let vnEvent () =
    Choose(Wrap(WaitFlag (kRaw vnFlag), fun _ -> vnEv 1 0),
           Choose(Wrap(Recv vnTxRing, fun h -> vnEv 2 h),
                  Wrap(Recv vnCtlRing, fun c -> vnEv 3 c)))

let vnDispatch (r: int) =
    let kind = r &&& 3
    let v = vnEvVal.[kind]
    if kind = 1 then
        vnIrqs <- vnIrqs + 1
        vnIrqPend <- 1
    if kind = 2 then
        if vnTxPending = 0 then vnTxPending <- v
        else
            vnTxDrops <- vnTxDrops + 1
            bufRelease v
    if kind = 3 then vnControl v

let vnLoop () =
    let evt = vnEvent ()
    let us = if tscPerUs > 0 then tscPerUs else 1000
    let polled = if vnMsix = 0 then 1 else 0
    let period = int64 (if polled = 1 then 2000 * us else 100000 * us)
    let mutable nextTick = int64 (cpuRdtsc ()) + period
    let mutable running = 1
    while running = 1 do
        let left = nextTick - int64 (cpuRdtsc ())
        let r = if left > 0L then syncUntil evt nextTick else NOT_READY
        if r > 0 then vnDispatch r
        let tick = if int64 (cpuRdtsc ()) >= nextTick then 1 else 0
        if tick = 1 then nextTick <- int64 (cpuRdtsc ()) + period
        if polled = 1 then
            if tick = 1 || r <> NOT_READY then vnService ()
        elif vnIrqPend = 1 then
            vnIrqPend <- 0
            vnService ()
        else
            // TX/control wake: push TX only; RX is the interrupt's job
            if r <> NOT_READY then vnTxPump ()
            if tick = 1 then
                vnCheckLink ()
                vnWatchdog ()

let vnProc () =
    if vnFind () = 0 then
        putS "[VNET] no virtio-net device\n"
    elif vnSetup () = 0 then
        putS "[VNET] init failed\n"
    else
        let bdf = (vnBus <<< 8) ||| (vnDevN <<< 3) ||| vnFn
        vnTag ()
        putS "virtio-net "
        putx8 vnBus; putc 58; putx8 vnDevN; putc 46; putd vnFn
        putS " rxq="
        putd vnRxQ
        putS " txq="
        putd vnTxQ
        putS (if vnMsix <> 0 then " irq msix" else " irq poll")
        putS (if vnFeat &&& vnFeatStatus <> 0 then " status" else "")
        nl ()
        vnRxFill () |> ignore
        if ndDrvRegister ndKindVirtio 0 1500 bdf (vnMacLo ()) (vnMacHi ()) vnTxRing vnRxRing vnCtlRing vnEvtRing = 1 then
            vnCheckLink ()
            vnLoop ()
        else putS "[VNET] netdev register failed\n"

// kernel.fs hook: the virtio-net driver proc (probes on its own)
let vnetBoot () =
    let p = spawnWith 0 0 50 (fun () -> vnProc ())
    putS "[VNET] driver pid="
    putd p
    nl ()
