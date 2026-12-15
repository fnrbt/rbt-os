[<AutoOpen>]
module Scsi

// ============================================================================
// Virtio-SCSI driver
// ============================================================================

let mutable vscsiBar0 = 0
let mutable vscsiBus = 0
let mutable vscsiDev = 0
let mutable vscsiFunc = 0
let mutable vscsiFound = 0
let mutable vscsiQI = 3       // virtqueue index for request queue (in vqCtx)

let virtioScsiFind () =
    let mutable dev = 0
    while dev < 32 do
        let mutable func = 0
        while func < 8 do
            if vscsiFound = 0 then
                let id = pciRead32 0 dev func 0x00
                let vid = id &&& 0xFFFF
                let did = (id >>> 16) &&& 0xFFFF
                if vid = 0x1AF4 && did = 0x1004 then
                    vscsiBar0 <- pciRead32 0 dev func 0x10 &&& ~~~3
                    vscsiBus <- 0
                    vscsiDev <- dev
                    vscsiFunc <- func
                    vscsiFound <- 1
            func <- func + 1
        dev <- dev + 1

// Request/response buffers (allocated once from pageAlloc)
let mutable vscsiReqBuf = 0   // 51-byte request header
let mutable vscsiRespBuf = 0  // 108-byte response header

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
    let buf = pageAlloc ()
    if buf <> 0 then
        memzero buf 4096
        vscsiReqBuf <- buf           // 0..50: request header (51 bytes)
        vscsiRespBuf <- buf + 256    // 256..363: response header (108 bytes)

    putS "[SCSI] Q="
    putd qSize
    nl ()

// Write the 51-byte virtio-scsi request header with a CDB
// lun: target 0, LUN 0. cdb is written by caller at vscsiReqBuf+19.
let vscsiSetupReqHdr () =
    let r = vscsiReqBuf
    // LUN: {0x01, 0x00, 0x40, 0x00, 0, 0, 0, 0}
    ptrWrite8 r 0x01
    ptrWrite8 (r + 1) 0x00
    ptrWrite8 (r + 2) 0x40
    ptrWrite8 (r + 3) 0x00
    ptrWrite32 (r + 4) 0    // lun[4..7] = 0
    ptrWrite64 (r + 8) 0    // tag = 0
    ptrWrite8 (r + 16) 0    // task_attr = SIMPLE
    ptrWrite8 (r + 17) 0    // prio
    ptrWrite8 (r + 18) 0    // crn
    // cdb[0..31] at r+19 — zeroed, caller fills in

// Submit a SCSI command with optional data-in buffer.
// Returns: 1 on success (response=OK, status=GOOD), 0 on failure.
let vscsiSubmit (dataAddr: int) (dataLen: int) =
    // Zero response buffer
    let mutable zi = 0
    while zi < 108 do
        ptrWrite8 (vscsiRespBuf + zi) 0
        zi <- zi + 1

    let qi = vscsiQI
    let bar0 = vscsiBar0
    if dataLen > 0 then
        // 3-descriptor chain: req(read) → resp(write) → data(write)
        let d0 = vqAllocDescQ qi
        let d1 = vqAllocDescQ qi
        let d2 = vqAllocDescQ qi
        if d0 < 0 || d1 < 0 || d2 < 0 then 0
        else
            vqSetDescChain qi d0 vscsiReqBuf 51 0 d1     // readable, NEXT
            vqSetDescChain qi d1 vscsiRespBuf 108 2 d2   // writable, NEXT
            vqSetDesc qi d2 dataAddr dataLen 2            // writable, no NEXT

            vqPushAvail qi d0
            portOut16 (bar0 + 0x10) 2  // notify queue 2

            // Poll for completion
            let mutable done_ = 0
            let mutable timeout = 1000000
            while done_ = 0 && timeout > 0 do
                let ud = vqPollUsed qi
                if ud >= 0 then done_ <- 1
                else
                    timeout <- timeout - 1
                    cpuPause ()
            vqFreeDescQ qi d2
            vqFreeDescQ qi d1
            vqFreeDescQ qi d0
            if done_ = 1 then
                let resp = ptrRead8 (vscsiRespBuf + 11)    // response code
                let status = ptrRead8 (vscsiRespBuf + 10)  // SCSI status
                if resp = 0 && status = 0 then 1 else 0
            else 0
    else
        // 2-descriptor chain: req(read) → resp(write)
        let d0 = vqAllocDescQ qi
        let d1 = vqAllocDescQ qi
        if d0 < 0 || d1 < 0 then 0
        else
            vqSetDescChain qi d0 vscsiReqBuf 51 0 d1   // readable, NEXT
            vqSetDesc qi d1 vscsiRespBuf 108 2          // writable

            vqPushAvail qi d0
            portOut16 (bar0 + 0x10) 2

            let mutable done_ = 0
            let mutable timeout = 1000000
            while done_ = 0 && timeout > 0 do
                let ud = vqPollUsed qi
                if ud >= 0 then done_ <- 1
                else
                    timeout <- timeout - 1
                    cpuPause ()
            vqFreeDescQ qi d1
            vqFreeDescQ qi d0
            if done_ = 1 then
                let resp = ptrRead8 (vscsiRespBuf + 11)
                let status = ptrRead8 (vscsiRespBuf + 10)
                if resp = 0 && status = 0 then 1 else 0
            else 0

// Submit a SCSI command with data-out buffer (host → device).
// Descriptor order: req(readable,NEXT) → data(readable,NEXT) → resp(writable)
// Virtio requires all readable descriptors before writable ones.
let vscsiSubmitOut (dataAddr: int) (dataLen: int) =
    let mutable zi = 0
    while zi < 108 do
        ptrWrite8 (vscsiRespBuf + zi) 0
        zi <- zi + 1

    let qi = vscsiQI
    let bar0 = vscsiBar0
    if dataLen > 0 then
        // 3-descriptor chain: req(readable,NEXT→d1)  d1: data(readable,NEXT→d2)  d2: resp(writable)
        let d0 = vqAllocDescQ qi
        let d1 = vqAllocDescQ qi
        let d2 = vqAllocDescQ qi
        if d0 < 0 || d1 < 0 || d2 < 0 then 0
        else
            vqSetDescChain qi d0 vscsiReqBuf 51 0 d1     // readable, NEXT
            vqSetDescChain qi d1 dataAddr dataLen 0 d2    // readable, NEXT
            vqSetDesc qi d2 vscsiRespBuf 108 2            // writable, no NEXT

            vqPushAvail qi d0
            portOut16 (bar0 + 0x10) 2  // notify queue 2

            let mutable done_ = 0
            let mutable timeout = 1000000
            while done_ = 0 && timeout > 0 do
                let ud = vqPollUsed qi
                if ud >= 0 then done_ <- 1
                else
                    timeout <- timeout - 1
                    cpuPause ()
            vqFreeDescQ qi d2
            vqFreeDescQ qi d1
            vqFreeDescQ qi d0
            if done_ = 1 then
                let resp = ptrRead8 (vscsiRespBuf + 11)
                let status = ptrRead8 (vscsiRespBuf + 10)
                if resp = 0 && status = 0 then 1 else 0
            else 0
    else
        // No data — same as vscsiSubmit no-data path
        let d0 = vqAllocDescQ qi
        let d1 = vqAllocDescQ qi
        if d0 < 0 || d1 < 0 then 0
        else
            vqSetDescChain qi d0 vscsiReqBuf 51 0 d1
            vqSetDesc qi d1 vscsiRespBuf 108 2

            vqPushAvail qi d0
            portOut16 (bar0 + 0x10) 2

            let mutable done_ = 0
            let mutable timeout = 1000000
            while done_ = 0 && timeout > 0 do
                let ud = vqPollUsed qi
                if ud >= 0 then done_ <- 1
                else
                    timeout <- timeout - 1
                    cpuPause ()
            vqFreeDescQ qi d1
            vqFreeDescQ qi d0
            if done_ = 1 then
                let resp = ptrRead8 (vscsiRespBuf + 11)
                let status = ptrRead8 (vscsiRespBuf + 10)
                if resp = 0 && status = 0 then 1 else 0
            else 0

// TEST UNIT READY (opcode 0x00, 6-byte CDB)
let scsiTestUnitReady () =
    vscsiSetupReqHdr ()
    let cdb = vscsiReqBuf + 19
    // Zero 32 bytes of CDB
    let mutable i = 0
    while i < 32 do
        ptrWrite8 (cdb + i) 0
        i <- i + 1
    ptrWrite8 cdb 0x00  // opcode
    vscsiSubmit 0 0

// READ CAPACITY(10) (opcode 0x25, 10-byte CDB, 8-byte data-in)
// Returns block count in *countOut, block size in *bsOut (via direct ptr writes)
let mutable scsiCapBlocks = 0
let mutable scsiCapBlockSz = 0

let scsiReadCapacity (dataBuf: int) =
    vscsiSetupReqHdr ()
    let cdb = vscsiReqBuf + 19
    let mutable i = 0
    while i < 32 do
        ptrWrite8 (cdb + i) 0
        i <- i + 1
    ptrWrite8 cdb 0x25  // opcode
    let rc = vscsiSubmit dataBuf 8
    if rc = 1 then
        // Parse big-endian response: last LBA (4 bytes) + block size (4 bytes)
        let lastLba = (ptrRead8 dataBuf <<< 24) ||| (ptrRead8 (dataBuf + 1) <<< 16) ||| (ptrRead8 (dataBuf + 2) <<< 8) ||| ptrRead8 (dataBuf + 3)
        let bs = (ptrRead8 (dataBuf + 4) <<< 24) ||| (ptrRead8 (dataBuf + 5) <<< 16) ||| (ptrRead8 (dataBuf + 6) <<< 8) ||| ptrRead8 (dataBuf + 7)
        scsiCapBlocks <- lastLba + 1
        scsiCapBlockSz <- bs
        1
    else 0

// READ(10) (opcode 0x28) — read one sector
let scsiRead (lba: int) (dataBuf: int) (blockSize: int) =
    vscsiSetupReqHdr ()
    let cdb = vscsiReqBuf + 19
    let mutable i = 0
    while i < 32 do
        ptrWrite8 (cdb + i) 0
        i <- i + 1
    ptrWrite8 cdb 0x28                          // opcode
    ptrWrite8 (cdb + 2) ((lba >>> 24) &&& 0xFF) // LBA big-endian
    ptrWrite8 (cdb + 3) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (cdb + 4) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 5) (lba &&& 0xFF)
    ptrWrite8 (cdb + 7) 0                       // transfer length high = 0
    ptrWrite8 (cdb + 8) 1                       // transfer length low = 1 block
    vscsiSubmit dataBuf blockSize

// READ(10) multiple sectors — read `count` blocks starting at `lba`
let scsiReadMulti (lba: int) (dataBuf: int) (blockSize: int) (count: int) =
    vscsiSetupReqHdr ()
    let cdb = vscsiReqBuf + 19
    let mutable i = 0
    while i < 32 do
        ptrWrite8 (cdb + i) 0
        i <- i + 1
    ptrWrite8 cdb 0x28
    ptrWrite8 (cdb + 2) ((lba >>> 24) &&& 0xFF)
    ptrWrite8 (cdb + 3) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (cdb + 4) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 5) (lba &&& 0xFF)
    ptrWrite8 (cdb + 7) ((count >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 8) (count &&& 0xFF)
    vscsiSubmit dataBuf (blockSize * count)

// WRITE(10) (opcode 0x2A) — write one sector
let scsiWrite (lba: int) (dataBuf: int) (blockSize: int) =
    vscsiSetupReqHdr ()
    let cdb = vscsiReqBuf + 19
    let mutable i = 0
    while i < 32 do
        ptrWrite8 (cdb + i) 0
        i <- i + 1
    ptrWrite8 cdb 0x2A                          // opcode
    ptrWrite8 (cdb + 2) ((lba >>> 24) &&& 0xFF) // LBA big-endian
    ptrWrite8 (cdb + 3) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (cdb + 4) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 5) (lba &&& 0xFF)
    ptrWrite8 (cdb + 7) 0                       // transfer length high = 0
    ptrWrite8 (cdb + 8) 1                       // transfer length low = 1 block
    vscsiSubmitOut dataBuf blockSize
