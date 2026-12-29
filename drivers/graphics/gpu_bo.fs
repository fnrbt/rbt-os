[<AutoOpen>]
module GpuBo

// ============================================================================
// GPU buffer objects and fences (track J3): device-agnostic layer.
// ============================================================================
// Our GEM / dma-buf.  Design note: trackJ3/DESIGN_BO.txt.
//
// * A BO is its own handle, (gen << 16) | idx, in a table outside every GC
//   heap.  Any native proc may read it; writes take boLock.  An entry holds
//   the owning device, a reference count, a placement (SYS / VRAM / ANY plus
//   CPU_ACCESS), the backing (SYS: one buf handle, ipc.fs), metadata
//   (tiling / stride / format / cache mode) and the implicit fences (last
//   write, last read).  On the iGPU every BO is a SYS buf; a discrete device
//   would back VRAM BOs itself (bo backing kind VRAM, offset in its heap).
// * CPU access goes through boCpuMap / boCpuUnmap (iGPU: the buf's identity
//   mapped address; a dGPU could map a BAR window or stage a copy).
// * Device addresses of SYS memory come from gpuDmaMap (identity today; an
//   IOMMU or bus offset later), never from raw physical addresses.
// * Fences are (timeline << 24) | (seqno & 0xFFFFFF): 31 bits, 0 = "already
//   signalled".  A timeline belongs to a device and has a breadcrumb dword the
//   device (or the CPU on error / reset) writes; gpuFenceDone is a
//   lock-free check any proc can make.  Seqnos are monotonic per timeline,
//   also across engine / GT resets.  A banned timeline (guilty context) marks
//   every fence from its ban point on as errored and signals them.

let gpuM32 = int 4294967295L    // low 32 bits under both int32 and the legacy compiler

// Addresses in a GT page-table domain are distinct from device DMA addresses.
[<Measure>] type gpuva
type GpuVa = int64<gpuva>
let gpuVaOf (raw: int64) : GpuVa = raw * 1L<gpuva>
let gpuVaAdd (va: GpuVa) (off: int<bytes>) : GpuVa = gpuVaOf (int64 va + int64 (int off))

// ---- placement / flags ----
let BO_SYS = 1
let BO_VRAM = 2
let BO_ANY = 3
let BO_CPU_ACCESS = 4
let BO_SCANOUT = 8          // may be scanned out: display-coherent (UC) caching
// ---- cache modes (iGPU PAT index semantics, i915 tgl_setup_private_ppat) ----
let BO_CACHE_WB = 0         // LLC-coherent with the CPU (snooped): default
let BO_CACHE_WC = 1
let BO_CACHE_WT = 2
let BO_CACHE_UC = 3         // display engine / non-coherent consumers
// ---- tiling ----
let BO_TILE_LINEAR = 0
let BO_TILE_X = 1
let BO_TILE_Y = 2

let boMax = 1024
let boEntSize = 128
// entry layout (bytes)
let boOGen = 0          // generation (low 16) | 1 << 16 = in use
let boORefs = 4
let boODev = 8
let boOPlace = 12       // placement | flags
let boOSize = 16        // bytes (int64)
let boOBuf = 24         // SYS backing: buf handle
let boOTiling = 28
let boOStride = 32
let boOFormat = 36
let boOCache = 40
let boOWFence = 44      // last-write fence
let boORFence = 48      // last-read fence
let boOCpuMaps = 52
let boOLmem = 56        // VRAM backing: byte offset in the device's LMEM (int64)
let boOCur = 64         // current backing: BO_SYS or BO_VRAM
let boOPins = 68        // GPU bindings (PPGTT/GGTT); pinned BOs never move
let boOExt = 72         // device-private word (e.g. virtio-gpu resource id)
let boOOwner = 76       // owning client capability id (0 = kernel/unscoped)
let boOVm = 80          // owning PPGTT/VMID domain id (0 = global/none)

let mutable boTable = kptrNull
let mutable boLock = kptrNull
let mutable gdTable = kptrNull
let mutable rpTable = kptrNull
let rpMax = 64
let rpRow = 32
let mutable boNextIdx = 1
let mutable boFreeIdx = 0      // free list head (idx; next in boOSize slot)
let mutable boLive = 0
let mutable boCreates = 0
let mutable boBad = 0

let boE (idx: int) : KPtr = kAdd boTable ((idx * boEntSize) * 1<bytes>)

// ============================================================================
// Devices and memory regions
// ============================================================================
// Each GPU registers once.  The generic layer knows, per device:
//   kind, flags (SYS coherency, LMEM present, LM bit needed in addresses),
//   the LMEM region: size, device base (DPA), CPU-visible BAR window
//   (phys/size, CPU address of the WC mapping), and the device's copy engine
//   (the owner proc's ops: copies for VRAM clears and migrations, fenced).
// Kinds: Intel iGPU (Gen12 GT, LLC, no LMEM), Intel dGPU (DG2: LMEM behind
// BAR2, SYS snooped over PCIe), virtio-gpu (SYS only, host resources), and a
// test carve-out (an LMEM-shaped region of system memory driven by the iGPU
// blitter, so the VRAM paths run before a discrete model exists).
let GPU_DEV_IGPU_INTEL = 1
let GPU_DEV_DGPU_INTEL = 2
let GPU_DEV_VIRTIO = 3
let GPU_DEV_TEST_LMEM = 4
let GPU_DF_SYS_COHERENT = 1   // CPU-cached SYS memory is coherent for the device
let GPU_DF_LMEM = 2           // has a local memory region
let GPU_DF_LM_ADDR = 4        // device addresses of LMEM carry gpuAddrLm
let gpuAddrLm = 1L <<< 60     // "this device address is LMEM" (PTE LM bit)
let LMEM_CHUNK = 65536        // allocation granule (DG2 needs 64K LMEM pages)

let gpuDevMax = 8
// Shared device rows live outside every process heap.
let gdRow = 80
let gdE (d: int) = kAdd gdTable ((d * gdRow) * 1<bytes>)
let gdKind d = kRd32 (gdE d) 0<bytes>
let gdSetKind d v = kWr32 (gdE d) 0<bytes> v
let gdFlags d = kRd32 (gdE d) 4<bytes>
let gdSetFlags d v = kWr32 (gdE d) 4<bytes> v
let gdCopyKind d = kRd32 (gdE d) 8<bytes>
let gdSetCopyKind d v = kWr32 (gdE d) 8<bytes> v
let gdOwner d = kRd32 (gdE d) 12<bytes>
let gdSetOwner d v = kWr32 (gdE d) 12<bytes> v
let gdLmemSize d = kRd64 (gdE d) 16<bytes>
let gdSetLmemSize d v = kWr64 (gdE d) 16<bytes> v
let gdLmemDpa d = dmaOfDevice (kRd64 (gdE d) 24<bytes>)
let gdSetLmemDpa d v = kWrDma (gdE d) 24<bytes> v
let gdBarPhys d = paddrOf (kRd64 (gdE d) 32<bytes>)
let gdSetBarPhys d v = kWr64 (gdE d) 32<bytes> (int64 v)
let gdBarSize d = kRd64 (gdE d) 40<bytes>
let gdSetBarSize d v = kWr64 (gdE d) 40<bytes> v
let gdBarVa d = kRdPtr (gdE d) 48<bytes>
let gdSetBarVa d v = kWrPtr (gdE d) 48<bytes> v
let gdLmemMap d = kRdPtr (gdE d) 56<bytes>
let gdSetLmemMap d v = kWrPtr (gdE d) 56<bytes> v
let gdLmemFree d = kRd64 (gdE d) 64<bytes>
let gdSetLmemFree d v = kWr64 (gdE d) 64<bytes> v

// Message passing only: device operations run only inside the device's
// engine owner proc (its own `ops`); every other proc asks that proc by ring
// message (gt_proc.fs) and gets a reply / fence back.  gpuDevIsOwner guards
// every path that needs the device.
let gpuDevSetOwner (d: int) (pid: int) = gdSetOwner (d) (pid + 1)
let gpuDevIsOwner (d: int) = if d > 0 && d < 8 && (gdOwner (d)) = int (selfPid ()) + 1 then 1 else 0
let mutable gpuDevN = 1                      // 0 = no device
let mutable gpuEvictions = 0
let mutable gpuMigrations = 0

// Device operations.  No stored hooks: the engine owner proc passes its own
// `ops` function into the calls that need the device (it runs in that proc,
// within the call; nothing is kept).  ops op dev a b c -> result:
//   GPU_OP_COPY  dev srcDevAddr dstDevAddr bytes -> fence (0 done, < 0 failed)
//   GPU_OP_CLEAR dev dstDevAddr unused bytes     -> fence (zero fill)
//   GPU_OP_WAIT  dev unused unused fence         -> 1 if retired within eviction budget
let GPU_OP_COPY = 1
let GPU_OP_CLEAR = 2
let GPU_OP_WAIT = 3

let gpuDevRegister (kind: int) (flags: int) : int =
    if gpuDevN >= gpuDevMax || kIsNull gdTable then 0
    else
    let d = gpuDevN
    gpuDevN <- gpuDevN + 1
    gdSetKind (d) (kind)
    gdSetFlags (d) (flags)
    d

let gpuDevOk (d: int) = if d > 0 && d < gpuDevN then 1 else 0
let gpuDevHasLmem (d: int) = if gpuDevOk d = 1 && ((gdFlags (d)) &&& GPU_DF_LMEM) <> 0 && not (kIsNull (gdLmemMap (d))) then 1 else 0
let gpuDevCoherent (d: int) = if gpuDevOk d = 1 && ((gdFlags (d)) &&& GPU_DF_SYS_COHERENT) <> 0 then 1 else 0

// LMEM region: `bytes` at device address dpa; the first barSize bytes are
// CPU visible at barVa (0 = no CPU access).  The bitmap lives in a buf.
let gpuDevSetLmem (d: int) (dpa: DmaAddr) (bytes: int64<bytes>) (barPhys: PAddr) (barSize: int64<bytes>) (barVa: KPtr) =
    let chunks = int (int64 bytes / int64 LMEM_CHUNK)
    let mb = (chunks + 7) / 8
    let h = if chunks > 0 && mb <= 2097152 then bufAlloc mb else 0
    if h <> 0 then
        let bitmap = bufAddrPtr h
        kZero bitmap (mb * 1<bytes>)
        gdSetLmemMap (d) (bitmap)
        gdSetLmemSize (d) (int64 chunks * int64 LMEM_CHUNK)
        gdSetLmemFree (d) (int64 chunks * int64 LMEM_CHUNK)
        gdSetLmemDpa (d) (dpa)
        gdSetBarPhys (d) (barPhys)
        gdSetBarSize (d) (int64 (if barSize > bytes then bytes else barSize))
        gdSetBarVa (d) (barVa)
        gdSetFlags (d) ((gdFlags (d)) ||| GPU_DF_LMEM)

let lmBit (d: int) (c: int) = (kRd8 (gdLmemMap (d)) ((c / 8) * 1<bytes>) >>> (c &&& 7)) &&& 1
let lmSet (d: int) (c: int) (v: int) =
    let off = (c / 8) * 1<bytes>
    let m = 1 <<< (c &&& 7)
    let old = kRd8 (gdLmemMap (d)) off
    kWr8 (gdLmemMap (d)) off (if v = 1 then old ||| m else old &&& (255 - m))

// First fit of n free chunks in [lo, hi); returns the first chunk or -1.
let lmFind (d: int) (n: int) (lo: int) (hi: int) =
    let mutable run = 0
    let mutable c = lo
    let mutable found = -1
    while found < 0 && c < hi do
        if lmBit d c = 0 then run <- run + 1 else run <- 0
        if run = n then found <- c - n + 1
        c <- c + 1
    found

// Allocate LMEM: CPU_ACCESS BOs from the CPU-visible window, the others from
// above it first (keep the small BAR for those that need it).  Returns the
// byte offset or -1.
let gpuLmemAlloc (d: int) (bytes: int) (cpu: int) =
    if gpuDevHasLmem d = 0 then -1L<bytes>
    else
    let n = (bytes + LMEM_CHUNK - 1) / LMEM_CHUNK
    let total = int ((gdLmemSize (d)) / int64 LMEM_CHUNK)
    let vis = int ((gdBarSize (d)) / int64 LMEM_CHUNK)
    spinLockK boLock
    let mutable c = -1
    if cpu = 1 then c <- lmFind d n 0 vis
    else
        c <- lmFind d n vis total
        if c < 0 then c <- lmFind d n 0 vis
    if c >= 0 then
        let mutable i = 0
        while i < n do
            lmSet d (c + i) 1
            i <- i + 1
        gdSetLmemFree (d) ((gdLmemFree (d)) - int64 n * int64 LMEM_CHUNK)
    spinUnlockK boLock
    if c < 0 then -1L<bytes> else (int64 c * int64 LMEM_CHUNK) * 1L<bytes>

let gpuLmemFree (d: int) (off: int64<bytes>) (bytes: int) =
    if gpuDevHasLmem d = 1 && off >= 0L<bytes> then
        let n = (bytes + LMEM_CHUNK - 1) / LMEM_CHUNK
        spinLockK boLock
        let mutable i = 0
        while i < n do
            lmSet d (int (int64 off / int64 LMEM_CHUNK) + i) 0
            i <- i + 1
        gdSetLmemFree (d) ((gdLmemFree (d)) + int64 n * int64 LMEM_CHUNK)
        spinUnlockK boLock

// Device address of LMEM offset `off`.
let gpuLmemAddr (d: int) (off: int64<bytes>) : DmaAddr =
    dmaOfDevice ((dmaRaw (gdLmemDpa (d)) + int64 off) ||| (if ((gdFlags (d)) &&& GPU_DF_LM_ADDR) <> 0 then gpuAddrLm else 0L))

let boInit () =
    if kIsNull boTable then
        let tableBytes = boMax * boEntSize
        let deviceBytes = gpuDevMax * gdRow
        let total = tableBytes + deviceBytes + rpMax * rpRow
        let h = bufAlloc total
        if h <> 0 then
            let a = bufAddrPtr h
            kZero a (total * 1<bytes>)
            boLock <- a           // entry 0 is never a BO: its first qword is the lock
            gdTable <- kAdd a (tableBytes * 1<bytes>)
            rpTable <- kAdd gdTable (deviceBytes * 1<bytes>)
            boTable <- a

// Entry address of a live handle, or 0.
let boCheck (bo: int) : KPtr =
    if kIsNull boTable || bo <= 0 then kptrNull
    else
    let idx = bo &&& 0xFFFF
    let gen = (bo >>> 16) &&& 0x7FFF
    if idx <= 0 || idx >= boMax then kptrNull
    else
    let e = boE idx
    let g = kRd32 e (boOGen * 1<bytes>)
    if (g &&& 0x10000) = 0 || (g &&& 0x7FFF) <> gen then kptrNull else e

let boBadHandle () =
    boBad <- boBad + 1
    0

let boTakeIdx () : int =
    if boFreeIdx <> 0 then
        let idx = boFreeIdx
        boFreeIdx <- kRd32 (boE idx) (boOSize * 1<bytes>)
        idx
    elif boNextIdx < boMax then
        let idx = boNextIdx
        boNextIdx <- boNextIdx + 1
        idx
    else 0

// Wrap a SYS buf (one reference transferred to the BO).
let boFromBuf (dev: int) (bufH: int) (place: int) : int =
    if kIsNull boTable || bufValid bufH = 0 then 0
    else
    spinLockK boLock
    let idx = boTakeIdx ()
    let mutable bo = 0
    if idx <> 0 then
        let e = boE idx
        let gen = ((kRd32 e (boOGen * 1<bytes>) &&& 0x7FFF) + 1) &&& 0x7FFF
        let gen1 = if gen = 0 then 1 else gen
        kZero e (boEntSize * 1<bytes>)
        kWr32 e (boORefs * 1<bytes>) 1
        kWr32 e (boODev * 1<bytes>) dev
        kWr32 e (boOPlace * 1<bytes>) place
        kWr64 e (boOSize * 1<bytes>) (int64 ((bufCap bufH)))
        kWr32 e (boOBuf * 1<bytes>) bufH
        kWr32 e (boOCur * 1<bytes>) BO_SYS
        kWr32 e (boOCache * 1<bytes>) (if (place &&& BO_SCANOUT) <> 0 then BO_CACHE_UC else BO_CACHE_WB)
        kWr32 e (boOGen * 1<bytes>) (0x10000 ||| gen1)
        boLive <- boLive + 1
        boCreates <- boCreates + 1
        bo <- (gen1 <<< 16) ||| idx
    spinUnlockK boLock
    bo

// New zeroed SYS BO (bufs are not zeroed by M's pool: stale contents must
// never reach another proc or the GPU).
let boCreateSys (dev: int) (bytes: int) (place: int) : int =
    let h = bufAlloc bytes
    if h = 0 then 0
    else
    bufFill h 0 (bufCap h) 0
    let bo = boFromBuf dev h place
    if bo = 0 then bufRelease h
    bo

// Clear LMEM: through the BAR when CPU visible, else the device's engine.
// Returns a fence (0 = done).
let gpuLmemClear (ops: int -> int -> DmaAddr -> DmaAddr -> int -> int) (d: int) (off: int64<bytes>) (bytes: int) =
    if not (kIsNull (gdBarVa (d))) && int64 off + int64 bytes <= (gdBarSize (d)) then
        kZero (kAddL (gdBarVa (d)) off) (bytes * 1<bytes>)
        cpuSfence ()
        0
    else ops GPU_OP_CLEAR d (gpuLmemAddr d off) (dmaOfDevice 0L) bytes

// New VRAM BO; 0 if LMEM is full (the caller may evict or fall back).
let boCreateVram (ops: int -> int -> DmaAddr -> DmaAddr -> int -> int) (dev: int) (bytes: int) (place: int) : int =
    let sz = ((bytes + LMEM_CHUNK - 1) / LMEM_CHUNK) * LMEM_CHUNK
    let off = gpuLmemAlloc dev sz (if (place &&& BO_CPU_ACCESS) <> 0 then 1 else 0)
    if off < 0L<bytes> then 0
    else
    let f = gpuLmemClear ops dev off sz
    if f < 0 then
        gpuLmemFree dev off sz
        0
    else
    spinLockK boLock
    let idx = boTakeIdx ()
    let mutable bo = 0
    if idx <> 0 then
        let e = boE idx
        let gen = ((kRd32 e (boOGen * 1<bytes>) &&& 0x7FFF) + 1) &&& 0x7FFF
        let gen1 = if gen = 0 then 1 else gen
        kZero e (boEntSize * 1<bytes>)
        kWr32 e (boORefs * 1<bytes>) 1
        kWr32 e (boODev * 1<bytes>) dev
        kWr32 e (boOPlace * 1<bytes>) place
        kWr64 e (boOSize * 1<bytes>) (int64 (sz))
        kWr64 e (boOLmem * 1<bytes>) (int64 (off))
        kWr32 e (boOCur * 1<bytes>) BO_VRAM
        kWr32 e (boOCache * 1<bytes>) BO_CACHE_WC
        kWr32 e (boOWFence * 1<bytes>) f
        kWr32 e (boOGen * 1<bytes>) (0x10000 ||| gen1)
        boLive <- boLive + 1
        boCreates <- boCreates + 1
        bo <- (gen1 <<< 16) ||| idx
    spinUnlockK boLock
    if bo = 0 then gpuLmemFree dev off sz
    bo


// Wrap a buf the caller holds a reference to (the BO takes its own).
let boImport (dev: int) (bufH: int) (place: int) : int =
    if bufValid bufH = 0 then 0
    else
    bufRetain bufH
    let bo = boFromBuf dev bufH place
    if bo = 0 then bufRelease bufH
    bo

let boRetain (bo: int) =
    let e = boCheck bo
    if not (kIsNull e) then
        spinLockK boLock
        kWr32 e (boORefs * 1<bytes>) (kRd32 e (boORefs * 1<bytes>) + 1)
        spinUnlockK boLock

let boRelease (bo: int) =
    let e = boCheck bo
    if kIsNull e then boBad <- boBad + 1
    else
    spinLockK boLock
    let r = kRd32 e (boORefs * 1<bytes>) - 1
    let mutable freeBuf = 0
    let mutable freeLm = -1L<bytes>
    let dev = kRd32 e (boODev * 1<bytes>)
    let sz = int (kRd64 e (boOSize * 1<bytes>))
    if r > 0 then kWr32 e (boORefs * 1<bytes>) r
    else
        if kRd32 e (boOCur * 1<bytes>) = BO_VRAM then freeLm <- kRd64 e (boOLmem * 1<bytes>) * 1L<bytes>
        else freeBuf <- kRd32 e (boOBuf * 1<bytes>)
        kWr32 e (boOGen * 1<bytes>) (kRd32 e (boOGen * 1<bytes>) &&& 0x7FFF)
        kWr32 e (boOSize * 1<bytes>) boFreeIdx
        boFreeIdx <- bo &&& 0xFFFF
        boLive <- boLive - 1
    spinUnlockK boLock
    if freeBuf <> 0 then bufRelease freeBuf
    if freeLm >= 0L<bytes> then gpuLmemFree dev freeLm sz

let boValid (bo: int) = if not (kIsNull (boCheck bo)) then 1 else 0
let boField (bo: int) (off: int) =
    let e = boCheck bo
    if kIsNull e then 0 else kRd32 e (off * 1<bytes>)
let boSetField (bo: int) (off: int) (v: int) =
    let e = boCheck bo
    if not (kIsNull e) then kWr32 e (off * 1<bytes>) v
let boSize (bo: int) =
    let e = boCheck bo
    if kIsNull e then 0 else int (kRd64 e (boOSize * 1<bytes>))
let boBuf (bo: int) = boField bo boOBuf
let boDev (bo: int) = boField bo boODev
let boRefs (bo: int) = boField bo boORefs
let boCache (bo: int) = boField bo boOCache
let boSetMeta (bo: int) (tiling: int) (stride: int) (format: int) =
    boSetField bo boOTiling tiling
    boSetField bo boOStride stride
    boSetField bo boOFormat format
let boTiling (bo: int) = boField bo boOTiling
let boStride (bo: int) = boField bo boOStride
let boSetOwner (bo: int) (owner: int) (vm: int) =
    boSetField bo boOOwner owner
    boSetField bo boOVm vm
let boOwner (bo: int) = boField bo boOOwner
let boVm (bo: int) = boField bo boOVm
let boCheckOwned (bo: int) (owner: int) (vm: int) =
    if owner <= 0 || boValid bo = 0 then 0
    elif boOwner bo <> owner then 0
    elif vm > 0 && boVm bo <> vm then 0
    else 1

let boIsVram (bo: int) = if boField bo boOCur = BO_VRAM then 1 else 0
let boLmemOff (bo: int) =
    let e = boCheck bo
    if kIsNull e then -1L<bytes> else kRd64 e (boOLmem * 1<bytes>) * 1L<bytes>

// CPU address of a BO's backing, or 0: SYS = the identity-mapped buf; VRAM =
// the WC BAR window when the BO lies in the CPU-visible part, else 0 (the
// caller migrates it to SYS first: boMigrate).
let boCpuAddrOf (e: KPtr) : KPtr =
    if kRd32 e (boOCur * 1<bytes>) <> BO_VRAM then bufAddrPtr (kRd32 e (boOBuf * 1<bytes>))
    else
    let d = kRd32 e (boODev * 1<bytes>)
    let off = kRd64 e (boOLmem * 1<bytes>)
    if not (kIsNull (gdBarVa (d))) && off + kRd64 e (boOSize * 1<bytes>) <= (gdBarSize (d)) then
        kAddL (gdBarVa (d)) (off * 1L<bytes>)
    else kptrNull

let boCpuMap (bo: int) : KPtr =
    let e = boCheck bo
    if kIsNull e then
        boBad <- boBad + 1
        kptrNull
    else
    let a = boCpuAddrOf e
    if not (kIsNull a) then kWr32 e (boOCpuMaps * 1<bytes>) (kRd32 e (boOCpuMaps * 1<bytes>) + 1)
    a

let boCpuUnmap (bo: int) =
    let e = boCheck bo
    if not (kIsNull e) then
        let n = kRd32 e (boOCpuMaps * 1<bytes>)
        if n > 0 then kWr32 e (boOCpuMaps * 1<bytes>) (n - 1)

// Coherency (i915 rules).  Call after CPU writes, before the GPU reads:
// SYS on a snooping device (LLC iGPU, PCIe-snooped dGPU) with a WB cache
// mode needs nothing; UC/WC targets or a non-coherent device need the lines
// flushed; VRAM through the WC BAR needs the write-combining buffers drained.
let boCpuFlush (bo: int) =
    let e = boCheck bo
    if not (kIsNull e) then
        let d = kRd32 e (boODev * 1<bytes>)
        if kRd32 e (boOCur * 1<bytes>) = BO_VRAM then cpuSfence ()
        elif gpuDevCoherent d = 0 || kRd32 e (boOCache * 1<bytes>) <> BO_CACHE_WB then
            let h = kRd32 e (boOBuf * 1<bytes>)
            let a = bufAddrPtr h
            kFlushRange a (bufCap h * 1<bytes>)
            kFlushFence ()

// Device (DMA) address of SYS memory: identity today (no IOMMU, no bus
// offset); per device so an IOMMU domain can slot in.
let gpuDmaMap (dev: int) (address: KPtr) : DmaAddr = dmaOfKva address
let boDmaAddr (bo: int) (off: int<bytes>) : DmaAddr =
    let e = boCheck bo
    if kIsNull e then dmaOfDevice 0L
    else
    let d = kRd32 e (boODev * 1<bytes>)
    if kRd32 e (boOCur * 1<bytes>) = BO_VRAM then gpuLmemAddr d ((kRd64 e (boOLmem * 1<bytes>) + int64 (int off)) * 1L<bytes>)
    else gpuDmaMap d (kAdd (bufAddrPtr (kRd32 e (boOBuf * 1<bytes>))) off)

// GPU bindings pin a BO in place (no migration / eviction while mapped).
let boPin (bo: int) = boSetField bo boOPins (boField bo boOPins + 1)
let boUnpin (bo: int) =
    let n = boField bo boOPins
    if n > 0 then boSetField bo boOPins (n - 1)

// ============================================================================
// Fences
// ============================================================================
let fenceTlMax = 128
let fenceTlEnt = 32
// timeline entry: +0 breadcrumb address (int64), +8 dev, +12 next seqno (24
// bit), +16 banned (0/1), +20 ban-from seqno, +24 in use
let mutable fenceTl = kptrNull
let mutable fenceTlNext = 1
let mutable fenceErrors = 0

// Entry zero is not a timeline. Use it for a generation and waiter bitmap.
// Only the GT owner publishes, after checking faults and making the CPU
// breadcrumb visible. An MSI alone can precede this publication.
let gpuFenceEpoch () =
    if kIsNull fenceTl then 0L else kRd64 fenceTl 8<bytes>

let gpuFenceEvent epoch = WatchChanged(fenceTl, epoch)

let gpuFenceChanged () =
    if not (kIsNull fenceTl) then
        kWr64 fenceTl 8<bytes> (gpuFenceEpoch () + 1L)
        rtWatchWake fenceTl

let fenceInit () =
    if kIsNull fenceTl then
        if rtWatchBytes > fenceTlEnt * 1<bytes> then failwith "GPU: fence watch exceeds timeline slot"
        let h = bufAlloc (fenceTlMax * fenceTlEnt)
        if h <> 0 then
            fenceTl <- bufAddrPtr h
            kZero fenceTl ((fenceTlMax * fenceTlEnt) * 1<bytes>)

let fenceTlE (tl: int) = kAdd fenceTl ((tl * fenceTlEnt) * 1<bytes>)

// New timeline whose breadcrumb lives at `bcAddr` (CPU address, the device
// writes it).  Returns the timeline id (1..127) or 0.
let fenceTimelineNew (dev: int) (bcAddr: KPtr) : int =
    if kIsNull fenceTl || fenceTlNext >= fenceTlMax then 0
    else
    let tl = fenceTlNext
    fenceTlNext <- fenceTlNext + 1
    let e = fenceTlE tl
    kWrPtr e 0<bytes> bcAddr
    kWr32 e 8<bytes> dev
    kWr32 e 12<bytes> 0
    kWr32 e 16<bytes> 0
    kWr32 e 24<bytes> 1
    kWr32 bcAddr 0<bytes> 0
    tl

// Next fence on a timeline (the device writes its seqno when done).
let fenceNext (tl: int) : int =
    let e = fenceTlE tl
    let s = (kRd32 e 12<bytes> + 1) &&& 0xFFFFFF
    let s1 = if s = 0 then 1 else s
    kWr32 e 12<bytes> s1
    (tl <<< 24) ||| s1

let fenceSeq (f: int) = f &&& 0xFFFFFF
let fenceTimeline (f: int) = (f >>> 24) &&& 0x7F
let fenceTlCurrent (tl: int) = kRd32 (kRdPtr (fenceTlE tl) 0<bytes>) 0<bytes> &&& 0xFFFFFF
let fenceTlLast (tl: int) = kRd32 (fenceTlE tl) 12<bytes>

// a is at or after b on a 24-bit wrapping counter.
let fenceSeqGe (a: int) (b: int) = if ((a - b) &&& 0xFFFFFF) < 0x800000 then 1 else 0

let gpuFenceDone (f: int) : int =
    if f = 0 || kIsNull fenceTl then 1
    else
    let tl = fenceTimeline f
    if tl <= 0 || tl >= fenceTlNext then 1
    else fenceSeqGe (fenceTlCurrent tl) (fenceSeq f)

// 1 if the fence signalled because its context was banned (hang / fault).
let gpuFenceError (f: int) : int =
    if f = 0 || kIsNull fenceTl then 0
    else
    let tl = fenceTimeline f
    if tl <= 0 || tl >= fenceTlNext then 0
    else
    let e = fenceTlE tl
    if kRd32 e 16<bytes> = 0 then 0
    else fenceSeqGe (fenceSeq f) (kRd32 e 20<bytes>)

// Ban: every fence from `fromSeq` on errors; all issued ones signal now.
let fenceTimelineBan (tl: int) (fromSeq: int) =
    let e = fenceTlE tl
    if kRd32 e 16<bytes> = 0 then
        kWr32 e 16<bytes> 1
        kWr32 e 20<bytes> fromSeq
    fenceErrors <- fenceErrors + 1
    kWr32 (kRdPtr e 0<bytes>) 0<bytes> (kRd32 e 12<bytes>)
    gpuFenceChanged ()

// Only for a private timeline after its failed jobs and waiters have retired.
let fenceTimelineResume (tl: int) =
    kWr32 (fenceTlE tl) 16<bytes> 0

// Signal (CPU side) everything issued so far, without an error: used after an
// engine reset for innocent contexts whose work completed but whose breadcrumb
// write was lost.  Never moves backwards.
let fenceTimelineSignalTo (tl: int) (seq: int) =
    let bc = kRdPtr (fenceTlE tl) 0<bytes>
    let previous = kRd32 bc 0<bytes>
    if seq <> previous && fenceSeqGe seq previous = 1 then
        kWr32 bc 0<bytes> seq
        gpuFenceChanged ()

// ============================================================================
// Migration and eviction (fence-aware)
// ============================================================================
// boMigrate moves an idle, unpinned, CPU-unmapped BO between SYS and VRAM with
// the device's copy engine.  The new backing is live at once; the BO's write
// fence becomes the copy fence (every later user orders behind it), and the
// old backing is freed when that fence signals (gpuBoReap).  Returns 1 moved
// (or already there), 0 busy / no space (retry later), -1 bad handle.
let rpE i = kAdd rpTable ((i * rpRow) * 1<bytes>)
let rpKind i = kRd32 (rpE i) 0<bytes>
let rpSetKind i v = kWr32 (rpE i) 0<bytes> v
let rpDev i = kRd32 (rpE i) 4<bytes>
let rpSetDev i v = kWr32 (rpE i) 4<bytes> v
let rpVal i = kRd64 (rpE i) 8<bytes>
let rpSetVal i v = kWr64 (rpE i) 8<bytes> v
let rpSize i = kRd32 (rpE i) 16<bytes>
let rpSetSize i v = kWr32 (rpE i) 16<bytes> v
let rpFence i = kRd32 (rpE i) 20<bytes>
let rpSetFence i v = kWr32 (rpE i) 20<bytes> v
let mutable rpN = 0

let gpuBoReap () =
    let mutable i = 0
    while i < rpN do
        if gpuFenceDone (rpFence (i)) = 1 then
            if (rpKind (i)) = 1 then bufRelease (int (rpVal (i)))
            else gpuLmemFree (rpDev (i)) (rpVal (i) * 1L<bytes>) (rpSize (i))
            rpN <- rpN - 1
            rpSetKind (i) ((rpKind (rpN)))
            rpSetDev (i) ((rpDev (rpN)))
            rpSetVal (i) ((rpVal (rpN)))
            rpSetSize (i) ((rpSize (rpN)))
            rpSetFence (i) ((rpFence (rpN)))
        else i <- i + 1

let gpuBoDefer (kind: int) (dev: int) (v: int64) (size: int) (f: int) =
    rpSetKind (rpN) (kind)
    rpSetDev (rpN) (dev)
    rpSetVal (rpN) (v)
    rpSetSize (rpN) (size)
    rpSetFence (rpN) (f)
    rpN <- rpN + 1
    gpuBoReap ()

let boIdle (e: KPtr) =
    if kRd32 e (boOPins * 1<bytes>) = 0 && kRd32 e (boOCpuMaps * 1<bytes>) = 0
       && gpuFenceDone (kRd32 e (boOWFence * 1<bytes>)) = 1
       && gpuFenceDone (kRd32 e (boORFence * 1<bytes>)) = 1 then 1 else 0

let boMigrateToVram (ops: int -> int -> DmaAddr -> DmaAddr -> int -> int) (e: KPtr) =
    let d = kRd32 e (boODev * 1<bytes>)
    let sz = int (kRd64 e (boOSize * 1<bytes>))
    let cpu = if (kRd32 e (boOPlace * 1<bytes>) &&& BO_CPU_ACCESS) <> 0 then 1 else 0
    let off = gpuLmemAlloc d sz cpu
    if off < 0L<bytes> then 0
    else
    let h = kRd32 e (boOBuf * 1<bytes>)
    let f = ops GPU_OP_COPY d (gpuDmaMap d (bufAddrPtr h)) (gpuLmemAddr d off) sz
    if f < 0 then
        gpuLmemFree d off sz
        0
    else
    kWr64 e (boOLmem * 1<bytes>) (int64 (off))
    kWr32 e (boOBuf * 1<bytes>) 0
    kWr32 e (boOCur * 1<bytes>) BO_VRAM
    kWr32 e (boOWFence * 1<bytes>) f
    gpuBoDefer 1 d (int64 h) sz f
    gpuMigrations <- gpuMigrations + 1
    1

let boMigrateToSys (ops: int -> int -> DmaAddr -> DmaAddr -> int -> int) (e: KPtr) =
    let d = kRd32 e (boODev * 1<bytes>)
    let sz = int (kRd64 e (boOSize * 1<bytes>))
    let h = if sz <= 2097152 then bufAlloc sz else 0
    if h = 0 then 0
    else
    let off = kRd64 e (boOLmem * 1<bytes>) * 1L<bytes>
    let f = ops GPU_OP_COPY d (gpuLmemAddr d off) (gpuDmaMap d (bufAddrPtr h)) sz
    if f < 0 then
        bufRelease h
        0
    else
    kWr32 e (boOBuf * 1<bytes>) h
    kWr64 e (boOLmem * 1<bytes>) (int64 (0))
    kWr32 e (boOCur * 1<bytes>) BO_SYS
    kWr32 e (boOCache * 1<bytes>) BO_CACHE_WB
    kWr32 e (boOWFence * 1<bytes>) f
    gpuBoDefer 2 d (int64 off) sz f
    gpuMigrations <- gpuMigrations + 1
    1

let boMigrate (ops: int -> int -> DmaAddr -> DmaAddr -> int -> int) (bo: int) (target: int) =
    let e = boCheck bo
    if kIsNull e then -1
    elif gpuDevIsOwner (kRd32 e (boODev * 1<bytes>)) = 0 then -1   // GT_BO_MIGRATE msg
    elif kRd32 e (boOCur * 1<bytes>) = target then 1
    elif boIdle e = 0 || rpN >= rpMax then 0
    elif target = BO_VRAM && gpuDevHasLmem (kRd32 e (boODev * 1<bytes>)) = 0 then 0
    elif target = BO_VRAM then boMigrateToVram ops e
    else boMigrateToSys ops e

// Default eviction: move idle ANY/SYS-allowed VRAM BOs of `dev` to SYS until
// `bytes` of LMEM are free again; waits (bounded, 50 ms) for the copies.
// Returns the bytes evicted.
let boEvictable (e: KPtr) (dev: int) =
    if (kRd32 e (boOGen * 1<bytes>) &&& 0x10000) = 0 || kRd32 e (boODev * 1<bytes>) <> dev then 0
    elif kRd32 e (boOCur * 1<bytes>) <> BO_VRAM || (kRd32 e (boOPlace * 1<bytes>) &&& BO_SYS) = 0 then 0
    else boIdle e

let boEvictOne (ops: int -> int -> DmaAddr -> DmaAddr -> int -> int) (e: KPtr) (dev: int) =
    if boEvictable e dev = 0 || rpN >= rpMax then 0
    elif boMigrateToSys ops e = 1 then int (kRd64 e (boOSize * 1<bytes>))
    else 0

let boEvict (ops: int -> int -> DmaAddr -> DmaAddr -> int -> int) (dev: int) (bytes: int) =
    let mutable got = 0
    let mutable last = 0
    let mutable idx = 1
    while got < bytes && idx < boNextIdx do
        let e = boE idx
        let n = boEvictOne ops e dev
        if n > 0 then
            got <- got + n
            last <- kRd32 e (boOWFence * 1<bytes>)
        idx <- idx + 1
    if gpuFenceDone last = 0 then
        ops GPU_OP_WAIT dev (dmaOfDevice 0L) (dmaOfDevice 0L) last |> ignore
    gpuBoReap ()
    if got > 0 then gpuEvictions <- gpuEvictions + 1
    if gpuFenceDone last = 1 then got else 0

// Run once, in kernel context (PID 0): the hook closure must live in the
// kernel heap, never in a proc's moving GC heap.
// Placement: VRAM only, SYS only, or ANY (VRAM first when the device has
// LMEM; SYS when it is full).  On a device without LMEM, VRAM == SYS.
let boCreate (ops: int -> int -> DmaAddr -> DmaAddr -> int -> int) (dev: int) (bytes: int) (place: int) : int =
    let want = place &&& BO_ANY
    if gpuDevHasLmem dev = 0 || want = BO_SYS then boCreateSys dev bytes place
    elif gpuDevIsOwner dev = 0 then 0         // VRAM: only the owner proc (BO_NEW msg)
    else
    let mutable bo = boCreateVram ops dev bytes place
    if bo = 0 && boEvict ops dev bytes > 0 then bo <- boCreateVram ops dev bytes place
    if bo = 0 && want = BO_ANY then bo <- boCreateSys dev bytes place
    bo

let gpuBoInit () =
    if kIsNull boTable then
        boInit ()
        fenceInit ()

