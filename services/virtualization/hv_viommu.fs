[<AutoOpen>]
module HvViommu

// virtio-iommu: modern PCI transport, request queue 0 and fault queue 1.
// The worker uses identity-mapped checked RAM for its own queues; data
// endpoints are separately bound to the DMA compartment and cannot query or
// reconfigure it. There is no passthrough or guest-writable bypass mode.
let viommuFeatures = 0x17L // INPUT_RANGE, DOMAIN_RANGE, MAP_UNMAP, PROBE
let private probeSize = 32
let private maxRequest = 72
let private maxReply = probeSize + 4
let private spansOffset = 128<bytes>
let private replyOffset = 80<bytes>

let viommuConfigure (vm: KPtr) =
    let c = kAdd (vioSlot vm viommuSlot) (VIO_CFG * 1<bytes>)
    kWr64 c 0<bytes> viommuPageMask
    kWr64 c 16<bytes> viommuIovaLast
    kWr32 c 28<bytes> viommuDomainLast
    kWr32 c 32<bytes> probeSize
    let mutable slot = 0
    while slot < 6 do
        let s = vioSlot vm slot
        if kRd64 s (VIO_DEVID * 1<bytes>) <> 0L then
            let features = VIO_DEVFEAT * 1<bytes>
            kWr64 s features (kRd64 s features ||| (1L <<< 33)) // ACCESS_PLATFORM
        slot <- slot + 1

let private span (scratch: KPtr) (i: int) = kAdd scratch (spansOffset + i * 16<bytes>)

// Snapshot and bound a split-ring scatter/gather chain. Copy readable bytes
// into local scratch and capture only the writable spans needed for the wire
// reply. The guest cannot change where a status is written after a command has
// side effects. INDIRECT_DESC isn't negotiated.
let private viommuChain (bq: KPtr) (scratch: KPtr) (head: int) (event: bool) =
    let mutable desc = head
    let mutable request = 0
    let mutable reply = 0
    let mutable spans = 0
    let mutable walked = 0
    let mutable done_ = false
    let mutable writes = false
    let mutable ok = true
    let num = bqNum bq
    let limit = if event then int viommuFaultSize else maxReply
    while ok && not done_ && walked < num do
        if desc >= num then ok <- false
        else
            let struct (read, addr, size, flags, next) = bqDesc bq desc
            let len = int size
            if not read || len < 0 || flags &&& ~~~3 <> 0 then ok <- false
            elif flags &&& 2 <> 0 then
                writes <- true
                let take = min len (limit - reply)
                if take <> 0 then
                    ok <- bqRange bq GuestDmaDirection.GuestDmaWrite addr (int64 take * 1L<bytes>)
                    if ok then
                        let s = span scratch spans
                        kWr64 s 0<bytes> (int64 addr)
                        kWr32 s 8<bytes> take
                        reply <- reply + take
                        spans <- spans + 1
            elif event || writes || len > maxRequest - request then ok <- false
            elif len <> 0 then
                ok <- bqCopy bq addr (kAdd scratch (request * 1<bytes>)) size GuestDmaDirection.GuestDmaRead
                request <- request + len
            done_ <- flags &&& 1 = 0
            if not done_ then desc <- next
        walked <- walked + 1
    if ok && done_ then request ||| (reply <<< 8) ||| (spans <<< 16) else 0

let private viommuReply (bq: KPtr) (scratch: KPtr) (spans: int) (len: int) =
    let reply = kAdd scratch replyOffset
    let mutable off = 0
    let mutable i = 0
    let mutable ok = true
    while off < len && i < spans && ok do
        let s = span scratch i
        let n = min (len - off) (kRd32 s 8<bytes>)
        ok <- bqCopy bq (guestIOVA (kRd64 s 0<bytes>)) (kAdd reply (off * 1<bytes>))
                     (n * 1<bytes>) GuestDmaDirection.GuestDmaWrite
        off <- off + n
        i <- i + 1
    if ok && off = len then len else 0

let private viommuHandle (c: KPtr) (bq: KPtr) (scratch: KPtr) (head: int) =
    let chain = viommuChain bq scratch head false
    let len = chain &&& 0xFF
    let replyLen = (chain >>> 8) &&& 0xFF
    let spans = chain >>> 16
    let kind = if len >= 4 then kRd8 scratch 0<bytes> else 0
    let out = if kind = 5 then probeSize + 4 else 4
    if len < 4 || replyLen < out then 0
    else
        let reply = kAdd scratch replyOffset
        kZero reply (out * 1<bytes>)
        let status =
            if kind = 1 && len = 20 then
                viommuAttach c (kRd32 scratch 4<bytes>) (kRd32 scratch 8<bytes>) (kRd32 scratch 12<bytes>)
            elif kind = 2 && len = 20 then
                viommuDetach c (kRd32 scratch 4<bytes>) (kRd32 scratch 8<bytes>)
            elif kind = 3 && len = 36 then
                viommuMap c (kRd32 scratch 4<bytes>) (kRd64 scratch 8<bytes>) (kRd64 scratch 16<bytes>)
                          (kRd64 scratch 24<bytes>) (kRd32 scratch 32<bytes>)
            elif kind = 4 && len = 28 then
                viommuUnmap c (kRd32 scratch 4<bytes>) (kRd64 scratch 8<bytes>) (kRd64 scratch 16<bytes>)
            elif kind = 5 && len = maxRequest then
                if not (viommuHasEndpoint c (kRd32 scratch 4<bytes>)) then viommuNoEntry
                else
                    // RESV_MEM/MSI: x86 MSI messages go to the virtual APIC
                    // through the PCI interrupt path, never through RAM DMA.
                    kWr16 reply 0<bytes> 1
                    kWr16 reply 2<bytes> 20
                    kWr8 reply 4<bytes> 1
                    kWr64 reply 8<bytes> 0xFEE00000L
                    kWr64 reply 16<bytes> 0xFEEFFFFFL
                    viommuOk
            elif kind >= 1 && kind <= 5 then viommuInvalid
            else viommuUnsupported
        kWr8 reply ((out - 4) * 1<bytes>) status
        viommuReply bq scratch spans out

let private viommuHandleEvent (c: KPtr) (bq: KPtr) (scratch: KPtr) (head: int) =
    let chain = viommuChain bq scratch head true
    let len = int viommuFaultSize
    if (chain >>> 8) &&& 0xFF = len && viommuTakeFault c (kAdd scratch replyOffset) then
        viommuReply bq scratch (chain >>> 16) len
    else 0

let private viommuInterrupt (bq: KPtr) =
    // No EVENT_IDX feature. The driver may suppress request completions
    // while it synchronously polls that queue.
    let struct (ok, flags) = bqRead bq (guestIOVA (kRd64 bq 16<bytes>)) 2
    ok && flags &&& 1L = 0L

let private viommuWork (c: KPtr) (bq: KPtr) (scratch: KPtr) (event: bool) =
    let mutable budget = 16
    let mutable used = false
    while budget > 0 && (not event || viommuHasFault c) do
        let head = bqPop bq
        if head < 0 then budget <- 0
        else
            let len =
                if event then viommuHandleEvent c bq scratch head
                else viommuHandle c bq scratch head
            used <- bqPush bq head len || used
            budget <- budget - 1
    used && viommuInterrupt bq

let hvViommuProc (ring: int) (up: int) (writers: ProcIdentity[]) =
    let c = hvGuestIommuControl (hvGuestDmaView viommuSlot)
    let page = if kIsNull c then kptrNull else pageAllocK ()
    if kIsNull page then vioBackendSend up viommuSlot VIO_CODE_FAILED
    else
        kZero page pageBytes
        let request = page
        let event = kAdd page (BQ_SIZE * 1<bytes>)
        let scratch = kAdd page 256<bytes>
        // Each data worker can wake its own IOMMU, never inject a command.
        // The protected fault FIFO, not the event word, supplies the payload.
        let mutable command = Recv ring
        let mutable ready = true
        let reader = currentProcIdentity ()
        for slot in 0 .. writers.Length - 1 do
            if writers.[slot] <> 0L<procidentity> then
                let wake = ringCreateBound 2 writers.[slot] reader
                if wake = 0 then ready <- false
                else
                    viommuSetWake c slot wake
                    let hint = Wrap(Recv wake, fun word -> if word = RING_CLOSED then RING_CLOSED else viommuFaultWake)
                    command <- Choose(command, hint)
        let work = Choose (command, Always 0)
        let mutable paused = 0
        let mutable pending = 0
        let mutable running = ready
        vioBackendSend up viommuSlot (if ready then VIO_CODE_READY else VIO_CODE_FAILED)
        while running do
            let x = syncUntil (if paused = 0 && pending <> 0 then work else command) deadlineNever
            let m = hvRingUnpack x
            let code = x &&& 0xF000
            if m <> 0 then
                let q = msgReadI64 m 0
                if q = 0 then bqSetup request m
                elif q = 1 then
                    bqSetup event m
                    pending <- pending ||| 2
                msgRelease m
            elif x = RING_CLOSED || code = VIO_CODE_EXIT then running <- false
            elif vioIsPauseControl x then paused <- vioBackendPause up viommuSlot paused x
            elif code = VIO_CODE_RESET then
                paused <- paused &&& ~~~VIO_PAUSE_VM
                pending <- 0
                kZero page (2 * BQ_SIZE * 1<bytes>)
                viommuReset c
                vioBackendSend up viommuSlot VIO_CODE_RESET_DONE
            elif code = VIO_CODE_DISABLE then
                let q = x &&& 0xFF
                if q < 2 then
                    pending <- pending &&& ~~~(1 <<< q)
                    kZero (kAdd page (q * BQ_SIZE * 1<bytes>)) (BQ_SIZE * 1<bytes>)
                    vioBackendSend up viommuSlot (VIO_CODE_DISABLED ||| (q <<< 4))
            elif x = (VIO_CODE_NOTIFY ||| 0) then pending <- pending ||| 1
            elif x = (VIO_CODE_NOTIFY ||| 1) || x = viommuFaultWake then pending <- pending ||| 2
            elif x = 0 then
                let mutable irqs = 0
                if pending &&& 1 <> 0 then
                    if viommuWork c request scratch false then irqs <- irqs ||| 1
                    if bqHasWork request = 0 then pending <- pending &&& ~~~1
                if pending &&& 2 <> 0 then
                    if viommuWork c event scratch true then irqs <- irqs ||| 2
                    if bqHasWork event = 0 || not (viommuHasFault c) then pending <- pending &&& ~~~2
                if irqs <> 0 then vioBackendQueuesUsed up viommuSlot irqs
                if pending <> 0 then yield_ ()
        pageFreeK page
        vioBackendSend up viommuSlot VIO_CODE_GONE
