[<AutoOpen>]
module HvVirtio

// ============================================================================
// Shared virtio worker protocol and MMIO transport for VMM guests.
//
// Transport (registers, feature negotiation, queue addresses) is emulated in
// the VMM proc. Each device's queues are served by its own backend proc;
// the guest's virtqueues live in guest RAM. Message flow, rings only:
//   VMM -> backend ring:  setup msg (msgAlloc: queue geometry), or a small
//                         code NOTIFY | q (doorbell), DISABLE | q, RESET, or EXIT
//   backend -> VMM ring:  IRQ | (used queues << 4) | slot, or a lifecycle ack
// Backends set VRING_USED_F_NO_NOTIFY while they work and re-check the
// avail ring after clearing it, so a busy queue costs no further exits.
// Guest RAM is page-allocator memory, not a GC heap. Queue setup carries a
// worker-specific ticket. A descriptor address alone gives no DMA access.
//
// int32 port: slots and queue views are KPtr; guest-physical addresses and
// feature words are int64; register values travel as int64.
// ============================================================================

let VIO_SLOT = 0x200
let VIO_DEVID = 0x00
let VIO_IRQ = 0x08
let VIO_DEVFEAT = 0x10
let VIO_DRVFEAT = 0x18
let VIO_DEVFSEL = 0x20
let VIO_DRVFSEL = 0x28
let VIO_STATUS = 0x30
let VIO_QSEL = 0x38
let VIO_ISR = 0x40
let VIO_RING = 0x48       // backend's inbound ring
let VIO_CFGGEN = 0x50
let VIO_NQ = 0x58
let VIO_QMAX = 0x60
let VIO_Q = 0x80          // 4 queues x 0x30: num, ready, desc, avail, used
let VIO_CFG = 0x140       // device config bytes (0xC0)

let VIO_CODE_NOTIFY = 0x1000
let VIO_CODE_RESET = 0x2000
let VIO_CODE_IRQ = 0x3000
let VIO_CODE_EXIT = 0x4000    // VMM -> backend: free everything, ack, exit
let VIO_CODE_GONE = 0x5000    // backend -> VMM: | slot (last message on its ring)
let VIO_CODE_CFG = 0x6000     // backend -> VMM: | slot: device config changed (config interrupt)
let VIO_CODE_READY = 0x8000
let VIO_CODE_FAILED = 0x9000   // final message if startup failed
let VIO_CODE_RESET_DONE = 0xA000
let VIO_CODE_DISABLE = 0xB000
let VIO_CODE_DISABLED = 0xC000  // backend -> VMM: | (queue << 4) | slot
let VIO_CODE_FREEZE = 0xD000
let VIO_CODE_FROZEN = 0xE000
let VIO_CODE_THAW = 0xF000
let VIO_CODE_THAWED = 0x7000
let VIO_PAUSE_VM = 0x100
let VIO_PAUSE_DMA = 0x200
let private VIO_PAUSE_REASONS = VIO_PAUSE_VM ||| VIO_PAUSE_DMA
let VIO_UPRING = 0x68         // backend -> VMM
let VIO_KIND = 0x70           // virtio-input: 1 keyboard, 2 tablet
let VIO_PENDING = 0x78        // queue bitmaps: setup bits 0..3, notify bits 4..7
let VIO_DMA_BLOCKED = 0x7C    // PCI fences worker DMA without retiring virtqueues

let VIRTIO_MMIO_BASE = 0xD000L <<< 16
let VIRTIO_NSLOTS = 10

// Dedicated MMIO slots for virtio-vsock (dev 19) and virtio-fs (dev 26).
let hvVsockSlot = 8
let hvVsockId = 19
let hvVsockIrq = 14
let hvFsSlot = 9
let hvFsId = 26
let hvFsIrq = 15

// Copy a string literal's bytes to host address h; returns the length
let vmPutStrAtRaw (h: KPtr) (str: string) : int =
    int (strCopyBytes str h (strByteLen str))

let vioSlot (vm: KPtr) (slot: int) : KPtr = kAdd vm ((VM_VIRTIO + slot * VIO_SLOT) * 1<bytes>)
let vioQ (s: KPtr) (q: int) : KPtr = kAdd s ((VIO_Q + q * 0x30) * 1<bytes>)

// Register a device in a slot (VMM side, before boot). ring: VMM -> backend,
// up: backend -> VMM (every ring has one writer and one reader)
let vioAdd (vm: KPtr) (slot: int) (devId: int) (irq: int) (nq: int) (features: int64) (ring: int) (up: int) =
    let s = vioSlot vm slot
    kZero s (VIO_SLOT * 1<bytes>)
    kWr64 s (VIO_DEVID * 1<bytes>) (int64 devId)
    kWr64 s (VIO_IRQ * 1<bytes>) (int64 irq)
    kWr64 s (VIO_NQ * 1<bytes>) (int64 nq)
    kWr64 s (VIO_QMAX * 1<bytes>) (int64 256)
    kWr64 s (VIO_DEVFEAT * 1<bytes>) (features ||| (1L <<< 32))     // VIRTIO_F_VERSION_1
    kWr64 s (VIO_RING * 1<bytes>) (int64 ring)
    kWr64 s (VIO_UPRING * 1<bytes>) (int64 up)

// Register a virtio-vsock device (devId 19, 3 queues: rx, tx, event).
// Config space (VIO_CFG + 0): 8-byte LE guest_cid.
let vioAddVsock (vm: KPtr) (slot: int) (irq: int) (guestCid: uint64) (ring: int) (up: int) =
    if slot >= 0 && slot < VIRTIO_NSLOTS then
        vioAdd vm slot 19 irq 3 0L ring up
        let s = vioSlot vm slot
        kWr64 s (VIO_CFG * 1<bytes>) (int64 guestCid)

// Register a virtio-fs device (devId 26, 2 queues: hiprio, request).
// Validates and writes 40-byte virtio_fs_config (36B NUL-padded UTF-8 tag +
// 4B LE num_request_queues = 1) at VIO_CFG + 0, matching HvFs.tryEncodeFsConfig.
// Returns false on invalid slot or tag without populating the slot.
let vioAddFs (vm: KPtr) (slot: int) (irq: int) (tag: string) (ring: int) (up: int) : bool =
    if slot < 0 || slot >= VIRTIO_NSLOTS then false
    else
        let mutable byteLen = 0
        let mutable ok = true
        let mutable i = 0
        while ok && i < tag.Length do
            let c = strCharUnchecked tag i
            if c < 0x20 || c = 0x7F || (c >= 0xD800 && c <= 0xDFFF) then
                ok <- false
            else
                let clen = if c < 0x80 then 1 elif c < 0x800 then 2 else 3
                if byteLen + clen > 36 then ok <- false
                else byteLen <- byteLen + clen
            i <- i + 1
        if not ok then false
        else
            vioAdd vm slot 26 irq 2 0L ring up
            let s = vioSlot vm slot
            let cfg = kAdd s (VIO_CFG * 1<bytes>)
            if byteLen > 0 then strCopyBytes tag cfg 36<bytes> |> ignore
            kWr32 s ((VIO_CFG + 36) * 1<bytes>) 1
            true

// Linux cmdline fragment for the slots in use: virtio_mmio.device=4K@addr:irq
let vioCmdline (vm: KPtr) (dst: KPtr) : int =
    let mutable n = 0
    let mutable i = 0
    while i < VIRTIO_NSLOTS do
        let s = vioSlot vm i
        if (int (kRd64 s (VIO_DEVID * 1<bytes>))) <> 0 then
            n <- n + vmPutStrAtRaw (kAdd dst (n * 1<bytes>)) " virtio_mmio.device=4K@0x"
            let a = VIRTIO_MMIO_BASE + int64 (i * 0x1000)
            let mutable sh = 28
            while sh >= 0 do
                let d = int ((a >>> sh) &&& 15L)
                kWr8 dst (n * 1<bytes>) (if d < 10 then 48 + d else 87 + d)
                n <- n + 1
                sh <- sh - 4
            kWr8 dst (n * 1<bytes>) 58
            n <- n + 1
            let irq = (int (kRd64 s (VIO_IRQ * 1<bytes>)))
            if irq >= 10 then
                kWr8 dst (n * 1<bytes>) (48 + irq / 10)
                n <- n + 1
            kWr8 dst (n * 1<bytes>) (48 + irq % 10)
            n <- n + 1
        i <- i + 1
    n

// Backend asked for an interrupt (used buffers added)
let vioRaise (vm: KPtr) (slot: int) =
    let s = vioSlot vm slot
    let old = (int (kRd64 s (VIO_ISR * 1<bytes>)))
    kWr64 s (VIO_ISR * 1<bytes>) (int64 (old ||| 1))
    if old = 0 then vIoapicPulse vm ((int (kRd64 s (VIO_IRQ * 1<bytes>))))

let vioBackendSend (up: int) (slot: int) (code: int) =
    syncUntil (Send (up, code ||| slot)) (deadlineInMs 5000L<ms>) |> ignore

let vioBackendQueuesUsed (up: int) (slot: int) (queues: int) =
    if queues <> 0 then vioBackendSend up slot (VIO_CODE_IRQ ||| (queues <<< 4))

// Acknowledge only between work batches, after publishing their completions.
// VM freeze and PCI bus-master disable are independent holds.
let vioIsPauseControl (x: int) =
    let command = x &&& ~~~VIO_PAUSE_REASONS
    command = VIO_CODE_FREEZE || command = VIO_CODE_THAW

let vioBackendPause (up: int) (slot: int) (paused: int) (x: int) =
    let reason = x &&& VIO_PAUSE_REASONS
    if x &&& 0xF000 = VIO_CODE_FREEZE then
        vioBackendSend up slot (VIO_CODE_FROZEN ||| reason)
        paused ||| reason
    else
        vioBackendSend up slot (VIO_CODE_THAWED ||| reason)
        paused &&& ~~~reason

let vioAwaitBackend (up: int) (slot: int) (expected: int) (deadline: Deadline) =
    let mutable result = 0
    let mutable waiting = true
    while waiting do
        let x = syncUntil (Recv up) deadline
        let m = hvRingUnpack x
        if m <> 0 then msgRelease m
        elif x = (expected ||| slot) || x = (VIO_CODE_FAILED ||| slot) then
            result <- x &&& 0xF000
            waiting <- false
        elif x = RING_CLOSED || x = NOT_READY then waiting <- false
        if deadlinePassed deadline then waiting <- false
    result

// RESET and EXIT supersede unsent queue work. Read this backend's up ring
// while retrying the command, so the backend can finish sending earlier IRQs.
// Its FIFO acknowledgement fences every previously published queue access.
let vioControl (s: KPtr) (slot: int) (command: int) (expected: int) =
    let down = int (kRd64 s (VIO_RING * 1<bytes>))
    let up = int (kRd64 s (VIO_UPRING * 1<bytes>))
    let deadline = deadlineInMs 5000L<ms>
    kWr32 s (VIO_PENDING * 1<bytes>) 0
    let mutable sent = false
    let mutable failed = false
    let either = Choose(Send(down, command), Wrap(Recv up, fun x ->
        let m = hvRingUnpack x
        if m <> 0 then msgRelease m
        failed <- x = RING_CLOSED || x = (VIO_CODE_FAILED ||| slot)
        0))
    while not sent && not failed && not (deadlinePassed deadline) do
        let rc = syncUntil either deadline
        sent <- rc = command
        if rc = RING_CLOSED || rc = NOT_READY then failed <- true
    if sent then vioAwaitBackend up slot expected deadline
    elif failed then VIO_CODE_FAILED
    else 0

let private VIO_DRIVER_OK = 4
let private VIO_FEATURES_OK = 8
let private VIO_F_VIRGL = 1L
let private VIO_F_VERSION_1 = 1L <<< 32

let private vioFeaturesOk (s: KPtr) : bool =
    int (kRd64 s (VIO_STATUS * 1<bytes>)) &&& VIO_FEATURES_OK <> 0

// Queue index, size, descriptor, available and used addresses, DMA ticket, then
// the accepted feature bits: zero unless negotiation finished.
let VIO_SETUP_SIZE = 56

let vioQueueSetup (vm: KPtr) (slot: int) (s: KPtr) (q: int) (ring: int) =
    let view = hvGuestDmaForSlot vm slot
    let m = if view = noGuestDmaView then 0 else msgAllocScoped VIO_SETUP_SIZE
    if m = 0 then false
    else
        let qq = vioQ s q
        let p = msgPayloadK m
        msgWriteI64 m 0 q
        kWr64 p 8<bytes> (kRd64 qq 0<bytes>)
        kWr64 p 16<bytes> (kRd64 qq 16<bytes>)
        kWr64 p 24<bytes> (kRd64 qq 24<bytes>)
        kWr64 p 32<bytes> (kRd64 qq 32<bytes>)
        hvGuestDmaWriteView p 40<bytes> view
        let accepted =
            if vioFeaturesOk s then kRd64 s (VIO_DRVFEAT * 1<bytes>) &&& kRd64 s (VIO_DEVFEAT * 1<bytes>)
            else 0L
        kWr64 p 48<bytes> accepted
        if ringTryWriteWake ring (hvRingPack m) = 1 then true
        else
            msgRelease m
            false

// Publish geometry before any kick for its queue. A kick is only a hint to
// examine the avail index, so several unsent kicks coalesce into one.
let vioFlush (vm: KPtr) =
    let mutable retry = Never
    let mutable slot = 0
    while slot < VIRTIO_NSLOTS do
        let s = vioSlot vm slot
        let mutable pending = kRd32 s (VIO_PENDING * 1<bytes>)
        if pending <> 0 && kRd32 s (VIO_DMA_BLOCKED * 1<bytes>) = 0 then
            let ring = int (kRd64 s (VIO_RING * 1<bytes>))
            let mutable q = 0
            let generation = msgGeneration ()
            let mutable noMessage = false
            while q < 4 && pending <> 0 do
                let setup = 1 <<< q
                let notify = setup <<< 4
                if pending &&& setup <> 0 && ringUsed ring < ringCapacity ring - 1 then
                    if vioQueueSetup vm slot s q ring then pending <- pending &&& ~~~setup
                    else noMessage <- true
                if pending &&& (setup ||| notify) = notify then
                    if ringTryWriteWake ring (VIO_CODE_NOTIFY ||| q) = 1 then pending <- pending &&& ~~~notify
                q <- q + 1
            kWr32 s (VIO_PENDING * 1<bytes>) pending
            if pending <> 0 then
                let ready = if noMessage then MessagesChanged generation else RingWritable ring
                retry <- Choose(retry, ready)
        slot <- slot + 1
    retry

let vioDeviceFeatureWord (s: KPtr) =
    let sel = kRd64 s (VIO_DEVFSEL * 1<bytes>)
    let features = kRd64 s (VIO_DEVFEAT * 1<bytes>)
    if sel = 0L then features &&& hvM32
    elif sel = 1L then (features >>> 32) &&& hvM32
    else 0L

let vioWriteFeatureWord (s: KPtr) (x: int64) =
    let sel = kRd64 s (VIO_DRVFSEL * 1<bytes>)
    let old = kRd64 s (VIO_DRVFEAT * 1<bytes>)
    if sel = 0L then kWr64 s (VIO_DRVFEAT * 1<bytes>) ((old &&& ~~~hvM32) ||| (x &&& hvM32))
    elif sel = 1L then kWr64 s (VIO_DRVFEAT * 1<bytes>) ((old &&& hvM32) ||| ((x &&& hvM32) <<< 32))

let vioQueueEnable (s: KPtr) (q: int) =
    kWr64 (vioQ s q) 8<bytes> 1L
    kWr32 s (VIO_PENDING * 1<bytes>) (kRd32 s (VIO_PENDING * 1<bytes>) ||| (1 <<< q))

let vioQueueNotify (s: KPtr) (q: int) =
    if q >= 0 && q < int (kRd64 s (VIO_NQ * 1<bytes>)) && kRd64 (vioQ s q) 8<bytes> = 1L then
        kWr32 s (VIO_PENDING * 1<bytes>) (kRd32 s (VIO_PENDING * 1<bytes>) ||| (1 <<< (q + 4)))

let vioReadConfig (s: KPtr) (off: int) (size: int) =
    let at = (VIO_CFG + off) * 1<bytes>
    if size = 1 then int64 (kRd8 s at)
    elif size = 2 then int64 (kRd16 s at)
    elif size = 4 then int64 (kRd32 s at) &&& hvM32
    else kRd64 s at

let vioMmioRead (vm: KPtr) (slot: int) (off: int) : int64 =
    let s = vioSlot vm slot
    let dev = (int (kRd64 s (VIO_DEVID * 1<bytes>)))
    if dev = 0 then 0L
    elif off = 0x000 then 0x74726976L
    elif off = 0x004 then 2L
    elif off = 0x008 then int64 dev
    elif off = 0x00C then 0x554D4551L
    elif off = 0x010 then vioDeviceFeatureWord s
    elif off = 0x034 then
        let q = (int (kRd64 s (VIO_QSEL * 1<bytes>)))
        if q >= 0 && q < (int (kRd64 s (VIO_NQ * 1<bytes>))) then int64 ((int (kRd64 s (VIO_QMAX * 1<bytes>)))) else 0L
    elif off = 0x044 then
        let q = (int (kRd64 s (VIO_QSEL * 1<bytes>)))
        if q >= 0 && q < 4 then kRd64 (vioQ s q) (8 * 1<bytes>) else 0L
    elif off = 0x060 then int64 ((int (kRd64 s (VIO_ISR * 1<bytes>))))
    elif off = 0x070 then int64 ((int (kRd64 s (VIO_STATUS * 1<bytes>))))
    elif off = 0x0B0 || off = 0x0B4 then hvM32  // SHMLen = ~0 for an absent region
    elif off = 0x0FC then int64 ((int (kRd64 s (VIO_CFGGEN * 1<bytes>))))
    elif off >= 0x100 && off <= 0x1BC then vioReadConfig s (off - 0x100) 4
    else 0L

// Byte/word config reads need the exact width
let vioMmioReadSized (vm: KPtr) (slot: int) (off: int) (size: int) : int64 =
    if off >= 0x100 && off < 0x1C0 then
        if off + size <= 0x1C0 then vioReadConfig (vioSlot vm slot) (off - 0x100) size else 0L
    else vioMmioRead vm slot off

let vioSetQField (s: KPtr) (fieldOff: int) (lowHalf: int) (x: int64) =
    let q = (int (kRd64 s (VIO_QSEL * 1<bytes>)))
    if q >= 0 && q < 4 then
        let a = vioQ s q
        if kRd64 a 8<bytes> = 0L then
            let old = kRd64 a (fieldOff * 1<bytes>)
            let nv = if lowHalf = 1 then (old &&& ~~~hvM32) ||| (x &&& hvM32) else (old &&& hvM32) ||| ((x &&& hvM32) <<< 32)
            kWr64 a (fieldOff * 1<bytes>) nv

let vioReset (vm: KPtr) (slot: int) =
    let s = vioSlot vm slot
    if vioControl s slot VIO_CODE_RESET VIO_CODE_RESET_DONE = VIO_CODE_RESET_DONE then
        kWr64 s (VIO_STATUS * 1<bytes>) 0L
        kWr64 s (VIO_ISR * 1<bytes>) 0L
        kWr64 s (VIO_DRVFEAT * 1<bytes>) 0L
        kWr64 s (VIO_DEVFSEL * 1<bytes>) 0L
        kWr64 s (VIO_DRVFSEL * 1<bytes>) 0L
        kWr64 s (VIO_QSEL * 1<bytes>) 0L
        kZero (kAdd s (VIO_Q * 1<bytes>)) 0xC0<bytes>
        true
    else
        putS "[HV] backend reset failed slot="
        putd slot
        nl ()
        kWr64 vm (VM_STATE * 1<bytes>) 3L
        false

// virtio-input config: answer the (select, subsel) the guest just wrote.
// Layout at VIO_CFG: select, subsel, size, 5 reserved, data[128].
let vioCfgBit (d: KPtr) (bit: int) =
    kWr8 d ((bit >>> 3) * 1<bytes>) (kRd8 d ((bit >>> 3) * 1<bytes>) ||| (1 <<< (bit &&& 7)))

let vioInputCfg (s: KPtr) =
    let c = kAdd s (VIO_CFG * 1<bytes>)
    let sel = kRd8 c (0 * 1<bytes>)
    let sub = kRd8 c (1 * 1<bytes>)
    let kind = (int (kRd64 s (VIO_KIND * 1<bytes>)))
    let d = kAdd c (8 * 1<bytes>)
    kZero d (128 * 1<bytes>)
    let mutable size = 0
    if sel = 1 then
        size <- vmPutStrAtRaw d (if kind = 1 then "FSC VM keyboard" else "FSC VM tablet")
    elif sel = 3 then
        // bustype BUS_VIRTUAL, vendor, product, version
        kWr16 d (0 * 1<bytes>) 6
        kWr16 d (2 * 1<bytes>) 0x1AF4
        kWr16 d (4 * 1<bytes>) (0x100 + kind)
        kWr16 d (6 * 1<bytes>) 1
        size <- 8
    elif sel = 0x11 then
        if kind = 1 && sub = 1 then
            // EV_KEY: keys 1..255
            let mutable k = 1
            while k < 256 do
                vioCfgBit d k
                k <- k + 1
            size <- 32
        elif kind = 2 && sub = 1 then
            vioCfgBit d 0x110
            vioCfgBit d 0x111
            vioCfgBit d 0x112
            size <- 35
        elif kind = 2 && sub = 3 then
            vioCfgBit d 0
            vioCfgBit d 1
            size <- 1
        elif kind = 2 && sub = 2 then
            vioCfgBit d 8
            size <- 2
    elif sel = 0x12 && kind = 2 && (sub = 0 || sub = 1) then
        // ABS_X / ABS_Y: min 0, max 32767, fuzz, flat, res 0
        kWr32 d (0 * 1<bytes>) 0
        kWr32 d (4 * 1<bytes>) 32767
        size <- 20
    kWr8 c (2 * 1<bytes>) size

let vioWriteDeviceConfig (s: KPtr) (off: int) (size: int) (x: int64) =
    let dev = int (kRd64 s (VIO_DEVID * 1<bytes>))
    if dev = 18 && off <= 1 && size = 1 then
        kWr8 s ((VIO_CFG + off) * 1<bytes>) (int x &&& 0xFF)
        vioInputCfg s
    elif dev = 16 && off = 4 && size = 4 then
        // virtio-gpu events_clear
        kWr32 s (VIO_CFG * 1<bytes>) (kRd32 s (VIO_CFG * 1<bytes>) &&& ~~~(int x))
    elif dev = 5 && off >= 4 && off + size <= 8 then
        // virtio-balloon `actual` (4-byte LE guest-writable field at config offset 4)
        let at = (VIO_CFG + off) * 1<bytes>
        if size = 1 then kWr8 s at (int x &&& 0xFF)
        elif size = 2 then kWr16 s at (int x &&& 0xFFFF)
        elif size = 4 then kWr32 s at (int x)

// Backend reports a config change (virtio-gpu: VIRTIO_GPU_EVENT_DISPLAY)
let vioUpdateConfig (s: KPtr) =
    if int (kRd64 s (VIO_DEVID * 1<bytes>)) = 16 then kWr32 s (VIO_CFG * 1<bytes>) (kRd32 s (VIO_CFG * 1<bytes>) ||| 1)
    kWr64 s (VIO_CFGGEN * 1<bytes>) (kRd64 s (VIO_CFGGEN * 1<bytes>) + 1L)

let vioConfigChanged (vm: KPtr) (slot: int) =
    let s = vioSlot vm slot
    vioUpdateConfig s
    let old = (int (kRd64 s (VIO_ISR * 1<bytes>)))
    kWr64 s (VIO_ISR * 1<bytes>) (int64 (old ||| 2))
    if old = 0 then vIoapicPulse vm ((int (kRd64 s (VIO_IRQ * 1<bytes>))))

let vioMmioBackendEvent (vm: KPtr) (x: int) =
    let slot = x &&& 15
    if x &&& 0xF000 = VIO_CODE_CFG then vioConfigChanged vm slot else vioRaise vm slot

// Unlike device reset, a DMA pause or a single-queue fence must still route
// completions from the worker through the active transport (including MSI-X).
let vioFence (vm: KPtr) (slot: int) (command: int) (expected: int) (onEvent: KPtr -> int -> unit) =
    let s = vioSlot vm slot
    let down = int (kRd64 s (VIO_RING * 1<bytes>))
    let up = int (kRd64 s (VIO_UPRING * 1<bytes>))
    let deadline = deadlineInMs 5000L<ms>
    let ack = Recv up
    let room = Choose(RingWritable down, RingReadable up)
    let mutable sent = false
    let mutable done_ = false
    let mutable failed = false
    while not done_ && not failed && not (deadlinePassed deadline) do
        if not sent then
            let rc = ringTryWriteWake down command
            sent <- rc = 1
            failed <- rc = RING_CLOSED
        if not sent && not failed then syncUntil room deadline |> ignore
        let x = if sent then syncUntil ack deadline elif failed then RING_CLOSED else ringTryRead up
        let m = hvRingUnpack x
        if m <> 0 then msgRelease m
        elif sent && x = (expected ||| slot) then done_ <- true
        elif x = RING_CLOSED || x = (VIO_CODE_FAILED ||| slot) || x = (VIO_CODE_GONE ||| slot) then failed <- true
        elif x &&& 15 = slot && (x &&& 0xF000 = VIO_CODE_IRQ || x &&& 0xF000 = VIO_CODE_CFG) then onEvent vm x
    if not done_ then
        putS "[HV] backend fence failed slot="
        putd slot
        putS " command="
        putx command
        nl ()
        kWr64 vm (VM_STATE * 1<bytes>) 3L
    done_

let vioQueueDisable (vm: KPtr) (slot: int) (q: int) onEvent =
    let s = vioSlot vm slot
    let setup = 1 <<< q
    let pending = kRd32 s (VIO_PENDING * 1<bytes>)
    // Cancel only the retired queue's unpublished work. Published work is
    // ordered before DISABLE on the backend ring.
    kWr32 s (VIO_PENDING * 1<bytes>) (pending &&& ~~~(setup ||| (setup <<< 4)))
    let done_ = vioFence vm slot (VIO_CODE_DISABLE ||| q) (VIO_CODE_DISABLED ||| (q <<< 4)) onEvent
    if done_ then kWr64 (vioQ s q) 8<bytes> 0L
    done_

// An accelerated GPU acts on its negotiated features, so its MMIO negotiation is as
// strict as the PCI transport's. Every other MMIO device keeps the lenient one.
let private vioStrictFeatures (s: KPtr) : bool =
    kRd64 s (VIO_DEVID * 1<bytes>) = 16L && kRd64 s (VIO_DEVFEAT * 1<bytes>) &&& VIO_F_VIRGL <> 0L

// Only a reset clears status bits. FEATURES_OK needs a subset of the offer that
// includes VERSION_1 and VIRGL, and DRIVER_OK needs FEATURES_OK.
let private vioStrictStatus (s: KPtr) (value: int) =
    let old = int (kRd64 s (VIO_STATUS * 1<bytes>))
    let offered = kRd64 s (VIO_DEVFEAT * 1<bytes>)
    let accepted = kRd64 s (VIO_DRVFEAT * 1<bytes>)
    let required = VIO_F_VERSION_1 ||| VIO_F_VIRGL
    let mutable next = old ||| (value &&& 0x8F)
    if old &&& VIO_FEATURES_OK = 0 &&
       (next &&& 3 <> 3 || accepted &&& ~~~offered <> 0L || accepted &&& required <> required) then
        next <- next &&& ~~~VIO_FEATURES_OK
    if next &&& VIO_FEATURES_OK = 0 then next <- next &&& ~~~VIO_DRIVER_OK
    kWr64 s (VIO_STATUS * 1<bytes>) (int64 next)

let vioMmioWrite (vm: KPtr) (slot: int) (off: int) (x: int64) =
    let s = vioSlot vm slot
    let xi = int (x &&& hvM32)
    if (int (kRd64 s (VIO_DEVID * 1<bytes>))) = 0 then ()
    elif off = 0x014 then kWr64 s (VIO_DEVFSEL * 1<bytes>) (int64 xi)
    elif off = 0x020 then
        if not (vioStrictFeatures s && vioFeaturesOk s) then vioWriteFeatureWord s x
    elif off = 0x024 then kWr64 s (VIO_DRVFSEL * 1<bytes>) (int64 xi)
    elif off = 0x030 then kWr64 s (VIO_QSEL * 1<bytes>) (int64 xi)
    elif off = 0x038 then
        let q = int (kRd64 s (VIO_QSEL * 1<bytes>))
        if q >= 0 && q < 4 then
            let qq = vioQ s q
            if kRd64 qq 8<bytes> = 0L then kWr64 qq 0<bytes> (int64 xi)
    elif off = 0x044 then
        let q = int (kRd64 s (VIO_QSEL * 1<bytes>))
        if q >= 0 && q < int (kRd64 s (VIO_NQ * 1<bytes>)) then
            let qq = vioQ s q
            let old = int (kRd64 qq 8<bytes>)
            let ready = xi &&& 1
            if old <> ready then
                if ready = 0 then vioQueueDisable vm slot q vioMmioBackendEvent |> ignore
                elif not (vioStrictFeatures s) || vioFeaturesOk s then vioQueueEnable s q
    elif off = 0x050 then vioQueueNotify s xi
    elif off = 0x064 then kWr64 s (VIO_ISR * 1<bytes>) (int64 ((int (kRd64 s (VIO_ISR * 1<bytes>))) &&& ~~~xi))
    elif off = 0x070 then
        if xi = 0 then
            let _ = vioReset vm slot
            ()
        elif vioStrictFeatures s then vioStrictStatus s xi
        else kWr64 s (VIO_STATUS * 1<bytes>) (int64 xi)
    elif off = 0x080 then vioSetQField s 16 1 x
    elif off = 0x084 then vioSetQField s 16 0 x
    elif off = 0x090 then vioSetQField s 24 1 x
    elif off = 0x094 then vioSetQField s 24 0 x
    elif off = 0x0A0 then vioSetQField s 32 1 x
    elif off = 0x0A4 then vioSetQField s 32 0 x
    elif off = 0x100 || off = 0x101 then vioWriteDeviceConfig s (off - 0x100) 1 x
    elif off = 0x104 then vioWriteDeviceConfig s 4 4 x
    else ()

// ============================================================================
// Backend-owned queue view: size, descriptor/available/used IOVAs, last
// available index, worker ticket, ready, and device-owned used index.
// No host pointers persist here.
let BQ_SIZE = 64

let bqNum (bq: KPtr) : int = int (kRd64 bq 0<bytes>)
let bqReady (bq: KPtr) : int = int (kRd64 bq 48<bytes>)

let private dmaRead = GuestDmaDirection.GuestDmaRead
let private dmaWrite = GuestDmaDirection.GuestDmaWrite
let private dmaReadWrite = GuestDmaDirection.GuestDmaReadWrite

[<Struct>]
type private BqDma =
    { View: GuestDmaView
      Iommu: KPtr
      Bdf: int }

let private bqEnter (view: GuestDmaView) (direction: GuestDmaDirection) =
    if not (hvGuestDmaBegin view direction) then { View = noGuestDmaView; Iommu = kptrNull; Bdf = 0 }
    else
        let c = hvGuestDmaIommu view direction
        if not (kIsNull c) then viommuDmaLock c
        { View = view; Iommu = c; Bdf = if kIsNull c then 0 else hvGuestDmaBdf view }

let private bqLeave (dma: BqDma) =
    if not (kIsNull dma.Iommu) then viommuDmaUnlock dma.Iommu
    hvGuestDmaEnd dma.View

let private bqTicket (bq: KPtr) = hvGuestDmaReadView bq 40<bytes>

let private bqSpan (dma: BqDma) (iova: GuestIOVA) =
    let leaf = if kIsNull dma.Iommu then 0x200000L else 4096L
    (leaf - (int64 iova &&& (leaf - 1L))) * 1L<bytes>

let private bqPa (dma: BqDma) (direction: GuestDmaDirection) (iova: GuestIOVA) =
    if kIsNull dma.Iommu then guestPA (int64 iova)
    else viommuDmaPage dma.Iommu dma.Bdf direction iova

let private bqLeaf (dma: BqDma) (direction: GuestDmaDirection) (iova: GuestIOVA) (len: int64<bytes>) =
    hvGuestDmaHost dma.View direction (bqPa dma direction iova) len

let private bqCheck (dma: BqDma) (direction: GuestDmaDirection) (iova: GuestIOVA) (len: int64<bytes>) =
    let start = int64 iova
    if start < 0L || len < 0L<bytes> || (len > 0L<bytes> && int64 len - 1L > 0x7FFFFFFFFFFFFFFFL - start) then false
    elif kIsNull dma.Iommu then hvGuestDmaRange dma.View direction (guestPA start) len
    else
        let mutable off = 0L<bytes>
        let mutable valid = true
        // Check zero-length addresses too; no access can launder an unmapped IOVA.
        let mutable more = true
        while more && valid do
            let at = iova + int64 off * 1L<guestiova>
            let n = min (len - off) (bqSpan dma at)
            valid <-
                if n = 0L<bytes> then hvGuestDmaRange dma.View direction (bqPa dma direction at) n
                else not (kIsNull (bqLeaf dma direction at n))
            off <- off + n
            more <- off < len
        valid

let bqRange (bq: KPtr) (direction: GuestDmaDirection) (iova: GuestIOVA) (len: int64<bytes>) =
    let dma = bqEnter (bqTicket bq) direction
    if dma.View = noGuestDmaView then false
    else
        let ok = bqCheck dma direction iova len
        bqLeave dma
        ok

// Preflight the complete span before moving bytes. For remapped devices the
// same lock protects translation through the last RAM access, so an UNMAP
// cannot race the check or redirect part of the operation.
let bqCopy (bq: KPtr) (iova: GuestIOVA) (buf: KPtr) (len: int<bytes>) (direction: GuestDmaDirection) =
    if len < 0<bytes> || (direction <> dmaRead && direction <> dmaWrite) then false
    else
        let dma = bqEnter (bqTicket bq) direction
        if dma.View = noGuestDmaView then false
        else
            let bytes = int64 len * 1L<bytes>
            let ok =
                if len > 0<bytes> && bytes <= bqSpan dma iova then
                    let p = bqLeaf dma direction iova bytes
                    if kIsNull p then false
                    else
                        if direction = dmaWrite then kCopy p buf len else kCopy buf p len
                        true
                elif not (bqCheck dma direction iova bytes) then false
                else
                    let mutable done_ = 0<bytes>
                    let mutable valid = true
                    while done_ < len && valid do
                        let at = iova + int64 done_ * 1L<guestiova>
                        let n = min (len - done_) (int (bqSpan dma at) * 1<bytes>)
                        let p = bqLeaf dma direction at (int64 n * 1L<bytes>)
                        if kIsNull p then valid <- false
                        else
                            if direction = dmaWrite then kCopy p (kAdd buf done_) n
                            else kCopy (kAdd buf done_) p n
                            done_ <- done_ + n
                    valid
            bqLeave dma
            ok

// Validate one span of a managed-array transfer, leaf by leaf, moving its
// bytes only when commit is set. Host pointers never outlive one leaf and the
// array is reopened by index, so a collection may move it.
let private bqArraySpan (dma: BqDma) (direction: GuestDmaDirection) (data: byte[]) (commit: bool) (address: int64) (offset: int) (count: int) : bool =
    if address < 0L || offset < 0 || count <= 0 || offset > data.Length - count ||
       int64 count - 1L > 0x7FFFFFFFFFFFFFFFL - address then false
    else
        let mutable moved = 0
        let mutable valid = true
        while moved < count && valid do
            let at = guestIOVA (address + int64 moved)
            let n = int (min (int64 (count - moved) * 1L<bytes>) (bqSpan dma at))
            let p = bqLeaf dma direction at (int64 n * 1L<bytes>)
            if kIsNull p then valid <- false
            else
                if commit then
                    if direction = dmaWrite then kCopyArrayBytes p data (offset + moved) n
                    else
                        let mutable i = 0
                        while i < n do
                            data.[offset + moved + i] <- byte (kRd8 p (i * 1<bytes>))
                            i <- i + 1
                moved <- moved + n
        valid

// Batched bqCopy between guest memory and one managed array. walk must yield
// the same (IOVA, array offset, length) spans on both calls and stop when the
// visitor returns false. Every leaf is checked before the first byte moves,
// under the one scope that also covers the copy.
let bqTransferArray (bq: KPtr) (direction: GuestDmaDirection) (data: byte[]) (walk: (int64 -> int -> int -> bool) -> bool) : bool =
    if direction <> dmaRead && direction <> dmaWrite then false
    else
        let dma = bqEnter (bqTicket bq) direction
        if dma.View = noGuestDmaView then false
        else
            let ok =
                walk (fun address offset count -> bqArraySpan dma direction data false address offset count) &&
                walk (fun address offset count -> bqArraySpan dma direction data true address offset count)
            bqLeave dma
            ok

let bqRead (bq: KPtr) (iova: GuestIOVA) (n: int) =
    if n <> 1 && n <> 2 && n <> 4 && n <> 8 then struct (false, 0L)
    else
        let dma = bqEnter (bqTicket bq) dmaRead
        if dma.View = noGuestDmaView then struct (false, 0L)
        else
            let bytes = int64 n * 1L<bytes>
            let result =
                if bytes <= bqSpan dma iova then
                    let p = bqLeaf dma dmaRead iova bytes
                    if kIsNull p then struct (false, 0L)
                    elif n = 1 then struct (true, int64 (kRd8 p 0<bytes>))
                    elif n = 2 then struct (true, int64 (kRd16 p 0<bytes>))
                    elif n = 4 then struct (true, int64 (kRd32 p 0<bytes>) &&& 0xFFFFFFFFL)
                    else struct (true, kRd64 p 0<bytes>)
                elif not (bqCheck dma dmaRead iova bytes) then struct (false, 0L)
                else
                    let mutable value = 0L
                    let mutable i = 0
                    while i < n do
                        let p = bqLeaf dma dmaRead (iova + int64 i * 1L<guestiova>) 1L<bytes>
                        value <- value ||| (int64 (kRd8 p 0<bytes>) <<< (i * 8))
                        i <- i + 1
                    struct (true, value)
            bqLeave dma
            result

let bqWrite (bq: KPtr) (iova: GuestIOVA) (n: int) (value: int64) =
    if n <> 1 && n <> 2 && n <> 4 && n <> 8 then false
    else
        let dma = bqEnter (bqTicket bq) dmaWrite
        if dma.View = noGuestDmaView then false
        else
            let bytes = int64 n * 1L<bytes>
            let ok =
                if bytes <= bqSpan dma iova then
                    let p = bqLeaf dma dmaWrite iova bytes
                    if kIsNull p then false
                    else
                        if n = 1 then kWr8 p 0<bytes> (int value)
                        elif n = 2 then kWr16 p 0<bytes> (int value)
                        elif n = 4 then kWr32 p 0<bytes> (int value)
                        else kWr64 p 0<bytes> value
                        true
                elif not (bqCheck dma dmaWrite iova bytes) then false
                else
                    let mutable i = 0
                    while i < n do
                        let p = bqLeaf dma dmaWrite (iova + int64 i * 1L<guestiova>) 1L<bytes>
                        kWr8 p 0<bytes> (int (value >>> (i * 8)))
                        i <- i + 1
                    true
            bqLeave dma
            ok

let bqSetup (bq: KPtr) (m: int) =
    if msgSize m = VIO_SETUP_SIZE then
        let p = msgPayloadK m
        let view = hvGuestDmaReadView p 40<bytes>
        let dma = bqEnter view dmaReadWrite
        if dma.View <> noGuestDmaView then
            let count = kRd64 p 8<bytes>
            let desc = kRd64 p 16<bytes>
            let avail = kRd64 p 24<bytes>
            let used = kRd64 p 32<bytes>
            let ok = count > 0L && count <= 32768L && count &&& (count - 1L) = 0L &&
                     desc &&& 15L = 0L && avail &&& 1L = 0L && used &&& 3L = 0L &&
                     bqCheck dma dmaRead (guestIOVA desc) (count * 16L<bytes>) &&
                     bqCheck dma dmaRead (guestIOVA avail) (6L<bytes> + count * 2L<bytes>) &&
                     bqCheck dma dmaWrite (guestIOVA used) (6L<bytes> + count * 8L<bytes>)
            bqLeave dma
            kZero bq (BQ_SIZE * 1<bytes>)
            if ok then
                kWr64 bq 0<bytes> count
                kWr64 bq 8<bytes> desc
                kWr64 bq 16<bytes> avail
                kWr64 bq 24<bytes> used
                hvGuestDmaWriteView bq 40<bytes> view
                kWr64 bq 48<bytes> 1L

// A published index alone does not make a queue runnable. The next slot
// may be unmapped, in which case the worker must await a new guest kick.
let private bqNext (bq: KPtr) consume : int =
    if bqReady bq = 0 then -1
    else
        let dma = bqEnter (bqTicket bq) dmaRead
        if dma.View = noGuestDmaView then -1
        else
            let avail = guestIOVA (kRd64 bq 16<bytes>)
            let last = int (kRd64 bq 32<bytes>)
            let num = bqNum bq
            let index = bqLeaf dma dmaRead (avail + 2L<guestiova>) 2L<bytes>
            let mutable result = -1
            if not (kIsNull index) then
                let pending = (kRd16 index 0<bytes> - last) &&& 0xFFFF
                if pending > 0 && pending <= num then
                    let at = avail + int64 (4 + (last &&& (num - 1)) * 2) * 1L<guestiova>
                    let entry = bqLeaf dma dmaRead at 2L<bytes>
                    if not (kIsNull entry) then
                        if not consume then result <- 1
                        else
                            let head = kRd16 entry 0<bytes>
                            kWr64 bq 32<bytes> (int64 ((last + 1) &&& 0xFFFF))
                            if head < num then result <- head
            bqLeave dma
            result

let bqPop bq = bqNext bq true
let bqHasWork bq = if bqNext bq false = 1 then 1 else 0

// Snapshot one split-ring descriptor while its translation is pinned.
let bqDesc (bq: KPtr) (i: int) =
    let denied = struct (false, 0L<guestiova>, 0<bytes>, 0, 0)
    if i < 0 || i >= bqNum bq then denied
    else
        let dma = bqEnter (bqTicket bq) dmaRead
        if dma.View = noGuestDmaView then denied
        else
            let at = guestIOVA (kRd64 bq 8<bytes> + int64 i * 16L)
            let p = bqLeaf dma dmaRead at 16L<bytes>
            let result =
                if kIsNull p then denied
                else
                    let tail = kRd32 p 12<bytes>
                    struct (true, guestIOVA (kRd64 p 0<bytes>), kRd32 p 8<bytes> * 1<bytes>,
                            tail &&& 0xFFFF, (tail >>> 16) &&& 0xFFFF)
            bqLeave dma
            result

let bqPush (bq: KPtr) (head: int) (len: int) =
    if head < 0 || head >= bqNum bq then false
    else
        let dma = bqEnter (bqTicket bq) dmaWrite
        if dma.View = noGuestDmaView then false
        else
            let used = guestIOVA (kRd64 bq 24<bytes>)
            let idx = int (kRd64 bq 56<bytes>)
            let e = used + int64 (4 + (idx &&& (bqNum bq - 1)) * 8) * 1L<guestiova>
            let index = bqLeaf dma dmaWrite (used + 2L<guestiova>) 2L<bytes>
            let ep = bqLeaf dma dmaWrite e 4L<bytes>
            let lp = bqLeaf dma dmaWrite (e + 4L<guestiova>) 4L<bytes>
            let ok = not (kIsNull index || kIsNull ep || kIsNull lp)
            if ok then
                kWr32 ep 0<bytes> head
                kWr32 lp 0<bytes> len
                cpuMfence ()
                let next = (idx + 1) &&& 0xFFFF
                kWr16 index 0<bytes> next
                kWr64 bq 56<bytes> (int64 next)
            bqLeave dma
            ok

// VRING_USED_F_NO_NOTIFY on/off
let bqNoNotify (bq: KPtr) (on: int) =
    if bqReady bq = 1 && bqWrite bq (guestIOVA (kRd64 bq 24<bytes>)) 2 (int64 on) then cpuMfence ()

// Bounded descriptor-chain byte gather/scatter helpers using a caller-owned
// DMA bounce buffer (no host pointers retained, strict direction ordering,
// cycle limit = bqNum, and total byte cap prevents guest-driven OOM).
let private vioCopyOutChunked (bq: KPtr) (iova: GuestIOVA) (len: int) (bounce: KPtr) (bounceCap: int) (dst: byte[]) (dstOff: int) : bool =
    let mutable done_ = 0
    let mutable ok = true
    while ok && done_ < len do
        let take = min (len - done_) bounceCap
        if not (bqCopy bq (iova + int64 done_ * 1L<guestiova>) bounce (take * 1<bytes>) dmaRead) then
            ok <- false
        else
            for i = 0 to take - 1 do
                dst.[dstOff + done_ + i] <- byte (kRd8 bounce (i * 1<bytes>))
            done_ <- done_ + take
    ok

let private vioCopyInChunked (bq: KPtr) (iova: GuestIOVA) (len: int) (bounce: KPtr) (bounceCap: int) (src: byte[]) (srcOff: int) : bool =
    let mutable done_ = 0
    let mutable ok = true
    while ok && done_ < len do
        let take = min (len - done_) bounceCap
        for i = 0 to take - 1 do
            kWr8 bounce (i * 1<bytes>) (int src.[srcOff + done_ + i])
        if not (bqCopy bq (iova + int64 done_ * 1L<guestiova>) bounce (take * 1<bytes>) dmaWrite) then
            ok <- false
        else
            done_ <- done_ + take
    ok

// Gather a purely readable descriptor chain (e.g. virtio-vsock TX).
// Returns total bytes copied, or -1 on malformed/oversized/mixed chain.
let vioReadChainBytes (bq: KPtr) (head: int) (bounce: KPtr) (bounceCap: int) (dst: byte[]) (maxBytes: int) : int =
    if bounceCap <= 0 || maxBytes < 0 || maxBytes > dst.Length then -1
    else
        let limit = min 256 (bqNum bq)
        let mutable d = head
        let mutable walked = 0
        let mutable copied = 0
        let mutable ok = true
        while ok && d >= 0 && walked < limit do
            let struct (valid, iova, len, flags, next) = bqDesc bq d
            let n = int len
            if not valid || flags &&& ~~~3 <> 0 || flags &&& 2 <> 0 || n < 0 || n > maxBytes - copied then
                ok <- false
            elif n > 0 && not (vioCopyOutChunked bq iova n bounce bounceCap dst copied) then
                ok <- false
            else
                copied <- copied + n
                walked <- walked + 1
                if flags &&& 1 = 0 then d <- -1
                else
                    d <- next
                    if d >= bqNum bq then ok <- false
        if ok && d < 0 then copied else -1

// Gather the readable prefix of a bidirectional chain (e.g. virtio-fs FUSE).
// Returns struct (ok, reqLen, writeStartDesc, walkedSoFar). If there are no
// writable descriptors (e.g. FUSE_FORGET), writeStartDesc is -1.
let vioReadChainPrefix (bq: KPtr) (head: int) (bounce: KPtr) (bounceCap: int) (dst: byte[]) (maxBytes: int) =
    if bounceCap <= 0 || maxBytes < 0 || maxBytes > dst.Length then struct (false, 0, -1, 0)
    else
        let limit = min 256 (bqNum bq)
        let mutable d = head
        let mutable walked = 0
        let mutable copied = 0
        let mutable writeStart = -1
        let mutable ok = true
        let mutable reading = true
        while ok && reading && d >= 0 && walked < limit do
            let struct (valid, iova, len, flags, next) = bqDesc bq d
            let n = int len
            if not valid || flags &&& ~~~3 <> 0 || n < 0 then
                ok <- false
            elif flags &&& 2 <> 0 then
                writeStart <- d
                reading <- false
            elif n > maxBytes - copied then
                ok <- false
            else
                if n > 0 && not (vioCopyOutChunked bq iova n bounce bounceCap dst copied) then
                    ok <- false
                else
                    copied <- copied + n
                    walked <- walked + 1
                    if flags &&& 1 = 0 then d <- -1
                    else
                        d <- next
                        if d >= bqNum bq then ok <- false
        if ok && (not reading || d < 0) then struct (true, copied, writeStart, walked)
        else struct (false, 0, -1, walked)

// Scatter src[0..len-1] into a purely writable descriptor chain starting at
// startDesc. Preflights full capacity so a short or mixed chain never writes
// partial/truncated frames. Returns bytes written, or 0 on rejection.
let vioWriteChainFrom (bq: KPtr) (startDesc: int) (startWalked: int) (bounce: KPtr) (bounceCap: int) (src: byte[]) (len: int) : int =
    if startDesc < 0 || bounceCap <= 0 || len < 0 || len > src.Length then 0
    else
        let limit = min 256 (bqNum bq)
        // Preflight pass: validate writable-only, no cycles, and capacity >= len.
        let mutable d = startDesc
        let mutable walked = startWalked
        let mutable cap = 0L
        let mutable ok = true
        while ok && d >= 0 && walked < limit do
            let struct (valid, iova, dlen, flags, next) = bqDesc bq d
            if not valid || flags &&& ~~~3 <> 0 || flags &&& 2 = 0 || dlen < 0<bytes> ||
               not (bqRange bq dmaWrite iova (int64 dlen * 1L<bytes>)) then
                ok <- false
            else
                cap <- cap + int64 dlen
                walked <- walked + 1
                if flags &&& 1 = 0 then d <- -1
                else
                    d <- next
                    if d >= bqNum bq then ok <- false
        if not ok || d >= 0 || cap < int64 len then 0
        else
            let mutable cur = startDesc
            let mutable written = 0
            let mutable step = startWalked
            while ok && cur >= 0 && written < len && step < limit do
                let struct (valid, iova, dlen, flags, next) = bqDesc bq cur
                if not valid then ok <- false
                else
                    let take = min (int dlen) (len - written)
                    if take > 0 && not (vioCopyInChunked bq iova take bounce bounceCap src written) then
                        ok <- false
                    else
                        written <- written + take
                        step <- step + 1
                        cur <- if flags &&& 1 = 0 then -1 else next
            if ok && written = len then written else 0

let vioWriteChainBytes (bq: KPtr) (head: int) (bounce: KPtr) (bounceCap: int) (src: byte[]) (len: int) : int =
    vioWriteChainFrom bq head 0 bounce bounceCap src len

// ============================================================================
// virtio-console backend proc (device 3, single port: rx q0, tx q1)
// Guest hvc0 output goes to our log as "[H<vm>] ..." lines.
// ============================================================================

let hvConLine (lb: KPtr) (vmId: int) =
    let n = (int (kRd64 lb (0 * 1<bytes>)))
    if n > 0 then
        putcLineAcquire ()
        putc 91
        putc 72
        putd vmId
        putc 93
        putc 32
        let mutable i = 0
        while i < n do
            let c = kRd8 lb ((8 + i) * 1<bytes>)
            if c >= 32 && c < 127 then putc c else putc 46
            i <- i + 1
        putc 13
        putc 10
        putcLineRelease ()
        kWr64 lb (0 * 1<bytes>) (int64 0)

let hvConByte (lb: KPtr) (vmId: int) (c: int) =
    if c = 10 then hvConLine lb vmId
    elif c = 13 then ()
    else
        let n = (int (kRd64 lb (0 * 1<bytes>)))
        if n >= 240 then hvConLine lb vmId
        let n2 = (int (kRd64 lb (0 * 1<bytes>)))
        kWr8 lb ((8 + n2) * 1<bytes>) c
        kWr64 lb (0 * 1<bytes>) (int64 (n2 + 1))

type private HvConTx = {
    mutable head: int
    mutable desc: int
    mutable walked: int
    mutable offset: int<bytes>
}

// Charge bytes as well as descriptors: even a single long chain must give
// DISABLE, RESET and EXIT a chance to run. The cursor never holds a GPA view.
let private hvConTx (bq: KPtr) (scratch: KPtr) (tx: HvConTx) (consume: KPtr -> int<bytes> -> unit) =
    let mutable budget = 512
    let mutable used = false
    while budget > 0 do
        if tx.head < 0 then
            tx.head <- bqPop bq
            tx.desc <- tx.head
            tx.walked <- 0
            tx.offset <- 0<bytes>
        if tx.head < 0 then budget <- 0
        else
            let struct (valid, iova, len, flags, next) = bqDesc bq tx.desc
            let count =
                if valid && flags &&& ~~~1 = 0 && tx.offset < len &&
                   (tx.offset > 0<bytes> || bqRange bq dmaRead iova (int64 len * 1L<bytes>)) then
                    min (len - tx.offset) (budget * 1<bytes>)
                else 0<bytes>
            let copied =
                count > 0<bytes> &&
                bqCopy bq (iova + int64 tx.offset * 1L<guestiova>) scratch count dmaRead
            if copied then
                consume scratch count
                tx.offset <- tx.offset + count
            budget <- budget - max 1 (int count)
            if not copied || tx.offset = len then
                tx.walked <- tx.walked + 1
                if valid && flags &&& 1 <> 0 && next < bqNum bq && tx.walked < bqNum bq then
                    tx.desc <- next
                    tx.offset <- 0<bytes>
                else
                    used <- bqPush bq tx.head 0 || used
                    tx.head <- -1
    used

let hvConProc (ring: int) (vmmRing: int) (slot: int) (vmId: int) =
    let page = pageAllocK ()
    if not (kIsNull page) then
        kZero page (4096 * 1<bytes>)
        let rxq = page
        let txq = kAdd page (BQ_SIZE * 1<bytes>)
        let lb = kAdd page 1024<bytes>
        let scratch = kAdd page 1280<bytes>
        let tx = { head = -1; desc = 0; walked = 0; offset = 0<bytes> }
        let logBytes p n =
            let mutable j = 0<bytes>
            while j < n do
                hvConByte lb vmId (kRd8 p j)
                j <- j + 1<bytes>
        let command = Recv ring
        let work = Choose (command, Always 0)
        let mutable pending = false
        let mutable paused = 0
        vioBackendSend vmmRing slot VIO_CODE_READY
        let mutable running = true
        while running do
            let x = syncUntil (if pending && paused = 0 then work else command) deadlineNever
            let m = hvRingUnpack x
            if m <> 0 then
                let q = msgReadI64 m 0
                if q = 0 then bqSetup rxq m
                elif q = 1 then bqSetup txq m
                msgRelease m
            elif vioIsPauseControl x then paused <- vioBackendPause vmmRing slot paused x
            elif x &&& 0xF000 = VIO_CODE_RESET then
                pending <- false
                tx.head <- -1
                kZero page 4096<bytes>
                paused <- paused &&& ~~~VIO_PAUSE_VM
                vioBackendSend vmmRing slot VIO_CODE_RESET_DONE
            elif x &&& 0xF000 = VIO_CODE_DISABLE then
                let q = x &&& 0xFF
                if q = 0 then kZero rxq (BQ_SIZE * 1<bytes>)
                elif q = 1 then
                    pending <- false
                    tx.head <- -1
                    kZero txq (BQ_SIZE * 1<bytes>)
                vioBackendSend vmmRing slot (VIO_CODE_DISABLED ||| (q <<< 4))
            elif x = RING_CLOSED || x &&& 0xF000 = VIO_CODE_EXIT then running <- false
            elif x = (VIO_CODE_NOTIFY ||| 1) then pending <- true
            elif x = 0 then
                bqNoNotify txq 1
                let used = hvConTx txq scratch tx logBytes
                bqNoNotify txq 0
                pending <- tx.head >= 0 || bqHasWork txq = 1
                if used then vioBackendQueuesUsed vmmRing slot 2
                yield_ ()
        pageFreeK page
        vioBackendSend vmmRing slot VIO_CODE_GONE
    else vioBackendSend vmmRing slot VIO_CODE_FAILED

// An opt-in console has its own host application connection and no log
// sink. The composer grants the clipboard and fixed directory entries;
// a guest cannot name a host file, another VM or a reply destination.
type HvAgentSlotGrant = { Bound: int<bytes>; Seed: string; Input: string }
type HvAgentTest = {
    Guest: int
    TokenBase: int
    ProbeBase: int
    Clipboard: HvAgentSlotGrant
    Exchange: HvAgentSlotGrant
    Readme: string
}

// A real desktop never executes the acceptance script or receives its
// fixtures. HvAgentDesktop true permits only explicit one-shot offers and
// pastes; false permits only the isolated document (slot 2) exchange.
type HvAgentGrant = HvAgentProof of HvAgentTest | HvAgentDesktop of bool

let hvExchangeLimit = 1016<bytes>
let hvExchangeSync = 20<vmop>
let hvExchangeAwait = 25<vmop>
// (op, pending request ID, frozen text or zero to cancel, 0)
let hvPasteDeliver = 26<vmop>
// Explicit paste mode follows this word with (kind, grant or zero, request
// ID): 1 offer, 2 sensitive offer, 3 paste request.
let hvExchangeReady = 5
let hvExchangeImported = 1
let hvExchangeSame = 2
let hvExchangeChanged = 3
let hvExchangeConfirmed = 4

let hvAgentMoveServer (server: VmServer) child transferable =
    let recv = endpointMoveRecv server.Commands child transferable
    let send = endpointMoveSend server.Responses child transferable
    if recv = 0L<recvendpoint> || send = 0L<sendendpoint> then None
    else Some { Commands = recv; Responses = send }

let private agentMaxPayload = 1029<bytes>
let private agentLastStep = 40
let private agentDone = -1
let private agentFailed = -2

// Stream frame: little-endian payload length, opcode, u32 request ID, body.
// Replies set opcode bit 7; their body begins with a status code. The only
// unsolicited frame is the exact (opcode=0, id=0, empty) ready record.
type private HvAgentSession = {
    Grant: HvAgentGrant
    Paste: bool
    mutable Pending: int // the one paste request the host may still answer
    Shadow: KPtr
    mutable ExchangeSlot: int
    mutable ImportSize: int<bytes>
    mutable Unconfirmed: int
    mutable Verify: bool
    Incoming: KPtr
    Outgoing: KPtr
    mutable Step: int
    mutable Serial: int
    mutable InCount: int<bytes>
    mutable FrameSize: int<bytes>
    mutable OutSize: int<bytes>
    mutable Sent: int<bytes>
    mutable Expiry: Deadline
    mutable Due: Deadline
    mutable ExpectCode: int
    mutable ExpectData: string
    mutable Client: int<vmop>
}

let private hvAgentLog s ok =
    putcLineAcquire ()
    putS "[HV-AGENT] guest="
    match s.Grant with HvAgentProof test -> putd test.Guest | HvAgentDesktop _ -> putS "desktop"
    if ok then putS " PASS\n"
    else
        putS " FAIL step="; putd s.Step; nl ()
    putcLineRelease ()

let private hvAgentReply port value =
    match port with
    | Some server -> vmReply server value |> ignore
    | None -> ()

let private hvAgentComplete s =
    s.Pending <- 0
    if s.Paste then
        kZero s.Incoming (4<bytes> + agentMaxPayload)
        kZero s.Outgoing (4<bytes> + agentMaxPayload)
    s.Client <- 0<vmop>
    s.OutSize <- 0<bytes>
    s.InCount <- 0<bytes>
    s.FrameSize <- 4<bytes>
    s.Expiry <- deadlineNever
    s.Due <- deadlineNever

let private hvAgentAbort s port value =
    if s.Client <> 0<vmop> then hvAgentReply port value
    hvAgentComplete s

let private hvAgentFail s port =
    hvAgentLog s false
    hvAgentAbort s port vmFailed
    s.Step <- agentFailed

let private hvAgentRequest s op body code data =
    let p = s.Outgoing
    s.Serial <- s.Serial + 1
    kWr32 p 0<bytes> (5 + body)
    kWr8 p 4<bytes> op
    kWr32 p 5<bytes> s.Serial
    s.OutSize <- (9 + body) * 1<bytes>
    s.Sent <- 0<bytes>
    s.Due <- deadlineNever
    s.ExpectCode <- code
    s.ExpectData <- data

// Request IDs authorize pastes, so they never wrap or restart.
let private agentLastSerial = 0x7FFFFFFF

let private hvAgentWatch s port =
    if s.Paste && s.Serial = agentLastSerial then hvAgentFail s port
    else hvAgentRequest s (if s.Paste then 10 else 8) 0 0 ""

let private hvAgentApp s op =
    if op = vmAppStart then
        kWr8 s.Outgoing 9<bytes> 1 // fixed allowlisted program
        hvAgentRequest s 1 1 0 ""
    else hvAgentRequest s (if op = vmAppStop then 3 else 2) 0 0 ""

let private hvAgentTransfer s (test: HvAgentTest) slot index =
    let scope = if slot = 1 then test.Clipboard else test.Exchange
    let local = test.TokenBase + (slot - 1) * 4
    let foreign = test.ProbeBase + (slot - 1) * 4
    let p = s.Outgoing
    let grant token direction code =
        kWr32 p 9<bytes> token
        kWr8 p 13<bytes> slot
        kWr8 p 14<bytes> direction
        kWr16 p 15<bytes> (int scope.Bound)
        hvAgentRequest s 4 8 code ""
    let get token code data =
        kWr32 p 9<bytes> token
        hvAgentRequest s 6 4 code data
    let put token code =
        kWr32 p 9<bytes> token
        let n = vmPutStrAtRaw (kAdd p 13<bytes>) scope.Input
        hvAgentRequest s 5 (4 + n) code ""
    // There is a live local grant when a foreign token is attempted.
    // Rejected input must not disturb that grant or replace the seed.
    match index with
    | 0 -> grant local 2 0
    | 1 -> get foreign 2 ""
    | 2 -> put local 2
    | 3 -> get local 0 scope.Seed
    | 4 -> get local 2 ""
    | 5 -> grant (local + 1) 1 0
    | 6 -> put (foreign + 1) 2
    | 7 -> put (local + 1) 0
    | 8 -> put (local + 1) 2
    | 9 -> grant (local + 2) 2 0
    | 10 -> get (local + 2) 0 scope.Input
    | 11 -> grant (local + 3) 2 0
    | 12 ->
        kWr32 p 9<bytes> (local + 3)
        hvAgentRequest s 7 4 0 ""
    | 13 -> get (local + 3) 2 ""
    | _ -> grant (local + 3) 2 2

let private hvAgentReadme s (test: HvAgentTest) =
    let p = s.Outgoing
    let token = test.TokenBase + 8
    kWr32 p 9<bytes> token
    match s.Step with
    | 36 | 38 ->
        kWr8 p 13<bytes> 3
        kWr8 p 14<bytes> (if s.Step = 36 then 1 else 2)
        kWr16 p 15<bytes> 64
        hvAgentRequest s 4 8 (if s.Step = 36 then 2 else 0) ""
    | 37 ->
        kWr8 p 13<bytes> 0
        hvAgentRequest s 5 5 2 ""
    | 39 -> hvAgentRequest s 6 4 0 test.Readme
    | _ -> hvAgentRequest s 6 4 2 ""

let private hvAgentSchedule s test =
    if s.Step = 2 then hvAgentApp s vmAppStart
    elif s.Step = 3 then
        kWr32 s.Outgoing 9<bytes> 0
        hvAgentRequest s 9 4 0 "" // WAIT_PROGRESS after zero
    elif s.Step = 4 then hvAgentApp s vmAppStop
    elif s.Step <= 5 then hvAgentApp s vmAppStatus
    elif s.Step > 35 then hvAgentReadme s test
    else
        let index = s.Step - 6
        hvAgentTransfer s test (1 + index / 15) (index % 15)

let private hvAgentMatches (p: KPtr) n (value: string) =
    let size = strByteLen value
    let mutable ok = n = size
    let mutable i = 0<bytes>
    while ok && i < size do
        ok <- kRd8 p i = strByteAt value (int i)
        i <- i + 1<bytes>
    ok

// One host transaction at a time. A request contains the current bytes
// of exactly one delegated blob. Compare to the last successful transfer:
// a host edit wins; otherwise read back the Linux selection/file. A reset
// clears both snapshots so the next session imports the current host data.
let private hvExchangeShadow s = kAdd s.Shadow ((s.ExchangeSlot - 1) * 1024<bytes>)

let private hvExchangeBegin s (server: VmServer) word =
    let struct (received, slot, handle, _) = endpointTryRead3 server.Commands
    let input = if received = 1 then bufFrozenReceive server.Commands handle else noFrozenBuf
    let n = bufFrozenLength input * 1<bytes>
    let p = s.Outgoing
    let staging = kAdd s.Shadow 2048<bytes>
    // Slot 1, the clipboard, is never synchronized.
    if word <> int hvExchangeSync || slot <> 2 ||
       n <= 0<bytes> || n > hvExchangeLimit || not (bufFrozenCopyOut input 0<bytes> staging n) then
        vmReply server vmDenied |> ignore
    elif s.Step <> agentDone then vmReply server (if s.Step = agentFailed then vmFailed else vmBadState) |> ignore
    else
        s.Client <- hvExchangeSync
        s.ExchangeSlot <- slot
        let prev = hvExchangeShadow s
        let changed = kRd32 prev 0<bytes> <> int n || not (kEq (kAdd prev 4<bytes>) staging n)
        s.ImportSize <- if changed then n else 0<bytes>
        kWr32 p 9<bytes> (s.Serial + 1)
        kWr8 p 13<bytes> slot
        kWr8 p 14<bytes> (if changed then 1 else 2)
        kWr16 p 15<bytes> (int hvExchangeLimit)
        hvAgentRequest s 4 8 0 ""
        s.Expiry <- deadlineInMs 5000L<ms>
    bufFrozenRelease input

let private hvExchangeFrame s port op code n =
    let p = s.Outgoing
    let prev = hvExchangeShadow s
    let data = kAdd s.Incoming 10<bytes>
    let bit = 1 <<< s.ExchangeSlot
    let snapshot src size =
        kWr32 prev 0<bytes> (int size)
        kCopy (kAdd prev 4<bytes>) src size
    if code <> 0 then
        if (op = 133 || op = 134) && n = 0<bytes> && code <= 5 then
            // A rejected transfer (e.g. oversized X11 selection) leaves
            // the token live. Revoke it before trying this direction again.
            hvAgentRequest s 7 4 0 ""
        else hvAgentFail s port
    elif op <> 134 && n <> 0<bytes> then hvAgentFail s port
    elif op = 132 then
        if s.ImportSize = 0<bytes> then hvAgentRequest s 6 4 0 ""
        else
            kCopy (kAdd p 13<bytes>) (kAdd s.Shadow 2048<bytes>) s.ImportSize
            hvAgentRequest s 5 (4 + int s.ImportSize) 0 ""
    elif op = 133 then
        snapshot (kAdd p 13<bytes>) s.ImportSize
        s.Unconfirmed <- s.Unconfirmed &&& ~~~bit
        hvAgentAbort s port hvExchangeImported
    elif op = 135 || (op = 134 && n = 0<bytes>) then hvAgentAbort s port vmDenied
    elif op <> 134 || n > hvExchangeLimit then hvAgentFail s port
    elif kRd32 prev 0<bytes> = int n && kEq (kAdd prev 4<bytes>) data n then
        // A GET means the fresh host read matched the shadow. Its reply
        // now independently confirms that Linux still sees those same bytes.
        let first = s.Unconfirmed &&& bit <> 0
        s.Unconfirmed <- s.Unconfirmed &&& ~~~bit
        hvAgentAbort s port (if first then hvExchangeConfirmed else hvExchangeSame)
    else
        let h = bufAllocPrivate n
        if h <> 0 then kCopy (bufAddrPtr h) data n
        let grant = if h = 0 then noFrozenBuf else bufFreeze h
        let sent =
            match port with
            | Some server when grant <> noFrozenBuf ->
                bufFrozenSend4 server.Responses hvExchangeChanged s.ExchangeSlot grant 0
            | _ -> false
        if grant <> noFrozenBuf then bufFrozenRelease grant
        elif h <> 0 then bufRelease h
        if sent then
            snapshot data n
            s.Unconfirmed <- s.Unconfirmed ||| bit
            s.Verify <- true
            hvAgentComplete s
        else hvAgentFail s port

// Any command consumes the pending request, even one that is then refused.
// The staged text lives only in Outgoing, until hvAgentComplete wipes it.
let private hvPasteBegin s (server: VmServer) word =
    let struct (received, token, handle, extra) = endpointTryRead3 server.Commands
    let input = if received = 1 then bufFrozenReceive server.Commands handle else noFrozenBuf
    let n = if handle = 0 then 0<bytes> else bufFrozenLength input * 1<bytes>
    let pending = s.Pending
    s.Pending <- 0
    if received <> 1 || word <> int hvPasteDeliver || extra <> 0 || pending = 0 || token <> pending ||
       s.Step <> agentDone || s.Serial = agentLastSerial || n > hvExchangeLimit ||
       (handle <> 0 && (n <= 0<bytes> || not (bufFrozenCopyOut input 0<bytes> (kAdd s.Outgoing 13<bytes>) n))) then
        vmReply server (if s.Step = agentFailed then vmFailed else vmDenied) |> ignore
    else
        s.Client <- hvPasteDeliver
        kWr32 s.Outgoing 9<bytes> pending
        hvAgentRequest s 11 (4 + int n) 0 ""
        s.Expiry <- deadlineInMs 5000L<ms>
    bufFrozenRelease input

let private hvPasteOffer (server: VmServer) kind serial data n =
    let h = bufAllocPrivate n
    if h = 0 then false
    else
        kCopy (bufAddrPtr h) data n
        let grant = bufFreeze h
        if grant = noFrozenBuf then
            kZero (bufAddrPtr h) n
            bufRelease h
            false
        else
            let sent = bufFrozenSend4 server.Responses hvExchangeReady kind grant serial
            bufFrozenRelease grant
            sent

// The caller has matched the request ID and opcode to the live request.
let private hvPasteFrame s port code n =
    if s.Client = hvPasteDeliver then
        if n = 0<bytes> && (code = 0 || code = 2) then
            hvAgentAbort s port (if code = 0 then hvExchangeImported else vmDenied)
        else hvAgentFail s port
    elif s.Client <> hvExchangeAwait || code <> 0 || n < 1<bytes> || n > hvExchangeLimit + 1<bytes> then
        hvAgentFail s port
    else
        let kind = kRd8 s.Incoming 10<bytes>
        let sent =
            match port with
            | Some server when n = 1<bytes> && kind = 3 ->
                endpointTrySend4 server.Responses hvExchangeReady kind 0 s.Serial = 1
            | Some server when n > 1<bytes> && (kind = 1 || kind = 2) ->
                hvPasteOffer server kind s.Serial (kAdd s.Incoming 11<bytes>) (n - 1<bytes>)
            | _ -> false
        if sent then
            hvAgentComplete s
            if kind = 3 then s.Pending <- s.Serial
        else hvAgentFail s port

// Only the console worker touches this parser. A bad length or transaction
// poisons the session; never scan attacker-chosen bytes for a new header.
let private hvAgentFrame s port =
    let p = s.Incoming
    let op = kRd8 p 4<bytes>
    let id = kRd32 p 5<bytes>
    if s.Step = 0 then
        if s.FrameSize = 9<bytes> && op = 0 && id = 0 then
            match s.Grant with
            | HvAgentDesktop _ ->
                s.Step <- agentDone
                s.Expiry <- deadlineNever
                if s.Client = hvExchangeAwait then hvAgentWatch s port
            | HvAgentProof _ ->
                s.Step <- 1
                s.Expiry <- deadlineInMs 15000L<ms>
                s.Due <- deadlineInMs 0L<ms>
        else hvAgentFail s port
    elif s.OutSize = 0<bytes> || s.Sent <> s.OutSize || s.FrameSize < 10<bytes> ||
         id <> s.Serial || op <> (kRd8 s.Outgoing 4<bytes> ||| 128) then
        hvAgentFail s port
    else
        let code = kRd8 p 9<bytes>
        let n = s.FrameSize - 10<bytes>
        s.OutSize <- 0<bytes>
        if s.Paste then hvPasteFrame s port code n
        elif s.Client = hvExchangeSync then hvExchangeFrame s port op code n
        elif s.Client = hvExchangeAwait then
            if op = 136 && code = 0 && n = 0<bytes> then hvAgentAbort s port hvExchangeReady
            else hvAgentFail s port
        elif s.Client <> 0<vmop> && code >= 1 && code <= 5 && n = 0<bytes> then
            hvAgentAbort s port (if code = 2 then vmDenied elif code = 3 || code = 4 then vmBadState else vmFailed)
        elif code <> s.ExpectCode then hvAgentFail s port
        elif op = 130 || op = 131 || op = 137 then
            if n <> 7<bytes> then hvAgentFail s port
            else
                let state = kRd8 p 10<bytes>
                let progress = int64 (kRd32 p 11<bytes>) &&& 0xFFFFFFFFL
                let exitCode = kRd8 p 15<bytes>
                let reaped = kRd8 p 16<bytes>
                let exited = state = 2 && (exitCode = 143 || exitCode = 137) && reaped = 1
                let idle = state = 0 && progress = 0L && exitCode = 0 && reaped = 0
                let running = state = 1 && exitCode = 0 && reaped = 0
                if s.Client <> 0<vmop> then
                    if exited || (op = 130 && (idle || running)) then
                        let report = int (min progress 0xFFFFFFL) * 8 + reaped * 4 + state
                        hvAgentAbort s port report
                    else hvAgentFail s port
                elif s.Step = 1 && idle then
                    s.Step <- 2
                    s.Due <- deadlineInMs 0L<ms>
                elif s.Step = 3 && running && progress > 0L then
                    s.Step <- 4
                    s.Due <- deadlineInMs 0L<ms>
                elif (s.Step = 4 || s.Step = 5) && exited && progress > 0L then
                    s.Step <- s.Step + 1
                    s.Due <- deadlineInMs 0L<ms>
                else hvAgentFail s port
        elif not (hvAgentMatches (kAdd p 10<bytes>) n s.ExpectData) then hvAgentFail s port
        elif s.Client <> 0<vmop> then hvAgentAbort s port vmAppRunning
        elif s.Step = agentLastStep then
            hvAgentLog s true
            hvAgentComplete s
            s.Step <- agentDone
        else
            s.Step <- s.Step + 1
            s.Due <- deadlineInMs 0L<ms>

let private hvAgentRead s port buf size =
    // The manager bounds guest boot. The transport deadline starts with the
    // first byte, not while Linux is still enumerating PCI devices.
    if s.Step = 0 && s.InCount = 0<bytes> && size > 0<bytes> then
        s.Expiry <- deadlineInMs 15000L<ms>
    let mutable off = 0<bytes>
    while off < size && s.Step <> agentFailed do
        let n = min (size - off) (s.FrameSize - s.InCount)
        kCopy (kAdd s.Incoming s.InCount) (kAdd buf off) n
        off <- off + n
        s.InCount <- s.InCount + n
        if s.InCount = s.FrameSize then
            if s.FrameSize = 4<bytes> then
                let len = kRd32 s.Incoming 0<bytes> * 1<bytes>
                if len < 5<bytes> || len > agentMaxPayload then hvAgentFail s port
                else s.FrameSize <- 4<bytes> + len
            else
                hvAgentFrame s port
                s.InCount <- 0<bytes>
                s.FrameSize <- 4<bytes>

// One bounded writable chain per batch; short buffers split a stream frame.
// Guest-provided lengths never control host allocation or DMA direction.
let private hvAgentWrite s (rxq: KPtr) =
    let head = bqPop rxq
    if head < 0 then struct (false, false, false)
    else
        let mutable count = 0<bytes>
        let mutable desc = head
        let mutable walked = 0
        let mutable more = true
        while more && walked < bqNum rxq && s.Sent + count < s.OutSize do
            let struct (valid, iova, len, flags, next) = bqDesc rxq desc
            if not valid || len < 0<bytes> || flags &&& ~~~1 <> 2 then more <- false
            else
                let n = min len (s.OutSize - s.Sent - count)
                if n > 0<bytes> && bqCopy rxq iova (kAdd s.Outgoing (s.Sent + count)) n dmaWrite then
                    count <- count + n
                elif n > 0<bytes> then more <- false
                more <- more && flags &&& 1 <> 0
                desc <- next
                walked <- walked + 1
        if bqPush rxq head (int count) then
            s.Sent <- s.Sent + count
            struct (true, s.Sent < s.OutSize, false)
        else struct (false, false, true)

let hvAgentConProc ring vmmRing slot grant port =
    bufCapStrict ()
    let bounded scope =
        scope.Bound >= 1<bytes> && scope.Bound <= hvExchangeLimit &&
        strByteLen scope.Seed <= scope.Bound && strByteLen scope.Input <= scope.Bound
    let struct (isDesktop, paste) =
        match grant with
        | HvAgentDesktop explicitPaste -> struct (true, explicitPaste)
        | HvAgentProof _ -> struct (false, false)
    let shadow = if isDesktop && not paste then pageAllocK () else kptrNull
    let valid =
        match grant with
        | HvAgentProof test -> bounded test.Clipboard && bounded test.Exchange && strByteLen test.Readme <= 64<bytes>
        | HvAgentDesktop _ -> (paste || not (kIsNull shadow)) && Option.isSome port
    let page = if valid then pageAllocK () else kptrNull
    if kIsNull page then vioBackendSend vmmRing slot VIO_CODE_FAILED
    else
        kZero page 4096<bytes>
        if not (kIsNull shadow) then kZero shadow pageBytes
        let rxq = page
        let txq = kAdd page (BQ_SIZE * 1<bytes>)
        let scratch = kAdd page 512<bytes>
        let tx = { head = -1; desc = 0; walked = 0; offset = 0<bytes> }
        let s = { Grant = grant; Incoming = kAdd page 1024<bytes>; Outgoing = kAdd page 2112<bytes>
                  Paste = paste; Pending = 0
                  Shadow = shadow; ExchangeSlot = 0; ImportSize = 0<bytes>; Unconfirmed = 0; Verify = false
                  Step = 0; Serial = 0; InCount = 0<bytes>; FrameSize = 4<bytes>; OutSize = 0<bytes>
                  Sent = 0<bytes>
                  Expiry = deadlineNever
                  Due = deadlineNever
                  ExpectCode = 0; ExpectData = ""; Client = 0<vmop> }
        let consume buf size =
            hvAgentRead s port buf size
            if paste then kZero buf size
        let command = Recv ring
        let mutable source = false
        let mutable connected = Option.isSome port
        let client =
            match port with
            | Some server -> Choose (command, Wrap (endpointRecvEvent server.Commands, fun word -> source <- true; word))
            | None -> command
        let work = Choose (command, Always 0)
        let mutable txPending = false
        let mutable rxPending = false
        let mutable paused = 0
        let mutable pauseAt = 0L<us>
        let mutable running = true
        vioBackendSend vmmRing slot VIO_CODE_READY
        while running do
            source <- false
            let busy = paused = 0 && (txPending || (rxPending && s.Sent < s.OutSize))
            let wait =
                if busy then work
                elif paused = 0 && connected && s.Client = 0<vmop> && (s.Step < 0 || isDesktop) then client
                else command
            let limit = if paused = 0 then deadlineEarliest s.Expiry s.Due else deadlineNever
            let x = syncUntil wait limit
            if source then
                if x = ENDPOINT_CLOSED then
                    connected <- false
                    s.Pending <- 0
                elif x = int hvExchangeAwait && isDesktop then
                    s.Pending <- 0
                    if s.Step = agentFailed then hvAgentReply port vmFailed
                    elif s.Verify then
                        s.Verify <- false
                        hvAgentReply port hvExchangeReady
                    else
                        s.Client <- hvExchangeAwait
                        if s.Step = agentDone then
                            hvAgentWatch s port
                            rxPending <- true
                elif x >= 0 && isDesktop then
                    match port with
                    | Some server ->
                        if paste then hvPasteBegin s server x else hvExchangeBegin s server x
                        rxPending <- true
                    | None -> connected <- false
                elif x >= 0 then
                    let op = (x &&& 255) * 1<vmop>
                    let selector = x >>> 8
                    if s.Step = agentFailed then hvAgentReply port vmFailed
                    elif op = vmAppReady && selector = 0 then hvAgentReply port vmAppExited
                    elif selector <> 1 || (op <> vmAppStart && op <> vmAppStatus && op <> vmAppStop) then hvAgentReply port vmDenied
                    else
                        s.Client <- op
                        s.Expiry <- deadlineInMs 5000L<ms>
                        hvAgentApp s op
                        rxPending <- true
            else
                let m = hvRingUnpack x
                if m <> 0 then
                    let q = msgReadI64 m 0
                    if q = 0 then
                        bqSetup rxq m
                        rxPending <- true
                    elif q = 1 then
                        bqSetup txq m
                        txPending <- true
                    msgRelease m
                elif vioIsPauseControl x then
                    let before = paused
                    paused <- vioBackendPause vmmRing slot paused x
                    if before = 0 && paused <> 0 then pauseAt <- nowUs ()
                    elif before <> 0 && paused = 0 then
                        let elapsed = nowUs () - pauseAt
                        s.Expiry <- deadlineNext s.Expiry elapsed
                        s.Due <- deadlineNext s.Due elapsed
                elif x &&& 0xF000 = VIO_CODE_RESET then
                    let watching = s.Client = hvExchangeAwait
                    if watching then hvAgentComplete s else hvAgentAbort s port vmBadState
                    if watching then s.Client <- hvExchangeAwait
                    s.Step <- 0
                    s.Unconfirmed <- 0
                    s.Verify <- false
                    if not (kIsNull shadow) then kZero shadow pageBytes
                    kZero page 4096<bytes>
                    tx.head <- -1
                    txPending <- false
                    rxPending <- false
                    paused <- paused &&& ~~~VIO_PAUSE_VM
                    pauseAt <- nowUs ()
                    vioBackendSend vmmRing slot VIO_CODE_RESET_DONE
                elif x &&& 0xF000 = VIO_CODE_DISABLE then
                    let q = x &&& 0xFF
                    if q = 0 then
                        kZero rxq (BQ_SIZE * 1<bytes>)
                        rxPending <- false
                    elif q = 1 then
                        kZero txq (BQ_SIZE * 1<bytes>)
                        tx.head <- -1
                        txPending <- false
                    if q < 2 && (s.Step > 0 || (s.Step = 0 && s.InCount > 0<bytes>)) then hvAgentFail s port
                    elif q < 2 && s.Step = agentDone then
                        hvAgentAbort s port vmBadState
                        s.Step <- agentFailed
                    vioBackendSend vmmRing slot (VIO_CODE_DISABLED ||| (q <<< 4))
                elif x = RING_CLOSED || x &&& 0xF000 = VIO_CODE_EXIT then
                    hvAgentAbort s port vmBadState
                    running <- false
                elif x = VIO_CODE_NOTIFY then rxPending <- true
                elif x = (VIO_CODE_NOTIFY ||| 1) then txPending <- true
            if running && paused = 0 then
                if deadlinePassed s.Expiry then hvAgentFail s port
                let mutable used = 0
                if txPending then
                    bqNoNotify txq 1
                    if hvConTx txq scratch tx consume then used <- 2
                    if s.Sent < s.OutSize then rxPending <- true
                    bqNoNotify txq 0
                    txPending <- tx.head >= 0 || bqHasWork txq = 1
                if deadlinePassed s.Due then
                    match grant with
                    | HvAgentProof test -> hvAgentSchedule s test
                    | HvAgentDesktop _ -> ()
                    rxPending <- true
                if rxPending && s.Sent < s.OutSize then
                    let struct (published, more, failed) = hvAgentWrite s rxq
                    rxPending <- more
                    if published then used <- used ||| 1
                    if failed then hvAgentFail s port
                vioBackendQueuesUsed vmmRing slot used
                if busy then yield_ ()
        if paste then kZero page 4096<bytes>
        pageFreeK page
        vioBackendSend vmmRing slot VIO_CODE_GONE
    if not (kIsNull shadow) then pageFreeK shadow

// ============================================================================
// virtio-blk backend proc (device 2, one request queue). Backing is either
// private RAM or an explicitly delegated 512-byte block connection.
// ============================================================================

let hvBlkReq (bq: KPtr) (disk: KPtr) (sectors: int) (head: int) : int =
    // header desc: type(u32) reserved(u32) sector(u64)
    let struct (header, hg, hlen, hflags, first) = bqDesc bq head
    if not header || hlen < 16<bytes> || hflags <> 1 then 0
    else
        let struct (typeOk, op) = bqRead bq hg 4
        let struct (sectorOk, sector) = bqRead bq (hg + 8L<guestiova>) 8
        if not typeOk || not sectorOk then 0
        else
            let typ = int op
            let mutable diskOffset =
                if sector < 0L || sector > int64 sectors then -1L
                else sector * 512L
            let mutable status = 0
            let mutable total = 0
            let mutable d = first
            let mutable guard = 0
            let mutable done_ = false
            while not done_ && guard < bqNum bq do
                let struct (valid, iova, len, flags, next) = bqDesc bq d
                let writable = flags &&& 2 <> 0
                if not valid || flags &&& ~~~3 <> 0 || len < 0<bytes> then done_ <- true
                elif flags &&& 1 = 0 then
                    done_ <- true
                    if writable && len >= 1<bytes> && bqWrite bq iova 1 (int64 status) then
                        total <- total + 1
                elif status = 0 then
                    if typ = 0 || typ = 1 then
                        if writable <> (typ = 0) || diskOffset < 0L || int64 len > int64 sectors * 512L - diskOffset then status <- 1
                        else
                            let dp = kAddL disk (diskOffset * 1L<bytes>)
                            if not (bqCopy bq iova dp len (if writable then dmaWrite else dmaRead)) then status <- 1
                            else
                                diskOffset <- diskOffset + int64 len
                                if writable then total <- total + int len
                    elif typ = 8 then
                        let n = min (int len) 20
                        if not writable || not (bqRange bq dmaWrite iova (int64 n * 1L<bytes>)) then status <- 1
                        else
                            let mutable i = 0
                            while i < n && status = 0 do
                                let value = if i < 8 then int64 (strByteAt "fsc-hvbk" i) else 0L
                                if bqWrite bq (iova + int64 i * 1L<guestiova>) 1 value then
                                    i <- i + 1
                                    total <- total + 1
                                else status <- 1
                    elif typ <> 4 then status <- 2
                d <- next
                guard <- guard + 1
            total

type private HvBdRequest = {
    mutable head: int
    mutable desc: int
    mutable count: int
    mutable statusIova: GuestIOVA
    mutable offset: int<bytes>
    mutable op: int
    mutable sector: int64
    mutable written: int
}

let private hvBdComplete (bq: KPtr) (req: HvBdRequest) status =
    let len =
        if req.statusIova >= 0L<guestiova> && bqWrite bq req.statusIova 1 (int64 status) then req.written + 1
        else 0
    let published = bqPush bq req.head len
    req.head <- -1
    published

// Snapshot only descriptor geometry, into the queue page behind the header.
// Validate the entire chain before I/O; a malformed or out-of-bounds write
// cannot commit an earlier, individually valid descriptor.
let private hvBdSeg bq index = kAdd bq ((BQ_SIZE + index * 12) * 1<bytes>)

let private hvBdBegin (bq: KPtr) capacity (req: HvBdRequest) =
    req.head <- bqPop bq
    if req.head < 0 then false
    else
        // Never acknowledge a new head through a previous request's status byte.
        req.statusIova <- -1L<guestiova>
        req.written <- 0
        let struct (headOk, gpa, header, kind, next) = bqDesc bq req.head
        if not headOk || header < 16<bytes> || kind <> 1 then hvBdComplete bq req 1
        else
            let struct (opOk, op) = bqRead bq gpa 4
            let struct (sectorOk, sector) = bqRead bq (gpa + 8L<guestiova>) 8
            req.op <- int op
            req.sector <- sector
            req.desc <- 0
            req.count <- 0
            req.offset <- 0<bytes>
            let rw = req.op = 0 || req.op = 1
            let mutable valid = opOk && sectorOk && (not rw || (req.sector >= 0L && req.sector <= capacity))
            let mutable total = 0L
            let mutable i = next
            let limit = min 256 (bqNum bq)
            while i < limit && req.count < limit - 1 && req.statusIova < 0L<guestiova> do
                let struct (ok, addr, size, flags, following) = bqDesc bq i
                let len = int size
                if not ok then i <- limit
                elif flags &&& 1 = 0 then
                    if flags = 2 && len >= 1 && bqRange bq dmaWrite addr 1L<bytes> then req.statusIova <- addr
                    i <- limit
                else
                    if flags &&& ~~~3 <> 0 || len < 0 || not (bqRange bq (if flags &&& 2 <> 0 then dmaWrite else dmaRead) addr (int64 len * 1L<bytes>)) ||
                       (rw && ((flags &&& 2 <> 0) <> (req.op = 0) || len % int HV_DISK_SECTOR <> 0)) ||
                       (req.op = 8 && flags &&& 2 = 0) || req.op = 4 then valid <- false
                    total <- total + int64 len
                    let s = hvBdSeg bq req.count
                    kWr64 s 0<bytes> (int64 addr)
                    kWr32 s 8<bytes> len
                    req.count <- req.count + 1
                    i <- following
            if req.statusIova < 0L<guestiova> || not valid || (rw && (total > 0x7FFFFFFEL || total / int64 HV_DISK_SECTOR > capacity - req.sector)) then
                hvBdComplete bq req 1
            elif not rw && req.op <> 4 && req.op <> 8 then hvBdComplete bq req 2
            else false

// Advance by at most one staging transfer or descriptor. The provider holds
// only the staging grant; DISABLE can discard the cursor between transfers.
let private hvBdStep (bq: KPtr) port stage (req: HvBdRequest) =
    if req.head < 0 then hvBdBegin bq (hvDiskCapacity port) req
    elif req.desc = req.count then
        let ok = req.op <> 4 || hvDiskIo port HV_DISK_FLUSH 0L 0 stage
        hvBdComplete bq req (if ok then 0 else 1)
    else
        let s = hvBdSeg bq req.desc
        let gpa = kRd64 s 0<bytes> * 1L<guestiova>
        let len = kRd32 s 8<bytes> * 1<bytes>
        if req.op = 8 then
            let n = min (int len) (20 - req.written)
            let mutable i = 0
            let mutable ok = true
            while ok && i < n do
                let at = req.written + i
                let value = if at < 8 then int64 (strByteAt "fsc-hvbd" at) else 0L
                ok <- bqWrite bq (gpa + int64 i * 1L<guestiova>) 1 value
                if ok then i <- i + 1
            req.written <- req.written + i
            req.desc <- req.desc + 1
            if not ok then hvBdComplete bq req 1 else false
        else
            let take = min (len - req.offset) HV_DISK_STAGE
            let read = req.op = 0
            let count = take / HV_DISK_SECTOR
            let at = gpa + int64 req.offset * 1L<guestiova>
            let buf = bufAddrPtr stage
            let ok = take = 0<bytes> ||
                     ((read || bqCopy bq at buf take dmaRead) &&
                      hvDiskIo port (if read then HV_DISK_READ else HV_DISK_WRITE) req.sector count stage &&
                      (not read || bqCopy bq at buf take dmaWrite))
            if not ok then hvBdComplete bq req 1
            else
                req.sector <- req.sector + int64 count
                req.offset <- req.offset + take
                if read then req.written <- req.written + int take
                if req.offset = len then
                    req.desc <- req.desc + 1
                    req.offset <- 0<bytes>
                false

let private hvBlkQueue (ring: int) (vmmRing: int) (slot: int) (bq: KPtr) (disk: KPtr) (sectors: int) (port: HvDiskPort option) (stage: int) =
    let command = Recv ring
    let work = Choose (command, Always 0)
    let req = { head = -1; desc = 0; count = 0; statusIova = -1L<guestiova>; offset = 0<bytes>; op = 0; sector = 0L; written = 0 }
    let mutable pending = false
    let mutable paused = 0
    let mutable running = true
    vioBackendSend vmmRing slot VIO_CODE_READY
    while running do
        let x = syncUntil (if pending && paused = 0 then work else command) deadlineNever
        let m = hvRingUnpack x
        if m <> 0 then
            if msgReadI64 m 0 = 0 then bqSetup bq m
            msgRelease m
        elif vioIsPauseControl x then paused <- vioBackendPause vmmRing slot paused x
        elif x &&& 0xF000 = VIO_CODE_RESET || x = VIO_CODE_DISABLE then
            pending <- false
            req.head <- -1
            kZero bq (BQ_SIZE * 1<bytes>)
            if x <> VIO_CODE_DISABLE then paused <- paused &&& ~~~VIO_PAUSE_VM
            vioBackendSend vmmRing slot (if x = VIO_CODE_DISABLE then VIO_CODE_DISABLED else VIO_CODE_RESET_DONE)
        elif x = RING_CLOSED || x &&& 0xF000 = VIO_CODE_EXIT then running <- false
        elif x = VIO_CODE_NOTIFY then pending <- true
        elif x = 0 then
            bqNoNotify bq 1
            let used =
                match port with
                | Some conn -> hvBdStep bq conn stage req
                | None ->
                    let head = bqPop bq
                    if head < 0 then false
                    else bqPush bq head (hvBlkReq bq disk sectors head)
            bqNoNotify bq 0
            pending <- req.head >= 0 || bqHasWork bq = 1
            if used then vioBackendQueuesUsed vmmRing slot 1
            yield_ ()

let hvBlkDevProc (ring: int) (vmmRing: int) (slot: int) (port: HvDiskPort) =
    bufCapStrict ()
    let page = pageAllocK ()
    let stage = if kIsNull page then 0 else bufAlloc (int HV_DISK_STAGE)
    if stage <> 0 then
        kZero page 4096<bytes>
        putS "[HV] virtio-blk: scoped disk\n"
        hvBlkQueue ring vmmRing slot page kptrNull 0 (Some port) stage
        hvDiskIo port HV_DISK_FLUSH 0L 0 stage |> ignore
        bufRelease stage
    if not (kIsNull page) then pageFreeK page
    vioBackendSend vmmRing slot (if stage <> 0 then VIO_CODE_GONE else VIO_CODE_FAILED)

let hvBlkProc (ring: int) (vmmRing: int) (slot: int) (sectors: int) =
    let page = pageAllocK ()
    let npages = (sectors * 512) / 4096
    let disk = if kIsNull page then kptrNull else pageAllocContiguousK npages
    if not (kIsNull disk) then
        kZero page (4096 * 1<bytes>)
        kZero disk ((sectors * 512) * 1<bytes>)
        hvBlkQueue ring vmmRing slot page disk sectors None 0
        let mutable i = 0
        while i < npages do
            pageFreeK (kAdd disk ((i * 4096) * 1<bytes>))
            i <- i + 1
        pageFreeK page
        vioBackendSend vmmRing slot VIO_CODE_GONE
    else
        if not (kIsNull page) then pageFreeK page
        vioBackendSend vmmRing slot VIO_CODE_FAILED

// ============================================================================
// virtio-net backend proc (device 1: RX q0, TX q1, no offloads).
// This point-to-point link terminates in the OS stack, not on another NIC.
// ndKindVmNet supplies the host address and connected route, without DHCP
// or a default gateway. Each frame crosses the proc boundary as a buf grant.
// ============================================================================

let private vnetHdr = 12<bytes>
let private vnetMaxFrame = 1518<bytes> // Ethernet header, MTU 1500, optional VLAN tag
let private vnetPending = 64

// A direct descriptor chain of one direction, in the device's 256-entry
// queue. Reject invalid/truncated chains; do not deliver a prefix of a frame.
// RX need only fill the specified prefix of the guest's writable storage.
let private vnetCopyChain (q: KPtr) (head: int) (buf: KPtr) (size: int<bytes>) (toGuest: bool) =
    let mutable copied = 0<bytes>
    let mutable d = head
    let mutable left = min 256 (bqNum q)
    let mutable valid = true
    while d >= 0 && valid && left > 0 do
        let struct (read, iova, len, flags, next) = bqDesc q d
        let direction = if toGuest then dmaWrite else dmaRead
        if not read || flags &&& ~~~3 <> 0 || (flags &&& 2 <> 0) <> toGuest ||
           not (bqRange q direction iova (int64 len * 1L<bytes>)) ||
           (not toGuest && len > size - copied) then valid <- false
        else
            let count = min len (size - copied)
            if count > 0<bytes> then
                let p = kAdd buf copied
                if bqCopy q iova p count direction then copied <- copied + count
                else valid <- false
            if (toGuest && copied = size) || flags &&& 1 = 0 then d <- -1
            else
                d <- next
                valid <- d < bqNum q
        left <- left - 1
    if not valid || d >= 0 || (toGuest && copied <> size) then 0<bytes> else copied

// Reject malformed L3/L4 geometry before the guest's frame reaches the stack.
let private vnetFrameValid (f: KPtr) (len: int<bytes>) =
    if len < 14<bytes> then false
    else
        let et = netRd16 (kAdd f 12<bytes>)
        if et = 0x0806 then len >= 42<bytes>
        elif et <> 0x0800 then true
        elif len < 34<bytes> then false
        else
            let ver = kRd8 f 14<bytes>
            let ihl = (ver &&& 15) * 4<bytes>
            let total = netRd16 (kAdd f 16<bytes>) * 1<bytes>
            let l4len = total - ihl
            if ver >>> 4 <> 4 || ihl < 20<bytes> || l4len < 0<bytes> || total > len - 14<bytes> ||
               netRd16 (kAdd f 20<bytes>) &&& 0x3FFF <> 0 then false // no IPv4 reassembly
            else
                let proto = kRd8 f 23<bytes>
                if proto = 1 then l4len >= 8<bytes>
                elif proto = 6 then
                    if l4len < 20<bytes> then false
                    else
                        let hlen = (kRd8 f (26<bytes> + ihl) >>> 4) * 4<bytes>
                        hlen >= 20<bytes> && hlen <= l4len
                elif proto = 17 then
                    if l4len < 8<bytes> then false
                    else
                        let udpLen = netRd16 (kAdd f (18<bytes> + ihl)) * 1<bytes>
                        udpLen >= 8<bytes> && udpLen <= l4len
                else true

type private HvNetQueues = {
    guestRx: KPtr
    guestTx: KPtr
    pending: int[]
    mutable first: int
    mutable count: int
    mutable rxFrames: int
    mutable txFrames: int
    mutable rxDrops: int
    mutable txDrops: int
}

let private vnetPop (s: HvNetQueues) =
    let h = s.pending.[s.first]
    s.first <- (s.first + 1) % vnetPending
    s.count <- s.count - 1
    h

let private vnetEnqueue (s: HvNetQueues) (h: int) =
    if s.count = vnetPending then
        bufRelease (vnetPop s)
        s.txDrops <- s.txDrops + 1
    s.pending.[(s.first + s.count) % vnetPending] <- h
    s.count <- s.count + 1

let private vnetFlushRx (s: HvNetQueues) =
    let mutable used = false
    let mutable go = true
    while s.count > 0 && go do
        let head = bqPop s.guestRx
        if head < 0 then go <- false
        else
            let h = vnetPop s
            let a = kAdd (bufAddrPtr h) (ndOffDrv * 1<bytes>)
            kZero a vnetHdr
            kWr16 a 10<bytes> 1
            let len = vnetCopyChain s.guestRx head a (vnetHdr + ndLen h * 1<bytes>) true
            used <- bqPush s.guestRx head (int len) || used
            bufRelease h
            if len > 0<bytes> then s.txFrames <- s.txFrames + 1
            else s.txDrops <- s.txDrops + 1
    used

// Pin both station identities on the private link. Raw guest frames cannot
// use the uplink as a bridge, advertise a peer address, or bypass IPv4 policy
// with another EtherType. A guest's pinned MAC may route its own /24 container
// subnet (host+1 .. .254) to the router while blocking the router IP,
// broadcast, and all foreign subnets. DHCP broadcasts and ARP probes have no
// source IP.
let private vnetGuestFrame subnet (f: KPtr) =
    let macHi = ndGuestMacHi subnet
    if kRd32 f 6<bytes> <> ndGuestMacLo || kRd16 f 10<bytes> <> macHi then false
    else
        let host = ndVmHostIp subnet
        let inSubnet addr =
            (addr &&& 0xFFFFFF00) = (host &&& 0xFFFFFF00) &&
            addr <> host && (addr &&& 0xFF) >= 2 && (addr &&& 0xFF) <= 254
        let destLo = kRd32 f 0<bytes>
        let destHi = kRd16 f 4<bytes>
        let toRouter = destLo = ndVmHostMacLo && destHi = ndVmHostMacHi subnet
        let broadcast = destLo = -1 && destHi = 65535
        let eth = netRd16 (kAdd f 12<bytes>)
        if eth = 0x0806 then
            let src = readBE32 (kAdd f 28<bytes>)
            let dst = readBE32 (kAdd f 38<bytes>)
            let op = netRd16 (kAdd f 20<bytes>)
            kRd32 f 14<bytes> = 0x00080100 && kRd16 f 18<bytes> = 0x0406 &&
            kRd32 f 22<bytes> = ndGuestMacLo && kRd16 f 26<bytes> = macHi &&
            ((inSubnet src && dst = host && ((op = 1 && (toRouter || broadcast)) || (op = 2 && toRouter))) ||
             (src = 0 && inSubnet dst && op = 1 && broadcast))
        elif eth = 0x0800 then
            let src = readBE32 (kAdd f 26<bytes>)
            if inSubnet src && toRouter then true
            elif not broadcast || (src <> 0 && not (inSubnet src)) || kRd8 f 23<bytes> <> 17 ||
                 readBE32 (kAdd f 30<bytes>) <> netMask32 then false
            else
                let udp = kAdd f ((14 + 4 * (kRd8 f 14<bytes> &&& 15)) * 1<bytes>)
                netRd16 udp = 68 && netRd16 (kAdd udp 2<bytes>) = 67
        else false

let private vnetFromGuest (s: HvNetQueues) device subnet =
    let mutable used = false
    let mutable left = 64
    let q = s.guestTx
    bqNoNotify q 1
    while left > 0 do
        let head = bqPop q
        if head < 0 then left <- 0
        else
            let h = ndBufAlloc ()
            if h > 0 then
                let a = kAdd (bufAddrPtr h) (ndOffDrv * 1<bytes>)
                let len = vnetCopyChain q head a (vnetHdr + vnetMaxFrame) false - vnetHdr
                let frame = ndFrameK h
                if len >= 14<bytes> && kRd16 a 0<bytes> = 0 &&
                   vnetFrameValid frame len && vnetGuestFrame subnet frame then
                    ndSetLen h (int len)
                    if ndVmDeliver device h = 1 then s.rxFrames <- s.rxFrames + 1
                    else s.rxDrops <- s.rxDrops + 1
                else
                    bufRelease h
                    s.rxDrops <- s.rxDrops + 1
            else s.rxDrops <- s.rxDrops + 1
            used <- bqPush q head 0 || used
            left <- left - 1
    bqNoNotify q 0
    used

// NETDEV lifecycle: -1 detached, 0 awaiting registration, 1 attached,
// 2 unregister sent. An expired submission leaves the state attached.
let private vnetUnregister (device: NdVmDriver) =
    let until = deadlineInMs 1000L<ms>
    let writable = EndpointWritable(device.evt, 1)
    let mutable sent = 0
    while sent = 0 && not (deadlinePassed until) && endpointReceiverForSend device.evt > 0 do
        if syncUntil writable until > 0 then
            let generation = bufGeneration ()
            sent <- ndVmUnregister device
            if sent = 0 && endpointReceiverForSend device.evt > 0 then
                syncUntil (BuffersChanged generation) until |> ignore
    if sent = 0 then 1
    elif ndVmAwaitUnregAck device then -1
    else 2

let private hvNetWorker (ring: int) (vmmRing: int) (slot: int) (port: NdPort) (device: NdVmDriver) =
    bufCapStrict ()
    let subnet = ndVmSubnet port
    let state = pageAllocK ()
    let regEvent = endpointRecvEvent device.ctl
    let register () =
        if ndVmRegister port = 1 then 0
        else
            putS "[HV] virtio-net: vmnet registration failed\n"
            -1
    let mutable registration = if not (kIsNull state) then register () else -1
    let mutable ready = false
    if registration = 0 then
        kZero state (2 * BQ_SIZE * 1<bytes>)
        let s = {
            guestRx = state; guestTx = kAdd state (BQ_SIZE * 1<bytes>)
            pending = Array.zeroCreate vnetPending
            first = 0; count = 0; rxFrames = 0; txFrames = 0; rxDrops = 0; txDrops = 0
        }
        let vmm = Recv ring
        let mutable source = 0
        let netControl = Wrap(regEvent, fun w -> source <- 2; w)
        let pausedControl = Choose(vmm, netControl)
        let network = Choose(pausedControl, Wrap(endpointRecvEvent device.tx, fun h -> source <- 1; h))
        // Bounded TX batches interleave with control, even with busy queues.
        let kick = Always (VIO_CODE_NOTIFY ||| 1)
        let networkKick = Choose(network, kick)
        let mutable linked = false
        let mutable resetPending = false
        let mutable txPending = false
        let mutable linkReady = Never
        let mutable paused = 0
        let mutable running = true
        while running do
            source <- 0
            let wait =
                if registration < 0 then vmm
                elif paused <> 0 then
                    if resetPending then pausedControl else vmm
                elif txPending && linked then networkKick
                else network
            let x = syncUntil (if paused = 0 && registration = 1 then Choose(wait, linkReady) else wait) deadlineNever
            let mutable txUsed = false
            if (source = 1 || source = 2) && x = ENDPOINT_CLOSED then running <- false
            elif source = 1 then
                if x > 0 && bufTakeGrant x = 1 then
                    let len = ndLen x * 1<bytes>
                    if linked && bqReady s.guestRx = 1 && len >= 14<bytes> && len <= vnetMaxFrame then vnetEnqueue s x
                    else
                        bufRelease x
                        s.txDrops <- s.txDrops + 1
            elif source = 2 then
                let op = x >>> 24
                if op = ndCtlStats && registration = 1 then
                    ndVmStats device s.rxFrames s.txFrames s.rxDrops s.txDrops |> ignore
                elif op = ndCtlUnregAck && registration = 2 then
                    ndDrainEndpoint device.tx
                    registration <- register ()
                elif op = ndCtlRegResult then
                    registration <- if x &&& 1 = 1 then 1 else -1
                    if registration = 1 then
                        putS "[HV] virtio-net: vmnet registered\n"
                        if not ready then
                            ready <- true
                            vioBackendSend vmmRing slot VIO_CODE_READY
                        elif resetPending then
                            resetPending <- false
                            vioBackendSend vmmRing slot VIO_CODE_RESET_DONE
                    else
                        putS "[HV] virtio-net: no netdev slot\n"
                        if not ready then running <- false
            else
                let m = hvRingUnpack x
                if m <> 0 then
                    let q = msgReadI64 m 0
                    if q = 0 then bqSetup s.guestRx m
                    elif q = 1 then bqSetup s.guestTx m
                    msgRelease m
                elif vioIsPauseControl x then paused <- vioBackendPause vmmRing slot paused x
                elif x &&& 0xF000 = VIO_CODE_RESET then
                    kZero state (2 * BQ_SIZE * 1<bytes>)
                    txPending <- false
                    paused <- paused &&& ~~~VIO_PAUSE_VM
                    while s.count > 0 do bufRelease (vnetPop s)
                    if linked then
                        linked <- false
                        resetPending <- true
                        // Detach fences old frame grants and netstack flow state.
                        registration <- vnetUnregister device
                        if registration = -1 then registration <- register ()
                    else vioBackendSend vmmRing slot VIO_CODE_RESET_DONE
                elif x &&& 0xF000 = VIO_CODE_DISABLE then
                    let q = x &&& 0xFF
                    if q = 0 then
                        kZero s.guestRx (BQ_SIZE * 1<bytes>)
                        while s.count > 0 do bufRelease (vnetPop s)
                    elif q = 1 then
                        kZero s.guestTx (BQ_SIZE * 1<bytes>)
                        txPending <- false
                    vioBackendSend vmmRing slot (VIO_CODE_DISABLED ||| (q <<< 4))
                elif x = RING_CLOSED || x &&& 0xF000 = VIO_CODE_EXIT then running <- false
                elif x = (VIO_CODE_NOTIFY ||| 1) then
                    if linked && paused = 0 then
                        txUsed <- vnetFromGuest s device subnet
                        txPending <- bqHasWork s.guestTx = 1
                        if txPending then yield_ ()
                    else txPending <- true
            if running && paused = 0 then
                linkReady <- Never
                // Bring the link up once both queues are configured. Individual
                // queue retirement must not close the link for the other queue.
                if registration = 1 && not resetPending && not linked && bqReady s.guestRx = 1 && bqReady s.guestTx = 1 then
                    let room = endpointSendRoom device.evt
                    if room = ENDPOINT_CLOSED then running <- false
                    elif room = 0 then linkReady <- EndpointWritable(device.evt, 1)
                    else
                        let generation = bufGeneration ()
                        if ndVmLinkChange device 1 10000 = 1 then linked <- true
                        else linkReady <- BuffersChanged generation
                let rxUsed = linked && vnetFlushRx s
                vioBackendQueuesUsed vmmRing slot ((if rxUsed then 1 else 0) ||| (if txUsed then 2 else 0))
        while s.count > 0 do bufRelease (vnetPop s)
    // Finish detaching before reporting retirement. A closed provider leaves
    // no actor capable of accepting more traffic from this station.
    while registration >= 0 && endpointReceiverForSend device.evt > 0 do
        if registration = 0 then
            let w = syncUntil regEvent deadlineNever
            if w >>> 24 = ndCtlRegResult then registration <- if w &&& 1 = 1 then 1 else -1
        elif registration = 1 then registration <- vnetUnregister device
        elif ndVmAwaitUnregAck device then registration <- -1
    ndDrainEndpoint device.tx
    if not (kIsNull state) then pageFreeK state
    vioBackendSend vmmRing slot (if ready then VIO_CODE_GONE else VIO_CODE_FAILED)

let hvNetProc ring vmmRing slot port =
    match ndVmDevice port with
    | Some device -> hvNetWorker ring vmmRing slot port device
    | None -> vioBackendSend vmmRing slot VIO_CODE_FAILED
