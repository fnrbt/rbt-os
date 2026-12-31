[<AutoOpen>]
module Vnet

module W = VnetWire

let private vnCall actor op payload =
    if W.body payload <> payload then 0L
    else
        let struct (entry, record, context) = rtActorToken actor
        let reply = rtActorInvoke entry record context (W.message op payload)
        if W.operation reply = op then W.body reply else 0L

// Virtio-net owns queue slots 1 and 2.
let vnQRx = 1
let vnQTx = 2
let vnFrameMax = 1518<bytes>

type VnetTransport =
    | VnLegacy of IoPort
    | VnModern of MmioBase * MmioBase * MmioBase * int // common, device, notify, multiplier

type VnetState =
    { bdf: Bdf
      transport: VnetTransport
      hdr: int<bytes>
      mutable rxNotify: MmioBase
      mutable txNotify: MmioBase
      mutable feat: int
      mutable msix: int
      mutable cfg: int<regoff>
      mutable irq: IrqWait
      mutable rxMap: KPtr
      mutable txMap: KPtr
      mutable rxQ: int
      mutable txQ: int
      txRing: int
      rxRing: int
      ctlRing: int
      evtRing: int
      mutable link: int
      mutable rxCount: int
      mutable txCount: int
      mutable rxDrops: int
      mutable txDrops: int
      mutable irqs: int
      mutable route: int
      mutable isr: MmioBase
      mutable linkWait: Event option
      mutable rxWait: Event option
      mutable txPending: int }

let vnTag () = putS "[VNET] "
let vnMapGet (map: KPtr) (i: int) = kRd32 map (i * 4<bytes>)
let vnMapSet (map: KPtr) (i: int) (h: int) = kWr32 map (i * 4<bytes>) h
let vnMacB (s: VnetState) (i: int) =
    let off = i * 1<regoff>
    match s.transport with
    | VnLegacy bar -> ioRd8 bar (s.cfg + off) &&& 0xFF
    | VnModern (_, device, _, _) -> regRd8 device off &&& 0xFF
let vnMacLo (s: VnetState) = vnMacB s 0 ||| (vnMacB s 1 <<< 8) ||| (vnMacB s 2 <<< 16) ||| (vnMacB s 3 <<< 24)
let vnMacHi (s: VnetState) = vnMacB s 4 ||| (vnMacB s 5 <<< 8)
let vnLinkNow (s: VnetState) =
    if s.feat &&& W.status = 0 then 1
    else
        match s.transport with
        | VnLegacy bar -> ioRd16 bar (s.cfg + 6<regoff>) &&& 1
        | VnModern (_, device, _, _) -> regRd16 device 6<regoff> &&& 1

let vnKick (s: VnetState) (q: int) =
    match s.transport with
    | VnLegacy bar -> ioWr16 bar 0x10<regoff> q
    | VnModern _ -> regWr16 (if q = 0 then s.rxNotify else s.txNotify) 0<regoff> q

let vnRxPost (s: VnetState) =
    let di = vqAllocDescQ vnQRx
    if di < 0 then 0
    else
        let epoch = bufGeneration ()
        let h = ndBufAlloc ()
        if h <= 0 then
            s.rxWait <- Some (BuffersChanged epoch)
            vqFreeDescQ vnQRx di
            0
        else
            vnMapSet s.rxMap di h
            let hdr = kAdd (ndFrameK h) (-s.hdr)
            vqSetDescD vnQRx di (dmaOfKva hdr) (s.hdr + vnFrameMax) 2
            vqPushAvail vnQRx di
            1

let vnRxFill (s: VnetState) =
    let mutable n = 0
    s.rxWait <- None
    while n < s.rxQ && vnRxPost s = 1 do n <- n + 1
    if n > 0 then vnKick s 0
    n

let vnRxOne (s: VnetState) (di: int) =
    if di < 0 || di >= s.rxQ || not (vqDescInFlight vnQRx di) then
        s.rxDrops <- s.rxDrops + 1
    else
        let h = vnMapGet s.rxMap di
        if h <= 0 then
            s.rxDrops <- s.rxDrops + 1
        else
            vnMapSet s.rxMap di 0
            vqFreeDescQ vnQRx di
            let n = vqUsedLenQ vnQRx - int s.hdr
            if n < 14 || n > int vnFrameMax then
                s.rxDrops <- s.rxDrops + 1
                bufRelease h
            else
                ndSetLen h n
                ndSetFlags h 0
                if ndDrvDeliver s.rxRing h = 1 then s.rxCount <- s.rxCount + 1
                else s.rxDrops <- s.rxDrops + 1

let vnRxPoll (s: VnetState) =
    let mutable n = 0
    let mutable more = true
    while n < 128 && more do
        let di = vqPollUsed vnQRx
        if di < 0 then more <- false
        else
            vnRxOne s di
            n <- n + 1
    if n > 0 || s.rxWait.IsSome then vnRxFill s |> ignore

let vnTxReclaim (s: VnetState) =
    let mutable n = 0
    let mutable more = true
    while n < 128 && more do
        let di = vqPollUsed vnQTx
        if di < 0 then more <- false
        elif di >= s.txQ || not (vqDescInFlight vnQTx di) then
            s.txDrops <- s.txDrops + 1
        else
            let h = vnMapGet s.txMap di
            if h > 0 then
                vnMapSet s.txMap di 0
                vqFreeDescQ vnQTx di
                bufRelease h
            else
                s.txDrops <- s.txDrops + 1
            n <- n + 1

let vnTxOne (s: VnetState) (h: int) =
    let frameLen = ndLen h
    if frameLen < 14 || frameLen > int vnFrameMax then
        s.txDrops <- s.txDrops + 1
        bufRelease h
        1
    else
        let di = vqAllocDescQ vnQTx
        if di < 0 then 0
        else
            ndSwCsum h
            let hdr = kAdd (ndFrameK h) (-s.hdr)
            kZero hdr s.hdr
            vnMapSet s.txMap di h
            vqSetDescD vnQTx di (dmaOfKva hdr) (frameLen * 1<bytes> + s.hdr) 0
            vqPushAvail vnQTx di
            s.txCount <- s.txCount + 1
            1

let vnTxPump (s: VnetState) =
    vnTxReclaim s
    let mutable sent = 0
    let mutable go = 1
    if s.txPending <> 0 then
        if vnTxOne s s.txPending = 1 then
            s.txPending <- 0
            sent <- sent + 1
        else go <- 0
    let mutable budget = 128
    while go = 1 && budget > 0 do
        budget <- budget - 1
        let h = ringTryRead s.txRing
        if h <= 0 then go <- 0
        elif bufTake h <> 1 then s.txDrops <- s.txDrops + 1
        elif vnTxOne s h = 1 then sent <- sent + 1
        else
            s.txPending <- h
            go <- 0
    if sent > 0 then vnKick s 1

let private vnStatus (s: VnetState) =
    match s.transport with
    | VnLegacy bar -> ioRd8 bar 0x12<regoff>
    | VnModern (common, _, _, _) -> regRd8 common 20<regoff>

let private vnReset (s: VnetState) =
    if s.msix = 1 then msixMaskEntry s.bdf 0 true
    match s.transport with
    | VnLegacy bar -> ioWr8 bar 0x12<regoff> 0
    | VnModern (common, _, _, _) -> regWr8 common 20<regoff> 0
    let deadline = deadlineInMs 100L<ms>
    while vnStatus s <> 0 && not (deadlinePassed deadline) do
        delayUs 100
    vnStatus s = 0

let private vnFreeQueue qi size map =
    if size > 0 then
        let mem = vqGetK qi vqfDescBase
        let pages = int (vqPages size (vqUsedOff size))
        for i in 0 .. pages - 1 do pageFreeK (kAdd mem (i * pageBytes))
        kZero (vqCtxK qi) vqCtxStride
        if not (kIsNull map) then
            let pages = int (bytesToPagesCeil (int64 (size * 4) * 1L<bytes>))
            for i in 0 .. pages - 1 do pageFreeK (kAdd map (i * pageBytes))

let private vnStop actor (s: VnetState) registered =
    if s.route >= 0 then
        pciIntxDisable s.bdf
        ioapicUnbindIntx s.route s.irq
        s.route <- -1
    let reset = vnReset s
    let timeout = if registered then vnCall actor W.stopping (W.flag reset) else 0L
    if not reset then
        // DMA may still be active. Do not retire the proc or release its buffers.
        putS "[VNET] reset failed; DMA retained\n"
        sync Never 0 |> ignore
    if not registered && s.irq <> 0<irqwait> then irqWaitFree s.irq true |> ignore
    vnFreeQueue vnQRx s.rxQ s.rxMap
    vnFreeQueue vnQTx s.txQ s.txMap
    // A faulted actor cannot authorize a restart, but the host must still
    // withdraw any published endpoints before releasing the worker.
    let valid = timeout > 0L && timeout <= 3000L
    let deadline = if valid then int timeout else 3000
    let ack =
        not registered ||
        (ndDrvUnregister s.evtRing = 1 && ndDrvAwaitUnregAck s.ctlRing s.txRing deadline = 1)
    let restart = registered && valid && vnCall actor W.unregistered (W.flag ack) = W.restart
    if ack then
        ndDrvFreeRings s.txRing s.rxRing s.ctlRing s.evtRing
        restart
    else
        // The stack has not released its endpoints; do not free them or restart.
        putS "[VNET] unregister failed\n"
        false

let private vnNegotiate (s: VnetState) plan =
    let wanted = int plan
    match s.transport with
    | VnLegacy bar ->
        ioWr8 bar 0x12<regoff> 1
        ioWr8 bar 0x12<regoff> 3
        s.feat <- ioRd32 bar 0<regoff> &&& wanted
        ioWr32 bar 4<regoff> s.feat
        true
    | VnModern (common, _, _, _) ->
        let struct (ok, features) = virtioModernNegotiateM common wanted (W.highOf plan)
        s.feat <- features
        ok

let private vnInitQueue (s: VnetState) qi q =
    match s.transport with
    | VnLegacy bar -> vqInitQueue qi (int bar) q
    | VnModern (common, _, notify, mul) ->
        let size = vqInitQueueModernVectorM qi common q (if s.msix = 1 then 0 else -1)
        if size > 0 then
            let doorbell = vqSelectedNotifyM common notify mul
            if q = 0 then s.rxNotify <- doorbell else s.txNotify <- doorbell
        size

// Use one counted vector for both queues AND config changes. Check all
// three assignments before activating queues so refusal can fall back to
// INTx without abandoning DMA memory or changing the legacy layout live.
let private vnMsix (s: VnetState) =
    if not (msixOn s.bdf) then false
    else
        msixSetVector s.bdf 0 (irqWaitVector s.irq) bspLapicId
        let mutable ok = true
        match s.transport with
        | VnLegacy bar ->
            ioWr16 bar 0x14<regoff> 0
            ok <- ioRd16 bar 0x14<regoff> = 0
            for q in 0 .. 1 do
                ioWr16 bar 0x0E<regoff> q
                ioWr16 bar 0x16<regoff> 0
                ok <- ok && ioRd16 bar 0x16<regoff> = 0
            if ok then s.cfg <- 0x18<regoff>
        | VnModern (common, _, _, _) ->
            regWr16 common 16<regoff> 0
            ok <- regRd16 common 16<regoff> = 0
            for q in 0 .. 1 do
                regWr16 common 22<regoff> q
                regWr16 common 26<regoff> 0
                ok <- ok && regRd16 common 26<regoff> = 0
        if not ok then
            msixMaskEntry s.bdf 0 true
            let ctrl = pciCapFind s.bdf 0x11 + 2<regoff>
            pciWr16 s.bdf ctrl (pciRd16 s.bdf ctrl &&& ~~~0x8000)
        ok

let private vnRoute actor (s: VnetState) acpi route =
    if s.irq = 0<irqwait> then s.irq <- irqWaitAlloc ()
    irqConsume s.irq |> ignore
    let msix = vnMsix s
    if msix then s.msix <- 1
    let action = vnCall actor W.msixResult (W.flag msix)
    if msix then action = W.setupQueues
    elif action <> W.tryIntx then false
    else
        let b = s.bdf
        let r = if route >= 0 then route else pciIntxRoute acpi b
        let readable =
            match s.transport with
            | VnLegacy _ -> true
            | VnModern _ ->
                s.isr <- virtioPciFindCfgM (bdfBus b) (bdfDev b) (bdfFn b) 3
                s.isr <> mmioOf 0L
        if readable && ioapicBindIntx r s.irq then
            s.route <- r
            pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~0x400)
        else putS "[VNET] no usable interrupt route\n"
        let action = vnCall actor W.intxResult (W.flag (s.route >= 0))
        s.route >= 0 && action = W.setupQueues

let private vnInitDevice actor plan (s: VnetState) acpi route =
    let legacy = match s.transport with VnLegacy _ -> true | VnModern _ -> false
    pciIntxDisable s.bdf
    pciEnable s.bdf true legacy true
    let ok = vnReset s && vnNegotiate s plan
    let action = vnCall actor W.negotiated (W.features s.feat ok)
    if not ok || action <> W.tryMsix || not (vnRoute actor s acpi route) then 0
    else
        s.rxQ <- vnInitQueue s vnQRx 0
        s.txQ <- vnInitQueue s vnQTx 1
        let ready = vnCall actor W.queues (W.queueSizes s.rxQ s.txQ)
        if s.rxQ <= 0 || s.txQ <= 0 || ready <> (if legacy then 7L else 15L) then 0
        else
            let rxPages = bytesToPagesCeil (int64 (s.rxQ * 4) * 1L<bytes>)
            let txPages = bytesToPagesCeil (int64 (s.txQ * 4) * 1L<bytes>)
            s.rxMap <- pageAllocContiguousK (int rxPages)
            s.txMap <- pageAllocContiguousK (int txPages)
            if s.rxMap = kptrNull || s.txMap = kptrNull then 0
            else
                kZeroL s.rxMap (pagesToBytes rxPages)
                kZeroL s.txMap (pagesToBytes txPages)
                match s.transport with
                | VnLegacy bar -> ioWr8 bar 0x12<regoff> (int ready)
                | VnModern (common, _, _, _) -> regWr8 common 20<regoff> (int ready)
                let mtu = vnCall actor W.driverStatus (int64 (vnStatus s))
                if mtu >= 68L && mtu <= int64 vnFrameMax - 18L then int mtu else 0

let vnCheckLink (s: VnetState) =
    let up = vnLinkNow s
    s.linkWait <- if up <> s.link then ndLinkWait s.evtRing up (if up = 1 then 10000 else 0) else None
    if up <> s.link && s.linkWait.IsNone then
        s.link <- up
        vnTag ()
        if up = 1 then putS "link up\n" else putS "link down\n"

let vnControl (s: VnetState) (c: int) =
    let op = (c >>> 24) &&& 0xFF
    if op = ndCtlStats then
        ndDrvStats s.evtRing s.rxCount s.txCount s.rxDrops s.txDrops s.irqs 0 |> ignore

let private vnLoop (s: VnetState) (fault: RecvEndpoint) =
    let service = Choose(Wrap(WaitIrq s.irq, fun _ -> 2), RingReadable s.ctlRing)
    let stalled =
        if int64 fault = 0L then service
        else Choose(Wrap(endpointRecvEvent fault, fun _ -> 4), service)
    let work = Choose(stalled, RingReadable s.txRing)
    let rx = vqGetK vnQRx vqfAvailBase
    let tx = vqGetK vnQTx vqfAvailBase
    let mutable wake = 0
    while wake <> 4 do
        // No EVENT_IDX negotiated: bit zero suppresses used notifications.
        // A config interrupt can still arrive while the queues are masked.
        kWr16 rx 0<bytes> 1
        kWr16 tx 0<bytes> 1
        let irq = wake = 2 || irqConsume s.irq
        if irq then
            s.irqs <- s.irqs + 1
            if s.route >= 0 then
                match s.transport with
                | VnLegacy bar -> ioRd8 bar 0x13<regoff> |> ignore
                | VnModern _ -> regRd8 s.isr 0<regoff> |> ignore
                ioapicRearmIntx s.route s.irq
        if irq || s.linkWait.IsSome then vnCheckLink s
        let c = ringTryRead s.ctlRing
        if c > 0 then vnControl s c
        vnRxPoll s
        vnTxPump s
        kWr16 rx 0<bytes> 0
        kWr16 tx 0<bytes> 0
        dmaRmb ()
        if vqUsedPending vnQRx = 1 || vqUsedPending vnQTx = 1 then
            yieldProc ()
            wake <- trySync stalled
        else
            let wait = if s.txPending = 0 then work else stalled
            let refill = match s.rxWait with Some e -> Choose(e, wait) | None -> wait
            let evt = match s.linkWait with Some e -> Choose(e, refill) | None -> refill
            wake <- sync evt 0

let private vnRun actor plan ((bdf, transport), port, acpi, route, fault: RecvEndpoint, report: SendEndpoint, irq: IrqWait) =
    let hdr = W.headerOf plan * 1<bytes>
    let s =
        { bdf = bdf; transport = transport; hdr = hdr; feat = 0; msix = 0; cfg = 0x14<regoff>
          rxNotify = mmioOf 0L; txNotify = mmioOf 0L
          irq = irq; rxMap = kptrNull; txMap = kptrNull; rxQ = 0; txQ = 0
          txRing = ringCreate 256; rxRing = ringCreate 256
          ctlRing = ringCreate 16; evtRing = ringCreate 16; link = -1
          rxCount = 0; txCount = 0; rxDrops = 0; txDrops = 0; irqs = 0
          route = -1; isr = mmioOf 0L; linkWait = None; rxWait = None; txPending = 0 }
    let rings = s.txRing <> 0 && s.rxRing <> 0 && s.ctlRing <> 0 && s.evtRing <> 0
    let mtu = if rings then vnInitDevice actor plan s acpi route else 0
    if not rings then
        ndDrvFreeRings s.txRing s.rxRing s.ctlRing s.evtRing
        putS "[VNET] ring allocation failed\n"
    elif mtu = 0 then
        vnStop actor s false |> ignore
        putS "[VNET] init failed\n"
    else
        vnTag ()
        putS "virtio-net "
        putx8 (bdfBus bdf); putc 58; putx8 (bdfDev bdf); putc 46; putd (bdfFn bdf)
        putS " rxq="; putd s.rxQ; putS " txq="; putd s.txQ
        putS (if s.msix = 1 then " irq msix" else " irq intx")
        putS (if s.feat &&& W.status <> 0 then " status" else "")
        match transport with
        | VnLegacy _ -> putS " legacy"
        | VnModern _ -> putS " modern"
        nl ()
        vnRxFill s |> ignore
        let registered = ndDrvRegister port ndKindVirtio 0 mtu (int bdf) (vnMacLo s) (vnMacHi s) s.txRing s.rxRing s.ctlRing s.evtRing = 1
        let action = vnCall actor W.registered (W.flag registered)
        if registered && action = W.serve then
            vnCheckLink s
            if int64 fault = 0L && int64 report <> 0L then endpointTrySend report 1 |> ignore
            vnLoop s fault
            putS "[VNET] injected worker failure\n"
            // Report identities only: the worker keeps every posted DMA
            // buffer pinned until reset and process retirement.
            endpointTrySend report s.rxQ |> ignore
            for di in 0 .. s.rxQ - 1 do
                endpointTrySend report (vnMapGet s.rxMap di) |> ignore
            if vnStop actor s true then
                endpointTrySend4 report s.txRing s.rxRing s.ctlRing s.evtRing |> ignore
                endpointTrySend report (int s.irq) |> ignore
        else
            vnStop actor s registered |> ignore
            putS "[VNET] netdev register failed\n"

let private vnProc (((_, transport), _, _, _, _, _, _) as args) =
    bufCapStrict ()
    match rtActorOpen 11 with
    | None -> putS "[VNET] actor unavailable\n"
    | Some actor ->
        let modern = match transport with VnModern _ -> true | VnLegacy _ -> false
        let plan = vnCall actor W.configure (W.flag modern)
        // The packet path only supports these two header layouts and no
        // offloads. Never accept a plan that changes descriptor semantics.
        let layout = if modern then W.plan 12 0 1 else W.plan 10 0 0
        if plan &&& ~~~(int64 (W.mac ||| W.status)) = layout then vnRun actor plan args
        else putS "[VNET] invalid configuration\n"
        rtActorClose actor

let private vnSpawn device port acpi route fault report irq =
    spawnWithEndpointWiring "vnet" 0 (heapSize 1048576L<bytes>) 0L<bytes> (fun child ->
        let moved = ndMovePort port child false
        let f = if int64 fault = 0L then fault else endpointMoveRecv fault child false
        let r = if int64 report = 0L then report else endpointMoveSend report child false
        if not (ndPortValid moved) || (int64 fault <> 0L && int64 f = 0L) ||
           (int64 report <> 0L && int64 r = 0L) then None
        else
            match acpiBindClient acpi child with
            | Some client -> Some (device, moved, client, route, f, r, irq)
            | None -> None) vnProc

// The restart test has one request to retire and one completion reply.
// The supervisor owns the replacement network port, not the test client.
type VnetRestartClient = private { fault: SendEndpoint; ready: RecvEndpoint }

let vnMoveRestart (client: VnetRestartClient) child =
    let fault = endpointMoveSend client.fault child false
    let ready = endpointMoveRecv client.ready child false
    if int64 fault = 0L || int64 ready = 0L then None else Some { fault = fault; ready = ready }

let vnInjectFault (client: VnetRestartClient) = endpointTrySend client.fault 1 = 1
let vnAwaitRestart (client: VnetRestartClient) =
    syncUntil (endpointRecvEvent client.ready) (deadlineInMs 8000L<ms>) = 1

let private vnRetired report count =
    let mutable reaped = 0
    for i in 1 .. count do
        let h = endpointTryRecv report
        if h > 0 && bufValid h = 0 then reaped <- reaped + 1
    let struct (tx, rx, ctl, evt) = endpointTryRecv4 report
    let irq = endpointTryRecv report
    if irq < 0 || reaped <> count ||
       tx <= 0 || rx <= 0 || ctl <= 0 || evt <= 0 ||
       ringCapacity tx <> 0 || ringCapacity rx <> 0 || ringCapacity ctl <> 0 || ringCapacity evt <> 0 ||
       vqGetI vnQRx vqfSize <> 0 || vqGetI vnQTx vqfSize <> 0 then -1
    else
        putS "[VNET] retired rx="; putd reaped; putS " rings=4 queues=2\n"
        irq

let private vnSupervise (device, port, replacement, acpi, fault, ready) =
    // Power-of-two ring for up to bufMax-1 posted handles plus the depth,
    // four ring identities and IRQ. No shared pointers or buffer grants.
    let struct (reportCtl, toSupervisor, report) = endpointCreate (2 * bufMax)
    // The supervisor keeps the non-transferable ACPI capability. Both
    // workers receive only the resolved PCI route, never a shared client.
    let bdf, _ = device
    let route = pciIntxRoute acpi bdf
    let p = vnSpawn device port None route fault toSupervisor 0<irqwait>
    if int64 p = 0L then kernelPanic "vnet initial worker"
    let serial = int (int64 p >>> 32)
    let ev = endpointRecvEvent report
    let count = syncUntil ev (deadlineInMs 60000L<ms>)
    if count <= 0 || count >= bufMax then putS "[VNET] restart FAIL: invalid RX inventory\n"
    else
        // The report starts before reset and the 3 s unregister handshake.
        let deadline = deadlineInMs 4000L<ms>
        let retired = Proc.waitRetired p deadline
        procReapDead ()
        let irq = if retired then vnRetired report count else -1
        if irq < 0 then
            putS "[VNET] restart FAIL: worker or resources not retired\n"
        else
            let struct (nextCtl, toSupervisor, nextReport) = endpointCreate 4
            let next = vnSpawn device replacement None route 0L<recvendpoint> toSupervisor (irq * 1<irqwait>)
            if int64 next <> 0L && int (int64 next >>> 32) <> serial &&
               syncUntil (endpointRecvEvent nextReport) (deadlineInMs 3000L<ms>) = 1 then
                putS "[VNET] restart OK: old worker buffer reaped, fresh serial\n"
                endpointTrySend ready 1 |> ignore
            else putS "[VNET] restart FAIL: replacement not registered\n"
            endpointRevoke nextCtl |> ignore
    endpointRevoke reportCtl |> ignore

let private vnFind () =
    // Keep the existing port path for transitional devices.
    let legacy = pciFindId 0x1AF4 0x1000 0
    if legacy >= 0 && barIsIo (pciBarOf (pciEntBdf legacy) 0) then
        let bdf = pciEntBdf legacy
        Some (bdf, VnLegacy (barPort (pciBarOf bdf 0)))
    else
        let ent = pciFindId 0x1AF4 0x1041 0
        if ent < 0 then None
        else
            let bdf = pciEntBdf ent
            let bus = bdfBus bdf
            let dev = bdfDev bdf
            let fn = bdfFn bdf
            let common = virtioPciFindCfgM bus dev fn 1
            let notify = virtioPciFindCfgM bus dev fn 2
            let device = virtioPciFindCfgM bus dev fn 4
            if common = mmioOf 0L || notify = mmioOf 0L || device = mmioOf 0L then None
            else Some (bdf, VnModern (common, device, notify, virtioNotifyMul bus dev fn))

// Generic Net.protocol.fs control-plane and zero-copy data-plane adapters.
let vnDeviceInfo (s: VnetState) (mtu: int) : Net.DeviceInfo =
    let up = vnLinkNow s = 1
    { MacLo = uint32 (vnMacLo s)
      MacHi = uint16 (vnMacHi s)
      Mtu = mtu
      SpeedMbps = if up then 10000 else 0
      Link = if up then Net.LinkState.Up else Net.LinkState.Down
      Duplex = Net.Duplex.Full }

let vnLinkChangedFrame (up: bool) : Wire.Frame =
    let state = if up then Net.LinkState.Up else Net.LinkState.Down
    Net.ControlResponseCodec.encode (Net.ControlResponse.LinkChanged (state, (if up then 10000 else 0), Net.Duplex.Full))

let vnHandleNetControl (s: VnetState) (mtu: int) (frame: Wire.Frame) : Wire.Frame =
    let reply =
        match Net.ControlRequestCodec.tryDecode frame with
        | Some Net.ControlRequest.QueryInfo ->
            Net.ControlResponse.Info (vnDeviceInfo s mtu)
        | Some (Net.ControlRequest.SetMtu requested) ->
            if requested >= 68 && requested <= int vnFrameMax - 18 then
                Net.ControlResponse.Ack Net.NetError.Ok
            else Net.ControlResponse.Ack Net.NetError.InvalidMtu
        | Some (Net.ControlRequest.SetLinkState _) ->
            Net.ControlResponse.Ack Net.NetError.Unsupported
        | Some Net.ControlRequest.OpenData ->
            Net.ControlResponse.Ack Net.NetError.Ok
        | Some (Net.ControlRequest.Attenuate _) ->
            Net.ControlResponse.Ack Net.NetError.Unsupported
        | None ->
            Net.ControlResponse.Ack Net.NetError.Denied
    Net.ControlResponseCodec.encode reply

let vnHandleNetData (s: VnetState) (frame: Wire.Frame) : Wire.Frame option =
    match Net.DataRequestCodec.tryDecode frame with
    | Some (Net.DataRequest.SubmitTx (_, length, _, buf)) ->
        let h = WireIpc.handle buf
        let status =
            if length < 14 || length > int vnFrameMax then
                bufRelease h
                Net.TxStatus.Oversize
            elif vnLinkNow s = 0 then
                bufRelease h
                Net.TxStatus.LinkDown
            else
                ndSetLen h length
                if vnTxOne s h = 1 then Net.TxStatus.Sent
                else
                    bufRelease h
                    Net.TxStatus.Dropped
        Some (Net.DataEventCodec.encode (Net.DataEvent.TxComplete (h, status)))
    | Some (Net.DataRequest.SubmitRx (_, buf)) ->
        bufRelease (WireIpc.handle buf)
        None
    | None ->
        WireIpc.discard frame
        None

let vnetBoot port replacement acpi =
    match vnFind () with
    | None ->
        acpiCloseClient acpi
        ndClosePort port
        ndClosePort replacement
        putS "[VNET] no supported virtio-net device\n"
        None
    | Some device ->
        let p, client =
            if fwcfgFind "opt/fsc/vnet-restart" = 0 then
                ndClosePort replacement
                vnSpawn device port acpi -1 0L<recvendpoint> 0L<sendendpoint> 0<irqwait>, None
            else
                let struct (_, fault, fromTest) = endpointCreate 4
                let struct (_, toTest, ready) = endpointCreate 4
                let pid = spawnWithEndpointWiring "vnet-supervisor" 0 (heapSize 1048576L<bytes>) 65536L<bytes> (fun child ->
                    let first = ndMovePort port child true
                    let next = ndMovePort replacement child true
                    let f = endpointMoveRecv fromTest child true
                    let r = endpointMoveSend toTest child false
                    if not (ndPortValid first && ndPortValid next) || int64 f = 0L || int64 r = 0L then None
                    else
                        match acpiBindClient acpi child with
                        | Some client -> Some (device, first, next, client, f, r)
                        | None -> None) vnSupervise
                pid, Some { fault = fault; ready = ready }
        if int64 p = 0L then kernelPanic "vnet wiring"
        putS "[VNET] driver pid="
        putd (int (procIdentityPid p))
        nl ()
        client
