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

let VIRTIO_MMIO_BASE = 0xD000 <<< 16
let VIRTIO_NSLOTS = 8

// Copy a string literal's bytes to host address h; returns the length
let vmPutStrAtRaw (h: int) (str: string) : int =
    let p = objAddr str
    let len = (ptrRead64 p >>> 16) &&& 0xFFFF
    let mutable i = 0
    while i < len do
        ptrWrite8 (h + i) (ptrRead8 (p + 16 + i))
        i <- i + 1
    len

let vioSlot (vm: int) (slot: int) = vm + VM_VIRTIO + slot * VIO_SLOT
let vioQ (s: int) (q: int) = s + VIO_Q + q * 0x30

// Register a device in a slot (VMM side, before boot). ring: VMM -> backend,
// up: backend -> VMM (every ring has one writer and one reader)
let vioAdd (vm: int) (slot: int) (devId: int) (irq: int) (nq: int) (features: int) (ring: int) (up: int) =
    let s = vioSlot vm slot
    memzero s VIO_SLOT
    ptrWrite64 (s + VIO_DEVID) devId
    ptrWrite64 (s + VIO_IRQ) irq
    ptrWrite64 (s + VIO_NQ) nq
    ptrWrite64 (s + VIO_QMAX) 256
    ptrWrite64 (s + VIO_DEVFEAT) (features ||| (1 <<< 32))     // VIRTIO_F_VERSION_1
    ptrWrite64 (s + VIO_RING) ring
    ptrWrite64 (s + VIO_UPRING) up

// Linux cmdline fragment for the slots in use: virtio_mmio.device=4K@addr:irq
let vioCmdline (vm: int) (dst: int) : int =
    let mutable n = 0
    let mutable i = 0
    while i < VIRTIO_NSLOTS do
        let s = vioSlot vm i
        if ptrRead64 (s + VIO_DEVID) <> 0 then
            n <- n + vmPutStrAtRaw (dst + n) " virtio_mmio.device=4K@0x"
            let a = VIRTIO_MMIO_BASE + i * 0x1000
            let mutable sh = 28
            while sh >= 0 do
                let d = (a >>> sh) &&& 15
                ptrWrite8 (dst + n) (if d < 10 then 48 + d else 87 + d)
                n <- n + 1
                sh <- sh - 4
            ptrWrite8 (dst + n) 58
            n <- n + 1
            let irq = ptrRead64 (s + VIO_IRQ)
            if irq >= 10 then
                ptrWrite8 (dst + n) (48 + irq / 10)
                n <- n + 1
            ptrWrite8 (dst + n) (48 + irq % 10)
            n <- n + 1
        i <- i + 1
    n

// Backend asked for an interrupt (used buffers added)
let vioRaise (vm: int) (slot: int) =
    let s = vioSlot vm slot
    let old = ptrRead64 (s + VIO_ISR)
    ptrWrite64 (s + VIO_ISR) (old ||| 1)
    if old = 0 then vIoapicPulse vm (ptrRead64 (s + VIO_IRQ))

let vioSend (s: int) (code: int) =
    let r = ptrRead64 (s + VIO_RING)
    if r <> 0 then
        let _ = ringTryWriteWake r code
        ()

// Queue became ready: hand its geometry to the backend
let vioQueueSetup (vm: int) (s: int) (q: int) =
    let qq = vioQ s q
    let m = msgAlloc 64
    if m <> 0 then
        msgWriteI64 m 0 q
        msgWriteI64 m 8 (ptrRead64 qq)
        msgWriteI64 m 16 (ptrRead64 (qq + 16))
        msgWriteI64 m 24 (ptrRead64 (qq + 24))
        msgWriteI64 m 32 (ptrRead64 (qq + 32))
        msgWriteI64 m 40 (ptrRead64 (vm + VM_RAMHPA))         // RAM map (2 MiB chunks)
        msgWriteI64 m 48 (ptrRead64 (vm + VM_RAMSIZE))
        let r = ptrRead64 (s + VIO_RING)
        if r = 0 || ringTryWriteWake r m = 0 then msgRelease m

let vioMmioRead (vm: int) (slot: int) (off: int) : int =
    let s = vioSlot vm slot
    let dev = ptrRead64 (s + VIO_DEVID)
    if dev = 0 then (if off = 0 then 0 else 0)
    elif off = 0x000 then 0x74726976
    elif off = 0x004 then 2
    elif off = 0x008 then dev
    elif off = 0x00C then 0x554D4551
    elif off = 0x010 then
        let f = ptrRead64 (s + VIO_DEVFEAT)
        if ptrRead64 (s + VIO_DEVFSEL) = 0 then f &&& hvM32
        elif ptrRead64 (s + VIO_DEVFSEL) = 1 then (f >>> 32) &&& hvM32
        else 0
    elif off = 0x034 then
        let q = ptrRead64 (s + VIO_QSEL)
        if q < ptrRead64 (s + VIO_NQ) then ptrRead64 (s + VIO_QMAX) else 0
    elif off = 0x044 then
        let q = ptrRead64 (s + VIO_QSEL)
        if q < 4 then ptrRead64 (vioQ s q + 8) else 0
    elif off = 0x060 then ptrRead64 (s + VIO_ISR)
    elif off = 0x070 then ptrRead64 (s + VIO_STATUS)
    elif off = 0x0FC then ptrRead64 (s + VIO_CFGGEN)
    elif off >= 0x100 && off < 0x1C0 then ptrRead32 (s + VIO_CFG + off - 0x100)
    else 0

// Byte/word config reads need the exact width
let vioMmioReadSized (vm: int) (slot: int) (off: int) (size: int) : int =
    if off >= 0x100 && off < 0x1C0 then
        let a = vioSlot vm slot + VIO_CFG + off - 0x100
        if size = 1 then ptrRead8 a elif size = 2 then ptrRead16 a elif size = 4 then ptrRead32 a else ptrRead64 a
    else vioMmioRead vm slot off

let vioSetQField (s: int) (fieldOff: int) (lowHalf: int) (x: int) =
    let q = ptrRead64 (s + VIO_QSEL)
    if q < 4 then
        let a = vioQ s q + fieldOff
        let old = ptrRead64 a
        let nv = if lowHalf = 1 then (old &&& ~~~hvM32) ||| (x &&& hvM32) else (old &&& hvM32) ||| ((x &&& hvM32) <<< 32)
        ptrWrite64 a nv

let vioReset (s: int) =
    ptrWrite64 (s + VIO_STATUS) 0
    ptrWrite64 (s + VIO_ISR) 0
    ptrWrite64 (s + VIO_DRVFEAT) 0
    memzero (s + VIO_Q) 0xC0
    vioSend s VIO_CODE_RESET

// virtio-input config: answer the (select, subsel) the guest just wrote.
// Layout at VIO_CFG: select, subsel, size, 5 reserved, data[128].
let vioCfgBit (d: int) (bit: int) =
    ptrWrite8 (d + (bit >>> 3)) (ptrRead8 (d + (bit >>> 3)) ||| (1 <<< (bit &&& 7)))

let vioInputCfg (s: int) =
    let c = s + VIO_CFG
    let sel = ptrRead8 c
    let sub = ptrRead8 (c + 1)
    let kind = ptrRead64 (s + VIO_KIND)
    let d = c + 8
    memzero d 128
    let mutable size = 0
    if sel = 1 then
        size <- vmPutStrAtRaw d (if kind = 1 then "FSC VM keyboard" else "FSC VM tablet")
    elif sel = 3 then
        // bustype BUS_VIRTUAL, vendor, product, version
        ptrWrite16 d 6
        ptrWrite16 (d + 2) 0x1AF4
        ptrWrite16 (d + 4) (0x100 + kind)
        ptrWrite16 (d + 6) 1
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
        ptrWrite32 d 0
        ptrWrite32 (d + 4) 32767
        size <- 20
    ptrWrite8 (c + 2) size

let vioMmioWrite (vm: int) (slot: int) (off: int) (x: int) =
    let s = vioSlot vm slot
    if ptrRead64 (s + VIO_DEVID) = 0 then ()
    elif off = 0x014 then ptrWrite64 (s + VIO_DEVFSEL) x
    elif off = 0x020 then
        let sel = ptrRead64 (s + VIO_DRVFSEL)
        let old = ptrRead64 (s + VIO_DRVFEAT)
        if sel = 0 then ptrWrite64 (s + VIO_DRVFEAT) ((old &&& ~~~hvM32) ||| (x &&& hvM32))
        elif sel = 1 then ptrWrite64 (s + VIO_DRVFEAT) ((old &&& hvM32) ||| ((x &&& hvM32) <<< 32))
    elif off = 0x024 then ptrWrite64 (s + VIO_DRVFSEL) x
    elif off = 0x030 then ptrWrite64 (s + VIO_QSEL) x
    elif off = 0x038 then
        let q = ptrRead64 (s + VIO_QSEL)
        if q < 4 then ptrWrite64 (vioQ s q) x
    elif off = 0x044 then
        let q = ptrRead64 (s + VIO_QSEL)
        if q < ptrRead64 (s + VIO_NQ) then
            ptrWrite64 (vioQ s q + 8) (x &&& 1)
            if x &&& 1 = 1 then vioQueueSetup vm s q
    elif off = 0x050 then
        if x < ptrRead64 (s + VIO_NQ) then vioSend s (VIO_CODE_NOTIFY ||| x)
    elif off = 0x064 then ptrWrite64 (s + VIO_ISR) (ptrRead64 (s + VIO_ISR) &&& ~~~x)
    elif off = 0x070 then
        if x = 0 then vioReset s else ptrWrite64 (s + VIO_STATUS) x
    elif off = 0x080 then vioSetQField s 16 1 x
    elif off = 0x084 then vioSetQField s 16 0 x
    elif off = 0x090 then vioSetQField s 24 1 x
    elif off = 0x094 then vioSetQField s 24 0 x
    elif off = 0x0A0 then vioSetQField s 32 1 x
    elif off = 0x0A4 then vioSetQField s 32 0 x
    elif (off = 0x100 || off = 0x101) && ptrRead64 (s + VIO_DEVID) = 18 then
        ptrWrite8 (s + VIO_CFG + off - 0x100) (x &&& 0xFF)
        vioInputCfg s
    elif off = 0x104 && ptrRead64 (s + VIO_DEVID) = 16 then
        // virtio-gpu events_clear
        ptrWrite32 (s + VIO_CFG) (ptrRead32 (s + VIO_CFG) &&& ~~~x)
    else ()

// Backend reports a config change (virtio-gpu: VIRTIO_GPU_EVENT_DISPLAY)
let vioConfigChanged (vm: int) (slot: int) =
    let s = vioSlot vm slot
    if ptrRead64 (s + VIO_DEVID) = 16 then ptrWrite32 (s + VIO_CFG) (ptrRead32 (s + VIO_CFG) ||| 1)
    ptrWrite64 (s + VIO_CFGGEN) (ptrRead64 (s + VIO_CFGGEN) + 1)
    let old = ptrRead64 (s + VIO_ISR)
    ptrWrite64 (s + VIO_ISR) (old ||| 2)
    if old = 0 then vIoapicPulse vm (ptrRead64 (s + VIO_IRQ))

// ============================================================================
// Backend side: a virtqueue view inside a backend proc. Per queue (raw
// page owned by the backend, 64 bytes per queue):
//   +0 num, +8 desc host, +16 avail host, +24 used host, +32 last avail idx,
//   +40 ram host base, +48 ram size, +56 ready
// ============================================================================

let BQ_SIZE = 64

// bq +40: the guest's RAM map (one host address per 2 MiB, 0 = hole),
// +48: end of the guest-physical range.
let bqChunk (bq: int) (gpa: int) : int = ptrRead64 (ptrRead64 (bq + 40) + (gpa >>> 21) * 8)

// 1 if [gpa, gpa+len) is guest RAM (any number of chunks)
let bqRangeOk (bq: int) (gpa: int) (len: int) : int =
    let size = ptrRead64 (bq + 48)
    if gpa < 0 || len < 0 || gpa + len > size || gpa + len < gpa then 0
    elif len = 0 then 1
    else
        let mutable ok = 1
        let mutable c = gpa >>> 21
        while ok = 1 && c <= ((gpa + len - 1) >>> 21) do
            if ptrRead64 (ptrRead64 (bq + 40) + c * 8) = 0 then ok <- 0
            c <- c + 1
        ok

// Guest-physical range -> host address, 0 unless it is RAM within one chunk
// (descriptor rings, headers, status bytes: callers copy bulk data with
// bqCopyIn / bqCopyOut, which cross chunks)
let bqHost (bq: int) (gpa: int) (len: int) : int =
    let size = ptrRead64 (bq + 48)
    if gpa < 0 || len < 0 || gpa + len > size || gpa + len < gpa then 0
    elif len > 0 && (gpa >>> 21) <> ((gpa + len - 1) >>> 21) then 0
    else
        let c = bqChunk bq gpa
        if c = 0 then 0 else c + (gpa &&& 0x1FFFFF)

// Guest -> host copy; 0 if the range is not RAM
let bqCopyIn (bq: int) (dst: int) (gpa: int) (len: int) : int =
    if bqRangeOk bq gpa len = 0 then 0
    else
        let mutable done_ = 0
        while done_ < len do
            let g = gpa + done_
            let room = 0x200000 - (g &&& 0x1FFFFF)
            let take = if room < len - done_ then room else len - done_
            memCopy (dst + done_) (bqChunk bq g + (g &&& 0x1FFFFF)) take
            done_ <- done_ + take
        1

// Host -> guest copy; 0 if the range is not RAM
let bqCopyOut (bq: int) (gpa: int) (src: int) (len: int) : int =
    if bqRangeOk bq gpa len = 0 then 0
    else
        let mutable done_ = 0
        while done_ < len do
            let g = gpa + done_
            let room = 0x200000 - (g &&& 0x1FFFFF)
            let take = if room < len - done_ then room else len - done_
            memCopy (bqChunk bq g + (g &&& 0x1FFFFF)) (src + done_) take
            done_ <- done_ + take
        1

let bqSetup (bq: int) (m: int) =
    let num = msgReadI64 m 8
    ptrWrite64 (bq + 40) (msgReadI64 m 40)
    ptrWrite64 (bq + 48) (msgReadI64 m 48)
    ptrWrite64 bq num
    ptrWrite64 (bq + 8) (bqHost bq (msgReadI64 m 16) (num * 16))
    ptrWrite64 (bq + 16) (bqHost bq (msgReadI64 m 24) (6 + num * 2))
    ptrWrite64 (bq + 24) (bqHost bq (msgReadI64 m 32) (6 + num * 8))
    ptrWrite64 (bq + 32) 0
    let ok = if ptrRead64 (bq + 8) <> 0 && ptrRead64 (bq + 16) <> 0 && ptrRead64 (bq + 24) <> 0 && num > 0 && num &&& (num - 1) = 0 then 1 else 0
    ptrWrite64 (bq + 56) ok

// Next available chain head, or -1
let bqPop (bq: int) : int =
    if ptrRead64 (bq + 56) = 0 then -1
    else
        let avail = ptrRead64 (bq + 16)
        let last = ptrRead64 (bq + 32)
        let idx = ptrRead16 (avail + 2)
        if (idx - last) &&& 0xFFFF = 0 then -1
        else
            let num = ptrRead64 bq
            let head = ptrRead16 (avail + 4 + (last &&& (num - 1)) * 2)
            ptrWrite64 (bq + 32) ((last + 1) &&& 0xFFFF)
            if head < num then head else -1

// Descriptor fields
let bqDesc (bq: int) (i: int) = ptrRead64 (bq + 8) + (i &&& (ptrRead64 bq - 1)) * 16
let bqDescAddr (bq: int) (i: int) = ptrRead64 (bqDesc bq i)
let bqDescLen (bq: int) (i: int) = ptrRead32 (bqDesc bq i + 8)
let bqDescFlags (bq: int) (i: int) = ptrRead16 (bqDesc bq i + 12)
let bqDescNext (bq: int) (i: int) = ptrRead16 (bqDesc bq i + 14)

let bqPush (bq: int) (head: int) (len: int) =
    let used = ptrRead64 (bq + 24)
    let num = ptrRead64 bq
    let idx = ptrRead16 (used + 2)
    let e = used + 4 + (idx &&& (num - 1)) * 8
    ptrWrite32 e head
    ptrWrite32 (e + 4) len
    cpuMfence ()
    ptrWrite16 (used + 2) ((idx + 1) &&& 0xFFFF)

// VRING_USED_F_NO_NOTIFY on/off
let bqNoNotify (bq: int) (on: int) =
    if ptrRead64 (bq + 56) = 1 then
        ptrWrite16 (ptrRead64 (bq + 24)) on
        cpuMfence ()

let bqHasWork (bq: int) : int =
    if ptrRead64 (bq + 56) = 0 then 0
    else
        let idx = ptrRead16 (ptrRead64 (bq + 16) + 2)
        if (idx - ptrRead64 (bq + 32)) &&& 0xFFFF <> 0 then 1 else 0

// ============================================================================
// virtio-console backend proc (device 3, single port: rx q0, tx q1)
// Guest hvc0 output goes to our log as "[H<vm>] ..." lines.
// ============================================================================

let hvConLine (lb: int) (vmId: int) =
    let n = ptrRead64 lb
    if n > 0 then
        putcLineAcquire ()
        putc 91
        putc 72
        putd vmId
        putc 93
        putc 32
        let mutable i = 0
        while i < n do
            let c = ptrRead8 (lb + 8 + i)
            if c >= 32 && c < 127 then putc c else putc 46
            i <- i + 1
        putc 13
        putc 10
        putcLineRelease ()
        ptrWrite64 lb 0

let hvConByte (lb: int) (vmId: int) (c: int) =
    if c = 10 then hvConLine lb vmId
    elif c = 13 then ()
    else
        let n = ptrRead64 lb
        if n >= 240 then hvConLine lb vmId
        let n2 = ptrRead64 lb
        ptrWrite8 (lb + 8 + n2) c
        ptrWrite64 lb (n2 + 1)

// Drain the tx queue: returns chains completed
let hvConTx (bq: int) (lb: int) (vmId: int) : int =
    let mutable done_ = 0
    let mutable head = bqPop bq
    while head >= 0 do
        let mutable d = head
        let mutable more = 1
        let mutable guard = 0
        while more = 1 && guard < 64 do
            let len = bqDescLen bq d
            let a = bqDescAddr bq d
            if bqRangeOk bq a len = 1 && bqDescFlags bq d &&& 2 = 0 then
                let mutable i = 0
                while i < len do
                    hvConByte lb vmId (ptrRead8 (bqHost bq (a + i) 1))
                    i <- i + 1
            if bqDescFlags bq d &&& 1 <> 0 then d <- bqDescNext bq d else more <- 0
            guard <- guard + 1
        bqPush bq head 0
        done_ <- done_ + 1
        head <- bqPop bq
    done_

let hvConProc (ring: int) (vmmRing: int) (slot: int) (vmId: int) =
    let page = pageAlloc ()
    if page <> 0 then
        memzero page 4096
        let rxq = page
        let txq = page + BQ_SIZE
        let lb = page + 1024
        let mutable running = 1
        while running = 1 do
            let x = sync (Recv ring) 0
            if x >= 0x100000 then
                let q = msgReadI64 x 0
                if q = 0 then bqSetup rxq x
                elif q = 1 then bqSetup txq x
                msgRelease x
            elif x &&& 0xF000 = VIO_CODE_RESET then
                memzero page 1024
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
        pageFree page
        // the ack is the last message on the up ring; a full ring just waits
        while ringTryWriteWake vmmRing (VIO_CODE_GONE ||| slot) = 0 do yield_ ()

// ============================================================================
// virtio-blk backend proc (device 2, one request queue). Backing store: a
// RAM disk of page-allocator memory owned by this proc (to be replaced by
// requests to the block layer, track V's bdev, through its ring).
// ============================================================================

let hvBlkReq (bq: int) (disk: int) (sectors: int) (head: int) : int =
    // header desc: type(u32) reserved(u32) sector(u64)
    let hlen = bqDescLen bq head
    let hh = bqHost bq (bqDescAddr bq head) 16
    if hh = 0 || hlen < 16 || bqDescFlags bq head &&& 1 = 0 then 0
    else
        let typ = ptrRead32 hh
        let mutable sector = ptrRead64 (hh + 8)
        let mutable status = 0
        let mutable total = 0
        let mutable d = bqDescNext bq head
        let mutable guard = 0
        let mutable statusAddr = 0
        while statusAddr = 0 && guard < 256 do
            let len = bqDescLen bq d
            let fl = bqDescFlags bq d
            let ga = bqDescAddr bq d
            if fl &&& 1 = 0 then
                // last descriptor: the status byte
                let h = bqHost bq ga 1
                statusAddr <- if h <> 0 && len >= 1 then h else -1
            elif bqRangeOk bq ga len = 0 then status <- 1
            elif typ = 0 || typ = 1 then
                if sector < 0 || sector * 512 + len > sectors * 512 then status <- 1
                else
                    if typ = 0 then
                        let _ = bqCopyOut bq ga (disk + sector * 512) len
                        ()
                    else
                        let _ = bqCopyIn bq (disk + sector * 512) ga len
                        ()
                    sector <- sector + len / 512
                    if typ = 0 then total <- total + len
            elif typ = 8 then
                // GET_ID: up to 20 bytes
                let mutable i = 0
                while i < len && i < 20 do
                    let h = bqHost bq (ga + i) 1
                    if h <> 0 then ptrWrite8 h (if i < 8 then ptrRead8 (objAddr "fsc-hvbk" + 16 + i) else 0)
                    i <- i + 1
                total <- total + len
            elif typ = 4 then ()
            else status <- 2
            if fl &&& 1 <> 0 then d <- bqDescNext bq d
            guard <- guard + 1
        if statusAddr > 0 then ptrWrite8 statusAddr status
        total + 1

let hvBlkProc (ring: int) (vmmRing: int) (slot: int) (sectors: int) =
    let page = pageAlloc ()
    let disk = pageAllocContiguous ((sectors * 512) / 4096)
    if page <> 0 && disk <> 0 then
        memzero page 4096
        memzero disk (sectors * 512)
        let bq = page
        let mutable running = 1
        while running = 1 do
            let x = sync (Recv ring) 0
            if x >= 0x100000 then
                if msgReadI64 x 0 = 0 then bqSetup bq x
                msgRelease x
            elif x &&& 0xF000 = VIO_CODE_RESET then memzero page 1024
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
        while i < (sectors * 512) / 4096 do
            pageFree (disk + i * 4096)
            i <- i + 1
        pageFree page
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
let bqGather (bq: int) (head: int) (dst: int) (max: int) : int =
    let mutable n = 0
    let mutable d = head
    let mutable more = 1
    let mutable guard = 0
    while more = 1 && guard < 64 do
        let len = bqDescLen bq d
        let fl = bqDescFlags bq d
        let ga = bqDescAddr bq d
        if fl &&& 2 = 0 && bqRangeOk bq ga len = 1 then
            let take = if n + len > max then max - n else len
            if take > 0 then
                let _ = bqCopyIn bq (dst + n) ga take
                n <- n + take
        if fl &&& 1 <> 0 then d <- bqDescNext bq d else more <- 0
        guard <- guard + 1
    n

// Copy len bytes from src into a chain's writable descriptors; returns bytes written
let bqScatter (bq: int) (head: int) (src: int) (len: int) : int =
    let mutable n = 0
    let mutable d = head
    let mutable more = 1
    let mutable guard = 0
    while more = 1 && n < len && guard < 64 do
        let dl = bqDescLen bq d
        let fl = bqDescFlags bq d
        let ga = bqDescAddr bq d
        if fl &&& 2 <> 0 && bqRangeOk bq ga dl = 1 then
            let take = if n + dl > len then len - n else dl
            let _ = bqCopyOut bq ga (src + n) take
            n <- n + take
        if fl &&& 1 <> 0 then d <- bqDescNext bq d else more <- 0
        guard <- guard + 1
    n

let vnetBe16 (a: int) = (ptrRead8 a <<< 8) ||| ptrRead8 (a + 1)
let vnetPutBe16 (a: int) (x: int) =
    ptrWrite8 a ((x >>> 8) &&& 0xFF)
    ptrWrite8 (a + 1) (x &&& 0xFF)

let vnetOurMac (a: int) =
    ptrWrite8 a 0x52
    ptrWrite8 (a + 1) 0x54
    ptrWrite8 (a + 2) 0
    ptrWrite8 (a + 3) 0xFC
    ptrWrite8 (a + 4) 0
    ptrWrite8 (a + 5) 1

// our IPv4 address 10.0.100.1 as 4 bytes
let vnetIsOurIp (a: int) =
    if ptrRead8 a = 10 && ptrRead8 (a + 1) = 0 && ptrRead8 (a + 2) = 100 && ptrRead8 (a + 3) = 1 then 1 else 0

let vnetCsum (a: int) (len: int) : int =
    let mutable s = 0
    let mutable i = 0
    while i + 1 < len do
        s <- s + vnetBe16 (a + i)
        i <- i + 2
    if i < len then s <- s + (ptrRead8 (a + i) <<< 8)
    while s > 0xFFFF do s <- (s &&& 0xFFFF) + (s >>> 16)
    (~~~s) &&& 0xFFFF

// Build a reply to frame f (len) into r; returns reply length or 0
let vnetRespond (f: int) (len: int) (r: int) : int =
    if len < 14 then 0
    else
        let et = vnetBe16 (f + 12)
        if et = 0x0806 && len >= 42 && vnetBe16 (f + 20) = 1 && vnetIsOurIp (f + 38) = 1 then
            // ARP request for us -> reply
            memCopy r (f + 6) 6
            vnetOurMac (r + 6)
            vnetPutBe16 (r + 12) 0x0806
            memCopy (r + 14) (f + 14) 6
            vnetPutBe16 (r + 20) 2
            vnetOurMac (r + 22)
            memCopy (r + 28) (f + 38) 4
            memCopy (r + 32) (f + 22) 10
            42
        elif et = 0x0800 && len >= 34 && ptrRead8 (f + 23) = 1 && vnetIsOurIp (f + 30) = 1 then
            let ihl = (ptrRead8 (f + 14) &&& 15) * 4
            let tot = vnetBe16 (f + 16)
            let icmp = 14 + ihl
            if tot + 14 > len || tot < ihl + 8 || ptrRead8 (f + icmp) <> 8 then 0
            else
                memCopy r f (14 + tot)
                memCopy r (f + 6) 6
                vnetOurMac (r + 6)
                memCopy (r + 26) (f + 30) 4
                memCopy (r + 30) (f + 26) 4
                ptrWrite8 (r + 22) 64
                vnetPutBe16 (r + 24) 0
                vnetPutBe16 (r + 24) (vnetCsum (r + 14) ihl)
                ptrWrite8 (r + icmp) 0
                vnetPutBe16 (r + icmp + 2) 0
                vnetPutBe16 (r + icmp + 2) (vnetCsum (r + icmp) (tot - ihl))
                14 + tot
        else 0

// Pending frames for the guest: page area, 4 slots of 2 KiB at +0x2000,
// count at state +0x100 (ring of slots: head +0x108, len per slot at +0x110..)
let vnetQueue (st: int) (src: int) (len: int) =
    let cnt = ptrRead64 (st + 0x100)
    if cnt < 4 && len <= 2000 then
        let slot = (ptrRead64 (st + 0x108) + cnt) &&& 3
        memzero (st + 0x2000 + slot * 0x800) VNET_HDR
        memCopy (st + 0x2000 + slot * 0x800 + VNET_HDR) src len
        ptrWrite64 (st + 0x110 + slot * 8) (len + VNET_HDR)
        ptrWrite64 (st + 0x100) (cnt + 1)

// Move pending frames into guest rx buffers; returns frames delivered
let vnetFlushRx (st: int) (rxq: int) : int =
    let mutable n = 0
    let mutable go = 1
    while go = 1 && ptrRead64 (st + 0x100) > 0 do
        let head = bqPop rxq
        if head < 0 then go <- 0
        else
            let slot = ptrRead64 (st + 0x108) &&& 3
            let a = st + 0x2000 + slot * 0x800
            // num_buffers = 1 (offset 10 in the v1 header)
            ptrWrite16 (a + 10) 1
            let w = bqScatter rxq head a (ptrRead64 (st + 0x110 + slot * 8))
            bqPush rxq head w
            ptrWrite64 (st + 0x108) ((slot + 1) &&& 3)
            ptrWrite64 (st + 0x100) (ptrRead64 (st + 0x100) - 1)
            n <- n + 1
    n

let hvNetProc (ring: int) (vmmRing: int) (slot: int) =
    // state page: rxq at +0, txq at +64, pending at +0x100.., frame buf +0x1000, slots +0x2000
    let st = pageAllocContiguous 4
    if st <> 0 then
        memzero st 16384
        let rxq = st
        let txq = st + BQ_SIZE
        let fb = st + 0x1000
        let rb = st + 0x1800
        let mutable running = 1
        while running = 1 do
            let x = sync (Recv ring) 0
            let mutable irq = 0
            if x >= 0x100000 then
                let q = msgReadI64 x 0
                if q = 0 then bqSetup rxq x
                elif q = 1 then bqSetup txq x
                msgRelease x
            elif x &&& 0xF000 = VIO_CODE_RESET then memzero st 0x200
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
                                let rl = vnetRespond (fb + VNET_HDR) (len - VNET_HDR) rb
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
            pageFree (st + i * 4096)
            i <- i + 1
        // the ack is the last message on the up ring; a full ring just waits
        while ringTryWriteWake vmmRing (VIO_CODE_GONE ||| slot) = 0 do yield_ ()
