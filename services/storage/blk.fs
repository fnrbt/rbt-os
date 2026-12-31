[<AutoOpen>]
module Blk

// ============================================================================
// SCSI (virtio-scsi) and USB mass-storage block driver processes.
//
// Both serve the generic bdev request protocol (services/storage/bdev.fs): each driver
// proc owns its device, registers it with bdevRegister64 (BDEV_SCSI /
// BDEV_USB), and serves REQ msgs from its request ring: the data travels in
// an out-of-heap buf (virtio-scsi stages DMA in private memory), the driver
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

// One request, block by block (both transports do one block per command).
let blkDoIo (m: int) (op: int) (lba: int64<blk>) (cnt: int64<blk>) (bs: int<bytes/blk>)
            (rd: int64<blk> -> KPtr -> int) (wr: int64<blk> -> KPtr -> int) =
    let len = blkToBytes cnt bs
    if len > 2147483647L<bytes> then BDEV_EINVAL
    else
        let a = bdevAccept m (int (bytesI32 len))
        if a <> 0 then a
        elif cnt = 0L<blk> then 0
        else
            let data = bdevReqAddrK m
            let mutable st = 0
            let mutable i = 0L
            while i < int64 cnt && st = 0 do
                let block = (int64 lba + i) * 1L<blk>
                let dst = kAdd data (bytesI32 (blkToBytes (i * 1L<blk>) bs))
                let ok = if op = BDEV_READ then rd block dst else wr block dst
                if ok <> 1 then st <- blkEio
                i <- i + 1L
            st

let blkStatus (m: int) (nblocks: int64<blk>) (bs: int<bytes/blk>)
              (rd: int64<blk> -> KPtr -> int) (wr: int64<blk> -> KPtr -> int) (flush: unit -> int) =
    let p = msgPayloadK m
    let op = kRd64 p (REQ_OP * 1<bytes>)
    let lba = bdevReqLba64 m
    let cnt = kRd64 p (REQ_CNT * 1<bytes>)
    // Command completion does not imply that a volatile write cache is clean.
    if op = int64 BDEV_FLUSH then
        if flush () = 1 then 0 else blkEio
    elif op <> int64 BDEV_READ && op <> int64 BDEV_WRITE then BDEV_EINVAL
    elif lba < 0L || cnt < 0L || lba > int64 nblocks || cnt > int64 nblocks - lba then BDEV_EBOUNDS
    else blkDoIo m (int op) (lba * 1L<blk>) (cnt * 1L<blk>) bs rd wr

// Request loop (never returns)
let blkServe (reqRing: int) (nblocks: int64<blk>) (bs: int<bytes/blk>)
             (rd: int64<blk> -> KPtr -> int) (wr: int64<blk> -> KPtr -> int) (flush: unit -> int) =
    while 1 = 1 do
        let m = sync (Recv reqRing) 0
        bdevComplete m (blkStatus m nblocks bs rd wr flush)

// Register the device + a whole-disk partition; tell the FS proc. 1 = ok.
let blkRegister (tag: string) (kind: int) (reqRing: int) (partRing: int) (bs: int<bytes/blk>) (nblocks: int64<blk>) =
    ringSetReader reqRing
    let maxBlk = (2 * 1024 * 1024) / int bs
    let d = bdevRegister64 kind reqRing 0 (int bs) (int64 nblocks) maxBlk 0 0
    let pi = if d >= 0 then partAdd64 d 0L (int64 nblocks) PART_OTHER 1 99 else -1
    putS tag
    putS " bdev="
    putd d
    putS " part="
    putd pi
    nl ()
    let _ = ringTryWriteWake partRing (pi + 1)
    if pi >= 0 then 1 else 0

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
    if scsiReadCapacity () <> 1 then
        putS "[SCSI-BLK] Cap fail\n"
        let _ = ringTryWriteWake partRing 0
        ()
    else
        let nblocks = scsiCapBlocks
        let bs = scsiCapBlockSz
        putS "[SCSI-BLK] "
        putdU (int64 nblocks)
        putS " blocks x "
        putd (int bs)
        putS "B\n"
        if blkRegister "[SCSI-BLK]" BDEV_SCSI reqRing partRing bs nblocks = 1 then
            let len = bytesI32 (blkToBytes 1L<blk> bs)
            blkServe reqRing nblocks bs (fun lba a -> scsiRead lba a len) (fun lba a -> scsiWrite lba a len) scsiSyncCache

// Registration is keyed by the media generation supplied on this connection.
// Controller RESET/S3 does not recreate the protected transport or the disk
// identity when the same device is revalidated.
let private usbBlkRegister req (msc: UsbMscPort) generation =
    let cap = bufAlloc 8
    let cc = if cap = 0 then USB_ENOSPC else usbMscReadCapacity msc generation cap
    let data = if cc = 0 then bufAtK (bufH cap) 0 8 else kptrNull
    let lastLba = if cc = 0 then u32ToI64 (be32 data 0<bytes>) else -1L
    let bs = if cc = 0 then be32 data 4<bytes> else 0
    if cap <> 0 then bufRelease cap
    if lastLba < 0L || lastLba = 4294967295L || bs < 512 || bs > 65536 || bs % 512 <> 0 then
        putS "[USB-BLK] Cap fail\n"
        struct (-1, 0L<blk>, 0<bytes/blk>)
    else
        let nblocks = (lastLba + 1L) * 1L<blk>
        let d = bdevRegister64 BDEV_USB req generation bs (int64 nblocks) (int usbMscMaxTransfer / bs) 0 0
        let pi = if d >= 0 then partAdd64 d 0L (int64 nblocks) PART_OTHER 1 99 else -1
        putS "[USB-BLK] "
        putdU (int64 nblocks)
        putS " blocks x "
        putd bs
        putS "B\n[USB-BLK] bdev="
        putd d
        putS " part="
        putd pi
        nl ()
        struct (pi, nblocks, bs * 1<bytes/blk>)

let private usbBlkStatus (msc: UsbMscPort) generation nblocks bs m =
    let p = msgPayloadK m
    let unit = kRd64 p (REQ_UNIT * 1<bytes>)
    let op = int (kRd64 p (REQ_OP * 1<bytes>))
    let lba = bdevReqLba64 m * 1L<blk>
    let count = kRd64 p (REQ_CNT * 1<bytes>) * 1L<blk>
    // Routes captured by open partitions are immutable, even after the
    // replacement has registered a new route on the same request ring.
    if unit <> int64 generation then blkEio
    elif op = BDEV_FLUSH then
        if usbMscSyncCache msc generation = 0 then 0 else blkEio
    elif op <> BDEV_READ && op <> BDEV_WRITE then BDEV_EINVAL
    elif lba < 0L<blk> || count < 0L<blk> || lba > nblocks || count > nblocks - lba then BDEV_EBOUNDS
    elif count = 0L<blk> then 0
    else
        let len = blkToBytes count bs
        let orig = kRd64 p (REQ_BOFF * 1<bytes>)
        let handle = int (kRd64 p (REQ_BUF * 1<bytes>))
        if orig < 0L || len > 2147483647L<bytes> || orig > 2147483647L - int64 len ||
           handle = 0 || int64 handle <> kRd64 p REQ_HELD || bufTakeGrant handle <> 1 then BDEV_EINVAL
        else
            kWr64 p REQ_HELD 0L
            let mutable status = bdevAccept m (int len)
            let maxBlocks = int64 (usbMscMaxTransfer / bs) * 1L<blk>
            let mutable index = 0L<blk>
            let mutable off = int orig * 1<bytes>
            while index < count && status = 0 do
                let batch = min maxBlocks (count - index)
                let size = bytesI32 (blkToBytes batch bs)
                let rc =
                    if op = BDEV_READ then usbMscRead10 msc generation (lba + index) handle off size
                    else usbMscWrite10 msc generation (lba + index) handle off size
                if rc <> 0 then status <- blkEio
                index <- index + batch
                off <- off + size
            bufRelease handle
            status

// Optional boot-time subscriber. A bit identifies one immutable bdev route,
// not a port: a replug receives a different bit and a different media token.
// Publish removal even if the adapter is about to enter its error-only loop.
let mutable private usbMediaWatch = kptrNull

let usbBlkWatchMedia (watch: KPtr) =
    usbMediaWatch <- watch
    cpuMfence ()

let usbMediaPresent (d: int) =
    let watch = usbMediaWatch
    d >= 0 && d < bdevMax && not (kIsNull watch) && kRd64 watch rtWatchBytes &&& (1L <<< d) <> 0L

let private usbBlkPublishMedia oldPart newPart =
    let watch = usbMediaWatch
    if not (kIsNull watch) then
        let mask pi = if pi < 0 then 0L else 1L <<< partDev pi
        let oldBit = mask oldPart
        let newBit = mask newPart
        let bits = rtWatchBytes
        spinLockK watch
        kWr64 watch bits ((kRd64 watch bits &&& ~~~oldBit) ||| newBit)
        kWr64 watch 8<bytes> (kRd64 watch 8<bytes> + 1L)
        spinUnlockK watch
        rtWatchWake watch

let private usbBlkServe req boot (observer: SendEndpoint) (msc: UsbMscPort) initial =
    ringSetReader req
    let requests = Wrap (Recv req, fun h -> ~~~h)
    let endpoints = Choose (endpointRecvEvent msc.Changes, requests)
    let mutable bootPending = boot <> 0
    let mutable currentPart = -1
    let mutable media = None
    let mutable value = if initial > 0 then initial else sync endpoints 0
    while true do
        if value >= 0 || value = ENDPOINT_CLOSED then
            let struct (part, count, size) =
                if value > 0 then usbBlkRegister req msc value
                else struct (-1, 0L<blk>, 0<bytes/blk>)
            media <- if part >= 0 then Some (struct (value, count, size)) else None
            usbBlkPublishMedia currentPart part
            currentPart <- part
            if bootPending then
                ringTryWriteWake boot (part + 1) |> ignore
                bootPending <- false
            if observer <> 0L<sendendpoint> then endpointTrySend observer (part + 1) |> ignore
        elif value < ENDPOINT_CLOSED then
            let m = ~~~value
            let status =
                match media with
                | Some (struct (generation, count, size)) -> usbBlkStatus msc generation count size m
                | None -> blkEio
            bdevComplete m status
        if value = ENDPOINT_CLOSED then
            while true do bdevComplete (sync (Recv req) 0) blkEio
        value <- sync endpoints 0

let usbBlkProc (req: int, boot: int, msc: UsbMscPort) =
    usbBlkServe req boot 0L<sendendpoint> msc 0

let usbBlkProcInitial (req: int, boot: int, msc: UsbMscPort, initial: int) =
    usbBlkServe req boot 0L<sendendpoint> msc initial

// A composer that already consumed the initial media notice may hand over
// the transport and receive partition changes on its own protected endpoint.
let usbBlkObserve (req, observer, msc, initial) =
    usbBlkServe req 0 observer msc initial
