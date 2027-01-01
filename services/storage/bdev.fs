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
// Request msg payload (80 bytes, i64 fields):
//   +0 op (BDEV_READ/WRITE/FLUSH)   +8 unit (NVMe nsid / AHCI port)
//   +16 lba (device blocks)         +24 count (device blocks)
//   +32 data buffer handle (bdevBufAlloc msg; 0 for flush)
//   +40 reply ring                  +48 status (0 = ok)
//   +56 byte offset into the buffer +64 driver scratch +72 retained buffer grant
// A buffer grant is retained from enqueue through bdevComplete, so the
// DMA target outlives the I/O even if the client frees its handle. The driver
// derives the DMA address itself (bdevReqAddrK). Then it writes status and
// pushes the same request msg to the reply ring.
//
// Clients use partition *handles* (bdevOpen): bounds-checked, partition-
// relative, 512-byte-sector emulation for FAT32/JFS on 4K-LBA disks, and a
// write gate: only designated partitions on writable media can be written.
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
let REQ_HELD = 72<bytes>   // driver-owned reference, distinct from the client's proposed buffer
let REQ_SIZE = 80

// Error codes (negative); positive = device status
let BDEV_EBOUNDS = -3
let BDEV_EROFS = -4
let BDEV_ENOMEM = -5
let BDEV_ETIMEDOUT = -6
let BDEV_EINVAL = -7

// --- DMA buffers: the single allocation point (swap for track M's bufs) ---
// DMA buffers are M's bufs (ipc.fs): ref-counted handles over physically
// contiguous, identity-mapped pages; 64-bit addresses. The one place that
// decides where DMA memory comes from.
let bdevBufAlloc (bytes: int) = bufAlloc bytes
let bdevBufFree (buf: int) = bufRelease buf


let u32Mask = int 4294967295L

let putSel (c: bool) (a: string) (b: string) =
    if c then putS a
    else putS b

// ----------------------------------------------------------------------------
// Device registry (one entry per namespace / SATA disk)
// ----------------------------------------------------------------------------
let bdevMax = 32
let bdevEntSize = 128
let mutable bdevTab = kptrNull
let mutable bdevCount = 0
// entry: +0 kind(1 nvme, 2 ahci) +8 reqRing +24 unit
//        +32 blockSize +40 numBlocks +48 maxBlocksPerIo +56 ctrl index
//        +64 flags (bit0 volatile write cache)
//        +104 1 = complete installed-disk GPT inventory (gptScanEntries)
let BDEV_NVME = 1
let BDEV_AHCI = 2
let BDEV_VIRTIO = 3      // virtio-blk (reserved; still on its own path)
let BDEV_SCSI = 4        // virtio-scsi disk, services/storage/blk.fs scsiBlkProc
let BDEV_USB = 5         // USB mass storage (BOT), services/storage/blk.fs usbBlkProc
let BDEV_SDHCI = 6
let BDEV_READ_ONLY = 2   // bit 0 is the volatile write cache flag

let bdevEnt (d: int) : KPtr = kAdd bdevTab (d * bdevEntSize * 1<bytes>)

let bdevTabInit () =
    if kIsNull bdevTab then
        let p = pageAllocK ()
        if not (kIsNull p) then
            kZero p 4096<bytes>
            bdevTab <- p

let bdevRegisterLocked (kind: int) (reqRing: int) (unit: int) (bs: int) (nblocks: int64) (maxBlk: int) (ctrl: int) (flags: int) =
    bdevTabInit ()
    if kIsNull bdevTab || bdevCount >= bdevMax then -1
    else
        let d = bdevCount
        let e = bdevEnt d
        kWr64 e 0<bytes> (int64 kind)
        kWr64 e 8<bytes> (int64 reqRing)
        kWr64 e 24<bytes> (int64 unit)
        kWr64 e 32<bytes> (int64 bs)
        kWr64 e 40<bytes> nblocks
        kWr64 e 48<bytes> (int64 maxBlk)
        kWr64 e 56<bytes> (int64 ctrl)
        kWr64 e 64<bytes> (int64 flags)
        bdevCount <- d + 1
        d

// Registration can come from driver procs on any CPU (SCSI / USB register
// after their own probe). Serialise registry and partition mutations.
let bdevRegister64 (kind: int) (reqRing: int) (unit: int) (bs: int) (nblocks: int64) (maxBlk: int) (ctrl: int) (flags: int) =
    let lk = rtAreaGet ()
    rtLock lk
    let d = bdevRegisterLocked kind reqRing unit bs nblocks maxBlk ctrl flags
    rtUnlock lk
    d


let bdevBlockSize (d: int) = int (kRd64 (bdevEnt d) 32<bytes>)
let bdevNumBlocks64 (d: int) = kRd64 (bdevEnt d) 40<bytes>
let bdevNumBlocks (d: int) = int (bdevNumBlocks64 d)
let bdevMaxBlk (d: int) = int (kRd64 (bdevEnt d) 48<bytes>)
let bdevKind (d: int) = int (kRd64 (bdevEnt d) 0<bytes>)
let bdevUnit (d: int) = int (kRd64 (bdevEnt d) 24<bytes>)
let bdevCtrl (d: int) = int (kRd64 (bdevEnt d) 56<bytes>)
let bdevFlags (d: int) = int (kRd64 (bdevEnt d) 64<bytes>)

let private bdevQueue (d: int) = int (kRd64 (bdevEnt d) 8<bytes>)
let internal bdevBindPci d (bdf: Bdf) = kWr32 (bdevEnt d) 96<bytes> (1 + int bdf)
let bdevPci d = kRd32 (bdevEnt d) 96<bytes> - 1

// Counters live in the registry, not in a driver's heap. A unit has a
// single completion owner. Do the reverse lookup only for failed I/O.
let bdevDiagnostics d =
    let e = bdevEnt d
    let queue = bdevQueue d
    struct (ringUsed queue, max 0 (ringCapacity queue - 1), kRd64 e 72<bytes>,
            kRd64 e 80<bytes>, kRd32 e 88<bytes>, ringReaderSerial queue)

let private bdevFault (request: KPtr) status =
    let owner = bufMe ()
    let unit = int (kRd64 request (REQ_UNIT * 1<bytes>))
    let mutable d = 0
    while d < bdevCount && (bdevUnit d <> unit || ringReaderSerial (bdevQueue d) <> owner) do
        d <- d + 1
    if d < bdevCount then
        let e = bdevEnt d
        let errors = kRd64 e 72<bytes> + 1L
        if status = BDEV_ETIMEDOUT then kWr64 e 80<bytes> (kRd64 e 80<bytes> + 1L)
        let changed = kRd32 e 88<bytes> <> status
        kWr32 e 88<bytes> status
        kWr64 e 72<bytes> errors
        if changed || errors &&& (errors - 1L) = 0L then
            putS "[BDEV] I/O failed dev="; putd d
            putS " op="; putd (int (kRd64 request (REQ_OP * 1<bytes>)))
            putS " status="; putd status
            putS " errors="; putdU errors
            putS " timeouts="; putdU (kRd64 e 80<bytes>); nl ()

// Publish one command on absolute device LBAs. The returned token is either
// a request message or a negative status; reply must be private to the caller.
let private bdevEnqueueRoute (queue: int) (unit: int) (rop: int) (lba: int64) (cnt: int) (buf: int) (boff: int) (reply: int) =
    let m = msgAlloc REQ_SIZE
    let reader = ringReaderSerial queue
    if m = 0 then BDEV_ENOMEM
    elif reader <= 0 || (buf <> 0 && bufShareTo buf reader = 0) then
        msgRelease m
        BDEV_EINVAL
    else
        let p = msgPayloadK m
        kWr64 p (REQ_OP * 1<bytes>) (int64 rop)
        kWr64 p (REQ_UNIT * 1<bytes>) (int64 unit)
        kWr64 p (REQ_LBA * 1<bytes>) lba
        kWr64 p (REQ_CNT * 1<bytes>) (int64 cnt)
        kWr64 p (REQ_BUF * 1<bytes>) (int64 buf)
        // The driver owns a pending grant even if it rejects the request
        // before bdevAccept. Keep the grant separate from the DMA field.
        kWr64 p REQ_HELD (int64 buf)
        kWr64 p (REQ_BOFF * 1<bytes>) (int64 boff)
        kWr64 p (REQ_REPLY * 1<bytes>) (int64 reply)
        kWr64 p (REQ_STATUS * 1<bytes>) (int64 BDEV_ETIMEDOUT)
        let mutable posted = ringTryWriteSerialized queue m
        if posted = 0 then
            let owner = procIdentityForSerial reader
            let ready = Choose(Wrap(Retired owner, fun _ -> 0), MultiRingWritable queue)
            while posted = 0 && int64 owner <> 0L && syncUntil ready deadlineNever = 1 do
                if ringReaderSerial queue <> reader then posted <- -1
                else posted <- ringTryWriteSerialized queue m
        if posted = 1 then m
        else
            if buf <> 0 then bufCancelGrant buf reader
            msgRelease m
            BDEV_EINVAL

let private bdevEnqueue64 (d: int) rop lba cnt buf boff reply =
    bdevEnqueueRoute (bdevQueue d) (bdevUnit d) rop lba cnt buf boff reply

// One outstanding command per reply ring.
let bdevAwait (reply: int) (m: int) =
    if m < 0 then m
    else
        let mutable r = sync (Recv reply) 0
        while r <> m do
            putS "[BDEV] stray reply "
            putx r
            putS " expected "
            putx m
            nl ()
            r <- sync (Recv reply) 0
        let st = int (kRd64 (msgPayloadK r) (REQ_STATUS * 1<bytes>))
        msgRelease r
        st

let bdevRequest64 (d: int) (rop: int) (lba: int64) (cnt: int) (buf: int) (boff: int) (reply: int) =
    bdevAwait reply (bdevEnqueue64 d rop lba cnt buf boff reply)

let bdevRequest (d: int) (rop: int) (lba: int) (cnt: int) (buf: int) (boff: int) (reply: int) =
    bdevRequest64 d rop (int64 lba) cnt buf boff reply

// Driver side: validate the caller's grant. Complete every request, including
// errors, to discharge the reference held for its entire time in the queue.
let bdevAccept (m: int) (bytes: int) =
    let p = msgPayloadK m
    let buf = int (kRd64 p (REQ_BUF * 1<bytes>))
    let off = kRd64 p (REQ_BOFF * 1<bytes>)
    if bytes = 0 then
        kWr64 p (REQ_BUF * 1<bytes>) 0L
        0
    elif bufIsContig buf <> 1 || off < 0L || bytes < 0 || off > int64 (bufCap buf) || int64 bytes > int64 (bufCap buf) - off then
        kWr64 p (REQ_BUF * 1<bytes>) 0L
        BDEV_EINVAL
    else
        0

// DMA address of an accepted request's data
let bdevReqAddrK (m: int) : KPtr =
    let p = msgPayloadK m
    kAddL (bufAddrPtr (int (kRd64 p (REQ_BUF * 1<bytes>)))) (kRd64 p (REQ_BOFF * 1<bytes>) * 1L<bytes>)

let bdevReqLba64 (m: int) : int64 = kRd64 (msgPayloadK m) (REQ_LBA * 1<bytes>)

// Driver side: finish a request (drop buffer ref, status, reply)
let bdevComplete (m: int) (status: int) =
    let p = msgPayloadK m
    if status <> 0 then bdevFault p status
    let held = int (kRd64 p REQ_HELD)
    if held <> 0 then
        kWr64 p REQ_HELD 0L
        if bufTake held <> 1 then kernelPanic "missing block I/O grant"
        bufRelease held
    kWr64 p (REQ_STATUS * 1<bytes>) (int64 status)
    // The client may have exited with the request in flight: its reply ring
    // can be freed or reused, so only reply to a live owner, else free it.
    let reply = int (kRd64 p (REQ_REPLY * 1<bytes>))
    if ringOwnerAlive reply <> 1 || ringTryWriteWake reply m <> 1 then msgRelease m

// ----------------------------------------------------------------------------
// Partition table: GPT, MBR, raw
// ----------------------------------------------------------------------------
let partMax = 64
let partEntSize = 64
let mutable partTab = kptrNull
let mutable partCount = 0
// entry: +0 dev +8 startBlk +16 numBlks +24 kind +32 writable +40 index on disk
//        +48 GPT type GUID (zero for non-GPT entries)
let PART_ESP = 1
let PART_DATA = 2
let PART_TEST_FAT = 3
let PART_TEST_JFS = 4
let PART_TEST_RAW = 5
let PART_RAW_FAT = 6       // whole disk FAT32, no partition table
let PART_MBR_FAT = 7
let PART_OTHER = 8
let PART_VM = 9            // GPT name "FSCVM-<name>": a VM disk we created (writable)
let PART_ROOT_JFS = 10     // GPT name "FSCROOT-JFS": provisioned environment store
let PART_BOOT_LOG = 11     // GPT name "RBT-LOG": persistent bare-metal boot/Wi-Fi debug log (writable)

// Sample once before scheduler startup; fw_cfg uses a shared selector.
// Desktop workspaces opt in separately from the root environment boot mode.
let developmentJfs = fwcfgFind "opt/fsc/development-jfs" <> 0
let rootEnvEnabled = developmentJfs || fwcfgFind "opt/fsc/root-env" <> 0
// Private stores come from the installed disk, never from dedicated disks.
let bdevInstalledMode = fwcfgFind "opt/fsc/boot-key" <> 0

// GPT metadata: 64 bytes per partition, +0 ASCII name, +40 sole unflagged entry.
let mutable partNames = kptrNull
// Set by the storage manager once every device's partitions are registered
let mutable partScanDone = 0

// Scan is a one-shot broadcast. A process that arrives between registration
// and sleep observes the published flag on the scheduler's armed recheck.
let mutable private scanWaiters = kptrNull

let partWaitScan deadline =
    if partScanDone <> 0 then true
    else
        let lk = rtAreaGet ()
        rtLock lk
        if kIsNull scanWaiters && partScanDone = 0 then
            let page = pageAllocK ()
            if not (kIsNull page) then
                kZero page rtWatchBytes
                scanWaiters <- page
        let waiters = scanWaiters
        rtUnlock lk
        if kIsNull waiters then partScanDone <> 0
        else
            rtWatchArm waiters true
            let ready = Proc.waitUntil (fun () -> partScanDone <> 0) deadline
            rtWatchArm waiters false
            ready

let partPublishScan () =
    let lk = rtAreaGet ()
    rtLock lk
    cpuMfence ()
    partScanDone <- 1
    let waiters = scanWaiters
    rtUnlock lk
    if not (kIsNull waiters) then
        cpuMfence ()
        rtWatchWake waiters

let partEnt (i: int) : KPtr = kAdd partTab (i * partEntSize * 1<bytes>)
let partDev (i: int) = int (kRd64 (partEnt i) 0<bytes>)
let partStart64 (i: int) = kRd64 (partEnt i) 8<bytes>
let partLen64 (i: int) = kRd64 (partEnt i) 16<bytes>
let partStart (i: int) = int (partStart64 i)
let partLen (i: int) = int (partLen64 i)
let partKind (i: int) = int (kRd64 (partEnt i) 24<bytes>)
let partWritable (i: int) = int (kRd64 (partEnt i) 32<bytes>)

// The persistent root is not a test fixture; its label alone is insufficient.
let partWritableKind (k: int) =
    if k = PART_TEST_FAT || k = PART_TEST_JFS || k = PART_TEST_RAW || k = PART_VM ||
       k = PART_BOOT_LOG || (k = PART_ROOT_JFS && rootEnvEnabled) then 1 else 0

let partAddLocked (dev: int) (start: int64) (len: int64) (kind: int) (wr: int) (idx: int) =
    if kIsNull partTab then
        let p = pageAllocK ()
        if not (kIsNull p) then
            kZero p 4096<bytes>
            partTab <- p
    if kIsNull partTab || partCount >= partMax then -1
    else
        let e = partEnt partCount
        // Removable media labels cannot grant write access or nominate a
        // read-only device as a scratch disk or writable VM backing.
        let readOnly = int (kRd64 (bdevEnt dev) 64<bytes>) &&& BDEV_READ_ONLY <> 0
        let kind = if readOnly && partWritableKind kind = 1 then PART_OTHER else kind
        let wr = if readOnly then 0 else wr
        kWr64 e 0<bytes> (int64 dev)
        kWr64 e 8<bytes> start
        kWr64 e 16<bytes> len
        kWr64 e 24<bytes> (int64 kind)
        kWr64 e 32<bytes> (int64 wr)
        kWr64 e 40<bytes> (int64 idx)
        partCount <- partCount + 1
        partCount - 1

// Same lock as bdevRegister: driver procs add whole-disk partitions too
let partAdd64 (dev: int) (start: int64) (len: int64) (kind: int) (wr: int) (idx: int) =
    let lk = rtAreaGet ()
    rtLock lk
    let pi = partAddLocked dev start len kind wr idx
    rtUnlock lk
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
    elif k = PART_ROOT_JFS then "FSCROOT-JFS"
    elif k = PART_BOOT_LOG then "RBT-LOG"
    else "other"

// CRC32 (IEEE, reflected)
let crc32UpdateK (crc0: int) (addr: KPtr) (len: int) =
    int (u32ToI64 (Mem.crc32Update crc0 addr (len * 1<bytes>)))

let crc32Update (crc0: int) (addr: int) (len: int) =
    crc32UpdateK crc0 (kptrOf (int64 addr)) len

let crc32 (addr: int) (len: int) =
    (crc32Update u32Mask addr len) ^^^ u32Mask

// Compare an ASCII F# string with a UTF-16LE GPT name (prefix match + NUL/end)
let gptNameIs (name16: KPtr) (s: string) =
    let n = int (strByteLen s)
    let mutable ok = 1
    let mutable i = 0
    while i < n && ok = 1 do
        if kRd16 name16 (i * 2<bytes>) <> strByteAt s i then ok <- 0
        i <- i + 1
    if ok = 1 && n < 36 then
        if kRd16 name16 (n * 2<bytes>) <> 0 then ok <- 0
    ok

// GPT name starts with prefix s and has at least one more character
let gptNamePrefix (name16: KPtr) (s: string) =
    let n = int (strByteLen s)
    let mutable ok = 1
    let mutable i = 0
    while i < n && ok = 1 do
        if kRd16 name16 (i * 2<bytes>) <> strByteAt s i then ok <- 0
        i <- i + 1
    if ok = 1 && n < 36 && kRd16 name16 (n * 2<bytes>) = 0 then ok <- 0
    ok

// GUID compare against (d1, d2, d3, last8) in on-disk mixed-endian layout
let gptGuidIs (g: KPtr) (d1: int) (d23: int) (b8hi: int) (b8lo: int) =
    if kRd32 g 0<bytes> = d1 && kRd32 g 4<bytes> = d23 && kRd32 g 8<bytes> = b8hi && kRd32 g 12<bytes> = b8lo then 1 else 0

// ESP: C12A7328-F81F-11D2-BA4B-00A0C93EC93B
let gptIsEsp (g: KPtr) =
    gptGuidIs g ((0xC12A <<< 16) ||| 0x7328) ((0x11D2 <<< 16) ||| 0xF81F) ((0xA000 <<< 16) ||| 0x4BBA) ((0x3BC9 <<< 16) ||| 0x3EC9)
// Microsoft basic data: EBD0A0A2-B9E5-4433-87C0-68B6B72699C7
let gptIsBasicData (g: KPtr) =
    gptGuidIs g ((0xEBD0 <<< 16) ||| 0xA0A2) ((0x4433 <<< 16) ||| 0xB9E5) ((0xB668 <<< 16) ||| 0xC087) ((0xC799 <<< 16) ||| 0x26B7)
let gptIsUnused (g: KPtr) =
    if kRd64 g 0<bytes> = 0L && kRd64 g 8<bytes> = 0L then 1 else 0

// Classify one GPT entry: test partitions are recognised by name only
let gptClassify (ent: KPtr) =
    let name = kAdd ent 56<bytes>
    if gptNameIs name "FSCTEST-FAT" = 1 then PART_TEST_FAT
    elif gptNameIs name "FSCTEST-JFS" = 1 then PART_TEST_JFS
    elif gptNameIs name "FSCTEST-RAW" = 1 then PART_TEST_RAW
    elif gptNameIs name "FSCROOT-JFS" = 1 then PART_ROOT_JFS
    elif gptNamePrefix name "FSCVM-" = 1 then PART_VM
    elif gptIsBasicData ent = 1 && gptNameIs name "RBT-LOG" = 1 then PART_BOOT_LOG
    elif gptIsEsp ent = 1 then PART_ESP
    elif gptIsBasicData ent = 1 then PART_DATA
    else PART_OTHER

// Record partition pi's GPT name (UTF-16LE, up to 36 chars) as ASCII
let partSetName (pi: int) (name16: KPtr) =
    if kIsNull partNames then
        let p = pageAllocK ()
        if not (kIsNull p) then
            kZero p 4096<bytes>
            partNames <- p
    if not (kIsNull partNames) && pi >= 0 && pi < partMax then
        let dst = kAdd partNames (pi * 64<bytes>)
        let mutable i = 0
        while i < 36 && kRd16 name16 (i * 2<bytes>) <> 0 do
            let c = kRd16 name16 (i * 2<bytes>)
            kWr8 dst (i * 1<bytes>) (if c < 128 then c else 63)
            i <- i + 1
        kWr8 dst (i * 1<bytes>) 0

let private partNameMatches (pi: int) (s: string) =
    let n = int (strByteLen s)
    let nm = kAdd partNames (pi * 64<bytes>)
    let mutable ok = n <= 36 && kRd8 nm (n * 1<bytes>) = 0
    let mutable j = 0
    while j < n && ok do
        ok <- kRd8 nm (j * 1<bytes>) = strByteAt s j
        j <- j + 1
    ok

// Partition index whose GPT name equals s, or -1. Callers should wait for
// partScanDone = 1 first.
let partFindName (s: string) =
    let mutable r = -1
    let mutable i = 0
    while i < partCount && r < 0 && not (kIsNull partNames) do
        if partNameMatches i s then r <- i
        i <- i + 1
    r

let partMatchesGpt pi name d1 d23 hi lo =
    not (kIsNull partNames) && gptGuidIs (kAdd (partEnt pi) 48<bytes>) d1 d23 hi lo = 1 &&
    partNameMatches pi name

let putGptName (name16: KPtr) =
    let mutable i = 0
    while i < 36 && kRd16 name16 (i * 2<bytes>) <> 0 do
        let c = kRd16 name16 (i * 2<bytes>)
        putc (if c < 128 then c else 63)
        i <- i + 1

let partReport (pi: int) (name16: KPtr) =
    putS "[PART] dev"
    putd (partDev pi)
    putS " #"
    putd (int (kRd64 (partEnt pi) 40<bytes>))
    putS " "
    putS (partKindName (partKind pi))
    putS " start="
    putd (partStart pi)
    putS " blocks="
    putd (partLen pi)
    putSel (partWritable pi = 1) " rw" " ro"
    if not (kIsNull name16) then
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
        let st = bdevRequest64 d BDEV_READ lba 1 b 0 reply
        if st = 0 then b
        else
            putS "[BDEV] dev"
            putd d
            putS " read lba "
            putx (int lba)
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
    if kRd32 h 0<bytes> <> sigLo || kRd32 h 4<bytes> <> sigHi then 0
    else
        let hsz = kRd32 h 12<bytes>
        if hsz < 92 || hsz > 512 then 0
        else
            let want = kRd32 h 16<bytes>
            kWr32 h 16<bytes> 0
            let got = crc32UpdateK u32Mask h hsz ^^^ u32Mask
            kWr32 h 16<bytes> want
            if got = want then 1 else 0

// An unused type GUID must not hide the remains of a malformed entry.
let private gptEntryBlank (ent: KPtr) (entSz: int) =
    let mutable blank = true
    let mutable off = 0
    while off < entSz && blank do
        blank <- kRd64 ent (off * 1<bytes>) = 0L
        off <- off + 8
    blank

let private installedEntries = 7

// Walk the GPT entry array; adds partitions. Returns count added.
let gptScanEntries(d: int) (entLba: int64) (nEnt: int) (entSz: int) (reply: int) =
    let bs = bdevBlockSize d
    let perBlk = bs / entSz
    let mutable added = 0
    let mutable used = 0
    let mutable unflagged = -1
    let mutable regular = true      // no malformed entry, no flags after the ESP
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
            let ent = kAdd (bufAddrPtr buf) ((i - (i / perBlk) * perBlk) * entSz * 1<bytes>)
            if gptIsUnused ent = 1 then
                if not (gptEntryBlank ent entSz) then regular <- false
            else
                used <- used + 1
                if i > 0 && kRd64 ent 48<bytes> <> 0L then regular <- false
                let first = kRd64 ent 32<bytes>
                let last = kRd64 ent 40<bytes>
                let kind = gptClassify ent
                let wr = partWritableKind kind
                let pi = partAdd64 d first (last - first + 1L) kind wr i
                if pi >= 0 then
                    partSetName pi (kAdd ent 56<bytes>)
                    kWr64 (partEnt pi) 48<bytes> (kRd64 ent 0<bytes>)
                    kWr64 (partEnt pi) 56<bytes> (kRd64 ent 8<bytes>)
                    if kRd64 ent 48<bytes> = 0L then unflagged <- pi
                    partReport pi (kAdd ent 56<bytes>)
                    added <- added + 1
        i <- i + 1
    if buf <> 0 then bdevBufFree buf
    // Only a complete inventory proves absence of siblings (including
    // overlapping partitions). This fact alone does not confer write access.
    if fail = 0 && used = 1 && unflagged >= 0 && not (kIsNull partNames) then
        kWr8 partNames ((unflagged * 64 + 40) * 1<bytes>) 1
    if fail = 0 && regular && used >= installedEntries && added = used && not (kIsNull partNames) then
        kWr64 (bdevEnt d) 104<bytes> 1L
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
            crc <- crc32UpdateK crc (bufAddrPtr buf) n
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
        let h = bufAddrPtr hb
        if gptHeaderOk h = 0 then
            bdevBufFree hb
            -1
        else
            let entLba = kRd64 h 72<bytes>
            let nEnt = kRd32 h 80<bytes>
            let entSz = kRd32 h 84<bytes>
            let entCrc = kRd32 h 88<bytes>
            bdevBufFree hb
            if entSz < 128 || nEnt > 1024 || (bdevBlockSize d) - ((bdevBlockSize d) / entSz) * entSz <> 0 then -1
            elif gptEntriesCrcOk d entLba nEnt entSz entCrc reply = 0 then
                putS "[GPT] entry array CRC mismatch\n"
                -1
            else gptScanEntries d entLba nEnt entSz reply

// FAT32 boot sector test: jump + "FAT32   " at 82
let fatBpbIsFat32K (b: KPtr) =
    let j = kRd8 b 0<bytes>
    let sig1 = (0x3354 <<< 16) ||| 0x4146   // "FAT3"
    if (j = 0xEB || j = 0xE9) && kRd32 b 82<bytes> = sig1 && kRd8 b 86<bytes> = 0x32 then 1 else 0

let fatBpbIsFat32 (b: int) = fatBpbIsFat32K (kptrOf (int64 b))

// FAT32 volume label (BPB +71, 11 bytes) == "FSCTEST    " marks a test image
let fatLabelIsTest (b: KPtr) =
    let s = "FSCTEST    "
    let mutable ok = 1
    let mutable i = 0
    while i < 11 do
        if kRd8 b ((71 + i) * 1<bytes>) <> strByteAt s i then ok <- 0
        i <- i + 1
    ok

// MBR partitions with FAT32 types (0x0B/0x0C) or EFI (0xEF): read-only
let mbrScan (d: int) (b0: KPtr) =
    let mutable added = 0
    let mutable i = 0
    while i < 4 do
        let e = kAdd b0 ((446 + i * 16) * 1<bytes>)
        let ty = kRd8 e 4<bytes>
        let start = u32ToI64 (kRd32 e 8<bytes>)
        let len = u32ToI64 (kRd32 e 12<bytes>)
        if (ty = 0x0B || ty = 0x0C || ty = 0xEF) && len > 0L then
            let pi = partAdd64 d start len (if ty = 0xEF then PART_ESP else PART_MBR_FAT) 0 i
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
        let nb = gptTryHeader d (bdevNumBlocks64 d - 1L) reply
        if nb >= 0 then
            // Installed grants require an intact primary table.
            kWr64 (bdevEnt d) 104<bytes> 0L
            putS "[GPT] primary header bad, used backup\n"
            nb
        else
            let b0 = bdevReadBlockBuf d 0L reply
            if b0 = 0 then 0
            else
                let p = bufAddrPtr b0
                let r =
                    if fatBpbIsFat32K p = 1 then
                        let wr = fatLabelIsTest p
                        let pi = partAdd64 d 0L (bdevNumBlocks64 d) PART_RAW_FAT wr 0
                        if pi >= 0 then partReport pi kptrNull
                        1
                    elif kRd8 p 510<bytes> = 0x55 && kRd8 p 511<bytes> = 0xAA then mbrScan d p
                    else 0
                bdevBufFree b0
                r

// A composer can delegate the physical route for just one partition/slice.
// The provider receives no device/partition index and cannot widen the view.
// Native FLUSH is a hardware fence (potentially wider than the partition),
// so it is available only on a writable view.
[<Struct>]
type BdevPartition =
    private { Queue: int; Unit: int; First: int64; Blocks: int64
              BlockBytes: int<bytes>; MaxTransfer: int; Writable: bool }

let bdevPartition (pi: int) : BdevPartition option =
    if pi < 0 || pi >= partCount then None
    else
        let d = partDev pi
        let first = partStart64 pi
        let blocks = partLen64 pi
        let deviceBlocks = bdevNumBlocks64 d
        if first < 0L || blocks <= 0L || first > deviceBlocks || blocks > deviceBlocks - first then None
        else
            Some
                { Queue = bdevQueue d
                  Unit = bdevUnit d
                  First = first
                  Blocks = blocks
                  BlockBytes = bdevBlockSize d * 1<bytes>
                  MaxTransfer = bdevMaxBlk d
                  Writable = partWritable pi = 1 }

let bdevPartitionBlockBytes (backing: BdevPartition) = backing.BlockBytes
let bdevPartitionBlocks (backing: BdevPartition) = backing.Blocks
let bdevPartitionWritable (backing: BdevPartition) = backing.Writable

let bdevPartitionSlice (backing: BdevPartition) (lba: int64) (blocks: int64) (writable: bool) : BdevPartition option =
    if lba < 0L || blocks <= 0L || lba > backing.Blocks || blocks > backing.Blocks - lba ||
       (writable && not backing.Writable) then None
    else
        Some
            { Queue = backing.Queue
              Unit = backing.Unit
              First = backing.First + lba
              Blocks = blocks
              BlockBytes = backing.BlockBytes
              MaxTransfer = backing.MaxTransfer
              Writable = writable }

let bdevPartitionIo (backing: BdevPartition) (reply: int) (op: int) (lba: int64) (count: int) (buf: int) (off: int<bytes>) =
    if reply = 0 || ringOwnerSerial reply <> bufMe () then BDEV_EINVAL
    elif op = BDEV_FLUSH then
        if not backing.Writable then BDEV_EROFS
        elif lba <> 0L || count <> 0 || buf <> 0 || off <> 0<bytes> then BDEV_EINVAL
        else bdevAwait reply (bdevEnqueueRoute backing.Queue backing.Unit op 0L 0 0 0 reply)
    elif op <> BDEV_READ && op <> BDEV_WRITE then BDEV_EINVAL
    elif op = BDEV_WRITE && not backing.Writable then BDEV_EROFS
    elif lba < 0L || count < 0 || lba > backing.Blocks || int64 count > backing.Blocks - lba then BDEV_EBOUNDS
    elif count > 0 && (off < 0<bytes> || int64 off + int64 count * int64 backing.BlockBytes > int64 (bufCap buf) ||
                       bufIsContig buf <> 1) then BDEV_EINVAL
    else
        let mutable done_ = 0
        let mutable st = 0
        while done_ < count && st = 0 do
            let n = min (count - done_) backing.MaxTransfer
            let absolute = backing.First + lba + int64 done_
            let offset = int (off + done_ * backing.BlockBytes)
            st <- bdevAwait reply (bdevEnqueueRoute backing.Queue backing.Unit op absolute n buf offset reply)
            done_ <- done_ + n
        st

// A read-only startup grant list travels on a dedicated composer endpoint.
// Route fields are private to bdev; a received word is not a grant unless
// the endpoint sender actually transferred the buffer to this recipient.
let private bdevReadGrantSize = 32<bytes>

[<Struct>]
type BdevReadGrants = private BdevReadGrants of int

let bdevReadGrantsAlloc () = BdevReadGrants (bufAlloc (partMax * int bdevReadGrantSize))

let bdevReadGrantsPut (BdevReadGrants buf) (index: int) (backing: BdevPartition) =
    if buf = 0 || index < 0 || index >= partMax then false
    else
        let p = kAdd (bufAddrK (bufH buf)) (index * bdevReadGrantSize)
        kWr32 p 0<bytes> backing.Queue
        kWr32 p 4<bytes> backing.Unit
        kWr64 p 8<bytes> backing.First
        kWr64 p 16<bytes> backing.Blocks
        kWr32 p 24<bytes> (int backing.BlockBytes)
        kWr32 p 28<bytes> backing.MaxTransfer
        true

let bdevReadGrantsSend (BdevReadGrants buf) (tx: SendEndpoint) (count: int) =
    let receiver = endpointReceiverForSend tx
    let mutable sent = false
    if buf > 0 then
        if receiver > 0 && count > 0 then
            bufSetLen buf (count * int bdevReadGrantSize)
            if bufGiveTo buf receiver = 1 then
                sent <- endpointTrySendTo tx receiver buf = 1
                if not sent then bufCancelGrant buf receiver
            else bufRelease buf
        else bufRelease buf
    endpointCloseSend tx |> ignore
    sent

let bdevReadGrantsRecv (rx: RecvEndpoint) =
    let buf = syncUntil (endpointRecvEvent rx) deadlineNever
    let granted = buf > 0 && bufTakeFrom buf (endpointSenderForRecv rx) = 1
    endpointCloseRecv rx |> ignore
    BdevReadGrants (if granted then buf else 0)

let bdevReadGrantsTake (rx: RecvEndpoint) (buf: int) =
    let granted = buf > 0 && bufTakeFrom buf (endpointSenderForRecv rx) = 1
    endpointCloseRecv rx |> ignore
    BdevReadGrants (if granted then buf else 0)

let bdevReadGrantsCount (BdevReadGrants buf) =
    if buf = 0 then 0 else bufLen buf / int bdevReadGrantSize

let bdevReadGrantsRelease (BdevReadGrants buf) =
    if buf > 0 then bufRelease buf

let private bdevReadGrantAt (BdevReadGrants buf) index =
    let p = kAdd (bufAddrK (bufH buf)) (index * bdevReadGrantSize)
    { Queue = kRd32 p 0<bytes>; Unit = kRd32 p 4<bytes>
      First = kRd64 p 8<bytes>; Blocks = kRd64 p 16<bytes>
      BlockBytes = kRd32 p 24<bytes> * 1<bytes>; MaxTransfer = kRd32 p 28<bytes>
      Writable = false }
// ----------------------------------------------------------------------------
// Handles: per-client view of a partition (own reply ring + bounce buffer)
// ----------------------------------------------------------------------------
// handle page: +0 queue +4 namespace/unit +8 startBlk +16 numBlks
//              +24 writable +32 reply ring +40 bounce buf +48 block size
//              +56 sectors(512) per block +64 reads +72 writes +80 errors
//              +88 maximum blocks per transfer
// Handles are indices, not narrowed page addresses. Each table page holds a
// next pointer and 511 page pointers; entries live for the lifetime of a boot.
let mutable bdevHandles = kptrNull
let mutable bdevHandleCount = 0
let bdevHandleSlots = 511

let bdevHandlePtr (h: int) : KPtr =
    let mutable page = bdevHandles
    let mutable index = h - 1
    while index >= bdevHandleSlots do
        page <- kRdPtr page 0<bytes>
        index <- index - bdevHandleSlots
    kRdPtr page ((8 + index * 8) * 1<bytes>)

let bdevHandleAdd (p: KPtr) : int =
    let lk = rtAreaGet ()
    rtLock lk
    let mutable page = bdevHandles
    let mutable index = bdevHandleCount
    if kIsNull page then
        page <- pageAllocK ()
        if not (kIsNull page) then
            kZero page 4096<bytes>
            bdevHandles <- page
    while not (kIsNull page) && index >= bdevHandleSlots do
        let mutable next = kRdPtr page 0<bytes>
        if kIsNull next then
            next <- pageAllocK ()
            if not (kIsNull next) then
                kZero next 4096<bytes>
                kWrPtr page 0<bytes> next
        page <- next
        index <- index - bdevHandleSlots
    let h =
        if kIsNull page then 0
        else
            kWrPtr page ((8 + index * 8) * 1<bytes>) p
            bdevHandleCount <- bdevHandleCount + 1
            bdevHandleCount
    rtUnlock lk
    h

let private bdevOpenRoute (backing: BdevPartition) =
    let p = pageAllocK ()
    if kIsNull p then 0
    else
        kZero p 4096<bytes>
        let bs = int backing.BlockBytes
        let reply = ringCreate 16
        let bounce = bdevBufAlloc bs
        kWr32 p 0<bytes> backing.Queue
        kWr32 p 4<bytes> backing.Unit
        kWr64 p 8<bytes> backing.First
        kWr64 p 16<bytes> backing.Blocks
        kWr64 p 24<bytes> (if backing.Writable then 1L else 0L)
        kWr64 p 32<bytes> (int64 reply)
        kWr64 p 40<bytes> (int64 bounce)
        kWr64 p 48<bytes> (int64 bs)
        kWr64 p 56<bytes> (int64 (bs / 512))
        kWr32 p 88<bytes> backing.MaxTransfer
        let h = if reply = 0 || bounce = 0 then 0 else bdevHandleAdd p
        if h = 0 then
            if reply <> 0 then ringFree reply
            if bounce <> 0 then bdevBufFree bounce
            pageFreeK p
        h

let bdevOpen (pi: int) =
    match bdevPartition pi with
    | Some backing -> bdevOpenRoute backing
    | None -> 0

// A trusted composer may request a private writable handle on a dedicated
// GPT disk. Never upgrade the registry entry or other clients' read grants.
let internal bdevOpenDedicated (pi: int) =
    if bdevInstalledMode || partScanDone = 0 || partCount = partMax || pi < 0 || pi >= partCount ||
       partKind pi <> PART_OTHER || kIsNull partNames ||
       kRd8 partNames ((pi * 64 + 40) * 1<bytes>) <> 1 ||
       bdevFlags (partDev pi) &&& BDEV_READ_ONLY <> 0 then 0
    else
        match bdevPartition pi with
        | Some backing -> bdevOpenRoute { backing with Writable = true }
        | None -> 0

// Installed disk: 512-byte sectors with seven GPT entries, in one of exactly three
// layouts, selected by the exact disk size. Entries 1-4 are the same in all, entry
// 5 is always at MiB 578..642, and entry 7 directly follows 6 (FSCAPP-BLOCKS):
//   723 MiB (legacy): 5 FSCPKG-BLOCKS, 6 at 642..658, 7 FSCPKG-BLOCKS-B at 658..722
//   963 MiB (v1):     5 FSCPKG-BLOCKS, 6 at 642..898, 7 FSCPKG-BLOCKS-B at 898..962
//   2435 MiB (v2):    5 RBT-STATE,     6 at 642..898, 7 RBT-CAS at 898..2434
let private installedSmallMiB = 723L
let private installedLargeMiB = 963L
let private installedCasMiB = 2435L
let private installedAppsStartMiB = 642L

/// Size in MiB of the installed layout whose disk size d has, or 0.
let private installedLayoutMiB (d: int) =
    let size = bdevNumBlocks64 d * int64 (bdevBlockSize d)
    if size = (installedSmallMiB <<< 20) then installedSmallMiB
    elif size = (installedLargeMiB <<< 20) then installedLargeMiB
    elif size = (installedCasMiB <<< 20) then installedCasMiB
    else 0L

/// Size in MiB of FSCAPP-BLOCKS in the layout for a disk of `layoutMiB`.
let private installedAppsMiB (layoutMiB: int64) =
    if layoutMiB = installedSmallMiB then 16L else 256L

let private installedAt pi (startMiB: int64) (sizeMiB: int64) =
    partStart64 pi = (startMiB <<< 11) && partLen64 pi = (sizeMiB <<< 11)

/// Whether one block of a GPT entry array names an installed-only partition.
let private installedNameIn (block: KPtr) (bytes: int) =
    let mutable found = false
    let mutable off = 0
    while off + 128 <= bytes && not found do
        let name = kAdd block ((off + 56) * 1<bytes>)
        found <- gptNameIs name "RBT-BOOT" = 1 || gptNameIs name "RBT-A" = 1 ||
                 gptNameIs name "RBT-B" = 1 || gptNameIs name "FSCPKG-BLOCKS-B" = 1 ||
                 gptNameIs name "RBT-STATE" = 1 || gptNameIs name "RBT-CAS" = 1
        off <- off + 128
    found

/// Look for installed-disk evidence on the media of a disk of an installed
/// size (exactly 723, 963 or 2435 MiB), without trusting GPT headers or CRCs: SCSI, virtio and USB disks are
/// never scanned, and a damaged table registers no partitions. Reads only.
/// A failed read proves nothing, so it counts as evidence.
let private installedMediaEvidence (d: int) =
    let reply = ringCreate 8
    if reply = 0 then true
    else
        let bs = bdevBlockSize d
        let last = bdevNumBlocks64 d - 1L
        let mutable found = false
        let mutable i = 0
        while i < 6 && not found do
            // 0-1: boot state records (lib/storage/BootState.fs), by byte offset.
            // 2-3 and 4-5: first blocks of the primary and backup entry arrays.
            let at = (65L <<< 20) + int64 i * 4096L
            let lba =
                if i < 2 then at / int64 bs
                elif i < 4 then int64 i
                else last - 32L + int64 (i - 4)
            let buf = bdevReadBlockBuf d lba reply
            if buf = 0 then found <- true
            else
                let block = bufAddrPtr buf
                found <-
                    if i < 2 then
                        kRd64 block (int (at - lba * int64 bs) * 1<bytes>) = 0x31544F4F42544252L // "RBTBOOT1"
                    else installedNameIn block bs
                bdevBufFree buf
            i <- i + 1
        ringFree reply
        found

/// Deliberately broader than installedDiskValid: a damaged or unscanned
/// installed disk still counts, for uniqueness and to refuse raw access.
/// Size alone is not evidence; it only selects disks whose media is checked.
/// May block on disk I/O, so call it from a process and without a lock.
let bdevInstalledDisk (d: int) =
    let mutable found = false
    let mutable slotA = false
    let mutable slotB = false
    let mutable pi = 0
    while pi < partCount && not found do
        if partDev pi = d then
            if installedAt pi 66L 256L then slotA <- true
            if installedAt pi 322L 256L then slotB <- true
            found <- not (kIsNull partNames) &&
                     (partNameMatches pi "RBT-BOOT" || partNameMatches pi "RBT-A" ||
                      partNameMatches pi "RBT-B" || partNameMatches pi "FSCPKG-BLOCKS-B" ||
                      partNameMatches pi "RBT-STATE" || partNameMatches pi "RBT-CAS")
        pi <- pi + 1
    found ||
    (installedLayoutMiB d <> 0L &&
     ((slotA && slotB) || installedMediaEvidence d))

let private installedBoot pi name =
    gptIsBasicData (kAdd (partEnt pi) 48<bytes>) = 1 && partNameMatches pi name

// Same type GUIDs as PackageStorage.isStore and AppStorage.isStore.
let private installedPackages pi name =
    partMatchesGpt pi name 0x5E0C7A31 0x4C836D2F 0x643B179A 0x5C0ED2F1

let private installedApps pi =
    partMatchesGpt pi "FSCAPP-BLOCKS" 0x31425041 0x4B544252 0x2B536981 0x37336148

/// Whether partition pi is exactly the 1-based installed GPT entry `index` of
/// the layout for a disk of `layoutMiB`.
let private installedEntryIs (layoutMiB: int64) pi index =
    if index = 1 then installedAt pi 1L 64L && gptIsEsp (kAdd (partEnt pi) 48<bytes>) = 1
    elif index = 2 then installedAt pi 65L 1L && installedBoot pi "RBT-BOOT"
    elif index = 3 then installedAt pi 66L 256L && installedBoot pi "RBT-A"
    elif index = 4 then installedAt pi 322L 256L && installedBoot pi "RBT-B"
    elif index = 5 then
        installedAt pi 578L 64L &&
        (if layoutMiB = installedCasMiB then installedBoot pi "RBT-STATE"
         else installedPackages pi "FSCPKG-BLOCKS")
    elif index = 6 then
        installedAt pi installedAppsStartMiB (installedAppsMiB layoutMiB) && installedApps pi
    elif index = 7 && layoutMiB = installedCasMiB then
        installedAt pi 898L 1536L && installedPackages pi "RBT-CAS"
    elif index = 7 then
        installedAt pi (installedAppsStartMiB + installedAppsMiB layoutMiB) 64L &&
        installedPackages pi "FSCPKG-BLOCKS-B"
    else false

let private partGptIndex pi = 1 + int (kRd64 (partEnt pi) 40<bytes>)

/// Logical role (1..7) of a partition on a dual-boot relocatable Version 2
/// disk (where non-RBT partitions such as LVM may precede the RBT-OS set).
/// Returns 0 for non-RBT partitions, -1 for an RBT-named partition with wrong
/// size or type GUID.
let private installedDualBootRole pi =
    if gptIsEsp (kAdd (partEnt pi) 48<bytes>) = 1 && partLen64 pi >= (64L <<< 11) then 1
    elif partNameMatches pi "RBT-BOOT" then
        if installedBoot pi "RBT-BOOT" && partLen64 pi = (1L <<< 11) then 2 else -1
    elif partNameMatches pi "RBT-A" then
        if installedBoot pi "RBT-A" && partLen64 pi = (256L <<< 11) then 3 else -1
    elif partNameMatches pi "RBT-B" then
        if installedBoot pi "RBT-B" && partLen64 pi = (256L <<< 11) then 4 else -1
    elif partNameMatches pi "RBT-STATE" then
        if installedBoot pi "RBT-STATE" && partLen64 pi = (64L <<< 11) then 5 else -1
    elif partNameMatches pi "FSCAPP-BLOCKS" then
        if installedApps pi && partLen64 pi = (256L <<< 11) then 6 else -1
    elif partNameMatches pi "RBT-CAS" then
        if installedPackages pi "RBT-CAS" && partLen64 pi = (1536L <<< 11) then 7 else -1
    else 0

// Every registry entry on a fixed-size installed disk must be one of the seven,
// each once. On larger dual-boot disks (>= 2435 MiB), require a unique complete
// Version 2 RBT-OS partition set (ESP + RBT-BOOT/A/B/STATE + FSCAPP-BLOCKS + RBT-CAS),
// ignoring unrelated partitions such as LVM or other OS volumes.
let private installedDiskValid d =
    let layoutMiB = installedLayoutMiB d
    if layoutMiB <> 0L then
        let mutable valid =
            bdevBlockSize d = 512 && bdevNumBlocks64 d = (layoutMiB <<< 11) &&
            bdevFlags d &&& BDEV_READ_ONLY = 0 && kRd64 (bdevEnt d) 104<bytes> = 1L
        let mutable seen = 0
        let mutable pi = 0
        while pi < partCount && valid do
            if partDev pi = d then
                let index = partGptIndex pi
                if installedEntryIs layoutMiB pi index && seen &&& (1 <<< index) = 0 then seen <- seen ||| (1 <<< index)
                else valid <- false
            pi <- pi + 1
        valid && seen = 0xFE
    else
        let mutable valid =
            bdevBlockSize d = 512 && bdevNumBlocks64 d >= (installedCasMiB <<< 11) &&
            bdevFlags d &&& BDEV_READ_ONLY = 0 && kRd64 (bdevEnt d) 104<bytes> = 1L
        let mutable seen = 0
        let mutable pi = 0
        while pi < partCount && valid do
            if partDev pi = d then
                let role = installedDualBootRole pi
                if role < 0 then valid <- false
                elif role = 1 then seen <- seen ||| 2
                elif role >= 2 then
                    if seen &&& (1 <<< role) = 0 then seen <- seen ||| (1 <<< role)
                    else valid <- false
            pi <- pi + 1
        valid && seen = 0xFE

/// Private writable handle on installed logical entry 2-7, or 0. Like
/// bdevOpenDedicated, this never changes the registry entry.
let internal bdevOpenInstalled (index: int) =
    if not bdevInstalledMode || index < 2 || index > installedEntries || partScanDone = 0 ||
       partCount >= partMax || bdevCount >= bdevMax || kIsNull partNames then 0
    else
        let mutable disk = -1
        let mutable d = 0
        while d < bdevCount && disk <> -2 do
            if bdevInstalledDisk d then disk <- if disk = -1 then d else -2
            d <- d + 1
        if disk < 0 || not (installedDiskValid disk) then 0
        else
            let isFixedLayout = installedLayoutMiB disk <> 0L
            let mutable found = -1
            let mutable pi = 0
            while pi < partCount && found < 0 do
                if partDev pi = disk then
                    let matches =
                        if isFixedLayout then partGptIndex pi = index
                        else installedDualBootRole pi = index
                    if matches then found <- pi
                pi <- pi + 1
            match bdevPartition found with
            | Some backing -> bdevOpenRoute { backing with Writable = true }
            | None -> 0

let bdevOpenReadGrant grants index =
    if index < 0 || index >= bdevReadGrantsCount grants then 0
    else bdevOpenRoute (bdevReadGrantAt grants index)

// The owner must have completed all requests and stopped using the handle.
// Clear its unique table entry before releasing its private resources.
let bdevClose (h: int) =
    if h > 0 then
        let lk = rtAreaGet ()
        rtLock lk
        let mutable page = bdevHandles
        let mutable index = h - 1
        if h > bdevHandleCount then page <- kptrNull
        while not (kIsNull page) && index >= bdevHandleSlots do
            page <- kRdPtr page 0<bytes>
            index <- index - bdevHandleSlots
        let mutable p = kptrNull
        if not (kIsNull page) then
            let off = (8 + index * 8) * 1<bytes>
            p <- kRdPtr page off
            kWrPtr page off kptrNull
        rtUnlock lk
        if not (kIsNull p) then
            ringFree (int (kRd64 p 32<bytes>))
            bdevBufFree (int (kRd64 p 40<bytes>))
            pageFreeK p

// Whole-device handle (raw, read-only) for scanning / boot-disk reads
let bdevOpenDev (d: int) (wr: int) =
    let pi = partAdd64 d 0L (bdevNumBlocks64 d) PART_OTHER wr 99
    if pi < 0 then 0 else bdevOpen pi

// Whole-device handle without adding an entry to partTab.
// Enforces BDEV_READ_ONLY regardless of the requested `writable` flag.
// Installed disks have no raw view in any boot mode, not even read-only.
let bdevOpenRaw (d: int) (writable: bool) =
    if d < 0 || d >= bdevCount || bdevInstalledDisk d then 0
    else
        let effWr = writable && ((bdevFlags d &&& BDEV_READ_ONLY) = 0)
        let backing : BdevPartition =
            { Queue = bdevQueue d
              Unit = bdevUnit d
              First = 0L
              Blocks = bdevNumBlocks64 d
              BlockBytes = bdevBlockSize d * 1<bytes>
              MaxTransfer = bdevMaxBlk d
              Writable = effWr }
        bdevOpenRoute backing

let hBlocks64 (h: int) = kRd64 (bdevHandlePtr h) 16<bytes>
let hBlocks (h: int) = int (hBlocks64 h)
let hBs (h: int) = int (kRd64 (bdevHandlePtr h) 48<bytes>)
let hSpb (h: int) = int (kRd64 (bdevHandlePtr h) 56<bytes>)
let hSectors64 (h: int) =
    let p = bdevHandlePtr h
    kRd64 p 16<bytes> * kRd64 p 56<bytes>
let hSectors (h: int) = int (hSectors64 h)
let hBounceBuf (h: int) = int (kRd64 (bdevHandlePtr h) 40<bytes>)
let hReply (h: int) = int (kRd64 (bdevHandlePtr h) 32<bytes>)

// Block I/O on partition-relative blocks into buffer `buf` at byte offset
// `boff`; splits by the driver's max transfer. Returns 0 or error.
let bdevIo64 (h: int) (rop: int) (blk: int64) (cnt: int) (buf: int) (boff: int) =
    let p = bdevHandlePtr h
    let blocks = kRd64 p 16<bytes>
    if blk < 0L || cnt < 0 || blk > blocks || int64 cnt > blocks - blk then BDEV_EBOUNDS
    elif rop = BDEV_WRITE && kRd64 p 24<bytes> <> 1L then BDEV_EROFS
    else
        let maxB = kRd32 p 88<bytes>
        let bs = hBs h
        let queue = kRd32 p 0<bytes>
        let unit = kRd32 p 4<bytes>
        let reply = int (kRd64 p 32<bytes>)
        let first = kRd64 p 8<bytes> + blk
        let mutable done_ = 0
        let mutable st = 0
        while done_ < cnt && st = 0 do
            let n = min (cnt - done_) maxB
            st <- bdevAwait reply (bdevEnqueueRoute queue unit rop (first + int64 done_) n buf (boff + done_ * bs) reply)
            done_ <- done_ + n
        if rop = BDEV_READ then kWr64 p 64<bytes> (kRd64 p 64<bytes> + int64 cnt)
        else kWr64 p 72<bytes> (kRd64 p 72<bytes> + int64 cnt)
        if st <> 0 then kWr64 p 80<bytes> (kRd64 p 80<bytes> + 1L)
        st

let bdevIo (h: int) (rop: int) (blk: int) (cnt: int) (buf: int) (boff: int) =
    bdevIo64 h rop (int64 blk) cnt buf boff

// WRITE acknowledges delivery to the device, which may cache it. FLUSH is
// a device-wide durability fence, not a partition-local cache operation.
let bdevStartFlush (h: int) =
    let p = bdevHandlePtr h
    if kRd64 p 24<bytes> <> 1L then BDEV_EROFS
    else bdevEnqueueRoute (kRd32 p 0<bytes>) (kRd32 p 4<bytes>) BDEV_FLUSH 0L 0 0 0 (int (kRd64 p 32<bytes>))

let bdevFlush (h: int) =
    bdevAwait (hReply h) (bdevStartFlush h)

// 512-byte sector emulation (FAT32/JFS view). dst/src: any address.
let bdevRead512K64 (h: int) (sec: int64) (dst: KPtr) =
    if sec < 0L then BDEV_EBOUNDS
    else
        let spb = int64 (hSpb h)
        let blk = sec / spb
        let off = int ((sec - blk * spb) * 512L)
        let st = bdevIo64 h BDEV_READ blk 1 (hBounceBuf h) 0
        if st = 0 then kCopy dst (kAdd (bufAddrPtr (hBounceBuf h)) (off * 1<bytes>)) 512<bytes>
        st

let bdevRead512K (h: int) (sec: int) (dst: KPtr) =
    bdevRead512K64 h (int64 sec) dst


let bdevWrite512K64 (h: int) (sec: int64) (src: KPtr) =
    if sec < 0L then BDEV_EBOUNDS
    else
        let spb = int64 (hSpb h)
        let blk = sec / spb
        let off = int ((sec - blk * spb) * 512L)
        let st = if spb = 1L then 0 else bdevIo64 h BDEV_READ blk 1 (hBounceBuf h) 0
        if st <> 0 then st
        else
            kCopy (kAdd (bufAddrPtr (hBounceBuf h)) (off * 1<bytes>)) src 512<bytes>
            bdevIo64 h BDEV_WRITE blk 1 (hBounceBuf h) 0

let bdevWrite512K (h: int) (sec: int) (src: KPtr) =
    bdevWrite512K64 h (int64 sec) src


// Multi-sector 512-unit I/O into a DMA buffer (fast path when aligned)
let bdevRead512N64 (h: int) (sec: int64) (n: int) (buf: int) (boff: int) =
    let spb = hSpb h
    let sectors = hSectors64 h
    if sec < 0L || n < 0 || sec > sectors || int64 n > sectors - sec then BDEV_EBOUNDS
    elif n > 0 && (bufIsContig buf <> 1 || boff < 0 || int64 boff + int64 n * 512L > int64 (bufCap buf)) then BDEV_EINVAL
    elif spb = 1 then bdevIo64 h BDEV_READ sec n buf boff
    elif sec % int64 spb = 0L && n % spb = 0 then bdevIo64 h BDEV_READ (sec / int64 spb) (n / spb) buf boff
    else
        let mutable st = 0
        let mutable i = 0
        while i < n && st = 0 do
            st <- bdevRead512K64 h (sec + int64 i) (kAdd (bufAddrPtr buf) ((boff + i * 512) * 1<bytes>))
            i <- i + 1
        st

let bdevRead512N (h: int) (sec: int) (n: int) (buf: int) (boff: int) =
    bdevRead512N64 h (int64 sec) n buf boff

let bdevWrite512N64 (h: int) (sec: int64) (n: int) (buf: int) (boff: int) =
    let spb = hSpb h
    let sectors = hSectors64 h
    if sec < 0L || n < 0 || sec > sectors || int64 n > sectors - sec then BDEV_EBOUNDS
    elif n > 0 && (bufIsContig buf <> 1 || boff < 0 || int64 boff + int64 n * 512L > int64 (bufCap buf)) then BDEV_EINVAL
    elif spb = 1 then bdevIo64 h BDEV_WRITE sec n buf boff
    elif sec % int64 spb = 0L && n % spb = 0 then bdevIo64 h BDEV_WRITE (sec / int64 spb) (n / spb) buf boff
    else
        let mutable st = 0
        let mutable i = 0
        while i < n && st = 0 do
            st <- bdevWrite512K64 h (sec + int64 i) (kAdd (bufAddrPtr buf) ((boff + i * 512) * 1<bytes>))
            i <- i + 1
        st

let bdevWrite512N (h: int) (sec: int) (n: int) (buf: int) (boff: int) =
    bdevWrite512N64 h (int64 sec) n buf boff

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
        let st = bdevRead512K h lba (msgPayloadK msg)
        if st = 0 then
            let _ = ringTryWriteWake respRing msg
            ()
        else
            msgRelease msg
            let _ = ringTryWriteWake respRing 0
            ()

// Control page (blk.fs): kind 1 = write  [lba:i32 @0][src:i64 @8]
//                       kind 2 = read-into [lba:i32 @16][dst:i64 @24]

// Every PCI function (boot table, all buses); calls f bus dev func classDword
let pciForEach (f: int -> int -> int -> int -> unit) =
    let mutable i = 0
    while i < pciCount () do
        f (int (pciBusOf i)) (int (pciDevOf i)) (int (pciFnOf i)) (pciEntRead32 i 8)
        i <- i + 1
