[<AutoOpen>]
module Scsi

// ============================================================================
// Virtio-SCSI driver
// ============================================================================
// int32 port (track V, RC.md 9.1): the request/response page and data buffers
// are KPtr, descriptor addresses DmaAddr (virtio.fs vqSetDesc*D), LBAs int64.
// The int-address entry points (scsiRead, scsiReadMulti, scsiWrite,
// scsiReadCapacity) stay as wrappers until blk.fs is ported.

let mutable vscsiBar0 = 0     // legacy I/O port base
let mutable vscsiBus = 0
let mutable vscsiDev = 0
let mutable vscsiFunc = 0
let mutable vscsiFound = 0
let mutable vscsiQI = 3       // virtqueue index for request queue (in vqCtx)

let virtioScsiFind () =
    let i = pciFindId 0x1AF4 0x1004 0
    if vscsiFound = 0 && i >= 0 then
        vscsiBar0 <- pciEntRead32 i 0x10 &&& ~~~3
        vscsiBus <- pciBusOf i
        vscsiDev <- pciDevOf i
        vscsiFunc <- pciFnOf i
        vscsiFound <- 1

// Request/response buffers (one page from pageAlloc)
let mutable vscsiReqBuf : KPtr = kptrNull   // 51-byte request header
let mutable vscsiRespBuf : KPtr = kptrNull  // 108-byte response header

let virtioScsiInit () =
    if vscsiFound = 0 then ()
    else
    let bar0 = vscsiBar0
    pciEnableBusMaster vscsiBus vscsiDev vscsiFunc

    // Reset → ACKNOWLEDGE → DRIVER
    portOut8 (bar0 + 0x12) 0
    portOut8 (bar0 + 0x12) 1
    portOut8 (bar0 + 0x12) 3

    // Feature negotiation: accept none
    let _ = portIn32 (bar0 + 0x00)
    portOut32 (bar0 + 0x04) 0

    // Init request queue (device queue 2 — skip controlq=0, eventq=1)
    let qSize = vqInitQueue vscsiQI bar0 2

    // DRIVER_OK
    portOut8 (bar0 + 0x12) 7

    // Allocate request/response buffers
    let buf = kptrOf (int64 (pageAlloc ()))
    if buf <> kptrNull then
        kZero buf 4096
        vscsiReqBuf <- buf               // 0..50: request header (51 bytes)
        vscsiRespBuf <- kAdd buf 256     // 256..363: response header (108 bytes)

    putS "[SCSI] Q="
    putd qSize
    nl ()

// CDB bytes live at vscsiReqBuf+19 (32 bytes).
let vscsiCdb = 19

// Write the 51-byte virtio-scsi request header and zero the CDB.
// lun: target 0, LUN 0. The caller fills the CDB (vscsiCdbWr).
let vscsiSetupReqHdr () =
    let r = vscsiReqBuf
    // LUN: {0x01, 0x00, 0x40, 0x00, 0, 0, 0, 0}
    kWr8 r 0 0x01
    kWr8 r 1 0x00
    kWr8 r 2 0x40
    kWr8 r 3 0x00
    kWr32 r 4 0     // lun[4..7] = 0
    kWr64 r 8 0L    // tag = 0
    kWr8 r 16 0     // task_attr = SIMPLE
    kWr8 r 17 0     // prio
    kWr8 r 18 0     // crn
    kZero (kAdd r vscsiCdb) 32

let vscsiCdbWr (i: int) (v: int) = kWr8 vscsiReqBuf (vscsiCdb + i) v

// Poll queue qi for the completion; 1 = done.
let vscsiWait (qi: int) =
    let mutable done_ = 0
    let mutable timeout = 1000000
    while done_ = 0 && timeout > 0 do
        let ud = vqPollUsed qi
        if ud >= 0 then done_ <- 1
        else
            timeout <- timeout - 1
            cpuPause ()
    done_

// 1 when the device answered response=OK, status=GOOD.
let vscsiRespOk () =
    let resp = kRd8 vscsiRespBuf 11    // response code
    let status = kRd8 vscsiRespBuf 10  // SCSI status
    if resp = 0 && status = 0 then 1 else 0

// Submit the command in vscsiReqBuf. dataLen > 0 adds a data descriptor:
// toDev = 0 data-in (device writes), 1 data-out (device reads). Virtio needs
// every readable descriptor before the writable ones:
//   data-in:  req(R) -> resp(W) -> data(W)
//   data-out: req(R) -> data(R) -> resp(W)
// Returns 1 on success (response=OK, status=GOOD), 0 on failure.
let vscsiSubmitK (data: KPtr) (dataLen: int) (toDev: int) =
    kZero vscsiRespBuf 108
    let qi = vscsiQI
    let req = dmaOfKva vscsiReqBuf
    let resp = dmaOfKva vscsiRespBuf
    if dataLen > 0 then
        let d0 = vqAllocDescQ qi
        let d1 = vqAllocDescQ qi
        let d2 = vqAllocDescQ qi
        if d0 < 0 || d1 < 0 || d2 < 0 then 0
        else
            vqSetDescChainD qi d0 req 51 0 d1                       // readable, NEXT
            if toDev = 1 then
                vqSetDescChainD qi d1 (dmaOfKva data) dataLen 0 d2  // readable, NEXT
                vqSetDescD qi d2 resp 108 2                         // writable
            else
                vqSetDescChainD qi d1 resp 108 2 d2                 // writable, NEXT
                vqSetDescD qi d2 (dmaOfKva data) dataLen 2          // writable
            vqPushAvail qi d0
            portOut16 (vscsiBar0 + 0x10) 2  // notify queue 2
            let done_ = vscsiWait qi
            vqFreeDescQ qi d2
            vqFreeDescQ qi d1
            vqFreeDescQ qi d0
            if done_ = 1 then vscsiRespOk () else 0
    else
        // 2-descriptor chain: req(read) → resp(write)
        let d0 = vqAllocDescQ qi
        let d1 = vqAllocDescQ qi
        if d0 < 0 || d1 < 0 then 0
        else
            vqSetDescChainD qi d0 req 51 0 d1   // readable, NEXT
            vqSetDescD qi d1 resp 108 2         // writable
            vqPushAvail qi d0
            portOut16 (vscsiBar0 + 0x10) 2
            let done_ = vscsiWait qi
            vqFreeDescQ qi d1
            vqFreeDescQ qi d0
            if done_ = 1 then vscsiRespOk () else 0

// TEST UNIT READY (opcode 0x00, 6-byte CDB)
let scsiTestUnitReady () =
    vscsiSetupReqHdr ()
    vscsiCdbWr 0 0x00  // opcode
    vscsiSubmitK kptrNull 0 0

// READ CAPACITY(10) (opcode 0x25, 10-byte CDB, 8-byte data-in)
// Sets scsiCapBlocks / scsiCapBlockSz.
let mutable scsiCapBlocks = 0
let mutable scsiCapBlockSz = 0

// Big-endian 32-bit field at k+off (raw bits; callers use small values).
let scsiBe32 (k: KPtr) (off: int) =
    (kRd8 k off <<< 24) ||| (kRd8 k (off + 1) <<< 16) ||| (kRd8 k (off + 2) <<< 8) ||| kRd8 k (off + 3)

let scsiReadCapacityK (dataBuf: KPtr) =
    vscsiSetupReqHdr ()
    vscsiCdbWr 0 0x25  // opcode
    let rc = vscsiSubmitK dataBuf 8 0
    if rc = 1 then
        // last LBA (4 bytes) + block size (4 bytes)
        scsiCapBlocks <- scsiBe32 dataBuf 0 + 1
        scsiCapBlockSz <- scsiBe32 dataBuf 4
        1
    else 0

// READ(10) / WRITE(10) CDB: opcode, 32-bit LBA and 16-bit count, big-endian.
let scsiRw10 (op: int) (lba: int64) (count: int) =
    vscsiSetupReqHdr ()
    vscsiCdbWr 0 op
    vscsiCdbWr 2 (int ((lba >>> 24) &&& 0xFFL))
    vscsiCdbWr 3 (int ((lba >>> 16) &&& 0xFFL))
    vscsiCdbWr 4 (int ((lba >>> 8) &&& 0xFFL))
    vscsiCdbWr 5 (int (lba &&& 0xFFL))
    vscsiCdbWr 7 ((count >>> 8) &&& 0xFF)
    vscsiCdbWr 8 (count &&& 0xFF)

// READ(10) (opcode 0x28): `count` blocks from `lba` into dataBuf.
let scsiReadMultiK (lba: int64) (dataBuf: KPtr) (blockSize: int) (count: int) =
    scsiRw10 0x28 lba count
    vscsiSubmitK dataBuf (blockSize * count) 0

let scsiReadK (lba: int64) (dataBuf: KPtr) (blockSize: int) =
    scsiReadMultiK lba dataBuf blockSize 1

// WRITE(10) (opcode 0x2A): one block.
let scsiWriteK (lba: int64) (dataBuf: KPtr) (blockSize: int) =
    scsiRw10 0x2A lba 1
    vscsiSubmitK dataBuf blockSize 1

// Unported callers (blk.fs): int LBA and int buffer address.
let scsiReadCapacity (dataBuf: int) = scsiReadCapacityK (kptrOf (int64 dataBuf))
let scsiRead (lba: int) (dataBuf: int) (blockSize: int) =
    scsiReadK (int64 lba) (kptrOf (int64 dataBuf)) blockSize
let scsiReadMulti (lba: int) (dataBuf: int) (blockSize: int) (count: int) =
    scsiReadMultiK (int64 lba) (kptrOf (int64 dataBuf)) blockSize count
let scsiWrite (lba: int) (dataBuf: int) (blockSize: int) =
    scsiWriteK (int64 lba) (kptrOf (int64 dataBuf)) blockSize
