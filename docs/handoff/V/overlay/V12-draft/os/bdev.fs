[<AutoOpen>]
module Bdev

// ============================================================================
// Generic block-device layer (track V): NVMe / AHCI drivers register here.
//
// Model: each controller runs a driver *process* (small heap) that owns the
// hardware queues. Clients talk to it through a request ring carrying
// ref-counted msg buffers (os/ipc.fs). DMA targets are out-of-heap buffers
// from bdevBufAlloc (one function, so the allocator can be swapped).
//
// Request msg payload (72 bytes, i64 fields):
//   +0 op (BDEV_READ/WRITE/FLUSH)   +8 unit (NVMe nsid / AHCI port)
//   +16 lba (device blocks)         +24 count (device blocks)
//   +32 data buffer handle (bdevBufAlloc msg; 0 for flush)
//   +40 reply ring                  +48 status (0 = ok)
//   +56 byte offset into the buffer +64 driver scratch
// The driver takes a reference on the buffer when it accepts the request
// (bdevAccept) and drops it in bdevComplete, so the DMA target outlives the
// I/O even if the client dies or frees its handle meanwhile. The driver
// derives the DMA address itself (bdevReqAddr). Then it writes status and
// pushes the same request msg to the reply ring.
//
// Clients use partition *handles* (bdevOpen): bounds-checked, partition-
// relative, 512-byte-sector emulation for FAT32/JFS on 4K-LBA disks, and a
// write gate: only partitions we created for testing are writable.
// ============================================================================

let BDEV_READ = 1
let BDEV_WRITE = 2
let BDEV_FLUSH = 3

let REQ_OP = 0
let REQ_UNIT = 8
let REQ_LBA = 16
let REQ_CNT = 24
let REQ_BUF = 32
let REQ_REPLY = 40
let REQ_STATUS = 48
let REQ_BOFF = 56
let REQ_AUX = 64
let REQ_SIZE = 72

// Error codes (negative); positive = device status
let BDEV_EBOUNDS = -3
let BDEV_EROFS = -4
let BDEV_ENOMEM = -5
let BDEV_ETIMEDOUT = -6
let BDEV_EINVAL = -7

// int32 port (track V, RC.md 9.1/9.3): the registry, partition, name, CRC and
// IRQ tables are raw pages (KPtr); request msgs are read through reqK (the msg
// handle stays an int until M's M6); LBAs and block counts are int64;
// partition handles are small ints (index + 1 into a handle table), not page
// addresses. The int-address helpers (bdevCopy, bdevBufAddr, bdevReqAddr,
// crc32/crc32Update, hBounce, bdevIrqFlag) stay for unported callers; new
// code uses the K/D twins.

// Request payload of msg m
let reqK (m: int) : KPtr = kptrOf (int64 (msgPayload m))
let reqGet (m: int) (off: int) : int64 = kRd64 (reqK m) off
let reqGetI (m: int) (off: int) : int = int (kRd64 (reqK m) off)
let reqSet (m: int) (off: int) (v: int64) = kWr64 (reqK m) off v

// --- DMA buffers: the single allocation point (swap for track M's bufs) ---
// DMA buffers are M's bufs (ipc.fs): ref-counted handles over physically
// contiguous, identity-mapped pages; 64-bit addresses. The one place that
// decides where DMA memory comes from.
let bdevBufAlloc (bytes: int) = bufAlloc bytes
let bdevBufAddr (buf: int) = bufAddr buf
let bdevBufK (buf: int) : KPtr = kptrOf (int64 (bufAddr buf))
let bdevBufFree (buf: int) = bufRelease buf

// Copy (unported callers: raw int addresses); new code uses kCopy
let bdevCopy (dst: int) (src: int) (len: int) = kCopy (kptrOf (int64 dst)) (kptrOf (int64 src)) len

// All-ones 32-bit word for raw 32-bit register/CRC values: 0xFFFFFFFF under
// fsc (64-bit int), -1 under int32 (same bits). (1 <<< 32) - 1 is 0 there.
let u32Mask = int 0xFFFFFFFFL

// putS of an if-expression string prints nothing under fsc (see report);
// choose with a statement instead.
let putSel (c: bool) (a: string) (b: string) =
    if c then putS a
    else putS b

// Deadline in TSC ticks `us` microseconds from now (3 GHz guess if uncalibrated)
let bdevTscPerUs () = if tscPerUs > 0 then tscPerUs else 3000
let bdevTsc () : int64 = int64 (cpuRdtsc ())
let bdevUsTicks (us: int) : int64 = int64 us * int64 (bdevTscPerUs ())
let bdevDeadline (us: int) : int64 = bdevTsc () + bdevUsTicks us
let bdevExpired (deadline: int64) = if bdevTsc () > deadline then 1 else 0

// sync with a timeout of timeoutTsc ticks: the event value, or NOT_READY
// once they pass. proc.fs's timed sync does this now (it used to go back to
// sleep at the deadline), so this is RC.3's syncUntil; bdev no longer touches
// the scheduler's internals (procState, schedLock, processSwitch).
let bdevSyncFor (evt: Event) (timeoutTsc: int64) : int =
    syncUntil evt (bdevTsc () + (if timeoutTsc < 1L then 1L else timeoutTsc))

// ----------------------------------------------------------------------------
// Device registry (one entry per namespace / SATA disk)
// ----------------------------------------------------------------------------
let bdevMax = 32
let bdevEntSize = 128
let mutable bdevTab : KPtr = kptrNull
let mutable bdevCount = 0
// entry: +0 kind(1 nvme, 2 ahci) +8 reqRing +16 lock addr +24 unit
//        +32 blockSize +40 numBlocks +48 maxBlocksPerIo +56 ctrl index
//        +64 flags (bit0 volatile write cache) +72 lock word (lock addr points here)
let BDEV_NVME = 1
let BDEV_AHCI = 2
let BDEV_VIRTIO = 3      // virtio-blk (reserved; still on its own path)
let BDEV_SCSI = 4        // virtio-scsi disk, os/blk.fs scsiBlkProc
let BDEV_USB = 5         // USB mass storage (BOT), os/blk.fs usbBlkProc

let bdevEnt (d: int) : KPtr = kAdd bdevTab (d * bdevEntSize)

// One zeroed page (kernel raw memory); kptrNull when out of memory.
let bdevPageK () : KPtr =
    let p = kptrOf (int64 (pageAllocContiguous 1))
    if p <> kptrNull then kZero p 4096
    p

let bdevTabInit () =
    if bdevTab = kptrNull then bdevTab <- bdevPageK ()

let bdevRegisterLocked (kind: int) (reqRing: int) (unit: int) (bs: int) (nblocks: int64) (maxBlk: int) (ctrl: int) (flags: int) =
    bdevTabInit ()
    if bdevTab = kptrNull || bdevCount >= bdevMax then -1
    else
        let d = bdevCount
        let e = bdevEnt d
        kWr64 e 0 (int64 kind)
        kWr64 e 8 (int64 reqRing)
        kWrPtr e 16 (kAdd e 72)
        kWr64 e 24 (int64 unit)
        kWr64 e 32 (int64 bs)
        kWr64 e 40 nblocks
        kWr64 e 48 (int64 maxBlk)
        kWr64 e 56 (int64 ctrl)
        kWr64 e 64 (int64 flags)
        kWr64 e 72 0L
        bdevCount <- d + 1
        d

// Registration can come from driver procs on any CPU (SCSI / USB register
// after their own probe): serialised by the spawn lock, which is set up by
// the first spawn, long before any driver proc runs. Rare and short.
let bdevRegister (kind: int) (reqRing: int) (unit: int) (bs: int) (nblocks: int64) (maxBlk: int) (ctrl: int) (flags: int) =
    spinLock procSpawnLock
    let d = bdevRegisterLocked kind reqRing unit bs nblocks maxBlk ctrl flags
    spinUnlock procSpawnLock
    d

let bdevEntI (d: int) (off: int) = int (kRd64 (bdevEnt d) off)
let bdevBlockSize (d: int) = bdevEntI d 32
let bdevNumBlocks (d: int) : int64 = kRd64 (bdevEnt d) 40
let bdevMaxBlk (d: int) = bdevEntI d 48
let bdevKind (d: int) = bdevEntI d 0
let bdevUnit (d: int) = bdevEntI d 24
let bdevCtrl (d: int) = bdevEntI d 56

// Post a request msg to the device's driver process. Multi-producer:
// the SPSC ring is guarded by the device's lock. Returns 1 when queued.
let bdevPost (d: int) (m: int) =
    let e = bdevEnt d
    let lk = kRaw (kRdPtr e 16)
    let ring = bdevEntI d 8
    let mutable ok = 0
    while ok = 0 do
        spinLock lk
        ok <- ringTryWriteWake ring m
        spinUnlock lk
        if ok = 0 then yield_ ()
    1

// Synchronous request on absolute device LBAs. reply = caller's own ring.
let bdevRequest (d: int) (rop: int) (lba: int64) (cnt: int) (buf: int) (boff: int) (reply: int) =
    let m = msgAlloc REQ_SIZE
    if m = 0 then BDEV_ENOMEM
    elif int64 m >= 0x100000000L then
        // IPC rings carry 32-bit values: a request msg above 4 GiB cannot be posted
        msgRelease m
        BDEV_ENOMEM
    else
        reqSet m REQ_OP (int64 rop)
        reqSet m REQ_UNIT (int64 (bdevUnit d))
        reqSet m REQ_LBA lba
        reqSet m REQ_CNT (int64 cnt)
        reqSet m REQ_BUF (int64 buf)
        reqSet m REQ_BOFF (int64 boff)
        reqSet m REQ_REPLY (int64 reply)
        reqSet m REQ_STATUS (int64 BDEV_ETIMEDOUT)
        let _ = bdevPost d m
        let mutable r = sync (Recv reply) 0
        while r <> m do
            putS "[BDEV] stray reply "
            putx r
            putS " expected "
            putx m
            nl ()
            r <- sync (Recv reply) 0
        let st = reqGetI r REQ_STATUS
        msgRelease r
        st

// Driver side: accept a request. Validates the buffer range for
// bytes and takes a reference on the buffer. 0 = ok, else error (the
// request must then be completed with that error, no ref taken).
let bdevAccept (m: int) (bytes: int) =
    let buf = reqGetI m REQ_BUF
    let off = reqGetI m REQ_BOFF
    if bytes = 0 then
        reqSet m REQ_BUF 0L
        0
    elif bufValid buf = 0 || off < 0 || off + bytes > bufCap buf then
        reqSet m REQ_BUF 0L
        BDEV_EINVAL
    else
        bufRetain buf
        0

// Kernel address / DMA address of an accepted request's data
let bdevReqK (m: int) : KPtr = kAdd (bdevBufK (reqGetI m REQ_BUF)) (reqGetI m REQ_BOFF)
let bdevReqDma (m: int) : DmaAddr = dmaOfKva (bdevReqK m)
// Unported callers: raw int address
let bdevReqAddr (m: int) = int (int64 (bdevReqK m))

// Driver side: finish a request (drop buffer ref, status, reply)
let bdevComplete (m: int) (status: int) =
    let buf = reqGetI m REQ_BUF
    if buf <> 0 then
        reqSet m REQ_BUF 0L
        bufRelease buf
    reqSet m REQ_STATUS (int64 status)
    // The client may have exited with the request in flight: its reply ring
    // can be freed or reused, so only reply to a live owner, else free it.
    let reply = reqGetI m REQ_REPLY
    if ringOwnerAlive reply = 1 then
        let _ = ringTryWriteWake reply m
        ()
    else msgRelease m

// ----------------------------------------------------------------------------
// Partition table: GPT, MBR, raw
// ----------------------------------------------------------------------------
let partMax = 64
let partEntSize = 64
let mutable partTab : KPtr = kptrNull
let mutable partCount = 0
// entry: +0 dev +8 startBlk +16 numBlks +24 kind +32 writable +40 index on disk
let PART_ESP = 1
let PART_DATA = 2
let PART_TEST_FAT = 3
let PART_TEST_JFS = 4
let PART_TEST_RAW = 5
let PART_RAW_FAT = 6       // whole disk FAT32, no partition table
let PART_MBR_FAT = 7
let PART_OTHER = 8
let PART_VM = 9            // GPT name "FSCVM-<name>": a VM disk we created (writable)

// GPT partition names, ASCII, 64 bytes per partition (set at scan time)
let mutable partNames : KPtr = kptrNull
// Set by the storage manager once every device's partitions are registered
let mutable partScanDone = 0

let partEnt (i: int) : KPtr = kAdd partTab (i * partEntSize)
let partDev (i: int) = int (kRd64 (partEnt i) 0)
let partStart (i: int) : int64 = kRd64 (partEnt i) 8
let partLen (i: int) : int64 = kRd64 (partEnt i) 16
let partKind (i: int) = int (kRd64 (partEnt i) 24)
let partWritable (i: int) = int (kRd64 (partEnt i) 32)
let partIdx (i: int) = int (kRd64 (partEnt i) 40)

let partAddLocked (dev: int) (start: int64) (len: int64) (kind: int) (wr: int) (idx: int) =
    if partTab = kptrNull then partTab <- bdevPageK ()
    if partTab = kptrNull || partCount >= partMax then -1
    else
        let e = partEnt partCount
        kWr64 e 0 (int64 dev)
        kWr64 e 8 start
        kWr64 e 16 len
        kWr64 e 24 (int64 kind)
        kWr64 e 32 (int64 wr)
        kWr64 e 40 (int64 idx)
        partCount <- partCount + 1
        partCount - 1

// Same lock as bdevRegister: driver procs add whole-disk partitions too
let partAdd (dev: int) (start: int64) (len: int64) (kind: int) (wr: int) (idx: int) =
    spinLock procSpawnLock
    let pi = partAddLocked dev start len kind wr idx
    spinUnlock procSpawnLock
    pi

// Find the n-th (0-based) partition of a kind, -1 if none
let partFind (kind: int) (nth: int) =
    let mutable i = 0
    let mutable seen = 0
    let mutable r = -1
    while i < partCount && r < 0 do
        if partKind i = kind then
            if seen = nth then r <- i
            seen <- seen + 1
        i <- i + 1
    r

let partKindName (k: int) =
    if k = PART_ESP then "ESP"
    elif k = PART_DATA then "data"
    elif k = PART_TEST_FAT then "FSCTEST-FAT"
    elif k = PART_TEST_JFS then "FSCTEST-JFS"
    elif k = PART_TEST_RAW then "FSCTEST-RAW"
    elif k = PART_RAW_FAT then "raw-FAT32"
    elif k = PART_MBR_FAT then "MBR-FAT32"
    elif k = PART_VM then "FSCVM"
    else "other"

// CRC32 (IEEE, reflected), table-driven (table page built on first use).
// Values are raw 32-bit words: logical right shifts are masked so the same
// code is right with 64-bit (fsc) and 32-bit (int32) ints.
let mutable crcTab : KPtr = kptrNull
let crcTabInit () =
    let poly = (0xEDB8 <<< 16) ||| 0x8320
    let t = bdevPageK ()
    let mutable n = 0
    while n < 256 do
        let mutable c = n
        let mutable k = 0
        while k < 8 do
            let lsb = c &&& 1
            c <- (c >>> 1) &&& 0x7FFFFFFF
            if lsb = 1 then c <- c ^^^ poly
            k <- k + 1
        kWr32 t (n * 4) c
        n <- n + 1
    crcTab <- t

let crc32UpdateK (crc0: int) (a: KPtr) (len: int) =
    if crcTab = kptrNull then crcTabInit ()
    let t = crcTab
    let mutable crc = crc0
    let mutable i = 0
    while i < len do
        crc <- (kRd32 t (((crc ^^^ kRd8 a i) &&& 0xFF) * 4)) ^^^ ((crc >>> 8) &&& 0x00FFFFFF)
        i <- i + 1
    crc

let crc32K (a: KPtr) (len: int) =
    (crc32UpdateK u32Mask a len) ^^^ u32Mask

// Unported callers: raw int address
let crc32Update (crc0: int) (addr: int) (len: int) = crc32UpdateK crc0 (kptrOf (int64 addr)) len
let crc32 (addr: int) (len: int) = crc32K (kptrOf (int64 addr)) len

// Decimal print of an int64 (block counts, LBAs)
let bdevPutdL (v: int64) =
    if v >= 0L && v < 1000000000L then putd (int v)
    else
        let mutable x = if v < 0L then 0L - v else v
        if v < 0L then putc 45
        // at most 19 digits; collect them from the right in a small buffer
        let digits : int[] = Array.zeroCreate 20
        let mutable n = 0
        while x > 0L || n = 0 do
            digits.[n] <- int (x % 10L)
            x <- x / 10L
            n <- n + 1
        while n > 0 do
            n <- n - 1
            putc (48 + digits.[n])

// Compare an ASCII F# string with a UTF-16LE GPT name (prefix match + NUL/end)
// (string bytes via objAddr: RB5's strByteLen/strByteAt replace it under rbt)
let gptNameIs (name16: KPtr) (s: string) =
    let sp = kptrOf (int64 (objAddr s + 16))
    let n = int (kRd64 (kptrOf (int64 (objAddr s))) 8)
    let mutable ok = 1
    let mutable i = 0
    while i < n && ok = 1 do
        if kRd16 name16 (i * 2) <> kRd8 sp i then ok <- 0
        i <- i + 1
    if ok = 1 && n < 36 then
        if kRd16 name16 (n * 2) <> 0 then ok <- 0
    ok

// GPT name starts with prefix s and has at least one more character
let gptNamePrefix (name16: KPtr) (s: string) =
    let sp = kptrOf (int64 (objAddr s + 16))
    let n = int (kRd64 (kptrOf (int64 (objAddr s))) 8)
    let mutable ok = 1
    let mutable i = 0
    while i < n && ok = 1 do
        if kRd16 name16 (i * 2) <> kRd8 sp i then ok <- 0
        i <- i + 1
    if ok = 1 && n < 36 && kRd16 name16 (n * 2) = 0 then ok <- 0
    ok

// GUID compare against (d1, d2, d3, last8) in on-disk mixed-endian layout.
// Raw 32-bit words compared for equality only (same bits under both models).
let gptGuidIs (g: KPtr) (d1: int) (d23: int) (b8hi: int) (b8lo: int) =
    if kRd32 g 0 = d1 && kRd32 g 4 = d23 && kRd32 g 8 = b8hi && kRd32 g 12 = b8lo then 1 else 0

// ESP: C12A7328-F81F-11D2-BA4B-00A0C93EC93B
let gptIsEsp (g: KPtr) =
    gptGuidIs g ((0xC12A <<< 16) ||| 0x7328) ((0x11D2 <<< 16) ||| 0xF81F) ((0xA000 <<< 16) ||| 0x4BBA) ((0x3BC9 <<< 16) ||| 0x3EC9)
// Microsoft basic data: EBD0A0A2-B9E5-4433-87C0-68B6B72699C7
let gptIsBasicData (g: KPtr) =
    gptGuidIs g ((0xEBD0 <<< 16) ||| 0xA0A2) ((0x4433 <<< 16) ||| 0xB9E5) ((0xB668 <<< 16) ||| 0xC087) ((0xC799 <<< 16) ||| 0x26B7)
let gptIsUnused (g: KPtr) =
    if kRd64 g 0 = 0L && kRd64 g 8 = 0L then 1 else 0

// Classify one GPT entry: test partitions are recognised by name only
let gptClassify (ent: KPtr) =
    let name = kAdd ent 56
    if gptNameIs name "FSCTEST-FAT" = 1 then PART_TEST_FAT
    elif gptNameIs name "FSCTEST-JFS" = 1 then PART_TEST_JFS
    elif gptNameIs name "FSCTEST-RAW" = 1 then PART_TEST_RAW
    elif gptNamePrefix name "FSCVM-" = 1 then PART_VM
    elif gptIsEsp ent = 1 then PART_ESP
    elif gptIsBasicData ent = 1 then PART_DATA
    else PART_OTHER

let partIsTestKind (k: int) =
    if k = PART_TEST_FAT || k = PART_TEST_JFS || k = PART_TEST_RAW then 1 else 0

// Writes are allowed only to partitions we created: FSCTEST-* (tests) and
// FSCVM-* (VM disks, created host-side on an image)
let partWritableKind (k: int) =
    if partIsTestKind k = 1 || k = PART_VM then 1 else 0

// Record partition pi's GPT name (UTF-16LE, up to 36 chars) as ASCII
let partSetName (pi: int) (name16: KPtr) =
    if partNames = kptrNull then partNames <- bdevPageK ()
    if partNames <> kptrNull && pi >= 0 && pi < partMax then
        let dst = kAdd partNames (pi * 64)
        let mutable i = 0
        while i < 36 && kRd16 name16 (i * 2) <> 0 do
            let c = kRd16 name16 (i * 2)
            kWr8 dst i (if c < 128 then c else 63)
            i <- i + 1
        kWr8 dst i 0

// Partition index whose GPT name equals s, or -1. Callers should wait for
// partScanDone = 1 first.
let partFindName (s: string) =
    let sp = kptrOf (int64 (objAddr s + 16))
    let n = int (kRd64 (kptrOf (int64 (objAddr s))) 8)
    let mutable r = -1
    let mutable i = 0
    while i < partCount && r < 0 && partNames <> kptrNull do
        let nm = kAdd partNames (i * 64)
        let mutable ok = if n < 64 && kRd8 nm n = 0 then 1 else 0
        let mutable j = 0
        while j < n && ok = 1 do
            if kRd8 nm j <> kRd8 sp j then ok <- 0
            j <- j + 1
        if ok = 1 then r <- i
        i <- i + 1
    r

let putGptName (name16: KPtr) =
    let mutable i = 0
    while i < 36 && kRd16 name16 (i * 2) <> 0 do
        let c = kRd16 name16 (i * 2)
        putc (if c < 128 then c else 63)
        i <- i + 1

// name16 = kptrNull: no name
let partReport (pi: int) (name16: KPtr) =
    putS "[PART] dev"
    putd (partDev pi)
    putS " #"
    putd (partIdx pi)
    putS " "
    putS (partKindName (partKind pi))
    putS " start="
    bdevPutdL (partStart pi)
    putS " blocks="
    bdevPutdL (partLen pi)
    putSel (partWritable pi = 1) " rw" " ro"
    if name16 <> kptrNull then
        putS " name="
        putGptName name16
    nl ()

// ----------------------------------------------------------------------------
// Partition-scan I/O (runs in a client process with its own reply ring)
// ----------------------------------------------------------------------------

// Read one device block into a fresh DMA buffer. Returns buf msg or 0.
let bdevReadBlockBuf (d: int) (lba: int64) (reply: int) =
    let bs = bdevBlockSize d
    let b = bdevBufAlloc bs
    if b = 0 then 0
    else
        let st = bdevRequest d BDEV_READ lba 1 b 0 reply
        if st = 0 then b
        else
            putS "[BDEV] dev"
            putd d
            putS " read lba "
            bdevPutdL lba
            putS " failed st="
            putd st
            nl ()
            bdevBufFree b
            0

// Validate GPT header in buffer h: signature, size, CRC. Returns 1 if ok.
let gptHeaderOk (h: KPtr) =
    // "EFI PART" = 45 46 49 20 50 41 52 54
    let sigLo = (0x2049 <<< 16) ||| 0x4645
    let sigHi = (0x5452 <<< 16) ||| 0x4150
    if kRd32 h 0 <> sigLo || kRd32 h 4 <> sigHi then 0
    else
        let hsz = kRd32 h 12
        if hsz < 92 || hsz > 512 then 0
        else
            let want = kRd32 h 16
            kWr32 h 16 0
            let got = crc32K h hsz
            kWr32 h 16 want
            if got = want then 1 else 0

// Walk the GPT entry array; adds partitions. Returns count added.
let gptScanEntries (d: int) (entLba: int64) (nEnt: int) (entSz: int) (reply: int) =
    let bs = bdevBlockSize d
    let perBlk = bs / entSz
    let mutable added = 0
    let mutable i = 0
    let mutable buf = 0
    let mutable bufLba = -1L
    let mutable fail = 0
    while i < nEnt && fail = 0 do
        let lba = entLba + int64 (i / perBlk)
        if lba <> bufLba then
            if buf <> 0 then bdevBufFree buf
            buf <- bdevReadBlockBuf d lba reply
            bufLba <- lba
            if buf = 0 then fail <- 1
        if fail = 0 then
            let ent = kAdd (bdevBufK buf) ((i - (i / perBlk) * perBlk) * entSz)
            if gptIsUnused ent = 0 then
                let first = kRd64 ent 32
                let last = kRd64 ent 40
                let kind = gptClassify ent
                let wr = partWritableKind kind
                let pi = partAdd d first (last - first + 1L) kind wr i
                if pi >= 0 then
                    partSetName pi (kAdd ent 56)
                    partReport pi (kAdd ent 56)
                    added <- added + 1
        i <- i + 1
    if buf <> 0 then bdevBufFree buf
    added

// Verify the entry-array CRC (header field +88) before trusting entries
let gptEntriesCrcOk (d: int) (entLba: int64) (nEnt: int) (entSz: int) (want: int) (reply: int) =
    let bs = bdevBlockSize d
    let total = nEnt * entSz
    let blocks = (total + bs - 1) / bs
    let mutable crc = u32Mask
    let mutable b = 0
    let mutable fail = 0
    while b < blocks && fail = 0 do
        let buf = bdevReadBlockBuf d (entLba + int64 b) reply
        if buf = 0 then fail <- 1
        else
            let left = total - b * bs
            let n = if left < bs then left else bs
            crc <- crc32UpdateK crc (bdevBufK buf) n
            bdevBufFree buf
        b <- b + 1
    if fail = 1 then 0
    elif (crc ^^^ u32Mask) = want then 1
    else 0

// Try the GPT header at `lba` (primary 1, backup last). Returns partitions added or -1.
let gptTryHeader (d: int) (lba: int64) (reply: int) =
    let hb = bdevReadBlockBuf d lba reply
    if hb = 0 then -1
    else
        let h = bdevBufK hb
        if gptHeaderOk h = 0 then
            bdevBufFree hb
            -1
        else
            let entLba = kRd64 h 72
            let nEnt = kRd32 h 80
            let entSz = kRd32 h 84
            let entCrc = kRd32 h 88
            bdevBufFree hb
            if entSz < 128 || nEnt < 0 || nEnt > 1024 || (bdevBlockSize d) - ((bdevBlockSize d) / entSz) * entSz <> 0 then -1
            elif gptEntriesCrcOk d entLba nEnt entSz entCrc reply = 0 then
                putS "[GPT] entry array CRC mismatch\n"
                -1
            else gptScanEntries d entLba nEnt entSz reply

// FAT32 boot sector test: jump + "FAT32   " at 82
let fatBpbIsFat32K (b: KPtr) =
    let j = kRd8 b 0
    let sig1 = (0x3354 <<< 16) ||| 0x4146   // "FAT3"
    if (j = 0xEB || j = 0xE9) && kRd32 b 82 = sig1 && kRd8 b 86 = 0x32 then 1 else 0
// Unported callers (storage.fs): raw int address
let fatBpbIsFat32 (b: int) = fatBpbIsFat32K (kptrOf (int64 b))

// FAT32 volume label (BPB +71, 11 bytes) == "FSCTEST    " marks a test image
let fatLabelIsTest (b: KPtr) =
    let s = kptrOf (int64 (objAddr "FSCTEST    " + 16))
    let mutable ok = 1
    let mutable i = 0
    while i < 11 do
        if kRd8 b (71 + i) <> kRd8 s i then ok <- 0
        i <- i + 1
    ok

// MBR partitions with FAT32 types (0x0B/0x0C) or EFI (0xEF): read-only.
// Start and length are unsigned 32-bit sector numbers.
let mbrScan (d: int) (b0: KPtr) =
    let mutable added = 0
    let mutable i = 0
    while i < 4 do
        let e = kAdd b0 (446 + i * 16)
        let ty = kRd8 e 4
        let start = int64 (kRd32 e 8) &&& 0xFFFFFFFFL
        let len = int64 (kRd32 e 12) &&& 0xFFFFFFFFL
        if (ty = 0x0B || ty = 0x0C || ty = 0xEF) && len > 0L then
            let pi = partAdd d start len (if ty = 0xEF then PART_ESP else PART_MBR_FAT) 0 i
            if pi >= 0 then
                partReport pi kptrNull
                added <- added + 1
        i <- i + 1
    added

// Scan a device: GPT (primary, then backup), else raw FAT32, else MBR.
let bdevScanDisk (d: int) (reply: int) =
    let n = gptTryHeader d 1L reply
    if n >= 0 then n
    else
        let nb = gptTryHeader d (bdevNumBlocks d - 1L) reply
        if nb >= 0 then
            putS "[GPT] primary header bad, used backup\n"
            nb
        else
            let b0 = bdevReadBlockBuf d 0L reply
            if b0 = 0 then 0
            else
                let p = bdevBufK b0
                let r =
                    if fatBpbIsFat32K p = 1 then
                        let wr = fatLabelIsTest p
                        let pi = partAdd d 0L (bdevNumBlocks d) PART_RAW_FAT wr 0
                        if pi >= 0 then partReport pi kptrNull
                        1
                    elif kRd8 p 510 = 0x55 && kRd8 p 511 = 0xAA then mbrScan d p
                    else 0
                bdevBufFree b0
                r

// ----------------------------------------------------------------------------
// Handles: per-client view of a partition (own reply ring + bounce buffer)
// ----------------------------------------------------------------------------
// handle page: +0 dev +8 startBlk +16 numBlks +24 writable +32 reply ring
//              +40 bounce buf msg +48 blockSize +56 sectors(512) per block
//              +64 reads +72 writes +80 errors
let bdevOpen (pi: int) =
    let h = pageAlloc ()
    if h = 0 then 0
    else
        memzero h 4096
        let d = partDev pi
        let bs = bdevBlockSize d
        ptrWrite64 h d
        ptrWrite64 (h + 8) (partStart pi)
        ptrWrite64 (h + 16) (partLen pi)
        ptrWrite64 (h + 24) (partWritable pi)
        ptrWrite64 (h + 32) (ringCreate 16)
        ptrWrite64 (h + 40) (bdevBufAlloc bs)
        ptrWrite64 (h + 48) bs
        ptrWrite64 (h + 56) (bs / 512)
        if ptrRead64 (h + 32) = 0 || ptrRead64 (h + 40) = 0 then 0 else h

// Whole-device handle (raw, read-only) for scanning / boot-disk reads
let bdevOpenDev (d: int) (wr: int) =
    let pi = partAdd d 0 (bdevNumBlocks d) PART_OTHER wr 99
    if pi < 0 then 0 else bdevOpen pi

let hDev (h: int) = ptrRead64 h
let hBlocks (h: int) = ptrRead64 (h + 16)
let hBs (h: int) = ptrRead64 (h + 48)
let hSpb (h: int) = ptrRead64 (h + 56)
let hSectors (h: int) = ptrRead64 (h + 16) * ptrRead64 (h + 56)
let hBounceBuf (h: int) = ptrRead64 (h + 40)
let hBounce (h: int) = bdevBufAddr (ptrRead64 (h + 40))

// Block I/O on partition-relative blocks into buffer `buf` at byte offset
// `boff`; splits by the driver's max transfer. Returns 0 or error.
let bdevIo (h: int) (rop: int) (blk: int) (cnt: int) (buf: int) (boff: int) =
    let d = hDev h
    if blk < 0 || cnt < 0 || blk + cnt > hBlocks h then BDEV_EBOUNDS
    elif rop = BDEV_WRITE && ptrRead64 (h + 24) <> 1 then BDEV_EROFS
    else
        let maxB = bdevMaxBlk d
        let bs = hBs h
        let mutable done_ = 0
        let mutable st = 0
        while done_ < cnt && st = 0 do
            let left = cnt - done_
            let n = if left < maxB then left else maxB
            st <- bdevRequest d rop (ptrRead64 (h + 8) + blk + done_) n buf (boff + done_ * bs) (ptrRead64 (h + 32))
            done_ <- done_ + n
        if rop = BDEV_READ then ptrWrite64 (h + 64) (ptrRead64 (h + 64) + cnt)
        else ptrWrite64 (h + 72) (ptrRead64 (h + 72) + cnt)
        if st <> 0 then ptrWrite64 (h + 80) (ptrRead64 (h + 80) + 1)
        st

let bdevFlush (h: int) =
    if ptrRead64 (h + 24) <> 1 then BDEV_EROFS
    else bdevRequest (hDev h) BDEV_FLUSH 0 0 0 0 (ptrRead64 (h + 32))

// 512-byte sector emulation (FAT32/JFS view). dst/src: any address.
let bdevRead512 (h: int) (sec: int) (dst: int) =
    let spb = hSpb h
    let blk = sec / spb
    let off = (sec - blk * spb) * 512
    let st = bdevIo h BDEV_READ blk 1 (hBounceBuf h) 0
    if st = 0 then bdevCopy dst (hBounce h + off) 512
    st

let bdevWrite512 (h: int) (sec: int) (src: int) =
    let spb = hSpb h
    let blk = sec / spb
    let off = (sec - blk * spb) * 512
    let st = if spb = 1 then 0 else bdevIo h BDEV_READ blk 1 (hBounceBuf h) 0
    if st <> 0 then st
    else
        bdevCopy (hBounce h + off) src 512
        bdevIo h BDEV_WRITE blk 1 (hBounceBuf h) 0

// Multi-sector 512-unit I/O into a DMA buffer (fast path when aligned)
let bdevRead512N (h: int) (sec: int) (n: int) (buf: int) (boff: int) =
    let spb = hSpb h
    if spb = 1 then bdevIo h BDEV_READ sec n buf boff
    elif sec - (sec / spb) * spb = 0 && n - (n / spb) * spb = 0 then bdevIo h BDEV_READ (sec / spb) (n / spb) buf boff
    else
        let mutable st = 0
        let mutable i = 0
        while i < n && st = 0 do
            st <- bdevRead512 h (sec + i) (bdevBufAddr buf + boff + i * 512)
            i <- i + 1
        st

let bdevWrite512N (h: int) (sec: int) (n: int) (buf: int) (boff: int) =
    let spb = hSpb h
    if spb = 1 then bdevIo h BDEV_WRITE sec n buf boff
    elif sec - (sec / spb) * spb = 0 && n - (n / spb) * spb = 0 then bdevIo h BDEV_WRITE (sec / spb) (n / spb) buf boff
    else
        let mutable st = 0
        let mutable i = 0
        while i < n && st = 0 do
            st <- bdevWrite512 h (sec + i) (bdevBufAddr buf + boff + i * 512)
            i <- i + 1
        st

// ----------------------------------------------------------------------------
// Legacy adapter: serves the 4-ring single-sector protocol of blk.fs
// (blkRead/blkWrite) on a handle, so jfsProc / fat32Proc run unchanged.
// ----------------------------------------------------------------------------
let bdevLegacyRead (h: int) (respRing: int) (lba: int) =
    let msg = msgAlloc 512
    if msg = 0 then
        let _ = ringTryWriteWake respRing 0
        ()
    else
        let st = bdevRead512 h lba (msgPayload msg)
        if st = 0 then
            let _ = ringTryWriteWake respRing msg
            ()
        else
            msgRelease msg
            let _ = ringTryWriteWake respRing 0
            ()

// Control page (blk.fs): kind 1 = write  [lba:i32 @0][src:i64 @8]
//                       kind 2 = read-into [lba:i32 @16][dst:i64 @24]
let bdevLegacyCtl (h: int) (wrRespRing: int) (wrBuf: int) (kind: int) =
    let st =
        if kind = 2 then bdevRead512 h (ptrRead32 (wrBuf + 16)) (ptrRead64 (wrBuf + 24))
        else bdevWrite512 h (ptrRead32 wrBuf) (ptrRead64 (wrBuf + 8))
    let _ = ringTryWriteWake wrRespRing (if st = 0 then 1 else 0)
    ()

let bdevLegacyProc (h: int) (cmdRing: int) (respRing: int) (wrCmdRing: int) (wrRespRing: int) =
    let wrBuf = pageAlloc ()
    let _ = ringTryWriteWake wrRespRing wrBuf
    while 1 = 1 do
        let v = sync (Choose(Wrap(Recv cmdRing, fun x -> x), Wrap(Recv wrCmdRing, fun x -> 0 - x - 1))) 0
        if v >= 0 then bdevLegacyRead h respRing v
        else bdevLegacyCtl h wrRespRing wrBuf (0 - v - 1)

// ----------------------------------------------------------------------------
// MSI / MSI-X helpers shared by NVMe and AHCI
// ----------------------------------------------------------------------------

// 64-bit-aware BAR address (memory BARs); 0 if I/O BAR
let pciBarAddr (bus: int) (dev: int) (func: int) (bar: int) =
    let off = 0x10 + bar * 4
    let lo = pciRead32 bus dev func off
    if lo &&& 1 = 1 then 0
    elif (lo &&& 6) = 4 then
        let hi = pciRead32 bus dev func (off + 4)
        (hi <<< 32) ||| (lo &&& ~~~0xF)
    else lo &&& ~~~0xF

// MSI message address for the BSP's LAPIC
let msiAddr () = (0xFEE <<< 20) ||| (bspLapicId <<< 12)

// ISR stub: [flag]=1; wake waiter ([flag+4] = proc state addr); LAPIC EOI.
// flag must be below 4 GiB (32-bit absolute). Same code as net.fs's RX stub.
let bdevIsrEmit (stub: int) (flag: int) =
    let eoiAddr = (0xFEE <<< 20) + 0xB0
    let fa0 = flag &&& 0xFF
    let fa1 = (flag >>> 8) &&& 0xFF
    let fa2 = (flag >>> 16) &&& 0xFF
    let fa3 = (flag >>> 24) &&& 0xFF
    let ea0 = eoiAddr &&& 0xFF
    let ea1 = (eoiAddr >>> 8) &&& 0xFF
    let ea2 = (eoiAddr >>> 16) &&& 0xFF
    let ea3 = (eoiAddr >>> 24) &&& 0xFF
    let code = [| 0x50; 0x51;
                  0xB9; fa0; fa1; fa2; fa3;              // mov ecx, flag
                  0xC7; 0x01; 0x01; 0x00; 0x00; 0x00;    // mov dword [rcx], 1
                  0xFF; 0x41; 0x08;                      // inc dword [rcx+8] (irq count)
                  0x8B; 0x41; 0x04;                      // mov eax, [rcx+4]
                  0x85; 0xC0;                            // test eax, eax
                  0x74; 0x13;                            // jz +19
                  // waiter: SLEEPING(3) -> READY(1) only. It may already be
                  // running (woken by the other event of a Choose); a plain
                  // store would let a second CPU dispatch it (track I's race).
                  0x48; 0x89; 0xC1;                      // mov rcx, rax
                  0xB8; 0x03; 0x00; 0x00; 0x00;          // mov eax, 3 (SLEEPING)
                  0x52;                                  // push rdx
                  0xBA; 0x01; 0x00; 0x00; 0x00;          // mov edx, 1 (READY)
                  0xF0; 0x0F; 0xB1; 0x11;                // lock cmpxchg [rcx], edx
                  0x5A;                                  // pop rdx
                  0xB9; ea0; ea1; ea2; ea3;              // mov ecx, eoi
                  0x31; 0xC0;                            // xor eax, eax
                  0x89; 0x01;                            // mov [rcx], eax
                  0x59; 0x58;                            // pop rcx; pop rax
                  0x48; 0xCF |]                          // iretq
    let mutable i = 0
    while i < Array.length code do
        ptrWrite8 (stub + i) code.[i]
        i <- i + 1

// Storage IRQ vectors 0x60.. ; stub page holds 64-byte stubs + flag words.
let mutable bdevIrqPage = 0
let mutable bdevIrqNext = 0
let bdevIrqBaseVector = 0x60

// Allocate vector + flag. Returns vector (flag via bdevIrqFlag v), 0 if none.
let bdevIrqAlloc () =
    if bdevIrqPage = 0 then
        let p = pageAllocContiguous 2
        if p <> 0 then
            memzero p 8192
            bdevIrqPage <- p
    // The ISR stub addresses its flag with a 32-bit immediate: no IRQ (poll) if not below 2 GiB (conservative)
    if bdevIrqPage = 0 || bdevIrqPage >= (1 <<< 31) || idtPage = 0 || bdevIrqNext >= 32 then 0
    else
        let k = bdevIrqNext
        bdevIrqNext <- k + 1
        let stub = bdevIrqPage + k * 64
        let flag = bdevIrqPage + 4096 + k * 64
        bdevIsrEmit stub flag
        idtSetEntry (bdevIrqBaseVector + k) stub
        bdevIrqBaseVector + k

let bdevIrqFlag (vector: int) = bdevIrqPage + 4096 + (vector - bdevIrqBaseVector) * 64
let bdevIrqCount (vector: int) = ptrRead32 (bdevIrqFlag vector + 8)

// Program MSI-X entry `idx` of table at tbl (unmasked) for vector
let msixProgram (tbl: int) (idx: int) (vector: int) =
    let e = tbl + idx * 16
    ptrWrite32 e (msiAddr ())
    ptrWrite32 (e + 4) 0
    ptrWrite32 (e + 8) vector
    ptrWrite32 (e + 12) 0

// Enable MSI-X with entry 0 -> vector, all other entries masked. Returns 1.
let msixSetup1 (bus: int) (dev: int) (func: int) (cap: int) (vector: int) =
    let ctrl = pciRead16 bus dev func (cap + 2)
    let n = (ctrl &&& 0x7FF) + 1
    let tblOff = pciRead32 bus dev func (cap + 4)
    let tbl = pciBarAddr bus dev func (tblOff &&& 7) + (tblOff &&& ~~~7)
    let _ = pageMapIdentityRange tbl (n * 16)
    // Enable + function mask while programming
    pciWrite16 bus dev func (cap + 2) (ctrl ||| 0xC000)
    let mutable i = 0
    while i < n do
        ptrWrite32 (tbl + i * 16 + 12) 1
        i <- i + 1
    msixProgram tbl 0 vector
    pciWrite16 bus dev func (cap + 2) ((ctrl ||| 0x8000) &&& ~~~0x4000)
    1

// Plain MSI, single message -> vector. Returns 1.
let msiSetup (bus: int) (dev: int) (func: int) (cap: int) (vector: int) =
    let ctrl = pciRead16 bus dev func (cap + 2)
    let is64 = (ctrl >>> 7) &&& 1
    pciWrite32 bus dev func (cap + 4) (msiAddr ())
    if is64 = 1 then
        pciWrite32 bus dev func (cap + 8) 0
        pciWrite16 bus dev func (cap + 12) vector
    else
        pciWrite16 bus dev func (cap + 8) vector
    // MME = 0 (one message), enable
    pciWrite16 bus dev func (cap + 2) ((ctrl &&& ~~~0x70) ||| 1)
    1

// Disable legacy INTx (command bit 10) once MSI/MSI-X is on
let pciIntxOff (bus: int) (dev: int) (func: int) =
    let cmd = pciRead16 bus dev func 0x04
    pciWrite16 bus dev func 0x04 (cmd ||| 0x400)

// Every PCI function (boot table, all buses); calls f bus dev func classDword
let pciForEach (f: int -> int -> int -> int -> unit) =
    let mutable i = 0
    while i < pciCount () do
        f (pciBusOf i) (pciDevOf i) (pciFnOf i) (pciEntRead32 i 8)
        i <- i + 1
