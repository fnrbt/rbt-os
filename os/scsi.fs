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

// One DMA page holds the request, response and READ CAPACITY payload.
let mutable vscsiBuffers = 0<dmabuf>
let vscsiReqBytes = 51<bytes>
let vscsiRespBytes = 108<bytes>
let vscsiRespOff = 256L<bytes>
let vscsiCapacityOff = 512L<bytes>

let virtioScsiInit () =
    if vscsiFound = 1 then
        let buffers = dmaPagesTry 1<pages>
        if dmaBufValid buffers then
            let io = ioPortOf vscsiBar0
            pciEnable vscsiPci false true true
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
                ioWr8 io vscsiDeviceStatus 7   // DRIVER_OK
                putS "[SCSI] Q="
                putd size
                nl ()
            else
                ioWr8 io vscsiDeviceStatus 0
                dmaFree buffers

let vscsiCdb (op: int) : KPtr =
    let cdb = kAdd (dmaBufK vscsiBuffers) 19<bytes>
    kZero cdb 32<bytes>
    kWr8 cdb 0<bytes> op
    cdb

// One synchronous request at a time. A live queue has at least three
// descriptors, and none is reused before the device returns ownership.
let vscsiSubmit (data: KPtr) (len: int<bytes>) (toDev: bool) =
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
    let io = ioPortOf vscsiBar0
    ioWr16 io vscsiQueueNotify vscsiQueue
    let deadline = deadlineInMs 1000L<ms>
    let mutable used = vqPollUsed qi
    while used < 0 && not (deadlinePassed deadline) do
        cpuRelax ()
        used <- vqPollUsed qi
    if used < 0 then
        // Stop DMA before the block layer releases the caller's buffer.
        // The device is not usable again without a new queue initialization.
        ioWr8 io vscsiDeviceStatus 0
        while ioRd8 io vscsiDeviceStatus <> 0 do cpuRelax ()
        vscsiBuffers <- 0<dmabuf>
        dmaFree buffers
        0
    else
        if tail >= 0 then vqFreeDescQ qi tail
        vqFreeDescQ qi next
        vqFreeDescQ qi head
        if kRd8 respK 11<bytes> = 0 && kRd8 respK 10<bytes> = 0 then 1 else 0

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
