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

// USB MSC block device driver process
let usbBlkProc (cmdRing: int) (respRing: int) (wrCmdRing: int) (wrRespRing: int) =
    let _ = usbMscTestUnitReady ()
    let _ = usbMscTestUnitReady ()
    let capBuf = pageAlloc ()
    if capBuf <> 0 then
        memzero capBuf 4096
        let capSt = usbMscReadCapacity capBuf
        if capSt = 0 then
            let lastLba = (ptrRead8 capBuf <<< 24) ||| (ptrRead8 (capBuf + 1) <<< 16) ||| (ptrRead8 (capBuf + 2) <<< 8) ||| ptrRead8 (capBuf + 3)
            let blkSz = (ptrRead8 (capBuf + 4) <<< 24) ||| (ptrRead8 (capBuf + 5) <<< 16) ||| (ptrRead8 (capBuf + 6) <<< 8) ||| ptrRead8 (capBuf + 7)
            putS "[USB-BLK] "
            putd (lastLba + 1)
            putS " blocks x "
            putd blkSz
            putS "B\n"

            // Allocate write command buffer and send address as ready signal
            let wrBuf = pageAlloc ()
            let _ = ringTryWriteWake wrRespRing wrBuf
            ()

            // Helper: read write command from shared buffer
            let doWrite (kind: int) =
                let rc =
                    if kind = 2 then usbMscRead10 (ptrRead32 (wrBuf + 16)) (ptrRead64 (wrBuf + 24)) blkSz
                    else usbMscWrite10 (ptrRead32 wrBuf) (ptrRead64 (wrBuf + 8)) blkSz
                let _ = ringTryWriteWake wrRespRing (if rc = 0 then 1 else 0)
                ()

            // Enter event loop
            let mutable running = 1
            while running = 1 do
                let rv = ringTryRead cmdRing
                if rv >= 0 then
                    let msg = msgAlloc 512
                    if msg <> 0 then
                        let payload = msgPayload msg
                        let rc = usbMscRead10 rv payload blkSz
                        if rc = 0 then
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
                            // Read command: v = LBA
                            let msg = msgAlloc 512
                            if msg <> 0 then
                                let payload = msgPayload msg
                                let rc = usbMscRead10 v payload blkSz
                                if rc = 0 then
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
            putS "[USB-BLK] Cap fail\n"
