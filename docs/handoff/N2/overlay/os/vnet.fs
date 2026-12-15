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
let mutable vnFlag = 0
let mutable vnStub = 0
let mutable vnRxMap = 0       // desc index -> buf handle (raw page, 8 bytes each)
let mutable vnTxMap = 0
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
// MSI-X stub: set the flag, wake a SLEEPING waiter (CAS 3 -> 1), EOI, iretq.
let vnWriteStub (stub: int) (flagAddr: int) =
    let eoiAddr = (0xFEE <<< 20) + 0xB0
    let code = [| 0x50; 0x51; 0x52;
                  0xB9; flagAddr &&& 0xFF; (flagAddr >>> 8) &&& 0xFF; (flagAddr >>> 16) &&& 0xFF; (flagAddr >>> 24) &&& 0xFF;
                  0xC7; 0x01; 0x01; 0x00; 0x00; 0x00;
                  0x8B; 0x41; 0x04;
                  0x85; 0xC0;
                  0x74; 0x11;
                  0x48; 0x89; 0xC2;
                  0xB8; 0x03; 0x00; 0x00; 0x00;
                  0xB9; 0x01; 0x00; 0x00; 0x00;
                  0xF0; 0x0F; 0xB1; 0x0A;
                  0xB9; eoiAddr &&& 0xFF; (eoiAddr >>> 8) &&& 0xFF; (eoiAddr >>> 16) &&& 0xFF; (eoiAddr >>> 24) &&& 0xFF;
                  0x31; 0xC0;
                  0x89; 0x01;
                  0x5A; 0x59; 0x58;
                  0x48; 0xCF |]
    let mutable i = 0
    while i < Array.length code do
        ptrWrite8 (stub + i) code.[i]
        i <- i + 1

// ---------------------------------------------------------------- queues
// Used-ring poll for one queue (local length, no shared global).
let vnPollUsed (qi: int) =
    let usedBase = vqCtxGet qi vqfUsedBase
    let lastUsed = vqCtxGet qi vqfLastUsed
    cpuMfence ()
    let usedIdx = ptrRead16 (usedBase + 2) &&& 0xFFFF
    if usedIdx = (lastUsed &&& 0xFFFF) then -1
    else
        let size = vqCtxGet qi vqfSize
        let off = 4 + (lastUsed &&& (size - 1)) * 8
        let di = ptrRead32 (usedBase + off) &&& 0xFFFF
        vnUsedLen <- ptrRead32 (usedBase + off + 4)
        vqCtxSet qi vqfLastUsed (lastUsed + 1)
        di

let vnUsedPending (qi: int) =
    let usedBase = vqCtxGet qi vqfUsedBase
    let lastUsed = vqCtxGet qi vqfLastUsed
    if (ptrRead16 (usedBase + 2) &&& 0xFFFF) <> (lastUsed &&& 0xFFFF) then 1 else 0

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
            ptrWrite64 (vnRxMap + di * 8) h
            vqSetDesc vnQRx di (ndFrame h - vnHdr) vnRxLen 2
            vqPushAvail vnQRx di
            1

let vnRxFill () =
    let mutable n = 0
    while vnRxPost () = 1 do n <- n + 1
    if n > 0 then vnKick 0
    n

let vnRxOne (di: int) =
    let h = ptrRead64 (vnRxMap + di * 8)
    ptrWrite64 (vnRxMap + di * 8) 0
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
        let h = ptrRead64 (vnTxMap + di * 8)
        ptrWrite64 (vnTxMap + di * 8) 0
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
        let hdr = ndFrame h - vnHdr
        let mutable i = 0
        while i < vnHdr do
            ptrWrite8 (hdr + i) 0
            i <- i + 1
        ptrWrite64 (vnTxMap + di * 8) h
        vqSetDesc vnQTx di hdr (ndLen h + vnHdr) 0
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
    vnRxMap <- pageAllocContiguous 1
    vnTxMap <- pageAllocContiguous 1
    let page = pageAllocContiguous 1
    if vnTxRing = 0 || vnRxRing = 0 || vnCtlRing = 0 || vnEvtRing = 0 || vnRxMap = 0 || vnTxMap = 0 || page = 0 then 0
    else
        memzero vnRxMap 4096
        memzero vnTxMap 4096
        memzero page 4096
        vnFlag <- page
        vnStub <- page + 2048
        vnWriteStub vnStub vnFlag
        idtSetEntry vnVec vnStub
        vnInitDevice ()

let vnEvent () =
    Choose(Wrap(WaitFlag vnFlag, fun _ -> vnIrqs <- vnIrqs + 1; vnIrqPend <- 1; 2),
           Choose(Wrap(Recv vnTxRing, fun h ->
                        if vnTxPending = 0 then vnTxPending <- h
                        else
                            vnTxDrops <- vnTxDrops + 1
                            bufRelease h
                        1),
                  Wrap(Recv vnCtlRing, fun c -> vnControl c; 1)))

let vnLoop () =
    let evt = vnEvent ()
    let us = if tscPerUs > 0 then tscPerUs else 1000
    let polled = if vnMsix = 0 then 1 else 0
    let period = if polled = 1 then 2000 * us else 100000 * us
    let mutable nextTick = cpuRdtsc () + period
    let mutable running = 1
    while running = 1 do
        let left = nextTick - cpuRdtsc ()
        let r = if left > 0 then sync evt left else NOT_READY
        let tick = if cpuRdtsc () >= nextTick then 1 else 0
        if tick = 1 then nextTick <- cpuRdtsc () + period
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
