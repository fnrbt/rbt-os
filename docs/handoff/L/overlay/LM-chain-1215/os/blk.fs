[<AutoOpen>]
module Blk

// ============================================================================
// Block device + FAT32 driver processes
// ============================================================================

// IPC helper: send LBA to block driver, wait for response msg address
let blkRead (cmdRing: int) (respRing: int) (lba: int) : int =
    let _ = ringTryWriteWake cmdRing lba
    sync (Recv respRing) 0

// IPC helper: write a 512-byte sector via block driver
// Uses a dedicated shared control page (wrBuf) instead of msg allocation.
// wrBuf layout: [LBA:i32 @0][srcAddr:i64 @8] (write, signal 1)
//               [LBA:i32 @16][dstAddr:i64 @24] (read-into, signal 2)
// (Addresses are 64-bit: the old i32 slots broke above 4 GiB.)
let blkWrite (wrCmdRing: int) (wrRespRing: int) (wrBuf: int) (lba: int) (srcAddr: int) : int =
    ptrWrite32 wrBuf lba
    ptrWrite64 (wrBuf + 8) srcAddr
    let _ = ringTryWriteWake wrCmdRing 1
    sync (Recv wrRespRing) 0

// Zero-copy read: the driver DMAs sector `lba` straight to dstAddr (e.g. a
// 512-byte-aligned slot of a buf). Returns 1 on success.
let mutable blkDirectReads = 0
let blkReadInto (wrCmdRing: int) (wrRespRing: int) (wrBuf: int) (lba: int) (dstAddr: int) : int =
    ptrWrite32 (wrBuf + 16) lba
    ptrWrite64 (wrBuf + 24) dstAddr
    let _ = ringTryWriteWake wrCmdRing 2
    blkDirectReads <- blkDirectReads + 1
    sync (Recv wrRespRing) 0

// SCSI block device driver process
let scsiBlkProc (cmdRing: int) (respRing: int) (wrCmdRing: int) (wrRespRing: int) =
    // Init: TUR twice (first clears unit attention), read capacity
    let tur1 = scsiTestUnitReady ()
    let tur2 = scsiTestUnitReady ()
    putS "[SCSI-BLK] TUR="
    putd tur1
    putc 47  // '/'
    putd tur2
    nl ()

    let capBuf = pageAlloc ()
    if capBuf <> 0 then
        memzero capBuf 4096
        let capOk = scsiReadCapacity capBuf
        if capOk = 1 then
            putS "[SCSI-BLK] "
            putd scsiCapBlocks
            putS " blocks x "
            putd scsiCapBlockSz
            putS "B\n"

            // Allocate write command buffer and send address as ready signal
            let wrBuf = pageAlloc ()
            let _ = ringTryWriteWake wrRespRing wrBuf
            ()

            // Helper: read write command from shared buffer
            let doWrite (kind: int) =
                let ok =
                    if kind = 2 then scsiRead (ptrRead32 (wrBuf + 16)) (ptrRead64 (wrBuf + 24)) scsiCapBlockSz
                    else scsiWrite (ptrRead32 wrBuf) (ptrRead64 (wrBuf + 8)) scsiCapBlockSz
                let _ = ringTryWriteWake wrRespRing (if ok = 1 then 1 else 0)
                ()

            // Event loop: serve read + write requests
            let mutable running = 1
            while running = 1 do
                let rv = ringTryRead cmdRing
                if rv >= 0 then
                    let msg = msgAlloc 512
                    if msg <> 0 then
                        let payload = msgPayload msg
                        let ok = scsiRead rv payload scsiCapBlockSz
                        if ok = 1 then
                            let _ = ringTryWriteWake respRing msg
                            ()
                        else
                            msgRelease msg
                            let _ = ringTryWriteWake respRing 0
                            ()
                    else
                        let _ = ringTryWriteWake respRing 0
                        ()
                else
                    let wv = ringTryRead wrCmdRing
                    if wv >= 0 then
                        doWrite wv
                    else
                        // Block on BOTH rings — encode write signals as negative
                        let v = sync (Choose(Wrap(Recv cmdRing, fun x -> x), Wrap(Recv wrCmdRing, fun x -> 0 - x - 1))) 0
                        if v >= 0 then
                            let msg = msgAlloc 512
                            if msg <> 0 then
                                let payload = msgPayload msg
                                let ok = scsiRead v payload scsiCapBlockSz
                                if ok = 1 then
                                    let _ = ringTryWriteWake respRing msg
                                    ()
                                else
                                    msgRelease msg
                                    let _ = ringTryWriteWake respRing 0
                                    ()
                            else
                                let _ = ringTryWriteWake respRing 0
                                ()
                        else
                            doWrite (0 - v - 1)
        else
            putS "[SCSI-BLK] Cap fail\n"

// USB mass storage, legacy blk protocol (fat32/jfs): a client of the xHCI
// driver process (xhci.fs), which owns the controller. Requests go to the
// disk's in-kernel request ring in the bdev format; data moves through one
// bounce buf (bufs, never the GC heap) because this protocol passes raw
// addresses. Block-layer clients (bdev.fs) DMA straight into their bufs.
let usbBlkIo (reply: int) (op: int) (lba: int) (buf: int) =
    let slot = usbMscDefault
    if slot = 0 then USB_ENODEV
    else
        let m = msgAlloc 72
        if m = 0 then USB_EIO
        else
            let p = msgPayload m
            ptrWrite64 p op
            ptrWrite64 (p + 8) (slot <<< 8)
            ptrWrite64 (p + 16) lba
            ptrWrite64 (p + 24) 1
            ptrWrite64 (p + 32) buf
            ptrWrite64 (p + 40) reply
            ptrWrite64 (p + 48) USB_EIO
            ptrWrite64 (p + 56) 0
            usbMscPost slot m
            let r = sync (Recv reply) 0
            let st = ptrRead64 (msgPayload r + 48)
            msgRelease r
            st

// cmdRing read: reply with a msg holding the sector (0 = error)
let usbBlkRead (reply: int) (bounce: int) (respRing: int) (lba: int) (blkSz: int) =
    let msg = msgAlloc blkSz
    if msg = 0 then
        let _ = ringTryWriteWake respRing 0
        ()
    elif usbBlkIo reply 1 lba bounce = 0 then
        memcpy (msgPayload msg) (bufAddr bounce) blkSz
        let _ = ringTryWriteWake respRing msg
        ()
    else
        msgRelease msg
        let _ = ringTryWriteWake respRing 0
        ()

// wrCmdRing: kind 1 = write ([wrBuf] lba i32, [wrBuf+8] source address),
// kind 2 = read into ([wrBuf+16] lba i32, [wrBuf+24] destination address).
// Replies 1 = ok, 0 = error.
let usbBlkWrCmd (reply: int) (bounce: int) (wrBuf: int) (wrRespRing: int) (kind: int) (blkSz: int) =
    let mutable ok = 0
    if kind = 2 then
        if usbBlkIo reply 1 (ptrRead32 (wrBuf + 16)) bounce = 0 then
            memcpy (ptrRead64 (wrBuf + 24)) (bufAddr bounce) blkSz
            ok <- 1
    else
        memcpy (bufAddr bounce) (ptrRead64 (wrBuf + 8)) blkSz
        if usbBlkIo reply 2 (ptrRead32 wrBuf) bounce = 0 then ok <- 1
    let _ = ringTryWriteWake wrRespRing ok
    ()

let usbBlkProc (cmdRing: int) (respRing: int) (wrCmdRing: int) (wrRespRing: int) =
    let reply = ringCreate 16
    let mutable waited = 0
    while (usbMscDefault = 0 || usbMscReady.[usbMscDefault] = 0) && waited < 20000 do
        yield_ ()
        waited <- waited + 1
    if usbMscDefault = 0 then putS "[USB-BLK] no disk\n"
    else
        let blkSz = usbMscBs.[usbMscDefault]
        putS "[USB-BLK] "
        putd usbMscBlocks.[usbMscDefault]
        putS " blocks x "
        putd blkSz
        putS "B (via driver process)\n"
        let bounce = bufAlloc blkSz
        let wrBuf = pageAlloc ()
        let _ = ringTryWriteWake wrRespRing wrBuf
        let mutable running = 1
        while running = 1 do
            // write-ring commands are encoded negative
            let v = sync (Choose(Wrap(Recv cmdRing, fun x -> x), Wrap(Recv wrCmdRing, fun x -> 0 - x - 1))) 0
            if v >= 0 then usbBlkRead reply bounce respRing v blkSz
            else usbBlkWrCmd reply bounce wrBuf wrRespRing (0 - v - 1) blkSz
