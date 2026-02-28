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
// Write command msg payload: [LBA:i32 @0][data:512B @4]
let blkWrite (wrCmdRing: int) (wrRespRing: int) (lba: int) (srcAddr: int) : int =
    // Pass LBA + source address (16 bytes) instead of copying 512B sector data
    putS "[BW"
    putd lba
    putc 93
    let cmd = msgAlloc 16
    if cmd = 0 then 0
    else
        let cp = msgPayload cmd
        ptrWrite32 cp lba
        ptrWrite32 (cp + 4) srcAddr
        let wok = ringTryWriteWake wrCmdRing cmd
        let r = sync (Recv wrRespRing) 0
        r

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
                        let cp = msgPayload wv
                        let lba = ptrRead32 cp
                        let sa = ptrRead32 (cp + 4)
                        msgRelease wv
                        let ok = scsiWrite lba sa scsiCapBlockSz
                        let _ = ringTryWriteWake wrRespRing (if ok = 1 then 1 else 0)
                        ()
                    else
                        // Block on BOTH rings — encode write addresses as negative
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
                            // Write command: decode address
                            let waddr = 0 - v - 1
                            let cp = msgPayload waddr
                            let lba = ptrRead32 cp
                            let sa = ptrRead32 (cp + 4)
                            msgRelease waddr
                            let ok = scsiWrite lba sa scsiCapBlockSz
                            let _ = ringTryWriteWake wrRespRing (if ok = 1 then 1 else 0)
                            ()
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
                        let cp = msgPayload wv
                        let lba = ptrRead32 cp
                        let sa = ptrRead32 (cp + 4)
                        msgRelease wv
                        let rc = usbMscWrite10 lba sa blkSz
                        let _ = ringTryWriteWake wrRespRing (if rc = 0 then 1 else 0)
                        ()
                    else
                        // Block on BOTH rings — encode write addresses as negative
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
                            // Write command: decode address
                            let waddr = 0 - v - 1
                            let cp = msgPayload waddr
                            let lba = ptrRead32 cp
                            let sa = ptrRead32 (cp + 4)
                            msgRelease waddr
                            let rc = usbMscWrite10 lba sa blkSz
                            let _ = ringTryWriteWake wrRespRing (if rc = 0 then 1 else 0)
                            ()
        else
            putS "[USB-BLK] Cap fail\n"

