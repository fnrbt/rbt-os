[<AutoOpen>]
module HvVirtio

// ============================================================================
// virtio-mmio for VMM guests (track H)
//
// Transport (registers, feature negotiation, queue addresses) is emulated in
// the VMM proc. Each device's queues are served by its own backend proc;
// the guest's virtqueues live in guest RAM. Message flow, rings only:
//   VMM -> backend ring:  setup msg (msgAlloc: queue geometry), or a small
//                         code NOTIFY | q (doorbell) / RESET
//   backend -> VMM ring:  IRQ | slot (used buffers were added)
// Backends set VRING_USED_F_NO_NOTIFY while they work and re-check the
// avail ring after clearing it, so a busy queue costs no further exits.
// Guest RAM is the VM's memory (page-allocator block, not a GC heap); the
// setup message tells the backend its host address and size, and every
// descriptor is bounds-checked against it.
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
let VIO_CODE_PWRBTN = 0x7000  // backend -> VMM: press the ACPI power button (window closed)
let VIO_UPRING = 0x68
let VIO_KIND = 0x70           // virtio-input: 1 keyboard, 2 tablet         // slot field: the backend's ring to the VMM

let VIRTIO_MMIO_BASE = 0xD000L <<< 16
let VIRTIO_NSLOTS = 8

// Copy a string literal's bytes to host address h; returns the length
let vmPutStrAtRaw (h: KPtr) (str: string) : int =
    let p = kptrOf (int64 (objAddr str))
    let len = int ((kRd64 p 0 >>> 16) &&& 0xFFFFL)
    let mutable i = 0
    while i < len do
        kWr8 h i (kRd8 p (16 + i))
        i <- i + 1
    len

let vioSlot (vm: KPtr) (slot: int) : KPtr = kAdd vm (VM_VIRTIO + slot * VIO_SLOT)
let vioQ (s: KPtr) (q: int) : KPtr = kAdd s (VIO_Q + q * 0x30)

// Register a device in a slot (VMM side, before boot). ring: VMM -> backend,
// up: backend -> VMM (every ring has one writer and one reader)
let vioAdd (vm: KPtr) (slot: int) (devId: int) (irq: int) (nq: int) (features: int64) (ring: int) (up: int) =
    let s = vioSlot vm slot
    hvZero s VIO_SLOT
    hvWrI s VIO_DEVID devId
    hvWrI s VIO_IRQ irq
    hvWrI s VIO_NQ nq
    hvWrI s VIO_QMAX 256
    kWr64 s VIO_DEVFEAT (features ||| (1L <<< 32))     // VIRTIO_F_VERSION_1
    hvWrI s VIO_RING ring
    hvWrI s VIO_UPRING up

// Linux cmdline fragment for the slots in use: virtio_mmio.device=4K@addr:irq
let vioCmdline (vm: KPtr) (dst: KPtr) : int =
    let mutable n = 0
    let mutable i = 0
    while i < VIRTIO_NSLOTS do
        let s = vioSlot vm i
        if hvRdI s VIO_DEVID <> 0 then
            n <- n + vmPutStrAtRaw (kAdd dst n) " virtio_mmio.device=4K@0x"
            let a = VIRTIO_MMIO_BASE + int64 (i * 0x1000)
            let mutable sh = 28
            while sh >= 0 do
                let d = int ((a >>> sh) &&& 15L)
                kWr8 dst n (if d < 10 then 48 + d else 87 + d)
                n <- n + 1
                sh <- sh - 4
            kWr8 dst n 58
            n <- n + 1
            let irq = hvRdI s VIO_IRQ
            if irq >= 10 then
                kWr8 dst n (48 + irq / 10)
                n <- n + 1
            kWr8 dst n (48 + irq % 10)
            n <- n + 1
        i <- i + 1
    n

// Backend asked for an interrupt (used buffers added)
let vioRaise (vm: KPtr) (slot: int) =
    let s = vioSlot vm slot
    let old = hvRdI s VIO_ISR
    hvWrI s VIO_ISR (old ||| 1)
    if old = 0 then vIoapicPulse vm (hvRdI s VIO_IRQ)

let vioSend (s: KPtr) (code: int) =
    let r = hvRdI s VIO_RING
    if r <> 0 then
        let _ = ringTryWriteWake r code
        ()

// Queue became ready: hand its geometry to the backend
let vioQueueSetup (vm: KPtr) (s: KPtr) (q: int) =
    let qq = vioQ s q
    let m = msgAlloc 64
    if m <> 0 then
        msgWriteI64 m 0 q
        msgWriteI64 m 8 (hvRdI qq 0)
        hvMsgWrL m 16 (kRd64 qq 16)
        hvMsgWrL m 24 (kRd64 qq 24)
        hvMsgWrL m 32 (kRd64 qq 32)
        hvMsgWrL m 40 (kRd64 vm VM_RAMHPA)
        hvMsgWrL m 48 (kRd64 vm VM_RAMSIZE)
        let r = hvRdI s VIO_RING
        if r = 0 || ringTryWriteWake r m = 0 then msgRelease m

let vioMmioRead (vm: KPtr) (slot: int) (off: int) : int64 =
    let s = vioSlot vm slot
    let dev = hvRdI s VIO_DEVID
    if dev = 0 then 0L
    elif off = 0x000 then 0x74726976L
    elif off = 0x004 then 2L
    elif off = 0x008 then int64 dev
    elif off = 0x00C then 0x554D4551L
    elif off = 0x010 then
        let f = kRd64 s VIO_DEVFEAT
        if hvRdI s VIO_DEVFSEL = 0 then f &&& hvM32
        elif hvRdI s VIO_DEVFSEL = 1 then (f >>> 32) &&& hvM32
        else 0L
    elif off = 0x034 then
        let q = hvRdI s VIO_QSEL
        if q < hvRdI s VIO_NQ then int64 (hvRdI s VIO_QMAX) else 0L
    elif off = 0x044 then
        let q = hvRdI s VIO_QSEL
        if q < 4 then kRd64 (vioQ s q) 8 else 0L
    elif off = 0x060 then int64 (hvRdI s VIO_ISR)
    elif off = 0x070 then int64 (hvRdI s VIO_STATUS)
    elif off = 0x0FC then int64 (hvRdI s VIO_CFGGEN)
    elif off >= 0x100 && off < 0x1C0 then int64 (kRd32 s (VIO_CFG + off - 0x100)) &&& hvM32
    else 0L

// Byte/word config reads need the exact width
let vioMmioReadSized (vm: KPtr) (slot: int) (off: int) (size: int) : int64 =
    if off >= 0x100 && off < 0x1C0 then
        let a = kAdd (vioSlot vm slot) (VIO_CFG + off - 0x100)
        if size = 1 then int64 (kRd8 a 0)
        elif size = 2 then int64 (kRd16 a 0)
        elif size = 4 then int64 (kRd32 a 0) &&& hvM32
        else kRd64 a 0
    else vioMmioRead vm slot off

let vioSetQField (s: KPtr) (fieldOff: int) (lowHalf: int) (x: int64) =
    let q = hvRdI s VIO_QSEL
    if q < 4 then
        let a = vioQ s q
        let old = kRd64 a fieldOff
        let nv = if lowHalf = 1 then (old &&& ~~~hvM32) ||| (x &&& hvM32) else (old &&& hvM32) ||| ((x &&& hvM32) <<< 32)
        kWr64 a fieldOff nv

let vioReset (s: KPtr) =
    hvWrI s VIO_STATUS 0
    hvWrI s VIO_ISR 0
    kWr64 s VIO_DRVFEAT 0L
    hvZero (kAdd s VIO_Q) 0xC0
    vioSend s VIO_CODE_RESET

// virtio-input config: answer the (select, subsel) the guest just wrote.
// Layout at VIO_CFG: select, subsel, size, 5 reserved, data[128].
let vioCfgBit (d: KPtr) (bit: int) =
    kWr8 d (bit >>> 3) (kRd8 d (bit >>> 3) ||| (1 <<< (bit &&& 7)))

let vioInputCfg (s: KPtr) =
    let c = kAdd s VIO_CFG
    let sel = kRd8 c 0
    let sub = kRd8 c 1
    let kind = hvRdI s VIO_KIND
    let d = kAdd c 8
    hvZero d 128
    let mutable size = 0
    if sel = 1 then
        size <- vmPutStrAtRaw d (if kind = 1 then "FSC VM keyboard" else "FSC VM tablet")
    elif sel = 3 then
        // bustype BUS_VIRTUAL, vendor, product, version
        kWr16 d 0 6
        kWr16 d 2 0x1AF4
        kWr16 d 4 (0x100 + kind)
        kWr16 d 6 1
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
        kWr32 d 0 0
        kWr32 d 4 32767
        size <- 20
    kWr8 c 2 size

let vioMmioWrite (vm: KPtr) (slot: int) (off: int) (x: int64) =
    let s = vioSlot vm slot
    let xi = int (x &&& hvM32)
    if hvRdI s VIO_DEVID = 0 then ()
    elif off = 0x014 then hvWrI s VIO_DEVFSEL xi
    elif off = 0x020 then
        let sel = hvRdI s VIO_DRVFSEL
        let old = kRd64 s VIO_DRVFEAT
        if sel = 0 then kWr64 s VIO_DRVFEAT ((old &&& ~~~hvM32) ||| (x &&& hvM32))
        elif sel = 1 then kWr64 s VIO_DRVFEAT ((old &&& hvM32) ||| ((x &&& hvM32) <<< 32))
    elif off = 0x024 then hvWrI s VIO_DRVFSEL xi
    elif off = 0x030 then hvWrI s VIO_QSEL xi
    elif off = 0x038 then
        let q = hvRdI s VIO_QSEL
        if q < 4 then hvWrI (vioQ s q) 0 xi
    elif off = 0x044 then
        let q = hvRdI s VIO_QSEL
        if q < hvRdI s VIO_NQ then
            hvWrI (vioQ s q) 8 (xi &&& 1)
            if xi &&& 1 = 1 then vioQueueSetup vm s q
    elif off = 0x050 then
        if xi >= 0 && xi < hvRdI s VIO_NQ then vioSend s (VIO_CODE_NOTIFY ||| xi)
    elif off = 0x064 then hvWrI s VIO_ISR (hvRdI s VIO_ISR &&& ~~~xi)
    elif off = 0x070 then
        if xi = 0 then vioReset s else hvWrI s VIO_STATUS xi
    elif off = 0x080 then vioSetQField s 16 1 x
    elif off = 0x084 then vioSetQField s 16 0 x
    elif off = 0x090 then vioSetQField s 24 1 x
    elif off = 0x094 then vioSetQField s 24 0 x
    elif off = 0x0A0 then vioSetQField s 32 1 x
    elif off = 0x0A4 then vioSetQField s 32 0 x
    elif (off = 0x100 || off = 0x101) && hvRdI s VIO_DEVID = 18 then
        kWr8 s (VIO_CFG + off - 0x100) (xi &&& 0xFF)
        vioInputCfg s
    elif off = 0x104 && hvRdI s VIO_DEVID = 16 then
        // virtio-gpu events_clear
        kWr32 s VIO_CFG (kRd32 s VIO_CFG &&& ~~~xi)
    else ()

// Backend reports a config change (virtio-gpu: VIRTIO_GPU_EVENT_DISPLAY)
let vioConfigChanged (vm: KPtr) (slot: int) =
    let s = vioSlot vm slot
    if hvRdI s VIO_DEVID = 16 then kWr32 s VIO_CFG (kRd32 s VIO_CFG ||| 1)
    hvWrI s VIO_CFGGEN (hvRdI s VIO_CFGGEN + 1)
    let old = hvRdI s VIO_ISR
    hvWrI s VIO_ISR (old ||| 2)
    if old = 0 then vIoapicPulse vm (hvRdI s VIO_IRQ)

// ============================================================================
// Backend side: a virtqueue view inside a backend proc. Per queue (raw
// page owned by the backend, 64 bytes per queue):
//   +0 num, +8 desc host, +16 avail host, +24 used host, +32 last avail idx,
//   +40 ram host base, +48 ram size, +56 ready
// ============================================================================

let BQ_SIZE = 64

let bqNum (bq: KPtr) : int = hvRdI bq 0
let bqDescT (bq: KPtr) : KPtr = kRdPtr bq 8
let bqAvail (bq: KPtr) : KPtr = kRdPtr bq 16
let bqUsed (bq: KPtr) : KPtr = kRdPtr bq 24
let bqReady (bq: KPtr) : int = hvRdI bq 56

// Guest-physical range -> host address, kptrNull if outside guest RAM
let bqHost (bq: KPtr) (gpa: int64) (len: int) : KPtr =
    let size = kRd64 bq 48
    let l = int64 len
    if gpa < 0L || len < 0 || gpa + l > size || gpa + l < gpa then kptrNull
    else kAddL (kRdPtr bq 40) gpa

let bqSetup (bq: KPtr) (m: int) =
    let num = msgReadI64 m 8
    kWr64 bq 40 (int64 (kvaOfPaddr (paddrOf (hvMsgRdL m 40))))
    kWr64 bq 48 (hvMsgRdL m 48)
    hvWrI bq 0 num
    let okNum = if num > 0 && num <= 32768 && num &&& (num - 1) = 0 then 1 else 0
    let n2 = if okNum = 1 then num else 0
    kWrPtr bq 8 (bqHost bq (hvMsgRdL m 16) (n2 * 16))
    kWrPtr bq 16 (bqHost bq (hvMsgRdL m 24) (6 + n2 * 2))
    kWrPtr bq 24 (bqHost bq (hvMsgRdL m 32) (6 + n2 * 8))
    hvWrI bq 32 0
    let ok = if not (hvNull (bqDescT bq)) && not (hvNull (bqAvail bq)) && not (hvNull (bqUsed bq)) && okNum = 1 then 1 else 0
    hvWrI bq 56 ok

// Next available chain head, or -1
let bqPop (bq: KPtr) : int =
    if bqReady bq = 0 then -1
    else
        let avail = bqAvail bq
        let last = hvRdI bq 32
        let idx = kRd16 avail 2
        if (idx - last) &&& 0xFFFF = 0 then -1
        else
            let num = bqNum bq
            let head = kRd16 avail (4 + (last &&& (num - 1)) * 2)
            hvWrI bq 32 ((last + 1) &&& 0xFFFF)
            if head < num then head else -1

// Descriptor fields
let bqDesc (bq: KPtr) (i: int) : KPtr = kAdd (bqDescT bq) ((i &&& (bqNum bq - 1)) * 16)
let bqDescAddr (bq: KPtr) (i: int) : int64 = kRd64 (bqDesc bq i) 0
// a 32-bit length; >= 2 GiB reads as negative and fails every bounds check
let bqDescLen (bq: KPtr) (i: int) : int = kRd32 (bqDesc bq i) 8
let bqDescFlags (bq: KPtr) (i: int) : int = kRd16 (bqDesc bq i) 12
let bqDescNext (bq: KPtr) (i: int) : int = kRd16 (bqDesc bq i) 14

let bqPush (bq: KPtr) (head: int) (len: int) =
    let used = bqUsed bq
    let num = bqNum bq
    let idx = kRd16 used 2
    let e = kAdd used (4 + (idx &&& (num - 1)) * 8)
    kWr32 e 0 head
    kWr32 e 4 len
    cpuMfence ()
    kWr16 used 2 ((idx + 1) &&& 0xFFFF)

// VRING_USED_F_NO_NOTIFY on/off
let bqNoNotify (bq: KPtr) (on: int) =
    if bqReady bq = 1 then
        kWr16 (bqUsed bq) 0 on
        cpuMfence ()

let bqHasWork (bq: KPtr) : int =
    if bqReady bq = 0 then 0
    else
        let idx = kRd16 (bqAvail bq) 2
        if (idx - hvRdI bq 32) &&& 0xFFFF <> 0 then 1 else 0

// ============================================================================
// virtio-console backend proc (device 3, single port: rx q0, tx q1)
// Guest hvc0 output goes to our log as "[H<vm>] ..." lines.
// ============================================================================

let hvConLine (lb: KPtr) (vmId: int) =
    let n = hvRdI lb 0
    if n > 0 then
        putcLineAcquire ()
        putc 91
        putc 72
        putd vmId
        putc 93
        putc 32
        let mutable i = 0
        while i < n do
            let c = kRd8 lb (8 + i)
            if c >= 32 && c < 127 then putc c else putc 46
            i <- i + 1
        putc 13
        putc 10
        putcLineRelease ()
        hvWrI lb 0 0

let hvConByte (lb: KPtr) (vmId: int) (c: int) =
    if c = 10 then hvConLine lb vmId
    elif c = 13 then ()
    else
        let n = hvRdI lb 0
        if n >= 240 then hvConLine lb vmId
        let n2 = hvRdI lb 0
        kWr8 lb (8 + n2) c
        hvWrI lb 0 (n2 + 1)

// Drain the tx queue: returns chains completed
let hvConTx (bq: KPtr) (lb: KPtr) (vmId: int) : int =
    let mutable done_ = 0
    let mutable head = bqPop bq
    while head >= 0 do
        let mutable d = head
        let mutable more = 1
        let mutable guard = 0
        while more = 1 && guard < 64 do
            let len = bqDescLen bq d
            let h = bqHost bq (bqDescAddr bq d) len
            if not (hvNull h) && bqDescFlags bq d &&& 2 = 0 then
                let mutable i = 0
                while i < len do
                    hvConByte lb vmId (kRd8 h i)
                    i <- i + 1
            if bqDescFlags bq d &&& 1 <> 0 then d <- bqDescNext bq d else more <- 0
            guard <- guard + 1
        bqPush bq head 0
        done_ <- done_ + 1
        head <- bqPop bq
    done_

let hvConProc (ring: int) (vmmRing: int) (slot: int) (vmId: int) =
    let page = pageAllocK ()
    if not (hvNull page) then
        hvZero page 4096
        let rxq = page
        let txq = kAdd page BQ_SIZE
        let lb = kAdd page 1024
        let mutable running = 1
        while running = 1 do
            let x = sync (Recv ring) 0
            if x >= 0x100000 then
                let q = msgReadI64 x 0
                if q = 0 then bqSetup rxq x
                elif q = 1 then bqSetup txq x
                msgRelease x
            elif x &&& 0xF000 = VIO_CODE_RESET then
                hvZero page 1024
            elif x &&& 0xF000 = VIO_CODE_EXIT then running <- 0
            elif x &&& 0xF000 = VIO_CODE_NOTIFY then
                if x &&& 0xFF = 1 then
                    let mutable n = 0
                    let mutable again = 1
                    while again = 1 do
                        bqNoNotify txq 1
                        n <- n + hvConTx txq lb vmId
                        bqNoNotify txq 0
                        again <- bqHasWork txq
                    if n > 0 then
                        let _ = ringTryWriteWake vmmRing (VIO_CODE_IRQ ||| slot)
                        ()
        hvPageFree page
        // the ack is the last message on the up ring; a full ring just waits
        while ringTryWriteWake vmmRing (VIO_CODE_GONE ||| slot) = 0 do yield_ ()

// ============================================================================
// virtio-blk backend proc (device 2, one request queue). Backing store: a
// RAM disk of page-allocator memory owned by this proc (to be replaced by
// requests to the block layer, track V's bdev, through its ring).
// ============================================================================

let hvBlkReq (bq: KPtr) (disk: KPtr) (sectors: int) (head: int) : int =
    // header desc: type(u32) reserved(u32) sector(u64)
    let hlen = bqDescLen bq head
    let hh = bqHost bq (bqDescAddr bq head) 16
    if hvNull hh || hlen < 16 || bqDescFlags bq head &&& 1 = 0 then 0
    else
        let typ = kRd32 hh 0
        let mutable sector = kRd64 hh 8
        let mutable status = 0
        let mutable total = 0
        let mutable d = bqDescNext bq head
        let mutable guard = 0
        let mutable statusAddr = kptrNull
        let mutable statusDone = 0
        while statusDone = 0 && guard < 256 do
            let len = bqDescLen bq d
            let fl = bqDescFlags bq d
            let h = bqHost bq (bqDescAddr bq d) len
            if fl &&& 1 = 0 then
                // last descriptor: the status byte
                statusDone <- 1
                if not (hvNull h) && len >= 1 then statusAddr <- h
            elif hvNull h then status <- 1
            elif typ = 0 || typ = 1 then
                if sector < 0L || sector * 512L + int64 len > int64 sectors * 512L then status <- 1
                else
                    let dp = kAddL disk (sector * 512L)
                    if typ = 0 then hvCopy h dp len
                    else hvCopy dp h len
                    sector <- sector + int64 (len / 512)
                    if typ = 0 then total <- total + len
            elif typ = 8 then
                // GET_ID: up to 20 bytes
                let idp = kptrOf (int64 (objAddr "fsc-hvbk"))
                let mutable i = 0
                while i < len && i < 20 do
                    kWr8 h i (if i < 8 then kRd8 idp (16 + i) else 0)
                    i <- i + 1
                total <- total + len
            elif typ = 4 then ()
            else status <- 2
            if fl &&& 1 <> 0 then d <- bqDescNext bq d
            guard <- guard + 1
        if not (hvNull statusAddr) then kWr8 statusAddr 0 status
        total + 1

let hvBlkProc (ring: int) (vmmRing: int) (slot: int) (sectors: int) =
    let page = pageAllocK ()
    let npages = (sectors * 512) / 4096
    let disk = pageAllocContiguousK npages
    if not (hvNull page) && not (hvNull disk) then
        hvZero page 4096
        hvZero disk (sectors * 512)
        let bq = page
        let mutable running = 1
        while running = 1 do
            let x = sync (Recv ring) 0
            if x >= 0x100000 then
                if msgReadI64 x 0 = 0 then bqSetup bq x
                msgRelease x
            elif x &&& 0xF000 = VIO_CODE_RESET then hvZero page 1024
            elif x &&& 0xF000 = VIO_CODE_EXIT then running <- 0
            elif x &&& 0xF000 = VIO_CODE_NOTIFY then
                let mutable n = 0
                let mutable again = 1
                while again = 1 do
                    bqNoNotify bq 1
                    let mutable head = bqPop bq
                    while head >= 0 do
                        let len = hvBlkReq bq disk sectors head
                        bqPush bq head (if len > 0 then len else 0)
                        n <- n + 1
                        head <- bqPop bq
                    bqNoNotify bq 0
                    again <- bqHasWork bq
                if n > 0 then
                    let _ = ringTryWriteWake vmmRing (VIO_CODE_IRQ ||| slot)
                    ()
        let mutable i = 0
        while i < npages do
            hvPageFree (kAdd disk (i * 4096))
            i <- i + 1
        hvPageFree page
        // the ack is the last message on the up ring; a full ring just waits
        while ringTryWriteWake vmmRing (VIO_CODE_GONE ||| slot) = 0 do yield_ ()

// ============================================================================
// virtio-net backend proc (device 1: rx q0, tx q1; VIRTIO_NET_F_MAC).
// Until the netdev link (N2's netdev v3) is wired, the far end of the link
// is a tiny responder inside this proc: our side is 10.0.100.1 with MAC
// 52:54:00:fc:00:01 and it answers ARP and ICMP echo, nothing else.
// ============================================================================

let VNET_HDR = 12

// Copy a descriptor chain's readable bytes to dst (at most max); returns length
let bqGather (bq: KPtr) (head: int) (dst: KPtr) (max: int) : int =
    let mutable n = 0
    let mutable d = head
    let mutable more = 1
    let mutable guard = 0
    while more = 1 && guard < 64 do
        let len = bqDescLen bq d
        let fl = bqDescFlags bq d
        let h = bqHost bq (bqDescAddr bq d) len
        if not (hvNull h) && fl &&& 2 = 0 then
            let take = if n + len > max then max - n else len
            if take > 0 then
                hvCopy (kAdd dst n) h take
                n <- n + take
        if fl &&& 1 <> 0 then d <- bqDescNext bq d else more <- 0
        guard <- guard + 1
    n

// Copy len bytes from src into a chain's writable descriptors; returns bytes written
let bqScatter (bq: KPtr) (head: int) (src: KPtr) (len: int) : int =
    let mutable n = 0
    let mutable d = head
    let mutable more = 1
    let mutable guard = 0
    while more = 1 && n < len && guard < 64 do
        let dl = bqDescLen bq d
        let fl = bqDescFlags bq d
        let h = bqHost bq (bqDescAddr bq d) dl
        if not (hvNull h) && fl &&& 2 <> 0 then
            let take = if n + dl > len then len - n else dl
            hvCopy h (kAdd src n) take
            n <- n + take
        if fl &&& 1 <> 0 then d <- bqDescNext bq d else more <- 0
        guard <- guard + 1
    n

let vnetBe16 (a: KPtr) (o: int) = (kRd8 a o <<< 8) ||| kRd8 a (o + 1)
let vnetPutBe16 (a: KPtr) (o: int) (x: int) =
    kWr8 a o ((x >>> 8) &&& 0xFF)
    kWr8 a (o + 1) (x &&& 0xFF)

let vnetOurMac (a: KPtr) (o: int) =
    kWr8 a o 0x52
    kWr8 a (o + 1) 0x54
    kWr8 a (o + 2) 0
    kWr8 a (o + 3) 0xFC
    kWr8 a (o + 4) 0
    kWr8 a (o + 5) 1

// our IPv4 address 10.0.100.1 as 4 bytes
let vnetIsOurIp (a: KPtr) (o: int) =
    if kRd8 a o = 10 && kRd8 a (o + 1) = 0 && kRd8 a (o + 2) = 100 && kRd8 a (o + 3) = 1 then 1 else 0

let vnetCsum (a: KPtr) (o: int) (len: int) : int =
    let mutable s = 0
    let mutable i = 0
    while i + 1 < len do
        s <- s + vnetBe16 a (o + i)
        i <- i + 2
    if i < len then s <- s + (kRd8 a (o + i) <<< 8)
    while s > 0xFFFF do s <- (s &&& 0xFFFF) + (s >>> 16)
    (~~~s) &&& 0xFFFF

// Build a reply to frame f (len) into r; returns reply length or 0
let vnetRespond (f: KPtr) (len: int) (r: KPtr) : int =
    if len < 14 then 0
    else
        let et = vnetBe16 f 12
        if et = 0x0806 && len >= 42 && vnetBe16 f 20 = 1 && vnetIsOurIp f 38 = 1 then
            // ARP request for us -> reply
            hvCopy r (kAdd f 6) 6
            vnetOurMac r 6
            vnetPutBe16 r 12 0x0806
            hvCopy (kAdd r 14) (kAdd f 14) 6
            vnetPutBe16 r 20 2
            vnetOurMac r 22
            hvCopy (kAdd r 28) (kAdd f 38) 4
            hvCopy (kAdd r 32) (kAdd f 22) 10
            42
        elif et = 0x0800 && len >= 34 && kRd8 f 23 = 1 && vnetIsOurIp f 30 = 1 then
            let ihl = (kRd8 f 14 &&& 15) * 4
            let tot = vnetBe16 f 16
            let icmp = 14 + ihl
            if tot + 14 > len || tot < ihl + 8 || kRd8 f icmp <> 8 then 0
            else
                hvCopy r f (14 + tot)
                hvCopy r (kAdd f 6) 6
                vnetOurMac r 6
                hvCopy (kAdd r 26) (kAdd f 30) 4
                hvCopy (kAdd r 30) (kAdd f 26) 4
                kWr8 r 22 64
                vnetPutBe16 r 24 0
                vnetPutBe16 r 24 (vnetCsum r 14 ihl)
                kWr8 r icmp 0
                vnetPutBe16 r (icmp + 2) 0
                vnetPutBe16 r (icmp + 2) (vnetCsum r icmp (tot - ihl))
                14 + tot
        else 0

// Pending frames for the guest: page area, 4 slots of 2 KiB at +0x2000,
// count at state +0x100 (ring of slots: head +0x108, len per slot at +0x110..)
let vnetQueue (st: KPtr) (src: KPtr) (len: int) =
    let cnt = hvRdI st 0x100
    if cnt < 4 && len <= 2000 then
        let slot = (hvRdI st 0x108 + cnt) &&& 3
        let a = kAdd st (0x2000 + slot * 0x800)
        hvZero a VNET_HDR
        hvCopy (kAdd a VNET_HDR) src len
        hvWrI st (0x110 + slot * 8) (len + VNET_HDR)
        hvWrI st 0x100 (cnt + 1)

// Move pending frames into guest rx buffers; returns frames delivered
let vnetFlushRx (st: KPtr) (rxq: KPtr) : int =
    let mutable n = 0
    let mutable go = 1
    while go = 1 && hvRdI st 0x100 > 0 do
        let head = bqPop rxq
        if head < 0 then go <- 0
        else
            let slot = hvRdI st 0x108 &&& 3
            let a = kAdd st (0x2000 + slot * 0x800)
            // num_buffers = 1 (offset 10 in the v1 header)
            kWr16 a 10 1
            let w = bqScatter rxq head a (hvRdI st (0x110 + slot * 8))
            bqPush rxq head w
            hvWrI st 0x108 ((slot + 1) &&& 3)
            hvWrI st 0x100 (hvRdI st 0x100 - 1)
            n <- n + 1
    n

let hvNetProc (ring: int) (vmmRing: int) (slot: int) =
    // state page: rxq at +0, txq at +64, pending at +0x100.., frame buf +0x1000, slots +0x2000
    let st = pageAllocContiguousK 4
    if not (hvNull st) then
        hvZero st 16384
        let rxq = st
        let txq = kAdd st BQ_SIZE
        let fb = kAdd st 0x1000
        let rb = kAdd st 0x1800
        let mutable running = 1
        while running = 1 do
            let x = sync (Recv ring) 0
            let mutable irq = 0
            if x >= 0x100000 then
                let q = msgReadI64 x 0
                if q = 0 then bqSetup rxq x
                elif q = 1 then bqSetup txq x
                msgRelease x
            elif x &&& 0xF000 = VIO_CODE_RESET then hvZero st 0x200
            elif x &&& 0xF000 = VIO_CODE_EXIT then running <- 0
            elif x &&& 0xF000 = VIO_CODE_NOTIFY then
                if x &&& 0xFF = 1 then
                    let mutable again = 1
                    while again = 1 do
                        bqNoNotify txq 1
                        let mutable head = bqPop txq
                        while head >= 0 do
                            let len = bqGather txq head fb 2048
                            bqPush txq head 0
                            irq <- 1
                            if len > VNET_HDR then
                                let rl = vnetRespond (kAdd fb VNET_HDR) (len - VNET_HDR) rb
                                if rl > 0 then vnetQueue st rb rl
                            head <- bqPop txq
                        bqNoNotify txq 0
                        again <- bqHasWork txq
            if vnetFlushRx st rxq > 0 then irq <- 1
            if irq = 1 then
                let _ = ringTryWriteWake vmmRing (VIO_CODE_IRQ ||| slot)
                ()
        let mutable i = 0
        while i < 4 do
            hvPageFree (kAdd st (i * 4096))
            i <- i + 1
        // the ack is the last message on the up ring; a full ring just waits
        while ringTryWriteWake vmmRing (VIO_CODE_GONE ||| slot) = 0 do yield_ ()
