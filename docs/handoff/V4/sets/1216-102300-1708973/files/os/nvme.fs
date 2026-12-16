[<AutoOpen>]
module Nvme

// ============================================================================
// NVMe driver (NVMe 1.4 / 2.0 base spec), track V.
//
// Init (kernel context, polled): CC.EN=0 -> wait CSTS.RDY=0 (CAP.TO), admin
// queues (AQA/ASQ/ACQ), CC (4 KiB pages, 64/16-byte entries, NVM set) -> wait
// RDY=1, Identify Controller, Set Features #Queues, create one I/O CQ+SQ pair,
// Identify active namespace list + each namespace -> bdevRegister.
// Runtime: one driver process per controller (nvmeServe) owns the I/O queue;
// requests arrive as msgs on its ring; completions by MSI-X (vector 0 of the
// table, shared with the admin CQ) with a timed polling fallback.
// ============================================================================

let nvmeMaxCtrl = 8
let mutable nvmeCount = 0
let nvmeCtrls : int[] = Array.zeroCreate 8

// Controller state page offsets (i64)
let NC_BAR = 0
let NC_STRIDE = 8
let NC_MQES = 16
let NC_TOUS = 24
let NC_ASQ = 32
let NC_ACQ = 40
let NC_ASQT = 48
let NC_ACQH = 56
let NC_ACQP = 64
let NC_IOSQ = 72
let NC_IOCQ = 80
let NC_IOSQT = 88
let NC_IOCQH = 96
let NC_IOCQP = 104
let NC_QD = 112
let NC_MAXB = 120      // max transfer bytes
let NC_NN = 128
let NC_VWC = 136
let NC_VEC = 144       // 0 = polling only
let NC_BUS = 152
let NC_DEV = 160
let NC_FUNC = 168
let NC_IDX = 176
let NC_RING = 184
let NC_IDBUF = 192
let NC_PRP = 200       // qd pages of PRP lists (one per CID)
let NC_CID = 208       // cid table page: 32 bytes per cid: msg, t0, lost
let NC_INFL = 216
let NC_DONE = 224
let NC_POLLS = 232
let NC_TIMEOUTS = 240
let NC_NSCOUNT = 248
let NC_LOST = 256      // lost interrupts detected by the watchdog
let NC_WDPEND = 264    // watchdog: completion visible at the previous tick
let NC_WDIRQ = 272     // watchdog: irq count at that tick
let NC_FAULT = 280     // test knob: drop one interrupt (fw_cfg opt/fsc/stor_fault)
let NC_IRQS = 288      // interrupt wakes seen

let ncGet (c: int) (off: int) = ptrRead64 (c + off)
let ncSet (c: int) (off: int) (v: int) = ptrWrite64 (c + off) v

let nvmeAqDepth = 32
let nvmeIoTimeoutUs = 30000000      // 30 s per I/O command
let nvmeAdminTimeoutUs = 5000000    // 5 s per admin command

// --- registers ---
let nvmeR32 (c: int) (off: int) = ptrRead32 (ncGet c NC_BAR + off)
let nvmeW32 (c: int) (off: int) (v: int) = ptrWrite32 (ncGet c NC_BAR + off) v
let nvmeR64 (c: int) (off: int) = (nvmeR32 c off) ||| ((nvmeR32 c (off + 4)) <<< 32)
let nvmeW64 (c: int) (off: int) (v: int) =
    nvmeW32 c off (v &&& u32Mask)
    nvmeW32 c (off + 4) (v >>> 32)

let nvmeSqDb (c: int) (qid: int) = 0x1000 + (2 * qid) * ncGet c NC_STRIDE
let nvmeCqDb (c: int) (qid: int) = 0x1000 + (2 * qid + 1) * ncGet c NC_STRIDE

let nvmeRdy (c: int) = nvmeR32 c 0x1C &&& 1
let nvmeCfs (c: int) = (nvmeR32 c 0x1C >>> 1) &&& 1

// Wait for CSTS.RDY = want within CAP.TO. 1 = ok.
let nvmeWaitRdy (c: int) (want: int) =
    let dl = bdevDeadline (ncGet c NC_TOUS)
    let mutable ok = 0
    let mutable gone = 0
    while ok = 0 && gone = 0 do
        let st = nvmeR32 c 0x1C
        if st = u32Mask then gone <- 1        // device fell off the bus
        elif (st &&& 1) = want then ok <- 1
        elif bdevExpired dl = 1 then gone <- 1
        else delayUs 100
    ok

let nvmeLog (c: int) (s: string) =
    putS "[NVME"
    putd (ncGet c NC_IDX)
    putS "] "
    putS s

// --- admin queue (polled, init time only) ---

// Build the common SQE fields at sqe (64 bytes)
let nvmeSqeFill (sqe: int) (opc: int) (cid: int) (nsid: int) (prp1: int) (prp2: int) =
    memzero sqe 64
    ptrWrite32 sqe (opc ||| (cid <<< 16))
    ptrWrite32 (sqe + 4) nsid
    ptrWrite64 (sqe + 24) prp1
    ptrWrite64 (sqe + 32) prp2

// Wait for the next admin CQE; returns status field (0 ok), -1 timeout
let nvmeAdminWait (c: int) =
    let head = ncGet c NC_ACQH
    let cqe = ncGet c NC_ACQ + head * 16
    let phase = ncGet c NC_ACQP
    let dl = bdevDeadline nvmeAdminTimeoutUs
    let mutable st = -2
    while st = -2 do
        let dw3 = ptrRead32 (cqe + 12)
        if ((dw3 >>> 16) &&& 1) = phase then
            st <- (dw3 >>> 17) &&& 0x7FFF
        elif bdevExpired dl = 1 then st <- -1
        else cpuPause ()
    if st >= 0 then
        let nh = head + 1
        if nh >= nvmeAqDepth then
            ncSet c NC_ACQH 0
            ncSet c NC_ACQP (1 - phase)
        else ncSet c NC_ACQH nh
        nvmeW32 c (nvmeCqDb c 0) (ncGet c NC_ACQH)
    st

// Submit one admin command and wait. cdw10..12 given; returns status.
let nvmeAdmin (c: int) (opc: int) (nsid: int) (prp1: int) (cdw10: int) (cdw11: int) =
    let tail = ncGet c NC_ASQT
    let sqe = ncGet c NC_ASQ + tail * 64
    nvmeSqeFill sqe opc tail nsid prp1 0
    ptrWrite32 (sqe + 40) cdw10
    ptrWrite32 (sqe + 44) cdw11
    let nt = if tail + 1 >= nvmeAqDepth then 0 else tail + 1
    ncSet c NC_ASQT nt
    cpuMfence ()
    nvmeW32 c (nvmeSqDb c 0) nt
    nvmeAdminWait c

let nvmeIdentify (c: int) (cns: int) (nsid: int) =
    nvmeAdmin c 0x06 nsid (ncGet c NC_IDBUF) cns 0

// --- controller bring-up ---

let nvmeAllocQueues (c: int) =
    let asq = pageAllocContiguous 1
    let acq = pageAllocContiguous 1
    let idb = pageAllocContiguous 1
    let iosq = pageAllocContiguous 1
    let iocq = pageAllocContiguous 1
    let cidt = pageAllocContiguous 1
    let prp = pageAllocContiguous 64
    if asq = 0 || acq = 0 || idb = 0 || iosq = 0 || iocq = 0 || cidt = 0 || prp = 0 then 0
    else
        memzero asq 4096
        memzero acq 4096
        memzero iosq 4096
        memzero iocq 4096
        memzero cidt 4096
        ncSet c NC_ASQ asq
        ncSet c NC_ACQ acq
        ncSet c NC_IDBUF idb
        ncSet c NC_IOSQ iosq
        ncSet c NC_IOCQ iocq
        ncSet c NC_CID cidt
        ncSet c NC_PRP prp
        1

// Disable, program admin queues, enable. 1 = controller ready.
let nvmeResetEnable (c: int) =
    let cc = nvmeR32 c 0x14
    if (cc &&& 1) = 1 then
        // A controller mid-enable must reach RDY=1 before EN may be cleared
        let _ = nvmeWaitRdy c 1
        nvmeW32 c 0x14 (cc &&& ~~~1)
    if nvmeWaitRdy c 0 = 0 then
        nvmeLog c "timeout waiting for RDY=0\n"
        0
    else
        nvmeW32 c 0x24 (((nvmeAqDepth - 1) <<< 16) ||| (nvmeAqDepth - 1))
        nvmeW64 c 0x28 (ncGet c NC_ASQ)
        nvmeW64 c 0x30 (ncGet c NC_ACQ)
        ncSet c NC_ASQT 0
        ncSet c NC_ACQH 0
        ncSet c NC_ACQP 1
        // IOCQES=4 (16B), IOSQES=6 (64B), MPS=0 (4 KiB), AMS=RR, CSS=NVM, EN
        nvmeW32 c 0x14 ((4 <<< 20) ||| (6 <<< 16) ||| 1)
        if nvmeWaitRdy c 1 = 0 then
            nvmeLog c "timeout waiting for RDY=1"
            if nvmeCfs c = 1 then putS " (CFS)"
            nl ()
            0
        else 1

let nvmePutAscii (a: int) (n: int) =
    let mutable i = 0
    let mutable lastNs = 0
    while i < n do
        if ptrRead8 (a + i) <> 32 then lastNs <- i + 1
        i <- i + 1
    i <- 0
    while i < lastNs do
        let ch = ptrRead8 (a + i)
        putc (if ch >= 32 && ch < 127 then ch else 63)
        i <- i + 1

// Identify Controller: model, MDTS, NN, VWC
let nvmeIdCtrl (c: int) =
    let st = nvmeIdentify c 1 0
    if st <> 0 then
        nvmeLog c "Identify Controller failed st="
        putx st
        nl ()
        0
    else
        let b = ncGet c NC_IDBUF
        let mdts = ptrRead8 (b + 77)
        let mpsMin = 4096 <<< (((nvmeR64 c 0) >>> 48) &&& 0xF)
        let lim = 131072
        let mx = if mdts = 0 then lim else mpsMin <<< mdts
        ncSet c NC_MAXB (if mx > lim then lim else mx)
        ncSet c NC_NN (ptrRead32 (b + 516))
        ncSet c NC_VWC (ptrRead8 (b + 525) &&& 1)
        nvmeLog c "model=\""
        nvmePutAscii (b + 24) 40
        putS "\" sn=\""
        nvmePutAscii (b + 4) 20
        putS "\" fw=\""
        nvmePutAscii (b + 64) 8
        putS "\" nn="
        putd (ncGet c NC_NN)
        putS " mdts="
        putd mdts
        putS " vwc="
        putd (ncGet c NC_VWC)
        nl ()
        1

// Number of Queues feature, then I/O CQ 1 + SQ 1
let nvmeCreateIoQueues (c: int) =
    let qd = ncGet c NC_QD
    let st0 = nvmeAdmin c 0x09 0 0 0x07 0     // 1 SQ + 1 CQ (0-based)
    if st0 <> 0 then
        nvmeLog c "Set Features #queues st="
        putx st0
        nl ()
    let ien = if ncGet c NC_VEC <> 0 then 2 else 0
    // Create I/O CQ: QID 1, size qd, PC | IEN, IV 0
    let st1 = nvmeAdmin c 0x05 0 (ncGet c NC_IOCQ) (((qd - 1) <<< 16) ||| 1) (1 ||| ien)
    if st1 <> 0 then
        nvmeLog c "Create I/O CQ st="
        putx st1
        nl ()
        0
    else
        // Create I/O SQ: QID 1, size qd, PC, CQID 1
        let st2 = nvmeAdmin c 0x01 0 (ncGet c NC_IOSQ) (((qd - 1) <<< 16) ||| 1) ((1 <<< 16) ||| 1)
        if st2 <> 0 then
            nvmeLog c "Create I/O SQ st="
            putx st2
            nl ()
            0
        else
            ncSet c NC_IOSQT 0
            ncSet c NC_IOCQH 0
            ncSet c NC_IOCQP 1
            1

// Register one namespace. Skips inactive / extended-LBA-metadata formats.
let nvmeAddNs (c: int) (nsid: int) =
    let st = nvmeIdentify c 0 nsid
    if st = 0 then
        let b = ncGet c NC_IDBUF
        let nsze = ptrRead64 b
        let flbas = ptrRead8 (b + 26)
        let nlbaf = ptrRead8 (b + 25)
        let fmt = (flbas &&& 0xF) ||| (if nlbaf >= 16 then ((flbas >>> 5) &&& 3) <<< 4 else 0)
        let lbaf = ptrRead32 (b + 128 + fmt * 4)
        let ms = lbaf &&& 0xFFFF
        let lbads = (lbaf >>> 16) &&& 0xFF
        let bs = 1 <<< lbads
        if nsze = 0 then ()
        elif lbads < 9 || lbads > 12 || (ms <> 0 && (flbas &&& 0x10) <> 0) then
            nvmeLog c "ns "
            putd nsid
            putS " unsupported format\n"
        else
            let maxBlk = ncGet c NC_MAXB / bs
            let d = bdevRegister BDEV_NVME (ncGet c NC_RING) nsid bs nsze maxBlk (ncGet c NC_IDX) (ncGet c NC_VWC)
            ncSet c NC_NSCOUNT (ncGet c NC_NSCOUNT + 1)
            nvmeLog c "ns "
            putd nsid
            putS " -> bdev"
            putd d
            putS ": "
            putd nsze
            putS " x "
            putd bs
            putS "B ("
            putd ((nsze * bs) >>> 20)
            putS " MiB)\n"

// Active namespace list (CNS 2), falling back to probing 1..NN
let nvmeScanNs (c: int) =
    let st = nvmeIdentify c 2 0
    if st = 0 then
        let ids = pageAlloc ()
        bdevCopy ids (ncGet c NC_IDBUF) 4096
        let mutable i = 0
        let mutable stop = 0
        while i < 1024 && stop = 0 do
            let nsid = ptrRead32 (ids + i * 4)
            if nsid = 0 then stop <- 1
            else nvmeAddNs c nsid
            i <- i + 1
        pageFree ids
    else
        let nn = ncGet c NC_NN
        let lim = if nn > 64 then 64 else nn
        let mutable n = 1
        while n <= lim do
            nvmeAddNs c n
            n <- n + 1

let nvmeSetupIrq (c: int) =
    let bus = ncGet c NC_BUS
    let dev = ncGet c NC_DEV
    let fn = ncGet c NC_FUNC
    let cap = pciFindCap bus dev fn 0x11
    if cap <> 0 then
        let v = bdevIrqAlloc ()
        if v <> 0 then
            let _ = msixSetup1 bus dev fn cap v
            pciIntxOff bus dev fn
            ncSet c NC_VEC v

// Full controller init. Returns 1 if usable.
let nvmeInitCtrl (c: int) =
    let cap = nvmeR64 c 0
    let mqes = (cap &&& 0xFFFF) + 1
    let tov = (cap >>> 24) &&& 0xFF
    let dstrd = (cap >>> 32) &&& 0xF
    let css = (cap >>> 37) &&& 0xFF
    let mpsMin = (cap >>> 48) &&& 0xF
    ncSet c NC_STRIDE (4 <<< dstrd)
    ncSet c NC_MQES mqes
    ncSet c NC_TOUS ((if tov = 0 then 1 else tov) * 500000)
    ncSet c NC_QD (if mqes < 64 then mqes else 64)
    let vs = nvmeR32 c 8
    nvmeLog c "ver="
    putd (vs >>> 16)
    putc 46
    putd ((vs >>> 8) &&& 0xFF)
    putS " mqes="
    putd mqes
    putS " to="
    putd (tov * 500)
    putS "ms dstrd="
    putd dstrd
    putS " css="
    putx8 css
    nl ()
    if mpsMin <> 0 || (css &&& 1) = 0 then
        nvmeLog c "unsupported (MPSMIN>4K or no NVM command set)\n"
        0
    elif nvmeAllocQueues c = 0 then
        nvmeLog c "out of memory\n"
        0
    elif nvmeResetEnable c = 0 then 0
    elif nvmeIdCtrl c = 0 then 0
    else
        nvmeSetupIrq c
        if nvmeCreateIoQueues c = 0 then 0
        else
            nvmeScanNs c
            1

// PCI probe callback: class 01 / subclass 08 / prog-if 02
let nvmeProbeFn (bus: int) (dev: int) (fn: int) (cls: int) =
    if (cls >>> 8) = 0x010802 && nvmeCount < nvmeMaxCtrl then
        let c = pageAllocContiguous 1
        if c <> 0 then
            memzero c 4096
            let idx = nvmeCount
            ncSet c NC_IDX idx
            ncSet c NC_BUS bus
            ncSet c NC_DEV dev
            ncSet c NC_FUNC fn
            pciEnableMemoryBusMaster bus dev fn
            let bar = pciBarAddr bus dev fn 0
            ncSet c NC_BAR bar
            let _ = pageMapIdentityRange bar 0x4000
            ncSet c NC_RING (ringCreate 64)
            putS "[NVME"
            putd idx
            putS "] pci "
            putd bus
            putc 58
            putd dev
            putc 46
            putd fn
            putS " bar0="
            putx bar
            nl ()
            if bar <> 0 && ncGet c NC_RING <> 0 && nvmeInitCtrl c = 1 then
                nvmeCtrls.[idx] <- c
                nvmeCount <- idx + 1

let nvmeProbeAll () =
    pciForEach nvmeProbeFn
    nvmeCount

// ============================================================================
// Driver process: I/O submission / completion
// ============================================================================

let nvmeCidEnt (c: int) (cid: int) = ncGet c NC_CID + cid * 32

// Free CID: msg slot 0 and not quarantined
let nvmeFindCid (c: int) =
    let qd = ncGet c NC_QD
    let mutable i = 0
    let mutable r = -1
    while i < qd - 1 && r < 0 do
        let e = nvmeCidEnt c i
        if ptrRead64 e = 0 && ptrRead64 (e + 16) = 0 then r <- i
        i <- i + 1
    r

// Fill PRP1/PRP2 for [buf, buf+bytes). Returns 1 or 0 (misaligned).
let nvmeBuildPrp (c: int) (sqe: int) (cid: int) (buf: int) (bytes: int) =
    if (buf &&& 3) <> 0 then 0
    else
        let first = 4096 - (buf &&& 4095)
        ptrWrite64 (sqe + 24) buf
        if bytes <= first then
            ptrWrite64 (sqe + 32) 0
        elif bytes <= first + 4096 then
            ptrWrite64 (sqe + 32) (buf + first)
        else
            let lst = ncGet c NC_PRP + cid * 4096
            let pages = (bytes - first + 4095) / 4096
            let mutable i = 0
            while i < pages do
                ptrWrite64 (lst + i * 8) (buf + first + i * 4096)
                i <- i + 1
            ptrWrite64 (sqe + 32) lst
        1

// Submit a request msg on I/O queue 1. Completes it immediately on error.
// NVM opcode for a bdev op: READ 0x02, WRITE 0x01, FLUSH 0x00.
// (fsc bug: a local named `op` was clobbered by compiler temporaries, so
// writes went out as reads; locals here are called `rop`.)
let nvmeOpcode (rop: int) =
    let mutable r = 0
    if rop = BDEV_READ then r <- 2
    if rop = BDEV_WRITE then r <- 1
    r

let nvmeSubmit (c: int) (m: int) (cid: int) =
    let p = msgPayload m
    let rop = ptrRead64 (p + REQ_OP)
    let nsid = ptrRead64 (p + REQ_UNIT)
    let lba = ptrRead64 (p + REQ_LBA)
    let cnt = ptrRead64 (p + REQ_CNT)
    let buf = if rop = BDEV_FLUSH then 0 else bdevReqAddr m
    let tail = ncGet c NC_IOSQT
    let sqe = ncGet c NC_IOSQ + tail * 64
    nvmeSqeFill sqe (nvmeOpcode rop) cid nsid 0 0
    let mutable ok = 1
    if rop <> BDEV_FLUSH then
        let bs = ptrRead64 (p + REQ_AUX)
        if cnt < 1 || cnt > 65536 || cnt * bs > ncGet c NC_MAXB then ok <- 0
        elif nvmeBuildPrp c sqe cid buf (cnt * bs) = 0 then ok <- 0
        ptrWrite32 (sqe + 40) (lba &&& u32Mask)
        ptrWrite32 (sqe + 44) (lba >>> 32)
        ptrWrite32 (sqe + 48) (cnt - 1)
    if ok = 0 then bdevComplete m BDEV_EINVAL
    else
        let e = nvmeCidEnt c cid
        ptrWrite64 e m
        ptrWrite64 (e + 8) (cpuRdtsc ())
        let qd = ncGet c NC_QD
        let nt = if tail + 1 >= qd then 0 else tail + 1
        ncSet c NC_IOSQT nt
        ncSet c NC_INFL (ncGet c NC_INFL + 1)
        cpuMfence ()
        nvmeW32 c (nvmeSqDb c 1) nt

// Accept a request from a client: annotate block size, then submit
let nvmeAccept (c: int) (m: int) =
    let p = msgPayload m
    // Block size for this nsid, found through the bdev table
    let nsid = ptrRead64 (p + REQ_UNIT)
    let mutable bs = 0
    let mutable i = 0
    while i < bdevCount do
        if bdevKind i = BDEV_NVME && bdevCtrl i = ncGet c NC_IDX && bdevUnit i = nsid then bs <- bdevBlockSize i
        i <- i + 1
    ptrWrite64 (p + REQ_AUX) bs
    let cid = nvmeFindCid c
    let rop = ptrRead64 (p + REQ_OP)
    let bytes = if rop = BDEV_FLUSH then 0 else ptrRead64 (p + REQ_CNT) * bs
    if bs = 0 || (rop <> BDEV_READ && rop <> BDEV_WRITE && rop <> BDEV_FLUSH) then bdevComplete m BDEV_EINVAL
    elif cid < 0 then bdevComplete m BDEV_ENOMEM
    else
        let a = bdevAccept m bytes
        if a <> 0 then bdevComplete m a
        else nvmeSubmit c m cid

// Reap all posted I/O completions. Returns count.
let nvmeReap (c: int) =
    let qd = ncGet c NC_QD
    let mutable n = 0
    let mutable more = 1
    while more = 1 do
        let head = ncGet c NC_IOCQH
        let cqe = ncGet c NC_IOCQ + head * 16
        let dw3 = ptrRead32 (cqe + 12)
        if ((dw3 >>> 16) &&& 1) <> ncGet c NC_IOCQP then more <- 0
        else
            let cid = dw3 &&& 0xFFFF
            let st = (dw3 >>> 17) &&& 0x7FFF
            let nh = head + 1
            if nh >= qd then
                ncSet c NC_IOCQH 0
                ncSet c NC_IOCQP (1 - ncGet c NC_IOCQP)
            else ncSet c NC_IOCQH nh
            if cid < qd then
                let e = nvmeCidEnt c cid
                let m = ptrRead64 e
                if m <> 0 then
                    ptrWrite64 e 0
                    ncSet c NC_INFL (ncGet c NC_INFL - 1)
                    bdevComplete m (if st = 0 then 0 else 0x10000 ||| st)
                // A completion for a timed-out (quarantined) cid frees it
                ptrWrite64 (e + 16) 0
            n <- n + 1
    if n > 0 then
        nvmeW32 c (nvmeCqDb c 1) (ncGet c NC_IOCQH)
        ncSet c NC_DONE (ncGet c NC_DONE + n)
    n

// Fail commands older than the I/O timeout; their CID stays quarantined
// until the device completes it (or forever if it never does).
let nvmeCheckTimeouts (c: int) =
    let qd = ncGet c NC_QD
    let lim = nvmeIoTimeoutUs * bdevTscPerUs ()
    let now = cpuRdtsc ()
    let mutable i = 0
    while i < qd do
        let e = nvmeCidEnt c i
        let m = ptrRead64 e
        if m <> 0 && now - ptrRead64 (e + 8) > lim then
            ptrWrite64 e 0
            ptrWrite64 (e + 16) 1
            ncSet c NC_INFL (ncGet c NC_INFL - 1)
            ncSet c NC_TIMEOUTS (ncGet c NC_TIMEOUTS + 1)
            nvmeLog c "I/O timeout cid="
            putd i
            nl ()
            bdevComplete m BDEV_ETIMEDOUT
        i <- i + 1

// Take requests while queue slots are free (non-blocking)
let nvmeDrain (c: int) =
    let ring = ncGet c NC_RING
    let mutable go = 1
    while go = 1 && ncGet c NC_INFL < ncGet c NC_QD - 1 do
        let m = ringTryRead ring
        if m <= 0 then go <- 0
        else nvmeAccept c m

// Reap until the CQ is empty. Edge-triggered MSI-X: an entry posted while
// we reap (before the CQ head doorbell write) raises no new message, so the
// phase bit is re-checked after every doorbell write.
let nvmeReapAll (c: int) =
    let mutable more = nvmeReap c
    while more > 0 do
        more <- nvmeReap c

// A completion is visible at the CQ head (phase bit matches)
let nvmeCqVisible (c: int) =
    let cqe = ncGet c NC_IOCQ + ncGet c NC_IOCQH * 16
    if ((ptrRead32 (cqe + 12) >>> 16) &&& 1) = ncGet c NC_IOCQP then 1 else 0

// Lost-interrupt watchdog tick (interrupt mode only; runs on the sync
// timeout). A completion visible on two ticks in a row with no interrupt
// in between was lost: count it, warn, and have the caller reap it.
// Returns 1 when the caller must reap.
let nvmeWdTick (c: int) (vec: int) =
    let irq = bdevIrqCount vec
    if nvmeCqVisible c = 0 then
        ncSet c NC_WDPEND 0
        0
    elif ncGet c NC_WDPEND = 1 && ncGet c NC_WDIRQ = irq then
        ncSet c NC_WDPEND 0
        ncSet c NC_LOST (ncGet c NC_LOST + 1)
        nvmeLog c "warn: lost interrupt, completions found by watchdog lost="
        putd (ncGet c NC_LOST)
        nl ()
        1
    else
        ncSet c NC_WDPEND 1
        ncSet c NC_WDIRQ irq
        0

// Interrupt wake: 1 = reap. The fault knob ignores the 20th one, as if
// the MSI-X message had been lost (the watchdog must catch it).
let nvmeIrqWake (c: int) =
    ncSet c NC_IRQS (ncGet c NC_IRQS + 1)
    ncSet c NC_WDPEND 0
    if ncGet c NC_FAULT = 1 && ncGet c NC_IRQS = 20 then
        ncSet c NC_FAULT 2
        nvmeLog c "fault knob: dropping one interrupt\n"
        0
    else 1

let nvmeServe (c: int) =
    let ring = ncGet c NC_RING
    let vec = ncGet c NC_VEC
    let flag = if vec <> 0 then bdevIrqFlag vec else pageAlloc ()
    ncSet c NC_FAULT (if vec <> 0 && fwcfgFind "opt/fsc/stor_fault" <> 0 then 1 else 0)
    // With MSI-X only the interrupt path reaps (new requests just submit, so
    // a lost interrupt can't hide behind other traffic); the 100 ms sync
    // timeout is the lost-interrupt watchdog. Without, poll every 50 us.
    let pollUs = if vec <> 0 then 100000 else 50
    nvmeLog c "driver running, irq vector="
    putd vec
    nl ()
    let tick = pollUs * bdevTscPerUs ()
    let mutable nextTick = cpuRdtsc () + tick
    let mutable wake = 1
    while 1 = 1 do
        nvmeDrain c
        if vec = 0 || wake = 1 then nvmeReapAll c
        wake <- 0
        if ncGet c NC_INFL > 0 then
            nvmeCheckTimeouts c
            let full = if ncGet c NC_INFL >= ncGet c NC_QD - 1 then 1 else 0
            // the watchdog runs on a fixed deadline, so steady request
            // traffic can't keep postponing it
            let left = nextTick - cpuRdtsc ()
            let tmo = if left < 1 then 1 else left
            let r =
                if full = 1 then bdevSyncFor (Wrap(WaitFlag flag, fun _ -> 0)) tmo
                else bdevSyncFor (Choose(Wrap(Recv ring, fun x -> x), Wrap(WaitFlag flag, fun _ -> 0))) tmo
            ncSet c NC_POLLS (ncGet c NC_POLLS + 1)
            if r > 0 then nvmeAccept c r
            elif r = 0 then wake <- nvmeIrqWake c
            if cpuRdtsc () >= nextTick then
                nextTick <- cpuRdtsc () + tick
                if vec <> 0 && wake = 0 then wake <- nvmeWdTick c vec
        else
            let r = sync (Recv ring) 0
            if r > 0 then nvmeAccept c r

// Lost interrupts detected over all controllers
let nvmeLostTotal () =
    let mutable n = 0
    let mutable i = 0
    while i < nvmeCount do
        n <- n + ncGet nvmeCtrls.[i] NC_LOST
        i <- i + 1
    n

// Spawn one driver process per controller. Returns spawned count.
let nvmeStartDrivers () =
    let mutable i = 0
    while i < nvmeCount do
        let c = nvmeCtrls.[i]
        let pid = spawn (fun () -> nvmeServe c)
        putS "[NVME"
        putd i
        putS "] driver pid="
        putd pid
        nl ()
        i <- i + 1
    nvmeCount
