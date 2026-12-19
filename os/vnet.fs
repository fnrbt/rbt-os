[<AutoOpen>]
module Vnet

// Virtio-net owns queue slots 1 and 2. VERSION_1 includes num_buffers
// even without mergeable RX; both headers fit in the netdev headroom.
let vnQRx = 1
let vnQTx = 2
let vnFrameMax = 1518<bytes>
let vnFeatMac = 0x20
let vnFeatStatus = 0x10000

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
      mutable irqPend: int
      mutable lost: int
      mutable wdPend: int
      mutable wdIrq: int
      mutable txPending: int
      evVal: int[] }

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
    if s.feat &&& vnFeatStatus = 0 then 1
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
        let h = ndBufAlloc ()
        if h <= 0 then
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
    while vnRxPost s = 1 do n <- n + 1
    if n > 0 then vnKick s 0
    n

let vnRxOne (s: VnetState) (di: int) =
    let h = vnMapGet s.rxMap di
    vnMapSet s.rxMap di 0
    vqFreeDescQ vnQRx di
    if h > 0 then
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
    let mutable di = vqPollUsed vnQRx
    while di >= 0 do
        vnRxOne s di
        n <- n + 1
        di <- vqPollUsed vnQRx
    if n > 0 then vnRxFill s |> ignore

let vnTxReclaim (s: VnetState) =
    let mutable di = vqPollUsed vnQTx
    while di >= 0 do
        let h = vnMapGet s.txMap di
        vnMapSet s.txMap di 0
        vqFreeDescQ vnQTx di
        if h > 0 then bufRelease h
        di <- vqPollUsed vnQTx

let vnTxOne (s: VnetState) (h: int) =
    let di = vqAllocDescQ vnQTx
    if di < 0 then 0
    else
        ndSwCsum h
        let hdr = kAdd (ndFrameK h) (-s.hdr)
        kZero hdr s.hdr
        vnMapSet s.txMap di h
        vqSetDescD vnQTx di (dmaOfKva hdr) (ndLen h * 1<bytes> + s.hdr) 0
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
    while go = 1 do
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

let private vnStop (s: VnetState) registered =
    if not (vnReset s) then
        // DMA may still be active. Do not retire the proc or release its buffers.
        putS "[VNET] reset failed; DMA retained\n"
        sync Never 0 |> ignore
    vnFreeQueue vnQRx s.rxQ s.rxMap
    vnFreeQueue vnQTx s.txQ s.txMap
    if not registered ||
        (ndDrvUnregister s.evtRing = 1 && ndDrvAwaitUnregAck s.ctlRing s.txRing 3000 = 1) then
        ndDrvFreeRings s.txRing s.rxRing s.ctlRing s.evtRing
        true
    else
        // The stack has not released its endpoints; do not free them or restart.
        putS "[VNET] unregister failed\n"
        false

let private vnNegotiate (s: VnetState) =
    let wanted = vnFeatMac ||| vnFeatStatus
    match s.transport with
    | VnLegacy bar ->
        ioWr8 bar 0x12<regoff> 1
        ioWr8 bar 0x12<regoff> 3
        s.feat <- ioRd32 bar 0<regoff> &&& wanted
        ioWr32 bar 4<regoff> s.feat
        true
    | VnModern (common, _, _, _) ->
        let struct (ok, features) = virtioModernNegotiateM common wanted 1
        s.feat <- features
        ok && features &&& vnFeatMac <> 0

let private vnInitQueue (s: VnetState) qi q =
    match s.transport with
    | VnLegacy bar ->
        let size = vqInitQueue qi (int bar) q
        if s.msix = 1 then ioWr16 bar 0x16<regoff> 0
        size
    | VnModern (common, _, notify, mul) ->
        let size = vqInitQueueModernVectorM qi common q (if s.msix = 1 then 0 else -1)
        if size > 0 then
            let doorbell = vqSelectedNotifyM common notify mul
            if q = 0 then s.rxNotify <- doorbell else s.txNotify <- doorbell
        size

let vnInitDevice (s: VnetState) =
    let legacy = match s.transport with VnLegacy _ -> true | VnModern _ -> false
    pciEnable s.bdf true legacy true
    if not (vnReset s && vnNegotiate s) then 0
    else
    if msixCount s.bdf > 0 then
        if s.irq = 0<irqwait> then s.irq <- irqWaitAlloc ()
        irqConsume s.irq |> ignore
        if msixOn s.bdf then
            msixSetVector s.bdf 0 (irqWaitVector s.irq) bspLapicId
            s.msix <- 1
            match s.transport with
            | VnLegacy bar ->
                s.cfg <- 0x18<regoff>
                ioWr16 bar 0x14<regoff> 0xFFFF
            | VnModern (common, _, _, _) -> regWr16 common 16<regoff> 0
    s.rxQ <- vnInitQueue s vnQRx 0
    s.txQ <- vnInitQueue s vnQTx 1
    if s.rxQ <= 0 || s.txQ <= 0 then 0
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
            | VnLegacy bar -> ioWr8 bar 0x12<regoff> 7
            | VnModern (common, _, _, _) -> regWr8 common 20<regoff> 15
            if vnStatus s &&& 0xC4 = 4 then 1 else 0

let vnCheckLink (s: VnetState) =
    let up = vnLinkNow s
    if up <> s.link then
        s.link <- up
        vnTag ()
        if up = 1 then putS "link up\n" else putS "link down\n"
        ndDrvLink s.evtRing up (if up = 1 then 10000 else 0) |> ignore

let vnControl (s: VnetState) (c: int) =
    let op = (c >>> 24) &&& 0xFF
    if op = ndCtlStats then
        ndDrvStats s.evtRing s.rxCount s.txCount s.rxDrops s.txDrops s.irqs s.lost |> ignore

let vnService (s: VnetState) =
    vnRxPoll s
    vnTxPump s
    vnCheckLink s

let vnWorkPending () =
    if vqUsedPending vnQRx = 1 || vqUsedPending vnQTx = 1 then 1 else 0

let vnWatchdog (s: VnetState) =
    let p = vnWorkPending ()
    if p = 1 && s.wdPend = 1 && s.irqs = s.wdIrq then
        s.lost <- s.lost + 1
        vnTag ()
        putS "warn: lost interrupt (work pending 100 ms, no irq) lost="
        putd s.lost
        nl ()
        vnService s
    s.wdPend <- vnWorkPending ()
    s.wdIrq <- s.irqs

// Wraps only stash values; dispatch performs all waking operations after sync.
let vnEv (s: VnetState) (kind: int) (v: int) =
    s.evVal.[kind] <- v
    kind
let private vnEvents (s: VnetState) (fault: RecvEndpoint) =
    let ctl = Wrap(Recv s.ctlRing, fun c -> vnEv s 3 c)
    let service = if s.msix = 1 then Choose(Wrap(WaitIrq s.irq, fun _ -> vnEv s 1 0), ctl) else ctl
    let stalled =
        if int64 fault = 0L then service
        else Choose(Wrap(endpointRecvEvent fault, fun _ -> 4), service)
    let work = Choose(stalled, Wrap(Recv s.txRing, fun h -> vnEv s 2 h))
    struct (work, stalled)

let vnDispatch (s: VnetState) (kind: int) =
    let v = s.evVal.[kind]
    if kind = 1 then
        s.irqs <- s.irqs + 1
        s.irqPend <- 1
    if kind = 2 then
        if bufTake v = 1 then s.txPending <- v
        else s.txDrops <- s.txDrops + 1
    if kind = 3 then vnControl s v

let private vnLoop (s: VnetState) (fault: RecvEndpoint) =
    let struct (work, stalled) = vnEvents s fault
    let polled = s.msix = 0
    let period = if polled then 2000L<us> else 100000L<us>
    let mutable nextTick = deadlineInUs period
    let mutable live = true
    while live do
        // A full TX queue already left us holding one frame. Leave subsequent
        // grants on the ring until a completion makes room for that frame.
        let evt = if s.txPending = 0 then work else stalled
        let r = if not (deadlinePassed nextTick) then Proc.syncUntil evt nextTick else NOT_READY
        if r = 4 then live <- false
        else
            if r > 0 then vnDispatch s r
            let tick = deadlinePassed nextTick
            if tick then
                nextTick <- deadlineInUs period
                // An empty RX queue cannot interrupt us when buffers become
                // available again. A full queue costs just a free-head check.
                vnRxFill s |> ignore
            if polled then
                if tick || r <> NOT_READY then vnService s
            elif s.irqPend = 1 then
                s.irqPend <- 0
                vnService s
            else
                if r <> NOT_READY then vnTxPump s
                if tick then
                    vnCheckLink s
                    vnWatchdog s

let private vnProc ((bdf, transport), port, fault: RecvEndpoint, report: SendEndpoint, irq: IrqWait) =
    bufCapStrict ()
    let hdr = match transport with VnLegacy _ -> 10<bytes> | VnModern _ -> 12<bytes>
    let s =
        { bdf = bdf; transport = transport; hdr = hdr; feat = 0; msix = 0; cfg = 0x14<regoff>
          rxNotify = mmioOf 0L; txNotify = mmioOf 0L
          irq = irq; rxMap = kptrNull; txMap = kptrNull; rxQ = 0; txQ = 0
          txRing = ringCreate 256; rxRing = ringCreate 256
          ctlRing = ringCreate 16; evtRing = ringCreate 16; link = -1
          rxCount = 0; txCount = 0; rxDrops = 0; txDrops = 0; irqs = 0
          irqPend = 0; lost = 0; wdPend = 0; wdIrq = 0; txPending = 0
          evVal = Array.zeroCreate 4 }
    if s.txRing = 0 || s.rxRing = 0 || s.ctlRing = 0 || s.evtRing = 0 then
        ndDrvFreeRings s.txRing s.rxRing s.ctlRing s.evtRing
        putS "[VNET] ring allocation failed\n"
    elif vnInitDevice s = 0 then
        vnStop s false |> ignore
        putS "[VNET] init failed\n"
    else
        vnTag ()
        putS "virtio-net "
        putx8 (bdfBus bdf); putc 58; putx8 (bdfDev bdf); putc 46; putd (bdfFn bdf)
        putS " rxq="; putd s.rxQ; putS " txq="; putd s.txQ
        putS (if s.msix = 1 then " irq msix" else " irq poll")
        putS (if s.feat &&& vnFeatStatus <> 0 then " status" else "")
        match transport with
        | VnLegacy _ -> putS " legacy"
        | VnModern _ -> putS " modern"
        nl ()
        vnRxFill s |> ignore
        if ndDrvRegister port ndKindVirtio 0 1500 (int bdf) (vnMacLo s) (vnMacHi s) s.txRing s.rxRing s.ctlRing s.evtRing = 1 then
            vnCheckLink s
            if int64 fault = 0L && int64 report <> 0L then endpointTrySend report 1 |> ignore
            vnLoop s fault
            putS "[VNET] injected worker failure\n"
            // Report identities only: the worker keeps every posted DMA
            // buffer pinned until reset and process retirement.
            endpointTrySend report s.rxQ |> ignore
            for di in 0 .. s.rxQ - 1 do
                endpointTrySend report (vnMapGet s.rxMap di) |> ignore
            if vnStop s true then
                endpointTrySend4 report s.txRing s.rxRing s.ctlRing s.evtRing |> ignore
                endpointTrySend report (int s.irq) |> ignore
        else
            vnStop s false |> ignore
            putS "[VNET] netdev register failed\n"

let private vnSpawn device port fault report irq =
    spawnWithEndpointWiring "vnet" 0 (heapSize 1048576L<bytes>) 0L<bytes> (fun child ->
        let moved = ndMovePort port child false
        let f = if int64 fault = 0L then fault else endpointMoveRecv fault child false
        let r = if int64 report = 0L then report else endpointMoveSend report child false
        if not (ndPortValid moved) || (int64 fault <> 0L && int64 f = 0L) ||
           (int64 report <> 0L && int64 r = 0L) then None
        else Some (device, moved, f, r, irq)) vnProc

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

let private vnSupervise (device, port, replacement, fault, ready) =
    // Power-of-two ring for up to bufMax-1 posted handles plus the depth,
    // four ring identities and IRQ. No shared pointers or buffer grants.
    let struct (reportCtl, toSupervisor, report) = endpointCreate (2 * bufMax)
    let p = vnSpawn device port fault toSupervisor 0<irqwait>
    if int64 p = 0L then kernelPanic "vnet initial worker"
    let serial = int (int64 p >>> 32)
    let ev = endpointRecvEvent report
    let count = syncUntil ev (deadlineInMs 60000L<ms>)
    if count <= 0 || count >= bufMax then putS "[VNET] restart FAIL: invalid RX inventory\n"
    else
        // The report starts before reset and the 3 s unregister handshake.
        let deadline = deadlineInMs 4000L<ms>
        while procSerialAlive serial = 1 && not (deadlinePassed deadline) do
            yield_ ()
        procReapDead ()
        let irq = if procSerialAlive serial = 0 then vnRetired report count else -1
        if irq < 0 then
            putS "[VNET] restart FAIL: worker or resources not retired\n"
        else
            let struct (nextCtl, toSupervisor, nextReport) = endpointCreate 4
            let next = vnSpawn device replacement 0L<recvendpoint> toSupervisor (irq * 1<irqwait>)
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

let vnetBoot port replacement =
    match vnFind () with
    | None ->
        ndClosePort port
        ndClosePort replacement
        putS "[VNET] no supported virtio-net device\n"
        None
    | Some device ->
        let p, client =
            if fwcfgFind "opt/fsc/vnet-restart" = 0 then
                ndClosePort replacement
                vnSpawn device port 0L<recvendpoint> 0L<sendendpoint> 0<irqwait>, None
            else
                let struct (_, fault, fromTest) = endpointCreate 4
                let struct (_, toTest, ready) = endpointCreate 4
                let pid = spawnWithEndpointWiring "vnet-supervisor" 0 (heapSize 1048576L<bytes>) 65536L<bytes> (fun child ->
                    let first = ndMovePort port child true
                    let next = ndMovePort replacement child true
                    let f = endpointMoveRecv fromTest child true
                    let r = endpointMoveSend toTest child false
                    if not (ndPortValid first && ndPortValid next) || int64 f = 0L || int64 r = 0L then None
                    else Some (device, first, next, f, r)) vnSupervise
                pid, Some { fault = fault; ready = ready }
        if int64 p = 0L then kernelPanic "vnet wiring"
        putS "[VNET] driver pid="
        putd (int (procIdentityPid p))
        nl ()
        client
