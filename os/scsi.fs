[<AutoOpen>]
module Scsi

// ============================================================================
// Virtio-SCSI driver
// ============================================================================

// Legacy PCI request queue: V10's queue initializer and the boot log take
// the numeric I/O port. Register accesses below go through the IoPort layer.
let mutable vscsiBar0 = 0
let mutable vscsiPci = bdfOf 0 0 0
let mutable vscsiFound = 0
let vscsiQI = 3             // slot in the OS virtqueue table
let vscsiQueue = 2          // controlq = 0, eventq = 1
let vscsiQueueNotify = 0x10<regoff>
let vscsiDeviceStatus = 0x12<regoff>

let virtioScsiFind () =
    let i = pciFindId 0x1AF4 0x1004 0
    if vscsiFound = 0 && i >= 0 then
        let b = bdfOf (pciBusOf i) (pciDevOf i) (pciFnOf i)
        let bar = pciBarOf b 0
        if barIsIo bar then
            vscsiBar0 <- int (barPort bar)
            vscsiPci <- b
            vscsiFound <- 1

// Keep all DMA private: even a device that ignores reset must never retain
// access to a completed block request. Most blocks fit after the response.
let mutable vscsiBuffers = 0<dmabuf>
let mutable private vscsiLargeBlock = 0<dmabuf>
let mutable private vscsiIrq = 0<irqwait>
let mutable private vscsiRoute = -1
let vscsiReqBytes = 51<bytes>
let vscsiRespBytes = 108<bytes>
let vscsiRespOff = 256L<bytes>
let vscsiCapacityOff = 512L<bytes>

let virtioScsiInit () =
    if vscsiFound = 1 then
        let buffers = dmaPagesTry 1<pages>
        if dmaBufValid buffers then
            let io = ioPortOf vscsiBar0
            pciIntxDisable vscsiPci
            pciEnable vscsiPci true true true
            ioWr8 io vscsiDeviceStatus 0       // reset
            ioWr8 io vscsiDeviceStatus 1       // ACKNOWLEDGE
            ioWr8 io vscsiDeviceStatus 3       // DRIVER
            ioWr32 io 0x04<regoff> 0           // no optional features
            let size = vqInitQueue vscsiQI vscsiBar0 vscsiQueue
            if size >= 3 then
                // LUN {1, target 0, 0x40, LUN 0, 0, 0, 0, 0}; tag,
                // task attribute (SIMPLE), priority and CRN remain zero.
                let req = dmaBufK buffers
                kWr8 req 0<bytes> 1
                kWr8 req 2<bytes> 0x40
                vscsiBuffers <- buffers
                // DRIVER_OK follows interrupt setup in the block proc, after
                // the kernel has installed the IDT and started the scheduler.
                putS "[SCSI] Q="
                putd size
                nl ()
            else
                ioWr8 io vscsiDeviceStatus 0
                dmaFree buffers

let private vscsiStart io =
    let irq = irqWaitAlloc ()
    let b = vscsiPci
    let mutable msix = false
    if msixOn b then
        msixSetVector b 0 (irqWaitVector irq) bspLapicId
        ioWr16 io 0x0E<regoff> vscsiQueue
        ioWr16 io 0x16<regoff> 0
        msix <- ioRd16 io 0x16<regoff> = 0
        if not msix then msixReset b |> ignore
    if not msix then vscsiRoute <- pciIntxRoute None b
    if msix || vscsiRoute >= 0 then
        vscsiIrq <- irq
        ioWr8 io vscsiDeviceStatus 7
        true
    else
        irqWaitFree irq true |> ignore
        false

// Subscribe to a shared level line only while a command is outstanding.
// Otherwise unrelated interrupts would wait on an idle block proc for ACK.
let private vscsiArm io =
    if vscsiIrq = 0<irqwait> && not (vscsiStart io) then false
    elif vscsiRoute < 0 then true
    elif ioapicBindIntx vscsiRoute vscsiIrq then
        pciWr16 vscsiPci 4<regoff> (pciRd16 vscsiPci 4<regoff> &&& ~~~0x400)
        true
    else false

let private vscsiStop io =
    let b = vscsiPci
    pciIntxDisable b
    let msix = vscsiIrq <> 0<irqwait> && vscsiRoute < 0
    if msix then msixMaskEntry b 0 true
    ioWr8 io vscsiDeviceStatus 0
    pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~4)
    // Legacy reset has no completion interrupt. If readback does not
    // confirm quiescence, quarantine both buffers along with the ring.
    let stopped = ioRd8 io vscsiDeviceStatus = 0
    if stopped then
        if msix then msixReset b |> ignore
        dmaFree vscsiLargeBlock
        dmaFree vscsiBuffers
    if vscsiIrq <> 0<irqwait> then
        irqWaitFree vscsiIrq (stopped || not msix) |> ignore
        vscsiIrq <- 0<irqwait>
    vscsiLargeBlock <- 0<dmabuf>
    vscsiBuffers <- 0<dmabuf>

let vscsiCdb (op: int) : KPtr =
    let cdb = kAdd (dmaBufK vscsiBuffers) 19<bytes>
    kZero cdb 32<bytes>
    kWr8 cdb 0<bytes> op
    cdb

// One synchronous request at a time. A live queue has at least three
// descriptors, and none is reused before the device returns ownership.
let private vscsiTransfer io (data: KPtr) (len: int<bytes>) (toDev: bool) =
    let qi = vscsiQI
    let buffers = vscsiBuffers
    let req = dmaBufDma buffers
    let resp = dmaBufAt buffers vscsiRespOff
    let respK = dmaBufKAt buffers vscsiRespOff
    kZero respK vscsiRespBytes

    let head = vqAllocDescQ qi
    let next = vqAllocDescQ qi
    let tail = if len = 0<bytes> then -1 else vqAllocDescQ qi
    vqSetDescChainD qi head req vscsiReqBytes 0 next
    // Virtio requires all device-readable descriptors before writable ones.
    if tail < 0 then
        vqSetDescD qi next resp vscsiRespBytes 2
    elif toDev then
        vqSetDescChainD qi next (dmaOfKva data) len 0 tail
        vqSetDescD qi tail resp vscsiRespBytes 2
    else
        vqSetDescChainD qi next resp vscsiRespBytes 2 tail
        vqSetDescD qi tail (dmaOfKva data) len 2

    vqPushAvail qi head
    let deadline = deadlineInMs 1000L<ms>
    ioWr16 io vscsiQueueNotify vscsiQueue
    let event = WaitIrq vscsiIrq
    let mutable used = vqPollUsed qi
    while used < 0 && not (deadlinePassed deadline) do
        syncUntil event deadline |> ignore
        if vscsiRoute >= 0 then
            ioRd8 io 0x13<regoff> |> ignore
            ioapicRearmIntx vscsiRoute vscsiIrq
        // One outstanding chain: drain at most one entry per wake, including
        // the final check on expiry. A shared-line wake need not be ours.
        used <- vqPollUsed qi
    if vscsiRoute >= 0 then
        pciIntxDisable vscsiPci
        ioRd8 io 0x13<regoff> |> ignore
        ioapicUnbindIntx vscsiRoute vscsiIrq
    if used <> head then
        putS "[SCSI] request timeout or invalid completion\n"
        vscsiStop io
        0
    else
        if tail >= 0 then vqFreeDescQ qi tail
        vqFreeDescQ qi next
        vqFreeDescQ qi head
        // These commands require the whole transfer. Never return stale
        // bytes from the previous block when the target reports a residual.
        if kRd8 respK 11<bytes> = 0 && kRd8 respK 10<bytes> = 0 && kRd32 respK 4<bytes> = 0 then 1 else 0

let private vscsiPayload (len: int<bytes>) =
    let size = bytesI64 len
    if size <= dmaBufBytes vscsiBuffers - vscsiCapacityOff then
        dmaBufKAt vscsiBuffers vscsiCapacityOff
    else
        if not (dmaBufValid vscsiLargeBlock) || dmaBufBytes vscsiLargeBlock < size then
            dmaFree vscsiLargeBlock
            vscsiLargeBlock <- dmaPagesTry (bytesToPagesCeil size)
        if dmaBufValid vscsiLargeBlock then dmaBufK vscsiLargeBlock else kptrNull

let vscsiSubmit (data: KPtr) (len: int<bytes>) (toDev: bool) =
    let io = ioPortOf vscsiBar0
    let payload = vscsiPayload len
    if payload = kptrNull then 0
    else
        if toDev && len > 0<bytes> then kCopy payload data len
        if not (vscsiArm io) then
            putS "[SCSI] no usable interrupt route\n"
            vscsiStop io
            0
        else
            let result = vscsiTransfer io payload len toDev
            if result = 1 && not toDev && len > 0<bytes> && data <> payload then kCopy data payload len
            result

let scsiTestUnitReady () =
    if not (dmaBufValid vscsiBuffers) then 0
    else
        vscsiCdb 0x00 |> ignore
        vscsiSubmit kptrNull 0<bytes> false

let mutable scsiCapBlocks = 0L<blk>
let mutable scsiCapBlockSz = 0<bytes/blk>

let scsiReadCapacity () =
    if not (dmaBufValid vscsiBuffers) then 0
    else
        vscsiCdb 0x25 |> ignore
        let data = dmaBufKAt vscsiBuffers vscsiCapacityOff
        if vscsiSubmit data 8<bytes> false <> 1 then 0
        else
            let lastLba = u32ToI64 (be32 data 0<bytes>)
            let blockSize = be32 data 4<bytes>
            // READ CAPACITY(10) returns the last LBA, not the count.
            // All ones requests READ CAPACITY(16); it is not a usable last LBA.
            if lastLba = 4294967295L || blockSize <= 0 then 0
            else
                scsiCapBlocks <- (lastLba + 1L) * 1L<blk>
                scsiCapBlockSz <- blockSize * 1<bytes/blk>
                1

let scsiRw10 (op: int) (lba: int64<blk>) (data: KPtr) (len: int<bytes>) (toDev: bool) =
    if not (dmaBufValid vscsiBuffers) then 0
    else
        let cdb = vscsiCdb op
        setBe32 cdb 2<bytes> (sx32 (int64 lba))
        setBe16 cdb 7<bytes> 1
        vscsiSubmit data len toDev

let scsiRead (lba: int64<blk>) (data: KPtr) (len: int<bytes>) =
    scsiRw10 0x28 lba data len false

let scsiWrite (lba: int64<blk>) (data: KPtr) (len: int<bytes>) =
    scsiRw10 0x2A lba data len true

let scsiSyncCache () =
    if not (dmaBufValid vscsiBuffers) then 0
    else
        vscsiCdb 0x35 |> ignore   // SYNCHRONIZE CACHE(10), whole LUN, IMMED=0
        vscsiSubmit kptrNull 0<bytes> false
