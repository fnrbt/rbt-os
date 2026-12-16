[<AutoOpen>]
module HvBlkDev

// ============================================================================
// virtio-blk backend over a real disk (track H, on track V's bdev layer).
// The guest disk is a GPT partition named "FSCVM-<name>" (kind PART_VM,
// writable); fw_cfg opt/fsc/hv/disk names it. The backend proc opens its own
// bdev handle (the reply ring belongs to the opener), stages guest data in a
// DMA buf (guest RAM is never handed to the driver) and serves one request
// at a time. Guest sectors are 512 bytes; on a 4K-LBA disk the device
// advertises VIRTIO_BLK_F_BLK_SIZE so Linux only issues aligned I/O, and
// anything unaligned fails with IOERR. FLUSH is a real device flush.
//
// int32 port: guest addresses and sector numbers are int64; the bdev API
// (track V) is called with its own int types at the boundary.
// ============================================================================

let HVBD_STAGE = 131072        // staging buf (one NVMe max transfer)

// Partition index of the PART_VM partition whose GPT name equals the bytes
// at nm (n bytes), or -1. Waits (bounded) for the storage scan to finish.
let hvDiskFind (nm: KPtr) (n: int) (waitMs: int) : int =
    let perMs = int64 (if tscPerUs > 0 then tscPerUs else 3000) * 1000L
    let deadline = hvTsc () + perMs * int64 waitMs
    while partScanDone = 0 && hvTsc () < deadline do yield_ ()
    let mutable r = -1
    let mutable i = 0
    while i < partCount && r < 0 && partNames <> 0 do
        let p = kAdd (kptrOf (int64 partNames)) (i * 64)
        let mutable ok = if n > 0 && n < 64 && kRd8 p n = 0 && partKind i = PART_VM then 1 else 0
        let mutable j = 0
        while j < n && ok = 1 do
            if kRd8 p j <> kRd8 nm j then ok <- 0
            j <- j + 1
        if ok = 1 then r <- i
        i <- i + 1
    r

// Capacity in 512-byte sectors and block size of partition pi
let hvDiskSectors (pi: int) : int64 = int64 (partLen pi) * int64 (bdevBlockSize (partDev pi) / 512)
let hvDiskBs (pi: int) : int = int (bdevBlockSize (partDev pi))

let hvBdSectors (h: int) : int64 = int64 (hSectors h)
let hvBdStage (stage: int) : KPtr = kptrOf (int64 (bdevBufAddr stage))

// One data descriptor: guest [gpa, gpa+len) <-> disk at 512-byte sector sec.
// Returns 0 ok, 1 I/O error.
let hvBdData (bq: KPtr) (h: int) (stage: int) (typ: int) (sec: int64) (gpa: int64) (len: int) : int =
    let bs = int (hBs h)
    let spb = int (hSpb h)
    if (sec % int64 spb) <> 0L || (len % bs) <> 0 then 1
    elif hvNull (bqHost bq gpa len) then 1
    else
        let mutable st = 0
        let mutable done_ = 0
        while done_ < len && st = 0 do
            let take = if len - done_ > HVBD_STAGE then HVBD_STAGE else len - done_
            let blk = sec / int64 spb + int64 (done_ / bs)
            let g = bqHost bq (gpa + int64 done_) take
            if typ = 1 then
                hvCopy (hvBdStage stage) g take
                st <- bdevIo h BDEV_WRITE (int blk) (take / bs) stage 0
            else
                st <- bdevIo h BDEV_READ (int blk) (take / bs) stage 0
                if st = 0 then hvCopy g (hvBdStage stage) take
            done_ <- done_ + take
        if st = 0 then 0 else 1

// One request chain; returns the used length: bytes written into the guest
// plus the status byte (0 = bad header)
let hvBdReq (bq: KPtr) (h: int) (stage: int) (head: int) : int =
    let hh = bqHost bq (bqDescAddr bq head) 16
    if hvNull hh || bqDescLen bq head < 16 || bqDescFlags bq head &&& 1 = 0 then 0
    else
        let typ = kRd32 hh 0
        let mutable sec = kRd64 hh 8
        let mutable status = 0
        let mutable total = 0
        let mutable d = bqDescNext bq head
        let mutable guard = 0
        let mutable statusAddr = kptrNull
        let mutable statusDone = 0
        while statusDone = 0 && guard < 256 do
            let len = bqDescLen bq d
            let fl = bqDescFlags bq d
            let ga = bqDescAddr bq d
            if fl &&& 1 = 0 then
                let sh = bqHost bq ga 1
                statusDone <- 1
                if not (hvNull sh) && len >= 1 then statusAddr <- sh
            elif status <> 0 then ()
            elif typ = 0 || typ = 1 then
                // direction must match: reads into device-writable buffers only
                let wr = if fl &&& 2 <> 0 then 1 else 0
                if (typ = 0 && wr = 0) || (typ = 1 && wr = 1) then status <- 1
                elif len < 0 || sec < 0L || sec + int64 (len / 512) > hvBdSectors h then status <- 1
                else
                    status <- hvBdData bq h stage typ sec ga len
                    sec <- sec + int64 (len / 512)
                    if typ = 0 then total <- total + len
            elif typ = 8 then
                let idp = kptrOf (int64 (objAddr "fsc-hvbd"))
                let mutable i = 0
                while i < len && i < 20 do
                    let p = bqHost bq (ga + int64 i) 1
                    if not (hvNull p) then kWr8 p 0 (if i < 8 then kRd8 idp (16 + i) else 0)
                    i <- i + 1
                total <- total + len
            else status <- 2
            if fl &&& 1 <> 0 then d <- bqDescNext bq d
            guard <- guard + 1
        if typ = 4 && status = 0 then
            if bdevFlush h <> 0 then status <- 1
        if not (hvNull statusAddr) then kWr8 statusAddr 0 status
        total + 1

// Close what bdevOpen made (it has no close of its own)
let hvBdClose (h: int) =
    if h <> 0 then
        let hk = kptrOf (int64 h)
        let rb = kRd64 hk 32
        if rb <> 0L then pageFree (int rb)
        let b = kRd64 hk 40
        if b <> 0L then bdevBufFree (int b)
        pageFree h

let hvBlkDevServe (bq: KPtr) (ring: int) (vmmRing: int) (slot: int) (h: int) (stage: int) =
    let mutable running = 1
    while running = 1 do
        let x = sync (Recv ring) 0
        if x >= 0x100000 then
            if msgReadI64 x 0 = 0 then bqSetup bq x
            msgRelease x
        elif x &&& 0xF000 = VIO_CODE_RESET then hvZero bq 1024
        elif x &&& 0xF000 = VIO_CODE_EXIT then running <- 0
        elif x &&& 0xF000 = VIO_CODE_NOTIFY then
            let mutable n = 0
            let mutable again = 1
            while again = 1 do
                bqNoNotify bq 1
                let mutable head = bqPop bq
                while head >= 0 do
                    let len = hvBdReq bq h stage head
                    bqPush bq head (if len > 0 then len else 0)   // data + status byte
                    n <- n + 1
                    head <- bqPop bq
                bqNoNotify bq 0
                again <- bqHasWork bq
            if n > 0 then
                let _ = ringTryWriteWake vmmRing (VIO_CODE_IRQ ||| slot)
                ()

let hvBlkDevProc (ring: int) (vmmRing: int) (slot: int) (pi: int) =
    let page = pageAllocK ()
    let h = bdevOpen pi
    let stage = bdevBufAlloc HVBD_STAGE
    if not (hvNull page) && h <> 0 && stage <> 0 then
        hvZero page 4096
        putS "[HV] virtio-blk: disk partition "
        putd pi
        putS " sectors="
        putd (hSectors h)
        putS " bs="
        putd (hBs h)
        nl ()
        hvBlkDevServe page ring vmmRing slot h stage
        // the device keeps its write cache coherent for the next boot
        let _ = bdevFlush h
        ()
    else
        putS "[HV] virtio-blk: cannot open the disk partition\n"
        // serve nothing; just wait for EXIT
        let mutable w = 1
        while w = 1 do
            let x = sync (Recv ring) 0
            if x >= 0x100000 then msgRelease x
            elif x &&& 0xF000 = VIO_CODE_EXIT then w <- 0
    if stage <> 0 then bdevBufFree stage
    hvBdClose h
    if not (hvNull page) then hvPageFree page
    while ringTryWriteWake vmmRing (VIO_CODE_GONE ||| slot) = 0 do yield_ ()
