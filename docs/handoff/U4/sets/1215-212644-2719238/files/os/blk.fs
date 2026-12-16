[<AutoOpen>]
module Blk

// ============================================================================
// SCSI (virtio-scsi) and USB mass-storage block driver processes.
//
// Both serve the generic bdev request protocol (os/bdev.fs): each driver
// proc owns its device, registers it with bdevRegister (BDEV_SCSI /
// BDEV_USB), and serves REQ msgs from its request ring: the data travels in
// an out-of-heap buf (DMA target, never copied by the driver), the driver
// takes a reference while the I/O runs, and completes by writing STATUS and
// pushing the request back to the client's reply ring. Clients (fat32Proc,
// jfsProc) use partition handles: bdevOpen / bdevIo / bdevRead512 ...
//
// Boot handshake: the driver adds a whole-disk partition and sends its index
// + 1 on partRing (0 = no device). The FS proc opens a handle on it.
// ============================================================================

// Status for a failed command when the transport gives no sense data:
// positive = device status (sense key << 16); key 4 = HARDWARE ERROR.
let blkEio = 0x040000

// One request, block by block (both transports do one block per command)
let blkDoIo (m: int) (op: int) (lba: int) (cnt: int) (bs: int) (rd: int -> int -> int) (wr: int -> int -> int) =
    let a = bdevAccept m (cnt * bs)
    if a <> 0 then a
    else
        let dma = bdevReqAddr m
        let mutable st = 0
        let mutable i = 0
        while i < cnt && st = 0 do
            let ok = if op = BDEV_READ then rd (lba + i) (dma + i * bs) else wr (lba + i) (dma + i * bs)
            if ok <> 1 then st <- blkEio
            i <- i + 1
        st

let blkStatus (m: int) (nblocks: int) (bs: int) (rd: int -> int -> int) (wr: int -> int -> int) =
    let p = msgPayload m
    let op = ptrRead64 (p + REQ_OP)
    let lba = ptrRead64 (p + REQ_LBA)
    let cnt = ptrRead64 (p + REQ_CNT)
    // FLUSH: every write above completes synchronously at the device
    if op = BDEV_FLUSH then 0
    elif op <> BDEV_READ && op <> BDEV_WRITE then BDEV_EINVAL
    elif lba < 0 || cnt < 0 || lba + cnt > nblocks then BDEV_EBOUNDS
    else blkDoIo m op lba cnt bs rd wr

// Request loop (never returns)
let blkServe (reqRing: int) (nblocks: int) (bs: int) (rd: int -> int -> int) (wr: int -> int -> int) =
    while 1 = 1 do
        let m = sync (Recv reqRing) 0
        bdevComplete m (blkStatus m nblocks bs rd wr)

// Register the device + a whole-disk partition; tell the FS proc. 1 = ok.
let blkRegister (tag: string) (kind: int) (reqRing: int) (partRing: int) (bs: int) (nblocks: int) =
    let maxBlk = (2 * 1024 * 1024) / bs
    let d = bdevRegister kind reqRing 0 bs nblocks maxBlk 0 0
    let pi = if d >= 0 then partAdd d 0 nblocks PART_OTHER 1 99 else -1
    putS tag
    putS " bdev="
    putd d
    putS " part="
    putd pi
    nl ()
    let _ = ringTryWriteWake partRing (pi + 1)
    if pi >= 0 then 1 else 0

let scsiCapProbe () =
    let capBuf = pageAlloc ()
    if capBuf = 0 then 0
    else
        memzero capBuf 4096
        scsiReadCapacity capBuf

let usbCapProbe (capBuf: int) =
    if capBuf = 0 then -1
    else
        memzero capBuf 4096
        usbMscReadCapacity capBuf

// SCSI block device driver process
let scsiBlkProc (reqRing: int) (partRing: int) =
    // Init: TUR twice (first clears unit attention), read capacity
    let tur1 = scsiTestUnitReady ()
    let tur2 = scsiTestUnitReady ()
    putS "[SCSI-BLK] TUR="
    putd tur1
    putc 47  // '/'
    putd tur2
    nl ()
    let capOk = scsiCapProbe ()
    if capOk <> 1 then
        putS "[SCSI-BLK] Cap fail\n"
        let _ = ringTryWriteWake partRing 0
        ()
    else
        putS "[SCSI-BLK] "
        putd scsiCapBlocks
        putS " blocks x "
        putd scsiCapBlockSz
        putS "B\n"
        let bs = scsiCapBlockSz
        if blkRegister "[SCSI-BLK]" BDEV_SCSI reqRing partRing bs scsiCapBlocks = 1 then
            blkServe reqRing scsiCapBlocks bs (fun lba a -> scsiRead lba a bs) (fun lba a -> scsiWrite lba a bs)

let usbBlkRd (bs: int) (lba: int) (a: int) = if usbMscRead10 lba a bs = 0 then 1 else 0
let usbBlkWr (bs: int) (lba: int) (a: int) = if usbMscWrite10 lba a bs = 0 then 1 else 0

// USB MSC block device driver process
let usbBlkProc (reqRing: int) (partRing: int) =
    let _ = usbMscTestUnitReady ()
    let _ = usbMscTestUnitReady ()
    let capBuf = pageAlloc ()
    let capSt = usbCapProbe capBuf
    if capSt <> 0 then
        putS "[USB-BLK] Cap fail\n"
        let _ = ringTryWriteWake partRing 0
        ()
    else
        let lastLba = (ptrRead8 capBuf <<< 24) ||| (ptrRead8 (capBuf + 1) <<< 16) ||| (ptrRead8 (capBuf + 2) <<< 8) ||| ptrRead8 (capBuf + 3)
        let blkSz = (ptrRead8 (capBuf + 4) <<< 24) ||| (ptrRead8 (capBuf + 5) <<< 16) ||| (ptrRead8 (capBuf + 6) <<< 8) ||| ptrRead8 (capBuf + 7)
        putS "[USB-BLK] "
        putd (lastLba + 1)
        putS " blocks x "
        putd blkSz
        putS "B\n"
        if blkRegister "[USB-BLK]" BDEV_USB reqRing partRing blkSz (lastLba + 1) = 1 then
            blkServe reqRing (lastLba + 1) blkSz (fun lba a -> usbBlkRd blkSz lba a) (fun lba a -> usbBlkWr blkSz lba a)
