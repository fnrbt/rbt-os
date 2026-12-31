[<AutoOpen>]
module Nvme

module W = NvmeWire

// ============================================================================
// NVMe driver (NVMe 1.4 / 2.0 base spec), track V.
//
// Init (kernel context, polled): CC.EN=0 -> wait CSTS.RDY=0 (CAP.TO), admin
// queues (AQA/ASQ/ACQ), CC (4 KiB pages, 64/16-byte entries, NVM set) -> wait
// RDY=1, Identify Controller, Set Features #Queues, create one I/O CQ+SQ pair,
// Identify active namespace list + each namespace -> bdevRegister.
// Runtime: one driver process per controller (nvmeServe) owns the I/O queue;
// requests arrive on its ring. The admin and I/O CQs share interrupt 0
// (MSI-X, MSI or INTx). Only outstanding commands arm a deadline.
// ============================================================================

let nvmeMaxCtrl = 8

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
let private NC_SCAN = 128
let NC_VWC = 136
let NC_VEC = 144
let NC_BUS = 152
let NC_DEV = 160
let NC_FUNC = 168
let NC_IDX = 176
let NC_RING = 184
let NC_IDBUF = 192
let NC_PRP = 200       // qd pages of PRP lists (one per CID)
let NC_CID = 208       // 32 bytes per CID: msg, deadline, mapping and bounce buffer
let NC_INFL = 216
let NC_DONE = 224
let private NC_RUNTIME = 232
let NC_NSCOUNT = 248
let NC_LOST = 256      // completions recovered at a command deadline
let private NC_ROUTE = 264 // -1 MSI-X, -2 MSI, otherwise shared INTx
let NC_FAULT = 280     // test knob: drop one interrupt (fw_cfg opt/fsc/stor_fault)
let NC_IRQS = 288      // interrupt wakes seen
let NC_ASQ_DMA = 296
let NC_ACQ_DMA = 304
let NC_IDBUF_DMA = 312
let NC_IOSQ_DMA = 320
let NC_IOCQ_DMA = 328
let NC_PRP_DMA = 336
let NC_IOMMU = 344
let NC_FENCE = 352     // 0: none, >0: queued FLUSH message, -1: FLUSH submitted
let NC_WAIT = 360
let NC_UNMAPPED = 368
let private NC_IO_BAD = 240
let private NC_ADMIN_BAD = 376
let private NC_IDENTITY = 384<bytes> // VID, SSVID, serial and model
let private NC_ASQ_BUF = 448
let private NC_ACQ_BUF = 456
let private NC_IDBUF_BUF = 464
let private NC_IOSQ_BUF = 472
let private NC_IOCQ_BUF = 480
let private NC_PRP_BUF = 488
let private NC_MAPPED = 496      // bitmask of IOMMU-mapped queue windows (bits 0..5)
let private NC_DMA_EXPOSED = 504 // 1 once queue DMA addresses have been programmed into hardware
let private NC_NAMESPACES = 512<bytes>
let private nvmeNsOffset i = NC_NAMESPACES + i * 48<bytes>
let private nvmeMaxNs = (4096 - 512) / 48

let ncGet (c: KPtr) (off: int) = int (kRd64 c (off * 1<bytes>))
let ncSet (c: KPtr) (off: int) (v: int) = kWr64 c (off * 1<bytes>) (int64 v)
let ncPtr (c: KPtr) (off: int) = kRdPtr c (off * 1<bytes>)
let ncSetPtr (c: KPtr) (off: int) (v: KPtr) = kWrPtr c (off * 1<bytes>) v
let ncDma (c: KPtr) (off: int) = dmaOfDevice (kRd64 c (off * 1<bytes>))
let ncSetDma (c: KPtr) (off: int) (v: DmaAddr) = kWrDma c (off * 1<bytes>) v

let nvmeAqDepth = 32
let nvmeIoTimeoutUs = 30000000L<us> // 30 s per I/O command
let nvmeAdminTimeoutUs = 5000000    // 5 s per admin command

// --- registers ---
let nvmeBar (c: KPtr) : MmioBase =
    mmioOf (kRd64 c (NC_BAR * 1<bytes>))
let nvmeR32 (c: KPtr) (off: int) = regRd32 (nvmeBar c) (off * 1<regoff>)
let nvmeW32 (c: KPtr) (off: int) (v: int) = regWr32 (nvmeBar c) (off * 1<regoff>) v
let nvmeR64 (c: KPtr) (off: int) = regRd64Halves (nvmeBar c) (off * 1<regoff>)
let nvmeW64 (c: KPtr) (off: int) (v: DmaAddr) =
    regWrDmaHalves (nvmeBar c) (off * 1<regoff>) v

let nvmeSqDb (c: KPtr) (qid: int) = 0x1000 + (2 * qid) * ncGet c NC_STRIDE
let nvmeCqDb (c: KPtr) (qid: int) = 0x1000 + (2 * qid + 1) * ncGet c NC_STRIDE

let nvmeNextIdx (idx: int) (depth: int) : int =
    if depth <= 0 || idx < 0 || idx + 1 >= depth then 0 else idx + 1

let nvmeNextCq (head: int) (phase: int) (depth: int) : struct (int * int) =
    if depth <= 0 || head < 0 then struct (0, phase &&& 1)
    elif head + 1 >= depth then struct (0, (phase &&& 1) ^^^ 1)
    else struct (head + 1, phase &&& 1)

// CSTS register classification: -1 = disconnected (all-ones) or fatal (CSTS.CFS when waiting for RDY=1),
// 1 = RDY matches want, 0 = pending.
let nvmeCstsState (st: int) (want: int) : int =
    if isOnes32 st then -1
    elif (want &&& 1) = 1 && (st &&& 2) <> 0 then -1
    elif (st &&& 1) = (want &&& 1) then 1
    else 0

let nvmeCstsFatal (st: int) : bool =
    isOnes32 st || (st &&& 2) <> 0

// Detect full or torn (half all-ones) disconnect on 64-bit NVMe CAP reads.
let nvmeCapDisconnected (cap: int64) : bool =
    isOnes32 (int cap) || isOnes32 (int (cap >>> 32))

// CC transition check for disable: -1 = disconnected, 1 = clear CC.EN, 0 = already disabled
let nvmeCcDisableAction (cc: int) : int =
    if isOnes32 cc then -1
    elif (cc &&& 1) <> 0 then 1
    else 0

// Pure NVMe CQE association check: SQID matches expected queue, SQHD in bounds, CID valid.
let nvmeCqeAssocOk (sqid: int) (expectedSqid: int) (sqhd: int) (qDepth: int) (cidValid: bool) : bool =
    qDepth > 0 && sqid = expectedSqid && sqhd >= 0 && sqhd < qDepth && cidValid

// Overflow-safe namespace capacity in MiB for power-of-two block sizes dividing 1 MiB.
let nvmeCapMiB (nsze: int64) (bs: int) : int64 =
    if nsze <= 0L || bs <= 0 then 0L
    elif bs <= 1048576 && (1048576 % bs) = 0 then nsze / int64 (1048576 / bs)
    else (nsze >>> 20) * int64 bs

// NVMe queue DMA base check: non-zero, 4 KiB page-aligned, free of full or torn all-ones.
let nvmeQueueBaseValid (addr: int64) : bool =
    addr > 0L && (addr &&& 0xFFFL) = 0L && not (nvmeCapDisconnected addr)

// Reject reserved NSID 0 and broadcast NSID 0xFFFFFFFF.
let nvmeNsidValid (nsid: int) : bool =
    nsid <> 0 && not (isOnes32 nsid)

// Valid NVMe I/O queue depth allocated by this driver (matches 64-page PRP pool).
let nvmeQueueDepthValid (qd: int) : bool =
    qd >= 2 && qd <= 64

// Validate NVMe I/O block count against 16-bit NLB field and controller max transfer bytes.
let nvmeIoCountValid (count: int64) (maxB: int) (bs: int) : bool =
    bs > 0 && maxB >= bs && count >= 1L && count <= 65536L && count <= int64 (maxB / bs)

let nvmeRdy (c: KPtr) =
    let st = nvmeR32 c 0x1C
    if isOnes32 st then 0 else st &&& 1

let nvmeCfs (c: KPtr) =
    if nvmeCstsFatal (nvmeR32 c 0x1C) then 1 else 0

let private nvmeRearm c =
    let route = ncGet c NC_ROUTE
    if route >= 0 then ioapicRearmIntx route (ncGet c NC_WAIT * 1<irqwait>)

let private nvmeWaitIrq c dl =
    syncUntil (WaitIrq (ncGet c NC_WAIT * 1<irqwait>)) dl >= 0

// Bounded short-interval backoff for runtime CSTS.RDY polling (100 us -> 1 ms -> 5 ms).
let nvmePollStepUs (attempt: int) : int64 =
    if attempt < 10 then 100L
    elif attempt < 50 then 1000L
    else 5000L

// Wait for CSTS.RDY = want within CAP.TO. 1 = ok.
let nvmeWaitRdy (c: KPtr) (want: int) =
    let dl = deadlineInUs (int64 (ncGet c NC_TOUS) * 1L<us>)
    let mutable ok = 0
    let mutable gone = 0
    let mutable attempt = 0
    while ok = 0 && gone = 0 do
        let s = nvmeCstsState (nvmeR32 c 0x1C) want
        if s < 0 then gone <- 1              // device fell off the bus or CSTS.CFS fatal
        elif s = 1 then ok <- 1
        elif deadlinePassed dl then gone <- 1
        elif ncGet c NC_RUNTIME = 0 then spinUs 100L<us>
        else
            // RDY has no dedicated interrupt. Poll in short bounded intervals
            // (100 us -> 1 ms -> 5 ms) up to CAP.TO instead of sleeping the full deadline.
            let slice = deadlineEarliest dl (deadlineInUs (nvmePollStepUs attempt * 1L<us>))
            if nvmeWaitIrq c slice then nvmeRearm c
            attempt <- attempt + 1
    ok

let nvmeLog (c: KPtr) (s: string) =
    putS "[NVME"
    putd (ncGet c NC_IDX)
    putS "] "
    putS s

// --- admin queue (synchronous boot handshake, IRQ-driven reset) ---

// Build the common SQE fields at sqe (64 bytes)
let nvmeSqeFill (sqe: KPtr) (opc: int) (cid: int) (nsid: int) (prp1: DmaAddr) (prp2: DmaAddr) =
    kZero sqe 64<bytes>
    kWr32 sqe 0<bytes> (opc ||| (cid <<< 16))
    kWr32 sqe 4<bytes> nsid
    kWrDma sqe 24<bytes> prp1
    kWrDma sqe 32<bytes> prp2

// Wait for the next admin CQE; returns status field (0 ok), -1 timeout
let nvmeAdminWait (c: KPtr) =
    let head = ncGet c NC_ACQH
    let cqe = kAdd (ncPtr c NC_ACQ) ((head * 16) * 1<bytes>)
    let phase = ncGet c NC_ACQP
    let dl = deadlineInUs (int64 nvmeAdminTimeoutUs * 1L<us>)
    let mutable st = -2
    let mutable delivered = false
    while st = -2 do
        let dw3 = kRd32 cqe 12<bytes>
        if ((dw3 >>> 16) &&& 1) = phase then
            dmaRmb ()
            // Only one admin command is outstanding. A stale completion
            // must never authorize reading stale Identify data.
            let expected = (ncGet c NC_ASQT + nvmeAqDepth - 1) % nvmeAqDepth
            if not (nvmeCqeAssocOk (kRd16 cqe 10<bytes>) 0 (kRd16 cqe 8<bytes>) nvmeAqDepth ((dw3 &&& 0xFFFF) = expected)) then st <- -1
            else st <- (dw3 >>> 17) &&& 0x7FFF
        elif deadlinePassed dl || nvmeCfs c <> 0 then st <- -1
        elif ncGet c NC_RUNTIME = 0 then cpuRelax ()
        else
            if delivered then nvmeRearm c
            delivered <- nvmeWaitIrq c dl
    if st >= 0 then
        let struct (nh, np) = nvmeNextCq head phase nvmeAqDepth
        ncSet c NC_ACQH nh
        ncSet c NC_ACQP np
        if nvmeCfs c = 0 then nvmeW32 c (nvmeCqDb c 0) nh
    else ncSet c NC_ADMIN_BAD 1
    if delivered then nvmeRearm c
    st

// Submit one admin command and wait. cdw10..12 given; returns status.
let nvmeAdmin (c: KPtr) (opc: int) (nsid: int) (prp1: DmaAddr) (cdw10: int) (cdw11: int) =
    if nvmeCfs c <> 0 then
        ncSet c NC_ADMIN_BAD 1
        -1
    else
        let tail = ncGet c NC_ASQT
        let sqe = kAdd (ncPtr c NC_ASQ) ((tail * 64) * 1<bytes>)
        nvmeSqeFill sqe opc tail nsid prp1 (dmaOfDevice 0L)
        kWr32 sqe 40<bytes> cdw10
        kWr32 sqe 44<bytes> cdw11
        let nt = nvmeNextIdx tail nvmeAqDepth
        ncSet c NC_ASQT nt
        dmaWmb ()
        nvmeW32 c (nvmeSqDb c 0) nt
        nvmeAdminWait c

let nvmeIdentify (c: KPtr) (cns: int) (nsid: int) =
    nvmeAdmin c 0x06 nsid (ncDma c NC_IDBUF_DMA) cns 0

// --- controller bring-up ---

// Scope a policy heap to each probe/reset, never to an I/O request. Only
// scalar observations cross the boundary; all MMIO and DMA stay here.
let private nvmePlan actor op payload =
    match rtActorCall actor (W.message op payload) with
    | Some reply when W.operation reply = op -> W.body reply
    | _ -> 0L

let private nvmeQueuePlan actor cap =
    let plan = nvmePlan actor W.capabilities (W.capFields cap)
    let qd = W.depthOf plan
    let stride = W.strideOf plan
    let timeout = W.timeoutOf plan
    if plan >>> 45 <> 0L || not (nvmeQueueDepthValid qd) || qd > W.field cap 0 65535 + 1 ||
       stride > 1024 || stride <> (4 <<< W.field cap 32 15) || timeout < 500000 || timeout > 127500000 ||
       W.field cap 48 15 <> 0 || W.field cap 37 1 = 0 then 0L
    else plan

let private nvmeLimits actor cap b =
    let mdts = kRd8 b 77<bytes>
    let nn = kRd32 b 516<bytes>
    let vwc = kRd8 b 525<bytes>
    let mps = W.field cap 48 15
    let plan = nvmePlan actor W.controller (W.identify mps mdts nn vwc)
    let bytes = W.bytesOf plan
    if plan >>> 26 <> 0L || mps <> 0 || bytes < 4096 || bytes > 131072 ||
       (mdts > 0 && mdts < 5 && bytes > (4096 <<< mdts)) ||
       W.scanOf plan > 64 || int64 (W.scanOf plan) > u32ToI64 nn || W.cacheOf plan <> (vwc &&& 1) then 0L
    else plan

let nvmeAllocQueues (c: KPtr) =
    let asq = dmaPagesTry 1<pages>
    let acq = dmaPagesTry 1<pages>
    let idb = dmaPagesTry 1<pages>
    let iosq = dmaPagesTry 1<pages>
    let iocq = dmaPagesTry 1<pages>
    let cidt = pageAllocContiguousK 1
    let prp = dmaPagesTry 64<pages>
    if not (dmaBufValid asq && dmaBufValid acq && dmaBufValid idb && dmaBufValid iosq && dmaBufValid iocq && dmaBufValid prp) || kIsNull cidt then
        dmaFree asq
        dmaFree acq
        dmaFree idb
        dmaFree iosq
        dmaFree iocq
        dmaFree prp
        if not (kIsNull cidt) then pageFreeP (paddrOfKva cidt)
        0
    else
        kZero cidt 4096<bytes>
        ncSetPtr c NC_ASQ (dmaBufK asq)
        ncSetPtr c NC_ACQ (dmaBufK acq)
        ncSetPtr c NC_IDBUF (dmaBufK idb)
        ncSetPtr c NC_IOSQ (dmaBufK iosq)
        ncSetPtr c NC_IOCQ (dmaBufK iocq)
        ncSetPtr c NC_CID cidt
        ncSetPtr c NC_PRP (dmaBufK prp)
        ncSetDma c NC_ASQ_DMA (dmaBufDma asq)
        ncSetDma c NC_ACQ_DMA (dmaBufDma acq)
        ncSetDma c NC_IDBUF_DMA (dmaBufDma idb)
        ncSetDma c NC_IOSQ_DMA (dmaBufDma iosq)
        ncSetDma c NC_IOCQ_DMA (dmaBufDma iocq)
        ncSetDma c NC_PRP_DMA (dmaBufDma prp)
        ncSet c NC_ASQ_BUF (int asq)
        ncSet c NC_ACQ_BUF (int acq)
        ncSet c NC_IDBUF_BUF (int idb)
        ncSet c NC_IOSQ_BUF (int iosq)
        ncSet c NC_IOCQ_BUF (int iocq)
        ncSet c NC_PRP_BUF (int prp)
        ncSet c NC_MAPPED 0
        ncSet c NC_DMA_EXPOSED 0
        1

// RDY=0 is the point at which the old queues and request DMA are quiescent.
let nvmeDisable (c: KPtr) =
    let cc = nvmeR32 c 0x14
    let action = nvmeCcDisableAction cc
    if action < 0 then
        nvmeLog c "controller disconnected during disable\n"
        0
    else
        let mutable alive = true
        if action = 1 then
            // A controller mid-enable must reach RDY=1 before EN may be cleared.
            let ready = nvmeWaitRdy c 1
            if isOnes32 (nvmeR32 c 0x1C) || isOnes32 (nvmeR32 c 0x14) then
                nvmeLog c "controller disconnected during disable\n"
                alive <- false
            elif ready = 0 then
                // An unfinished enable already reads RDY=0; it cannot
                // prove that the controller has stopped accessing memory.
                nvmeLog c "controller never became ready for disable\n"
                alive <- false
            else
                nvmeW32 c 0x14 (cc &&& ~~~1)
        if not alive then 0
        else
            let stopped = nvmeWaitRdy c 0
            if stopped = 0 then nvmeLog c "timeout waiting for RDY=0\n"
            else ncSet c NC_DMA_EXPOSED 0
            stopped

let nvmeEnable (c: KPtr) =
    if nvmeCstsState (nvmeR32 c 0x1C) 0 <> 1 then
        nvmeLog c "controller not quiesced or disconnected before enable\n"
        0
    elif not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_ASQ_DMA))) ||
         not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_ACQ_DMA))) then
        nvmeLog c "invalid admin queue DMA base\n"
        0
    elif not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_IDBUF_DMA))) then
        nvmeLog c "invalid identify buffer DMA base\n"
        0
    else
        // Old CQEs must not match the initial phase of the new queues.
        kZero (ncPtr c NC_ACQ) 4096<bytes>
        kZero (ncPtr c NC_IOCQ) 4096<bytes>
        dmaWmb ()
        ncSet c NC_DMA_EXPOSED 1
        nvmeW32 c 0x24 (((nvmeAqDepth - 1) <<< 16) ||| (nvmeAqDepth - 1))
        nvmeW64 c 0x28 (ncDma c NC_ASQ_DMA)
        nvmeW64 c 0x30 (ncDma c NC_ACQ_DMA)
        ncSet c NC_ADMIN_BAD 0
        ncSet c NC_ASQT 0
        ncSet c NC_ACQH 0
        ncSet c NC_ACQP 1
        // IOCQES=4 (16B), IOSQES=6 (64B), MPS=0 (4 KiB), AMS=RR, CSS=NVM, EN
        nvmeW32 c 0x14 ((4 <<< 20) ||| (6 <<< 16) ||| 1)
        if nvmeWaitRdy c 1 = 0 then
            let st = nvmeR32 c 0x1C
            nvmeLog c "timeout waiting for RDY=1"
            if isOnes32 st then putS " (disconnected)"
            elif nvmeCstsFatal st then putS " (CFS)"
            nl ()
            0
        else 1

let nvmePutAscii (a: KPtr) (n: int) =
    let mutable i = 0
    let mutable lastNs = 0
    while i < n do
        if kRd8 a (i * 1<bytes>) <> 32 then lastNs <- i + 1
        i <- i + 1
    i <- 0
    while i < lastNs do
        let ch = kRd8 a (i * 1<bytes>)
        putc (if ch >= 32 && ch < 127 then ch else 63)
        i <- i + 1

// Identify Controller: model, MDTS, NN, VWC
let private nvmeIdCtrl (c: KPtr) actor =
    let st = nvmeIdentify c 1 0
    if st <> 0 then
        nvmeLog c "Identify Controller failed st="
        putx st
        nl ()
        0
    else
        let cap = nvmeR64 c 0
        if nvmeCapDisconnected cap then
            nvmeLog c "controller disconnected during Identify Controller\n"
            0
        else
        let b = ncPtr c NC_IDBUF
        let plan = nvmeLimits actor cap b
        if plan = 0L then
            nvmeLog c "invalid page size or MDTS\n"
            0
        else
            kCopy (kAdd c NC_IDENTITY) b 64<bytes>
            ncSet c NC_MAXB (W.bytesOf plan)
            ncSet c NC_SCAN (W.scanOf plan)
            ncSet c NC_VWC (W.cacheOf plan)
            nvmeLog c "model=\""
            nvmePutAscii (kAdd b 24<bytes>) 40
            putS "\" sn=\""
            nvmePutAscii (kAdd b 4<bytes>) 20
            putS "\" fw=\""
            nvmePutAscii (kAdd b 64<bytes>) 8
            putS "\" nn="
            putd (kRd32 b 516<bytes>)
            putS " mdts="
            putd (kRd8 b 77<bytes>)
            putS " vwc="
            putd (ncGet c NC_VWC)
            nl ()
            1

// Number of Queues feature, then I/O CQ 1 + SQ 1
let nvmeCreateIoQueues (c: KPtr) =
    let qd = ncGet c NC_QD
    let st0 = nvmeAdmin c 0x09 0 (dmaOfDevice 0L) 0x07 0     // 1 SQ + 1 CQ (0-based)
    if st0 <> 0 then
        nvmeLog c "Set Features #queues st="
        putx st0
        nl ()
    if not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_IOCQ_DMA))) ||
       not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_IOSQ_DMA))) then
        nvmeLog c "invalid I/O queue DMA base\n"
        0
    elif not (nvmeQueueDepthValid qd) || not (nvmeQueueBaseValid (dmaRaw (ncDma c NC_PRP_DMA))) then
        nvmeLog c "invalid I/O queue depth or PRP pool DMA base\n"
        0
    else
    // Create I/O CQ: QID 1, size qd, PC | IEN, IV 0
    let st1 = if st0 < 0 then -1 else nvmeAdmin c 0x05 0 (ncDma c NC_IOCQ_DMA) (((qd - 1) <<< 16) ||| 1) 3
    if st1 <> 0 then
        nvmeLog c "Create I/O CQ st="
        putx st1
        nl ()
        0
    else
        // Create I/O SQ: QID 1, size qd, PC, CQID 1
        let st2 = nvmeAdmin c 0x01 0 (ncDma c NC_IOSQ_DMA) (((qd - 1) <<< 16) ||| 1) ((1 <<< 16) ||| 1)
        if st2 <> 0 then
            nvmeLog c "Create I/O SQ st="
            putx st2
            nl ()
            0
        else
            ncSet c NC_IO_BAD 0
            ncSet c NC_IOSQT 0
            ncSet c NC_IOCQH 0
            ncSet c NC_IOCQP 1
            1

// Pure PRP geometry for [addr, addr + bytes) with 4 KiB pages and one 512-entry PRP list page.
// Returns struct (firstBytes, prpListCount):
//   firstBytes = 0    -> invalid (DWORD-misaligned, non-positive bytes, or PRP list overflow)
//   prpListCount = 0  -> fits in PRP1 only (bytes <= firstBytes)
//   prpListCount = -1 -> fits in PRP1 + direct PRP2 (firstBytes < bytes <= firstBytes + 4096)
//   prpListCount > 0  -> number of 8-byte entries in PRP list page (2..512)
let nvmePrpPlan (addr: int64) (bytes: int) : struct (int * int) =
    if (addr &&& 3L) <> 0L || bytes <= 0 then struct (0, 0)
    else
        let first = 4096 - int (addr &&& 4095L)
        if bytes <= first then struct (first, 0)
        elif bytes <= first + 4096 then struct (first, -1)
        else
            let pages = (bytes - first - 1) / 4096 + 1
            if pages > 512 then struct (0, 0)
            else struct (first, pages)

// Authorize only the active descriptor within the Identify page, and
// never publish a block size or transfer larger than the hardware allows.
let private nvmeGeometry actor b maxBytes =
    let flbas = kRd8 b 26<bytes>
    let nlbaf = kRd8 b 25<bytes>
    let slot = nvmePlan actor W.selectFormat (W.formats flbas nlbaf)
    let fmt = int slot - 1
    if slot < 1L || slot > 64L || nlbaf > 63 || fmt > nlbaf ||
       (fmt &&& 15) <> (flbas &&& 15) || (fmt >>> 4) <> (if nlbaf < 16 then 0 else (flbas >>> 5) &&& 3) then 0L
    else
        let lbaf = kRd32 b ((128 + fmt * 4) * 1<bytes>)
        let plan = nvmePlan actor W.geometry (W.descriptor (int slot) lbaf)
        let bs = W.sizeOf plan
        let count = W.countOf plan
        let shift = (lbaf >>> 16) &&& 255
        if plan >>> 22 <> 0L || (lbaf &&& 65535) <> 0 || shift < 9 || shift > 12 ||
           bs <> (1 <<< shift) || count < 1 || count * bs > maxBytes then 0L
        else plan

let private nvmeNsExists (c: KPtr) (nsid: int) : bool =
    let count = ncGet c NC_NSCOUNT
    let mutable found = false
    let mutable i = 0
    while not found && i < count do
        if kRd32 c (nvmeNsOffset i) = nsid then found <- true
        i <- i + 1
    found

let private nvmeAddNs actor (c: KPtr) (nsid: int) =
    if not (nvmeNsidValid nsid) || nvmeNsExists c nsid then ()
    else
    let st = nvmeIdentify c 0 nsid
    if st = 0 then
        let b = ncPtr c NC_IDBUF
        let nsze = kRd64 b 0<bytes>
        let plan = if nsze > 0L then nvmeGeometry actor b (ncGet c NC_MAXB) else 0L
        if nsze <= 0L then ()
        elif plan = 0L then
            nvmeLog c "ns "
            putd nsid
            putS " unsupported format\n"
        elif ncGet c NC_NSCOUNT >= nvmeMaxNs then
            nvmeLog c "ns "
            putd nsid
            putS " skipped (namespace table full)\n"
        else
            let bs = W.sizeOf plan
            let maxBlk = W.countOf plan
            let d = bdevRegister64 BDEV_NVME (ncGet c NC_RING) nsid bs nsze maxBlk (ncGet c NC_IDX) (ncGet c NC_VWC)
            if d >= 0 then
                bdevBindPci d (bdfOf (ncGet c NC_BUS) (ncGet c NC_DEV) (ncGet c NC_FUNC))
                let count = ncGet c NC_NSCOUNT
                let entry = nvmeNsOffset count
                kWr32 c entry nsid
                kWr32 c (entry + 4<bytes>) bs
                kWr64 c (entry + 8<bytes>) nsze
                kCopy (kAdd c (entry + 16<bytes>)) (kAdd b 104<bytes>) 24<bytes> // NGUID, EUI64
                ncSet c NC_NSCOUNT (count + 1)
                nvmeLog c "ns "
                putd nsid
                putS " -> bdev"
                putd d
                putS ": "
                putd (int nsze)
                putS " x "
                putd bs
                putS "B ("
                putd (int (nvmeCapMiB nsze bs))
                putS " MiB)\n"

// Active namespace list (CNS 2), falling back to probing 1..NN
let private nvmeScanNs actor (c: KPtr) =
    let st = nvmeIdentify c 2 0
    if st = 0 then
        let ids = pageAllocContiguousK 1
        if not (kIsNull ids) then
            kCopy ids (ncPtr c NC_IDBUF) 4096<bytes>
            let mutable i = 0
            let mutable stop = 0
            while i < 1024 && stop = 0 && ncGet c NC_ADMIN_BAD = 0 do
                let nsid = kRd32 ids (i * 4<bytes>)
                if nsid = 0 then stop <- 1
                elif not (isOnes32 nsid) then nvmeAddNs actor c nsid
                i <- i + 1
            pageFreeP (paddrOfKva ids)
    elif st > 0 then
        let lim = ncGet c NC_SCAN
        let mutable n = 1
        while n <= lim && ncGet c NC_ADMIN_BAD = 0 do
            nvmeAddNs actor c n
            n <- n + 1

// Open partition routes survive a controller reset. Never register new
// routes here or use an old route for a reformatted/replaced namespace.
let private nvmeRevalidate c actor =
    let b = ncPtr c NC_IDBUF
    let cap = nvmeR64 c 0
    let queues = if nvmeCapDisconnected cap then 0L else nvmeQueuePlan actor cap
    let limits =
        if W.strideOf queues = ncGet c NC_STRIDE && W.depthOf queues >= ncGet c NC_QD &&
           nvmeIdentify c 1 0 = 0 && kEq (kAdd c NC_IDENTITY) b 64<bytes> then nvmeLimits actor cap b
        else 0L
    let mutable ok = W.bytesOf limits >= ncGet c NC_MAXB && W.cacheOf limits = ncGet c NC_VWC
    let mutable i = 0
    while ok && i < ncGet c NC_NSCOUNT do
        let entry = nvmeNsOffset i
        ok <- nvmeIdentify c 0 (kRd32 c entry) = 0 &&
              W.sizeOf (nvmeGeometry actor b (W.bytesOf limits)) = kRd32 c (entry + 4<bytes>) &&
              kRd64 b 0<bytes> = kRd64 c (entry + 8<bytes>) &&
              kEq (kAdd c (entry + 16<bytes>)) (kAdd b 104<bytes>) 24<bytes>
        i <- i + 1
    if ok then
        nvmeLog c "revalidated namespaces="
        putd i
        nl ()
    ok

type private NvmeIrOutcome = Deliver | DenyVtd | DenyAmdVi

// Hold the I/O completion until its interrupt or rejection is observed.
let private nvmeIrTestCommand (c: KPtr) (w: IrqWait) (d: IoDomain) (outcome: NvmeIrOutcome) =
    let before = irqWaitCount w
    let tail = ncGet c NC_IOSQT
    let sqe = kAdd (ncPtr c NC_IOSQ) ((tail * 64) * 1<bytes>)
    // NSID 1 may be absent or require metadata. Use a registered namespace.
    let nsid = kRd32 c NC_NAMESPACES
    nvmeSqeFill sqe 0x02 tail nsid (ncDma c NC_IDBUF_DMA) (dmaOfDevice 0L)
    ncSet c NC_IOSQT (nvmeNextIdx tail (ncGet c NC_QD))
    dmaWmb ()
    nvmeW32 c (nvmeSqDb c 1) (ncGet c NC_IOSQT)
    let dl = deadlineInMs 1000L<ms>
    let head = ncGet c NC_IOCQH
    let cqe = kAdd (ncPtr c NC_IOCQ) (head * 16<bytes>)
    let phase = ncGet c NC_IOCQP
    let mutable status = kRd32 cqe 12<bytes>
    while ((status >>> 16) &&& 1) <> phase && nvmeCfs c = 0 && not (deadlinePassed dl) do
        cpuRelax ()
        status <- kRd32 cqe 12<bytes>
    if nvmeCfs c <> 0 || ((status >>> 16) &&& 1) <> phase || ((status >>> 17) &&& 0x7FFF) <> 0 || (status &&& 0xFFFF) <> tail then
        kernelPanic "NVMe: interrupt test command did not complete successfully"
    match outcome with
    | Deliver ->
        while irqWaitCount w = before && not (deadlinePassed dl) do cpuRelax ()
        if irqWaitCount w = before then kernelPanic "NVMe: remapped interrupt not delivered"
    | DenyVtd ->
        while not (ioInterruptFaultPending d) && not (deadlinePassed dl) do cpuRelax ()
        if not (ioInterruptDenied d) || irqWaitCount w <> before then
            kernelPanic "VT-d: wrong-source interrupt not rejected"
    | DenyAmdVi ->
        // QEMU does not log interrupt aborts in the AMD-Vi event ring. The
        // trace check must see the abort, not just the lack of delivery here.
        let quiet = deadlineInMs 20L<ms>
        while irqWaitCount w = before && not (deadlinePassed quiet) do cpuRelax ()
        if irqWaitCount w <> before then kernelPanic "AMD-Vi: revoked interrupt delivered"
    let struct (next, nextPhase) = nvmeNextCq head (ncGet c NC_IOCQP) (ncGet c NC_QD)
    ncSet c NC_IOCQH next
    ncSet c NC_IOCQP nextPhase
    if nvmeCfs c = 0 then nvmeW32 c (nvmeCqDb c 1) next

let nvmeDmaDomain (c: KPtr) = ioLoadDomain c (NC_IOMMU * 1<bytes>)
let private nvmeTranslated (c: KPtr) = ioDomainPresent (nvmeDmaDomain c)
let nvmeBdf (c: KPtr) = bdfOf (ncGet c NC_BUS) (ncGet c NC_DEV) (ncGet c NC_FUNC)

let nvmeSetupIrqWithAcpi (acpi: AcpiClient option) (c: KPtr) (test: bool) =
    let bus = ncGet c NC_BUS
    let dev = ncGet c NC_DEV
    let fn = ncGet c NC_FUNC
    let bdf = bdfOf bus dev fn
    let d = nvmeDmaDomain c
    let ir = ioDomainIr d
    let w = irqWaitAlloc ()
    let mutable routed = true
    ncSet c NC_ROUTE (-1)
    if msixOn bdf then
        if ir then
            ioInterruptStart d (irqWaitVector w) bspLapicId test
            if ioDomainAmd d then amdViMsixRoute bdf amdViNvmeIr
            else vtdMsixRoute bdf vtdNvmeIr
        else msixSetVector bdf 0 (irqWaitVector w) bspLapicId
    elif ir then kernelPanic "IOMMU: NVMe interrupt remapping requires MSI-X"
    elif msiProgram bdf (irqWaitVector w) bspLapicId then ncSet c NC_ROUTE (-2)
    else
        let route = pciIntxRoute acpi bdf
        if ioapicBindIntx route w then ncSet c NC_ROUTE route
        else
            irqWaitFree w true |> ignore
            nvmeLog c "no usable interrupt route\n"
            routed <- false
    if routed then
        ncSet c NC_WAIT (int w)
        ncSet c NC_VEC (int (irqWaitVector w))

let nvmeSetupIrq (c: KPtr) (test: bool) = nvmeSetupIrqWithAcpi None c test

let private nvmeUnmask c =
    let route = ncGet c NC_ROUTE
    if route >= 0 then
        nvmeW32 c 0x10 1 // INTMC: NVMe §3.1.4 restricts INTMC/INTMS to pin-based INTx
        let b = nvmeBdf c
        let cmd = pciRd16 b 4<regoff>
        if cmd <> 0xFFFF then pciWr16 b 4<regoff> (cmd &&& ~~~0x400)

let private nvmeMaskIntx c =
    if ncGet c NC_ROUTE >= 0 then
        pciIntxDisable (nvmeBdf c)
        nvmeRearm c

// Keep queue mappings for the controller lifetime. PRP lists and SQs are
// device-readable only; CQs and the identify buffer are device-writable only.
let nvmeTranslate (c: KPtr) =
    let d = nvmeDmaDomain c
    ncSetDma c NC_ASQ_DMA (ioDomainMap d (ioSlot 0<pages>) (ncPtr c NC_ASQ) 1<pages> false)
    ncSet c NC_MAPPED (ncGet c NC_MAPPED ||| 0x01)
    ncSetDma c NC_ACQ_DMA (ioDomainMap d (ioSlot 1<pages>) (ncPtr c NC_ACQ) 1<pages> true)
    ncSet c NC_MAPPED (ncGet c NC_MAPPED ||| 0x02)
    ncSetDma c NC_IDBUF_DMA (ioDomainMap d (ioSlot 2<pages>) (ncPtr c NC_IDBUF) 1<pages> true)
    ncSet c NC_MAPPED (ncGet c NC_MAPPED ||| 0x04)
    ncSetDma c NC_IOSQ_DMA (ioDomainMap d (ioSlot 3<pages>) (ncPtr c NC_IOSQ) 1<pages> false)
    ncSet c NC_MAPPED (ncGet c NC_MAPPED ||| 0x08)
    ncSetDma c NC_IOCQ_DMA (ioDomainMap d (ioSlot 4<pages>) (ncPtr c NC_IOCQ) 1<pages> true)
    ncSet c NC_MAPPED (ncGet c NC_MAPPED ||| 0x10)
    ncSetDma c NC_PRP_DMA (ioDomainMap d (ioSlot 5<pages>) (ncPtr c NC_PRP) 64<pages> false)
    ncSet c NC_MAPPED (ncGet c NC_MAPPED ||| 0x20)
    ioDomainFlush d

// Teardown queue resources on init failure or permanent retirement.
// Only free DMA-visible queue pages when quiesced, never exposed to hardware,
// or fully isolated by revoked IOMMU mappings.
let private nvmeTeardownQueues (c: KPtr) stopped =
    let b = nvmeBdf c
    let command = pciRd16 b 4<regoff>
    if command <> 0xFFFF then pciWr16 b 4<regoff> ((command &&& ~~~4) ||| 0x400)
    if ncGet c NC_VEC <> 0 || ncGet c NC_WAIT <> 0 then
        let mutable irqQuiesced = false
        let cmd = pciRd16 b 4<regoff>
        let route = ncGet c NC_ROUTE
        if route >= 0 then
            ioapicUnbindIntx route (ncGet c NC_WAIT * 1<irqwait>)
            irqQuiesced <- true
        elif route = -2 then
            let cap = if cmd = 0xFFFF then 0<regoff> else pciCapFind b 0x05
            if cap <> 0<regoff> then
                let ctrl = pciRd16 b (cap + 2<regoff>)
                if ctrl <> 0xFFFF then
                    pciWr16 b (cap + 2<regoff>) (ctrl &&& ~~~1)
                    irqQuiesced <- stopped = 1 && pciRd16 b (cap + 2<regoff>) &&& 1 = 0
        elif cmd <> 0xFFFF && (cmd &&& 2) <> 0 then
            let cap = pciCapFind b 0x11
            if cap <> 0<regoff> then
                let ctrl = pciRd16 b (cap + 2<regoff>)
                if ctrl <> 0xFFFF && (ctrl &&& 0x8000) <> 0 then
                    if stopped = 1 then
                        irqQuiesced <- msixReset b
                    else
                        msixMaskEntry b 0 true
                        pciWr16 b (cap + 2<regoff>) (ctrl &&& ~~~0x8000)
                elif ctrl <> 0xFFFF && (ctrl &&& 0x8000) = 0 then
                    irqQuiesced <- stopped = 1
        let w = ncGet c NC_WAIT
        if w <> 0 then
            let d = nvmeDmaDomain c
            let canFree =
                if not irqQuiesced then false
                elif ioDomainIr d then ioInterruptStop d
                else true
            if not (irqWaitFree (w * 1<irqwait>) canFree) then
                nvmeLog c "warn: retaining IRQ wait vector (not quiesced or IR teardown failed)\n"
        ncSet c NC_WAIT 0
        ncSet c NC_VEC 0
    let mapped = ncGet c NC_MAPPED
    let isolated = (mapped &&& 0x3F) = 0x3F && nvmeTranslated c
    if mapped <> 0 && nvmeTranslated c then
        let d = nvmeDmaDomain c
        if (mapped &&& 0x01) <> 0 then ioDomainRevoke d (ncDma c NC_ASQ_DMA) 1<pages>
        if (mapped &&& 0x02) <> 0 then ioDomainRevoke d (ncDma c NC_ACQ_DMA) 1<pages>
        if (mapped &&& 0x04) <> 0 then ioDomainRevoke d (ncDma c NC_IDBUF_DMA) 1<pages>
        if (mapped &&& 0x08) <> 0 then ioDomainRevoke d (ncDma c NC_IOSQ_DMA) 1<pages>
        if (mapped &&& 0x10) <> 0 then ioDomainRevoke d (ncDma c NC_IOCQ_DMA) 1<pages>
        if (mapped &&& 0x20) <> 0 then ioDomainRevoke d (ncDma c NC_PRP_DMA) 64<pages>
        ncSet c NC_MAPPED 0
    let cidt = ncPtr c NC_CID
    if not (kIsNull cidt) then
        pageFreeP (paddrOfKva cidt)
        ncSetPtr c NC_CID kptrNull
    if stopped = 1 || ncGet c NC_DMA_EXPOSED = 0 || isolated then
        dmaFree (ncGet c NC_ASQ_BUF * 1<dmabuf>)
        dmaFree (ncGet c NC_ACQ_BUF * 1<dmabuf>)
        dmaFree (ncGet c NC_IDBUF_BUF * 1<dmabuf>)
        dmaFree (ncGet c NC_IOSQ_BUF * 1<dmabuf>)
        dmaFree (ncGet c NC_IOCQ_BUF * 1<dmabuf>)
        dmaFree (ncGet c NC_PRP_BUF * 1<dmabuf>)
        ncSet c NC_ASQ_BUF 0
        ncSet c NC_ACQ_BUF 0
        ncSet c NC_IDBUF_BUF 0
        ncSet c NC_IOSQ_BUF 0
        ncSet c NC_IOCQ_BUF 0
        ncSet c NC_PRP_BUF 0
        ncSetPtr c NC_ASQ kptrNull
        ncSetPtr c NC_ACQ kptrNull
        ncSetPtr c NC_IDBUF kptrNull
        ncSetPtr c NC_IOSQ kptrNull
        ncSetPtr c NC_IOCQ kptrNull
        ncSetPtr c NC_PRP kptrNull
        ncSetDma c NC_ASQ_DMA (dmaOfDevice 0L)
        ncSetDma c NC_ACQ_DMA (dmaOfDevice 0L)
        ncSetDma c NC_IDBUF_DMA (dmaOfDevice 0L)
        ncSetDma c NC_IOSQ_DMA (dmaOfDevice 0L)
        ncSetDma c NC_IOCQ_DMA (dmaOfDevice 0L)
        ncSetDma c NC_PRP_DMA (dmaOfDevice 0L)
    else
        nvmeLog c "warn: retaining queue DMA buffers (controller did not quiesce)\n"

let nvmeIsolationTest (c: KPtr) =
    let d = nvmeDmaDomain c
    let id = ncPtr c NC_IDBUF
    let addr = ncDma c NC_IDBUF_DMA
    let saved = dmaPages 1<pages>
    let copy = dmaBufK saved
    kCopy copy id 4096<bytes>
    ioDomainRevoke d addr 1<pages>
    kFill32 id 1024 0x5A5A5A5A
    let st = nvmeIdentify c 1 0
    // A posted PCI write can complete at the controller even though the
    // remapper dropped it. Require a completed command and hardware evidence.
    if (st <> 0 && st <> 4) || not (ioDomainDenied d addr true) then
        putS "[IOMMU] denied Identify status="
        putx st
        nl ()
        kernelPanic "IOMMU: missing NVMe data transfer fault"
    let mutable i = 0<bytes>
    while i < 4096<bytes> do
        if kRd32 id i <> 0x5A5A5A5A then kernelPanic "IOMMU: revoked page changed"
        i <- i + 4<bytes>
    putS "[IOMMU] revoked write blocked\n"
    let replacement = dmaPages 1<pages>
    let dest = dmaBufK replacement
    ioDomainMap d addr dest 1<pages> true |> ignore
    ioDomainFlush d
    if nvmeIdentify c 1 0 <> 0 then kernelPanic "IOMMU: remap failed"
    i <- 0<bytes>
    while i < 4096<bytes> do
        if kRd32 dest i <> kRd32 copy i || kRd32 id i <> 0x5A5A5A5A then kernelPanic "IOMMU: incorrect remap"
        i <- i + 4<bytes>
    ioDomainRevoke d addr 1<pages>
    ioDomainMap d addr id 1<pages> true |> ignore
    ioDomainFlush d
    dmaFree replacement
    dmaFree saved
    putS "[IOMMU] remap verified\n"

let private nvmeStart (c: KPtr) (test: bool) actor =
    if nvmeDisable c = 0 then 0
    else
        let b = nvmeBdf c
        if nvmeTranslated c then
            nvmeTranslate c
            pciEnable b true false true
        if nvmeEnable c = 0 then 0
        elif nvmeIdCtrl c actor = 0 then
            nvmeDisable c |> ignore
            0
        else
            if nvmeTranslated c then
                putS (if ioDomainAmd (nvmeDmaDomain c) then "[IOMMU] AMD-Vi translated NVMe\n" else "[IOMMU] VT-d translated NVMe\n")
                if test then nvmeIsolationTest c
            1

// Full controller init. Returns 1 if usable.
let private nvmeInitCtrl (c: KPtr) (test: bool) actor =
    let cap = nvmeR64 c 0
    if nvmeCapDisconnected cap then
        nvmeLog c "controller disconnected\n"
        0
    else
    let mqes = int (cap &&& 0xFFFFL) + 1
    let tov = int ((cap >>> 24) &&& 0xFFL)
    let dstrd = int ((cap >>> 32) &&& 0xFL)
    let css = int ((cap >>> 37) &&& 0xFFL)
    let vs = nvmeR32 c 8
    if isOnes32 vs then
        nvmeLog c "controller disconnected\n"
        0
    else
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
    let plan = nvmeQueuePlan actor cap
    if plan = 0L then
        nvmeLog c "unsupported page size, command set, queue depth or doorbell stride\n"
        0
    else
    ncSet c NC_STRIDE (W.strideOf plan)
    ncSet c NC_MQES mqes
    ncSet c NC_TOUS (W.timeoutOf plan)
    ncSet c NC_QD (W.depthOf plan)
    if nvmeAllocQueues c = 0 then
        nvmeLog c "out of memory\n"
        0
    elif nvmeStart c test actor = 0 then
        nvmeTeardownQueues c (nvmeDisable c)
        0
    else
        nvmeSetupIrq c test
        if ncGet c NC_WAIT = 0 || nvmeCreateIoQueues c = 0 then
            nvmeTeardownQueues c (nvmeDisable c)
            0
        else
            nvmeScanNs actor c
            let d = nvmeDmaDomain c
            if test && ioDomainIr d then
                if ncGet c NC_NSCOUNT = 0 then kernelPanic "NVMe: interrupt test requires a usable namespace"
                let b = nvmeBdf c
                let w = ncGet c NC_WAIT * 1<irqwait>
                if ioDomainAmd d then
                    amdViMsixRoute b amdViTestIr
                    nvmeIrTestCommand c w d Deliver
                    ioRemoveTestIrte d
                    nvmeIrTestCommand c w d DenyAmdVi
                    putS "[IOMMU] revoked interrupt blocked\n"
                    amdViMsixRoute b amdViNvmeIr
                else
                    vtdMsixRoute b vtdTestIr
                    nvmeIrTestCommand c w d DenyVtd
                    putS "[IOMMU] wrong-source interrupt blocked\n"
                    vtdMsixRoute b vtdNvmeIr
                    ioRemoveTestIrte d
                nvmeIrTestCommand c w d Deliver
                putS "[IOMMU] remapped interrupt delivered\n"
            if ncGet c NC_NSCOUNT = 0 then
                nvmeTeardownQueues c (nvmeDisable c)
                0
            else 1

let nvmeProbe (idx: int) (bdf: Bdf) (d: IoDomain) (test: bool) (fault: bool) =
    let mem = dmaPagesTry 1<pages>
    if not (dmaBufValid mem) then 0<dmabuf>
    else
        let c = dmaBufK mem
        ncSet c NC_IDX idx
        ncSet c NC_BUS (bdfBus bdf)
        ncSet c NC_DEV (bdfDev bdf)
        ncSet c NC_FUNC (bdfFn bdf)
        ioBindDomain c (NC_IOMMU * 1<bytes>) bdf d
        let translated = ioDomainPresent d
        pciIntxDisable bdf
        let resource = pciBarOf bdf 0
        let bar =
            if barIsMem resource && not (barPrefetch resource) && barBytes resource >= 0x2000L<bytes> then barMap resource
            else mmioOf 0L
        if bar <> mmioOf 0L then pciEnable bdf true false (not translated)
        kWr64 c (NC_BAR * 1<bytes>) (int64 bar)
        let req = ringCreate 64
        ncSet c NC_RING req
        nvmeLog c "pci "
        putd (bdfBus bdf)
        putc 58
        putd (bdfDev bdf)
        putc 46
        putd (bdfFn bdf)
        nl ()
        let ready =
            if bar = mmioOf 0L || req = 0 then false
            else
                match rtActorOpen 10 with
                | None -> false
                | Some actor ->
                    let ok = nvmeInitCtrl c test actor = 1
                    rtActorClose actor
                    ok
        if ready then
            ncSet c NC_FAULT (if ncGet c NC_VEC <> 0 && fault then 1 else 0)
            mem
        else
            let cmd = pciRd16 bdf 4<regoff>
            if cmd <> 0xFFFF then pciWr16 bdf 4<regoff> (cmd &&& ~~~4)
            if req <> 0 then ringFree req
            dmaFree mem
            0<dmabuf>

// ============================================================================
// Driver process: I/O submission / completion
// ============================================================================

let nvmeCidEnt (c: KPtr) (cid: int) = kAdd (ncPtr c NC_CID) ((cid * 32) * 1<bytes>)

// 128 KiB per CID. Don't grant access to unrelated bytes sharing the
// first/last page of a partial-page request. Full pages map in place with
// an IOMMU. Without revocation, only expose driver-owned bounce pages:
// a stuck or removed controller must never pin or overwrite a returned grant.
let nvmeWindow (cid: int) = ioSlot (512<pages> + cid * 32<pages>)

let nvmeMapData (c: KPtr) (cid: int) (buf: KPtr) (size: int<bytes>) (read: bool) =
    let e = nvmeCidEnt c cid
    let pages = bytesToPagesCeil (bytesI64 size)
    let translated = nvmeTranslated c
    let copy = not translated || (int64 buf &&& 4095L) <> 0L || (int size &&& 4095) <> 0
    let bounce = if copy then dmaPagesTry pages else 0<dmabuf>
    if copy && not (dmaBufValid bounce) then dmaOfDevice 0L
    else
        let backing = if copy then dmaBufK bounce else buf
        if copy && not read then kCopy backing buf size
        kWr32 e 16<bytes> (int size)
        kWr32 e 20<bytes> (int bounce)
        if not translated then dmaBufDma bounce
        else
            let d = nvmeDmaDomain c
            let addr = ioDomainMap d (nvmeWindow cid) backing pages read
            ioDomainFlush d
            addr

let nvmeReleaseData (c: KPtr) (cid: int) (m: int) (success: bool) =
    let e = nvmeCidEnt c cid
    let size = kRd32 e 16<bytes> * 1<bytes>
    if size > 0<bytes> then
        if nvmeTranslated c then
            ioDomainRevoke (nvmeDmaDomain c) (nvmeWindow cid) (bytesToPagesCeil (bytesI64 size))
        let bounce = kRd32 e 20<bytes> * 1<dmabuf>
        if dmaBufValid bounce then
            if success && int (kRd64 (msgPayloadK m) (REQ_OP * 1<bytes>)) = BDEV_READ then
                kCopy (bdevReqAddrK m) (dmaBufK bounce) size
            dmaFree bounce
        kWr32 e 16<bytes> 0
        kWr32 e 20<bytes> 0
        if nvmeTranslated c && ncGet c NC_UNMAPPED = 0 then
            ncSet c NC_UNMAPPED 1
            putS "[IOMMU] payload unmapped\n"

// A CID is reusable once completed or the controller has been reset.
let nvmeFindCid (c: KPtr) =
    let qd = ncGet c NC_QD
    let mutable i = 0
    let mutable r = -1
    while i < qd - 1 && r < 0 do
        let e = nvmeCidEnt c i
        if kRd64 e 0<bytes> = 0L then r <- i
        i <- i + 1
    r

// Fill PRP1/PRP2 for [buf, buf+bytes). Returns 1 or 0 (misaligned/invalid).
let nvmeBuildPrp (c: KPtr) (sqe: KPtr) (cid: int) (addr: DmaAddr) (bytes: int) =
    let struct (first, count) = nvmePrpPlan (dmaRaw addr) bytes
    if first = 0 then 0
    else
        kWrDma sqe 24<bytes> addr
        if count = 0 then
            kWr64 sqe 32<bytes> 0L
        elif count < 0 then
            kWrDma sqe 32<bytes> (dmaAdd addr (int64 first * 1L<bytes>))
        else
            let lst = kAdd (ncPtr c NC_PRP) ((cid * 4096) * 1<bytes>)
            let mutable i = 0
            while i < count do
                kWrDma lst ((i * 8) * 1<bytes>) (dmaAdd addr (int64 (first + i * 4096) * 1L<bytes>))
                i <- i + 1
            kWrDma sqe 32<bytes> (dmaAdd (ncDma c NC_PRP_DMA) (int64 (cid * 4096) * 1L<bytes>))
        1

// Submit a request msg on I/O queue 1. Completes it immediately on error.
// NVM opcode for a bdev op: READ 0x02, WRITE 0x01, FLUSH 0x00.
let nvmeOpcode (rop: int) =
    let mutable r = 0
    if rop = BDEV_READ then r <- 2
    if rop = BDEV_WRITE then r <- 1
    r

let nvmeSubmit (c: KPtr) (m: int) (cid: int) =
    let p = msgPayloadK m
    let rop = int (kRd64 p (REQ_OP * 1<bytes>))
    let nsid = int (kRd64 p (REQ_UNIT * 1<bytes>))
    let lba = bdevReqLba64 m
    let cnt = kRd64 p (REQ_CNT * 1<bytes>)
    let buf = if rop = BDEV_FLUSH then kptrNull else bdevReqAddrK m
    let tail = ncGet c NC_IOSQT
    let sqe = kAdd (ncPtr c NC_IOSQ) ((tail * 64) * 1<bytes>)
    nvmeSqeFill sqe (nvmeOpcode rop) cid nsid (dmaOfDevice 0L) (dmaOfDevice 0L)
    let mutable ok = 1
    if rop <> BDEV_FLUSH then
        let bs = kRd64 p (REQ_AUX * 1<bytes>)
        if bs <= 0L || bs > 2147483647L || not (nvmeIoCountValid cnt (ncGet c NC_MAXB) (int bs)) then ok <- 0
        else
            let size = int (cnt * bs)
            if not (nvmeTranslated c) && (int64 buf &&& 3L) <> 0L then ok <- 0
            else
                let addr = nvmeMapData c cid buf (size * 1<bytes>) (rop = BDEV_READ)
                if dmaRaw addr = 0L then ok <- -1
                elif nvmeBuildPrp c sqe cid addr size = 0 then ok <- 0
        kWr32 sqe 40<bytes> (sx32 lba)
        kWr32 sqe 44<bytes> (sx32 (lba >>> 32))
        kWr32 sqe 48<bytes> (int (cnt - 1L))
    if ok < 0 then bdevComplete m BDEV_ENOMEM
    elif ok = 0 then
        nvmeReleaseData c cid m false
        bdevComplete m BDEV_EINVAL
    else
        let e = nvmeCidEnt c cid
        kWr64 e 0<bytes> (int64 m)
        kWrDeadline e 8<bytes> (deadlineInUs nvmeIoTimeoutUs)
        let qd = ncGet c NC_QD
        let nt = nvmeNextIdx tail qd
        ncSet c NC_IOSQT nt
        ncSet c NC_INFL (ncGet c NC_INFL + 1)
        if rop = BDEV_FLUSH then ncSet c NC_FENCE -1
        dmaWmb ()
        if nvmeCfs c = 0 then nvmeW32 c (nvmeSqDb c 1) nt

// Accept a request from a client: annotate block size, then submit
let private nvmeAccept (c: KPtr) (m: int) =
    let p = msgPayloadK m
    // Only namespaces enumerated by this controller can be submitted here.
    let nsid = int (kRd64 p (REQ_UNIT * 1<bytes>))
    let mutable bs = 0
    let mutable blocks = 0L
    let mutable i = 0
    while bs = 0 && i < ncGet c NC_NSCOUNT do
        let entry = nvmeNsOffset i
        if kRd32 c entry = nsid then
            bs <- kRd32 c (entry + 4<bytes>)
            blocks <- kRd64 c (entry + 8<bytes>)
        i <- i + 1
    kWr64 p (REQ_AUX * 1<bytes>) (int64 bs)
    let cid = nvmeFindCid c
    let rop = int (kRd64 p (REQ_OP * 1<bytes>))
    let count = kRd64 p (REQ_CNT * 1<bytes>)
    let lba = bdevReqLba64 m
    if bs = 0 || int64 nsid <> kRd64 p (REQ_UNIT * 1<bytes>) || int64 rop <> kRd64 p (REQ_OP * 1<bytes>) ||
       (rop <> BDEV_READ && rop <> BDEV_WRITE && rop <> BDEV_FLUSH) then bdevComplete m BDEV_EINVAL
    elif rop = BDEV_FLUSH && (count <> 0L || lba <> 0L || kRd64 p (REQ_BUF * 1<bytes>) <> 0L ||
                              kRd64 p (REQ_BOFF * 1<bytes>) <> 0L) then bdevComplete m BDEV_EINVAL
    elif lba < 0L || count < 0L || lba > blocks || count > blocks - lba then bdevComplete m BDEV_EBOUNDS
    elif rop <> BDEV_FLUSH && not (nvmeIoCountValid count (ncGet c NC_MAXB) bs) then bdevComplete m BDEV_EINVAL
    elif cid < 0 then bdevComplete m BDEV_ENOMEM
    else
        let a = bdevAccept m (int count * bs)
        if a <> 0 then bdevComplete m a
        else nvmeSubmit c m cid

// NVMe may execute SQ entries out of order. FLUSH covers writes completed
// before submission, so wait for all older requests, and keep younger ones
// in the software ring until the fence completes.
let private nvmeDispatch (c: KPtr) (m: int) =
    if ncGet c NC_INFL <> 0 && kRd64 (msgPayloadK m) (REQ_OP * 1<bytes>) = int64 BDEV_FLUSH then
        ncSet c NC_FENCE m
    else nvmeAccept c m

// Reap all posted I/O completions. Returns count.
let nvmeReap (c: KPtr) =
    let qd = ncGet c NC_QD
    let mutable n = 0
    let mutable more = ncGet c NC_IO_BAD = 0
    while more && n < qd do
        let head = ncGet c NC_IOCQH
        let cqe = kAdd (ncPtr c NC_IOCQ) ((head * 16) * 1<bytes>)
        let dw3 = kRd32 cqe 12<bytes>
        if ((dw3 >>> 16) &&& 1) <> ncGet c NC_IOCQP then more <- false
        else
            dmaRmb ()
            let cid = dw3 &&& 0xFFFF
            let st = (dw3 >>> 17) &&& 0x7FFF
            let e = if cid < qd then nvmeCidEnt c cid else kptrNull
            let m = if kIsNull e then 0 else int (kRd64 e 0<bytes>)
            if not (nvmeCqeAssocOk (kRd16 cqe 10<bytes>) 1 (kRd16 cqe 8<bytes>) qd (m <> 0)) then
                // No trustworthy association with a live command. Keep all
                // remaining grants until RDY=0, even for a duplicate CID.
                ncSet c NC_IO_BAD 1
                more <- false
            else
                let struct (nh, np) = nvmeNextCq head (ncGet c NC_IOCQP) qd
                ncSet c NC_IOCQH nh
                ncSet c NC_IOCQP np
                kWr64 e 0<bytes> 0L
                ncSet c NC_INFL (ncGet c NC_INFL - 1)
                if ncGet c NC_FENCE = -1 then ncSet c NC_FENCE 0
                nvmeReleaseData c cid m (st = 0)
                bdevComplete m (if st = 0 then 0 else 0x10000 ||| st)
                n <- n + 1
    if n > 0 then
        if nvmeCfs c = 0 then nvmeW32 c (nvmeCqDb c 1) (ncGet c NC_IOCQH)
        ncSet c NC_DONE (ncGet c NC_DONE + n)
    n

// CQEs can arrive out of order. Never extend an older command's budget
// because a newer request or an unrelated interrupt woke the owner.
let private nvmeOldest (c: KPtr) =
    let mutable oldest = deadlineNever
    let mutable selected = -1
    if ncGet c NC_INFL > 0 then
        let qd = ncGet c NC_QD
        for cid = 0 to qd - 2 do
            let e = nvmeCidEnt c cid
            if kRd64 e 0<bytes> <> 0L then
                let dl = kRdDeadline e 8<bytes>
                if deadlineBeforeOrEqual dl oldest then
                    oldest <- dl
                    selected <- cid
    struct (selected, oldest)

let nvmeRecover (c: KPtr) (cid: int) =
    if ncGet c NC_IO_BAD <> 0 then nvmeLog c "invalid I/O completion\n"
    elif cid < 0 then nvmeLog c "controller fatal status\n"
    else
        nvmeLog c "I/O timeout cid="
        putd cid
        nl ()
    nvmeMaskIntx c
    let stopped = nvmeDisable c
    // Invalidate the old data windows while the controller is stopped.
    // A new queue must not see even temporarily valid PRPs from the old one.
    let qd = ncGet c NC_QD
    if stopped = 1 || nvmeTranslated c then
        let mutable old = 0
        while old < qd do
            let msg = int (kRd64 (nvmeCidEnt c old) 0<bytes>)
            if msg <> 0 then nvmeReleaseData c old msg false
            old <- old + 1
    else nvmeLog c "retaining exposed request DMA pages\n"
    let enabled = stopped = 1 && nvmeEnable c = 1
    if enabled then nvmeUnmask c
    let online =
        if not enabled then false
        else
            match rtActorOpen 10 with
            | None -> false
            | Some actor ->
                let valid = nvmeRevalidate c actor
                rtActorClose actor
                valid && nvmeCreateIoQueues c = 1
    nvmeLog c (if online then "I/O queues restored after reset\n" else "offline after reset\n")
    // Reset aborted the entire queue. Never replay writes whose outcome is unknown.
    let mutable i = 0
    while i < qd do
        let e = nvmeCidEnt c i
        let m = int (kRd64 e 0<bytes>)
        if m <> 0 then
            kWr64 e 0<bytes> 0L
            bdevComplete m BDEV_ETIMEDOUT
        i <- i + 1
    ncSet c NC_INFL 0
    let fence = ncGet c NC_FENCE
    ncSet c NC_FENCE 0
    // A parked fence was waiting on work aborted by this reset. It cannot
    // turn that failure into a durable success by flushing a new queue.
    if fence > 0 then bdevComplete fence BDEV_ETIMEDOUT
    if not online then
        nvmeMaskIntx c
        nvmeTeardownQueues c (if stopped = 1 then nvmeDisable c else 0)
    online

let private nvmeCanReceive (c: KPtr) =
    ncGet c NC_FENCE = 0 && ncGet c NC_INFL < ncGet c NC_QD - 1

// Take requests while queue slots are free and no fence blocks the ring.
let nvmeDrain (c: KPtr) =
    let fence = ncGet c NC_FENCE
    if fence > 0 && ncGet c NC_INFL = 0 then
        ncSet c NC_FENCE 0
        nvmeAccept c fence
    let ring = ncGet c NC_RING
    // Invalid requests consume no CIDs; bound these too.
    let mutable budget = 64
    while budget > 0 && nvmeCanReceive c do
        let m = ringTryRead ring
        if m <= 0 then budget <- 0
        else
            budget <- budget - 1
            nvmeDispatch c m

// Reap until the CQ is empty. Edge-triggered MSI-X: an entry posted while
// we reap (before the CQ head doorbell write) raises no new message, so the
// phase bit is re-checked after every doorbell write.
let nvmeReapAll (c: KPtr) =
    // Each successful pass consumes at least one CID. No submissions
    // during the drain; allow one final phase check after the last write.
    let mutable budget = ncGet c NC_INFL + 1
    while budget > 0 do
        let n = nvmeReap c
        if n = 0 then budget <- 0 else budget <- budget - n

let nvmeIrqWake (c: KPtr) =
    ncSet c NC_IRQS (ncGet c NC_IRQS + 1)
    if ncGet c NC_FAULT = 1 && ncGet c NC_IRQS = 20 then
        ncSet c NC_FAULT 2
        nvmeLog c "fault knob: dropping one interrupt\n"
        0
    else 1

let nvmeServe (c: KPtr) (irqWait: IrqWait) =
    let ring = ncGet c NC_RING
    let irq = Wrap(WaitIrq irqWait, fun _ -> 0)
    let work = Choose(irq, RingReadable ring)
    nvmeLog c "driver running, irq vector="
    putd (ncGet c NC_VEC)
    nl ()
    ncSet c NC_RUNTIME 1
    nvmeUnmask c
    let mutable online = true
    let mutable armed = deadlineNever
    while online do
        if ncGet c NC_ADMIN_BAD <> 0 || ncGet c NC_IO_BAD <> 0 || nvmeCfs c <> 0 then
            online <- nvmeRecover c (-1)
            armed <- deadlineNever
        elif deadlinePassed armed then
            // Check the CQ before admitting younger requests. A lost IRQ
            // must not turn a completed write into an ambiguous failure.
            let before = ncGet c NC_INFL
            nvmeReapAll c
            if ncGet c NC_INFL < before then
                ncSet c NC_LOST (ncGet c NC_LOST + 1)
                nvmeLog c "warn: lost interrupt, completions found by watchdog lost="
                putd (ncGet c NC_LOST)
                nl ()
            let struct (cid, next) = nvmeOldest c
            if deadlinePassed next then online <- nvmeRecover c cid
            armed <- deadlineNever
        else
            nvmeDrain c
            let struct (_, dl) = nvmeOldest c
            armed <- dl
            if ncGet c NC_INFL = 0 || nvmeCfs c = 0 then
                let r = syncUntil (if nvmeCanReceive c then work else irq) dl
                if r = 0 then
                    if nvmeIrqWake c = 1 then nvmeReapAll c
                    nvmeRearm c
    // Keep draining the registered endpoint and release each caller's grant.
    while true do
        let r = sync (Recv ring) 0
        if r > 0 then bdevComplete r BDEV_ETIMEDOUT

let nvmeLost (mem: DmaBuf) = ncGet (dmaBufK mem) NC_LOST

let private nvmeRebindIntxAcpi (c: KPtr) (acpi: AcpiClient option) =
    if Option.isSome acpi && ncGet c NC_ROUTE >= 0 then
        let bdf = nvmeBdf c
        let newRoute = pciIntxRoute acpi bdf
        let oldRoute = ncGet c NC_ROUTE
        if newRoute >= 0 && newRoute <> oldRoute then
            let w = ncGet c NC_WAIT * 1<irqwait>
            pciIntxDisable bdf
            ioapicUnbindIntx oldRoute w
            if ioapicBindIntx newRoute w then ncSet c NC_ROUTE newRoute
            else ioapicBindIntx oldRoute w |> ignore

let nvmeStartDriverWithAcpi (mem: DmaBuf) (verifyMove: bool) (acpi: AcpiClient option) =
    let c = dmaBufK mem
    let d = nvmeDmaDomain c
    let start = ringCreate 2
    if start = 0 then kernelPanic "NVMe: cannot schedule controller owner"
    let wire child =
        match acpiBindClient acpi child with
        | Some client -> Some (mem, start, client)
        | None -> None
    let identity =
        spawnWithEndpointWiring "nvme" 0 (heapSize 1048576L<bytes>) 0L<bytes> wire
            (fun (state, ready, client) ->
                sync (Recv ready) 0 |> ignore
                ringFree ready
                let c = dmaBufK state
                nvmeRebindIntxAcpi c client
                acpiCloseClient client
                nvmeServe c (ncGet c NC_WAIT * 1<irqwait>))
    if identity = 0L<procidentity> then kernelPanic "NVMe: cannot start controller owner"
    let pid = procIdentityPid identity
    ioMoveDomain d identity
    if verifyMove && (ioTryRevoke d (ioSlot 0<pages>) 1<pages> || ioTryRevoke ioNoDomain (ioSlot 0<pages>) 1<pages>) then
        kernelPanic "IOMMU: stale or missing NVMe scope allowed revocation"
    ringSetReaderSerial (ncGet c NC_RING) (procSerialOf (int pid))
    if ringTryWriteWake start 1 <> 1 then kernelPanic "NVMe: cannot publish controller owner"
    nvmeLog c "driver pid="
    putd (int pid)
    nl ()

let nvmeStartDriver (mem: DmaBuf) (verifyMove: bool) = nvmeStartDriverWithAcpi mem verifyMove None
