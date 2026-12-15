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

let gpuM32 = (1 <<< 32) - 1    // low 32 bits mask (hex >= 0x80000000 does not parse)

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
let boOChunks = 76      // SYS BOs > 2 MiB: buf handle of the chunk handle list (int32 each)
let boChunkBytes = 2097152   // largest buf (M's pool: 512 pages)

let mutable boTable = 0
let mutable boLock = 0
let mutable boNextIdx = 1
let mutable boFreeIdx = 0      // free list head (idx; next in boOSize slot)
let mutable boLive = 0
let mutable boCreates = 0
let mutable boBad = 0

let boE (idx: int) = boTable + idx * boEntSize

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
let gpuAddrLm = 1 <<< 60      // "this device address is LMEM" (PTE LM bit)
let LMEM_CHUNK = 65536        // allocation granule (DG2 needs 64K LMEM pages)

let gpuDevMax = 8
let gdKind : int[] = Array.zeroCreate 8
let gdFlags : int[] = Array.zeroCreate 8
let gdLmemSize : int[] = Array.zeroCreate 8
let gdLmemDpa : int[] = Array.zeroCreate 8
let gdBarPhys : int[] = Array.zeroCreate 8
let gdBarSize : int[] = Array.zeroCreate 8   // CPU-visible part of LMEM
let gdBarVa : int[] = Array.zeroCreate 8     // CPU address of the BAR mapping (WC)
let gdLmemMap : int[] = Array.zeroCreate 8   // chunk bitmap (buf address)
let gdLmemFree : int[] = Array.zeroCreate 8  // free bytes
let gdCopyKind : int[] = Array.zeroCreate 8  // which engine backend copies for it
let gdOwner : int[] = Array.zeroCreate 8     // pid of the engine owner proc (+1; 0 = none)

// Message passing only: device operations run only inside the device's
// engine owner proc (its own `ops`); every other proc asks that proc by ring
// message (gt_proc.fs) and gets a reply / fence back.  gpuDevIsOwner guards
// every path that needs the device.
let gpuDevSetOwner (d: int) (pid: int) = gdOwner.[d] <- pid + 1
let gpuDevIsOwner (d: int) = if d > 0 && d < 8 && gdOwner.[d] = getMyPid () + 1 then 1 else 0
let mutable gpuDevN = 1                      // 0 = no device
let mutable gpuEvictions = 0
let mutable gpuMigrations = 0

// Device operations.  No stored hooks: the engine owner proc passes its own
// `ops` function into the calls that need the device (it runs in that proc,
// within the call; nothing is kept).  ops op dev a b c -> result:
//   GPU_OP_COPY  dev srcDevAddr dstDevAddr bytes -> fence (0 done, < 0 failed)
//   GPU_OP_CLEAR dev dstDevAddr bytes value      -> fence
//   GPU_OP_POLL  dev 0 0 0                       -> 0 (service the engines)
let GPU_OP_COPY = 1
let GPU_OP_CLEAR = 2
let GPU_OP_POLL = 3

let gpuDevRegister (kind: int) (flags: int) : int =
    if gpuDevN >= gpuDevMax then 0
    else
    let d = gpuDevN
    gpuDevN <- gpuDevN + 1
    gdKind.[d] <- kind
    gdFlags.[d] <- flags
    d

let gpuDevOk (d: int) = if d > 0 && d < gpuDevN then 1 else 0
let gpuDevHasLmem (d: int) = if gpuDevOk d = 1 && (gdFlags.[d] &&& GPU_DF_LMEM) <> 0 && gdLmemMap.[d] <> 0 then 1 else 0
let gpuDevCoherent (d: int) = if gpuDevOk d = 1 && (gdFlags.[d] &&& GPU_DF_SYS_COHERENT) <> 0 then 1 else 0

// LMEM region: `bytes` at device address dpa; the first barSize bytes are
// CPU visible at barVa (0 = no CPU access).  The bitmap lives in a buf.
let gpuDevSetLmem (d: int) (dpa: int) (bytes: int) (barPhys: int) (barSize: int) (barVa: int) =
    let chunks = bytes / LMEM_CHUNK
    let mb = (chunks + 7) / 8
    let h = if chunks > 0 && mb <= 2097152 then bufAlloc mb else 0
    if h <> 0 then
        memzero (bufAddr h) mb
        gdLmemMap.[d] <- bufAddr h
        gdLmemSize.[d] <- chunks * LMEM_CHUNK
        gdLmemFree.[d] <- chunks * LMEM_CHUNK
        gdLmemDpa.[d] <- dpa
        gdBarPhys.[d] <- barPhys
        gdBarSize.[d] <- if barSize > bytes then bytes else barSize
        gdBarVa.[d] <- barVa
        gdFlags.[d] <- gdFlags.[d] ||| GPU_DF_LMEM

let lmBit (d: int) (c: int) = ((ptrRead8 (gdLmemMap.[d] + c / 8)) >>> (c &&& 7)) &&& 1
let lmSet (d: int) (c: int) (v: int) =
    let a = gdLmemMap.[d] + c / 8
    let m = 1 <<< (c &&& 7)
    ptrWrite8 a (if v = 1 then (ptrRead8 a) ||| m else (ptrRead8 a) &&& (255 - m))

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
    if gpuDevHasLmem d = 0 then -1
    else
    let n = (bytes + LMEM_CHUNK - 1) / LMEM_CHUNK
    let total = gdLmemSize.[d] / LMEM_CHUNK
    let vis = gdBarSize.[d] / LMEM_CHUNK
    spinLock boLock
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
        gdLmemFree.[d] <- gdLmemFree.[d] - n * LMEM_CHUNK
    spinUnlock boLock
    if c < 0 then -1 else c * LMEM_CHUNK

let gpuLmemFree (d: int) (off: int) (bytes: int) =
    if gpuDevHasLmem d = 1 && off >= 0 then
        let n = (bytes + LMEM_CHUNK - 1) / LMEM_CHUNK
        spinLock boLock
        let mutable i = 0
        while i < n do
            lmSet d (off / LMEM_CHUNK + i) 0
            i <- i + 1
        gdLmemFree.[d] <- gdLmemFree.[d] + n * LMEM_CHUNK
        spinUnlock boLock

// Device address of LMEM offset `off`.
let gpuLmemAddr (d: int) (off: int) =
    (gdLmemDpa.[d] + off) ||| (if (gdFlags.[d] &&& GPU_DF_LM_ADDR) <> 0 then gpuAddrLm else 0)

let boInit () =
    if boTable = 0 then
        let h = bufAlloc (boMax * boEntSize)
        if h <> 0 then
            let a = bufAddr h
            memzero a (boMax * boEntSize)
            boLock <- a           // entry 0 is never a BO: its first qword is the lock
            boTable <- a

// Entry address of a live handle, or 0.
let boCheck (bo: int) : int =
    if boTable = 0 || bo <= 0 then 0
    else
    let idx = bo &&& 0xFFFF
    let gen = (bo >>> 16) &&& 0x7FFF
    if idx <= 0 || idx >= boMax then 0
    else
    let e = boE idx
    let g = ptrRead32 (e + boOGen)
    if (g &&& 0x10000) = 0 || (g &&& 0x7FFF) <> gen then 0 else e

let boBadHandle () =
    boBad <- boBad + 1
    0

let boTakeIdx () : int =
    if boFreeIdx <> 0 then
        let idx = boFreeIdx
        boFreeIdx <- ptrRead32 (boE idx + boOSize)
        idx
    elif boNextIdx < boMax then
        let idx = boNextIdx
        boNextIdx <- boNextIdx + 1
        idx
    else 0

// Wrap a SYS buf (one reference transferred to the BO).
let boFromBuf (dev: int) (bufH: int) (place: int) : int =
    if boTable = 0 || bufValid bufH = 0 then 0
    else
    spinLock boLock
    let idx = boTakeIdx ()
    let mutable bo = 0
    if idx <> 0 then
        let e = boE idx
        let gen = ((ptrRead32 (e + boOGen) &&& 0x7FFF) + 1) &&& 0x7FFF
        let gen1 = if gen = 0 then 1 else gen
        memzero e boEntSize
        ptrWrite32 (e + boORefs) 1
        ptrWrite32 (e + boODev) dev
        ptrWrite32 (e + boOPlace) place
        ptrWrite64 (e + boOSize) (bufCap bufH)
        ptrWrite32 (e + boOBuf) bufH
        ptrWrite32 (e + boOCur) BO_SYS
        ptrWrite32 (e + boOCache) (if (place &&& BO_SCANOUT) <> 0 then BO_CACHE_UC else BO_CACHE_WB)
        ptrWrite32 (e + boOGen) (0x10000 ||| gen1)
        boLive <- boLive + 1
        boCreates <- boCreates + 1
        bo <- (gen1 <<< 16) ||| idx
    spinUnlock boLock
    bo

// New zeroed SYS BO (bufs are not zeroed by M's pool: stale contents must
// never reach another proc or the GPU).
let boFreeChunks (lst: int) =
    let la = bufAddr lst
    let n = bufCap lst / 4
    let mutable i = 0
    while i < n do
        let h = ptrRead32 (la + i * 4)
        if h <> 0 then bufRelease h
        i <- i + 1
    bufRelease lst

// Fill the chunk list with zeroed 2 MiB bufs; 1 if all allocated.
let boChunksAlloc (la: int) (n: int) =
    let mutable ok = 1
    let mutable i = 0
    while i < n do
        let h = if ok = 1 then bufAlloc boChunkBytes else 0
        if h = 0 then ok <- 0
        else bufFill h 0 boChunkBytes 0
        ptrWrite32 (la + i * 4) h
        i <- i + 1
    ok

// SYS BO bigger than one buf: 2 MiB chunks, contiguous only in GPU address
// space (PPGTT / GGTT map them page by page); no single CPU address.
let boCreateSysChunked (dev: int) (bytes: int) (place: int) : int =
    let n = (bytes + boChunkBytes - 1) / boChunkBytes
    let lst = bufAlloc (n * 4)
    if lst = 0 then 0
    else
    let la = bufAddr lst
    memzero la (bufCap lst)
    if boChunksAlloc la n = 0 then
        boFreeChunks lst
        0
    else
    let first = ptrRead32 la
    bufRetain first                       // the list and the BO's Buf slot share it
    let bo = boFromBuf dev first place
    if bo = 0 then
        bufRelease first
        boFreeChunks lst
        0
    else
    let e = boCheck bo
    ptrWrite64 (e + boOSize) (n * boChunkBytes)
    ptrWrite32 (e + boOChunks) lst
    bo

let boCreateSys (dev: int) (bytes: int) (place: int) : int =
    if bytes > boChunkBytes then boCreateSysChunked dev bytes place
    else
    let h = bufAlloc bytes
    if h = 0 then 0
    else
    bufFill h 0 (bufCap h) 0
    let bo = boFromBuf dev h place
    if bo = 0 then bufRelease h
    bo

// Clear LMEM: through the BAR when CPU visible, else the device's engine.
// Returns a fence (0 = done).
let gpuLmemClear (ops: int -> int -> int -> int -> int -> int) (d: int) (off: int) (bytes: int) =
    if gdBarVa.[d] <> 0 && off + bytes <= gdBarSize.[d] then
        memzero (gdBarVa.[d] + off) bytes
        cpuSfence ()
        0
    else ops GPU_OP_CLEAR d (gpuLmemAddr d off) bytes 0

// New VRAM BO; 0 if LMEM is full (the caller may evict or fall back).
let boCreateVram (ops: int -> int -> int -> int -> int -> int) (dev: int) (bytes: int) (place: int) : int =
    let sz = ((bytes + LMEM_CHUNK - 1) / LMEM_CHUNK) * LMEM_CHUNK
    let off = gpuLmemAlloc dev sz (if (place &&& BO_CPU_ACCESS) <> 0 then 1 else 0)
    if off < 0 then 0
    else
    let f = gpuLmemClear ops dev off sz
    if f < 0 then
        gpuLmemFree dev off sz
        0
    else
    spinLock boLock
    let idx = boTakeIdx ()
    let mutable bo = 0
    if idx <> 0 then
        let e = boE idx
        let gen = ((ptrRead32 (e + boOGen) &&& 0x7FFF) + 1) &&& 0x7FFF
        let gen1 = if gen = 0 then 1 else gen
        memzero e boEntSize
        ptrWrite32 (e + boORefs) 1
        ptrWrite32 (e + boODev) dev
        ptrWrite32 (e + boOPlace) place
        ptrWrite64 (e + boOSize) sz
        ptrWrite64 (e + boOLmem) off
        ptrWrite32 (e + boOCur) BO_VRAM
        ptrWrite32 (e + boOCache) BO_CACHE_WC
        ptrWrite32 (e + boOWFence) f
        ptrWrite32 (e + boOGen) (0x10000 ||| gen1)
        boLive <- boLive + 1
        boCreates <- boCreates + 1
        bo <- (gen1 <<< 16) ||| idx
    spinUnlock boLock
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
    if e <> 0 then
        spinLock boLock
        ptrWrite32 (e + boORefs) (ptrRead32 (e + boORefs) + 1)
        spinUnlock boLock

let boRelease (bo: int) =
    let e = boCheck bo
    if e = 0 then boBad <- boBad + 1
    else
    spinLock boLock
    let r = ptrRead32 (e + boORefs) - 1
    let mutable freeBuf = 0
    let mutable freeLm = -1
    let mutable freeCh = 0
    let dev = ptrRead32 (e + boODev)
    let sz = ptrRead64 (e + boOSize)
    if r > 0 then ptrWrite32 (e + boORefs) r
    else
        if ptrRead32 (e + boOCur) = BO_VRAM then freeLm <- ptrRead64 (e + boOLmem)
        else freeBuf <- ptrRead32 (e + boOBuf)
        freeCh <- ptrRead32 (e + boOChunks)
        ptrWrite32 (e + boOGen) (ptrRead32 (e + boOGen) &&& 0x7FFF)
        ptrWrite32 (e + boOSize) boFreeIdx
        boFreeIdx <- bo &&& 0xFFFF
        boLive <- boLive - 1
    spinUnlock boLock
    if freeBuf <> 0 then bufRelease freeBuf
    if freeCh <> 0 then boFreeChunks freeCh
    if freeLm >= 0 then gpuLmemFree dev freeLm sz

let boValid (bo: int) = if boCheck bo <> 0 then 1 else 0
let boField (bo: int) (off: int) =
    let e = boCheck bo
    if e = 0 then 0 else ptrRead32 (e + off)
let boSetField (bo: int) (off: int) (v: int) =
    let e = boCheck bo
    if e <> 0 then ptrWrite32 (e + off) v
let boSize (bo: int) =
    let e = boCheck bo
    if e = 0 then 0 else ptrRead64 (e + boOSize)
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

let boIsVram (bo: int) = if boField bo boOCur = BO_VRAM then 1 else 0
let boLmemOff (bo: int) =
    let e = boCheck bo
    if e = 0 then -1 else ptrRead64 (e + boOLmem)

// CPU address of a BO's backing, or 0: SYS = the identity-mapped buf; VRAM =
// the WC BAR window when the BO lies in the CPU-visible part, else 0 (the
// caller migrates it to SYS first: boMigrate).
let boCpuAddrOf (e: int) =
    if ptrRead32 (e + boOChunks) <> 0 then 0
    elif ptrRead32 (e + boOCur) <> BO_VRAM then bufAddr (ptrRead32 (e + boOBuf))
    else
    let d = ptrRead32 (e + boODev)
    let off = ptrRead64 (e + boOLmem)
    if gdBarVa.[d] <> 0 && off + ptrRead64 (e + boOSize) <= gdBarSize.[d] then gdBarVa.[d] + off else 0

let boIsChunked (bo: int) = if boField bo boOChunks <> 0 then 1 else 0
// CPU address of byte `off` of a SYS BO (valid to the end of its chunk).
let boCpuAddrAt (bo: int) (off: int) : int =
    let e = boCheck bo
    if e = 0 || ptrRead32 (e + boOCur) = BO_VRAM then 0
    else
    let ch = ptrRead32 (e + boOChunks)
    if ch = 0 then bufAddr (ptrRead32 (e + boOBuf)) + off
    else bufAddr (ptrRead32 (bufAddr ch + (off / boChunkBytes) * 4)) + off % boChunkBytes
// Contiguous bytes from `off` within one backing piece.
let boRunBytes (bo: int) (off: int) =
    if boIsChunked bo = 0 then boSize bo - off else boChunkBytes - off % boChunkBytes

let boCpuMap (bo: int) : int =
    let e = boCheck bo
    if e = 0 then boBadHandle ()
    else
    let a = boCpuAddrOf e
    if a <> 0 then ptrWrite32 (e + boOCpuMaps) (ptrRead32 (e + boOCpuMaps) + 1)
    a

let boCpuUnmap (bo: int) =
    let e = boCheck bo
    if e <> 0 then
        let n = ptrRead32 (e + boOCpuMaps)
        if n > 0 then ptrWrite32 (e + boOCpuMaps) (n - 1)

// Coherency (i915 rules).  Call after CPU writes, before the GPU reads:
// SYS on a snooping device (LLC iGPU, PCIe-snooped dGPU) with a WB cache
// mode needs nothing; UC/WC targets or a non-coherent device need the lines
// flushed; VRAM through the WC BAR needs the write-combining buffers drained.
let boCpuFlush (bo: int) =
    let e = boCheck bo
    if e <> 0 then
        let d = ptrRead32 (e + boODev)
        if ptrRead32 (e + boOCur) = BO_VRAM then cpuSfence ()
        elif gpuDevCoherent d = 0 || ptrRead32 (e + boOCache) <> BO_CACHE_WB then
            let n = ptrRead64 (e + boOSize)
            let mutable i = 0
            while i < n do
                cpuClflush (boCpuAddrAt bo i)
                i <- i + 64
            cpuMfence ()

// Device (DMA) address of SYS memory: identity today (no IOMMU, no bus
// offset); per device so an IOMMU domain can slot in.
let gpuDmaMap (dev: int) (phys: int) = phys
let boDmaAddr (bo: int) (off: int) : int =
    let e = boCheck bo
    if e = 0 then 0
    else
    let d = ptrRead32 (e + boODev)
    if ptrRead32 (e + boOChunks) <> 0 then gpuDmaMap d (boCpuAddrAt bo off)
    elif ptrRead32 (e + boOCur) = BO_VRAM then gpuLmemAddr d (ptrRead64 (e + boOLmem) + off)
    else gpuDmaMap d (bufAddr (ptrRead32 (e + boOBuf)) + off)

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
let mutable fenceTl = 0
let mutable fenceTlNext = 1
let mutable fenceErrors = 0

let fenceInit () =
    if fenceTl = 0 then
        let h = bufAlloc (fenceTlMax * fenceTlEnt)
        if h <> 0 then
            fenceTl <- bufAddr h
            memzero fenceTl (fenceTlMax * fenceTlEnt)

let fenceTlE (tl: int) = fenceTl + tl * fenceTlEnt

// New timeline whose breadcrumb lives at `bcAddr` (CPU address, the device
// writes it).  Returns the timeline id (1..127) or 0.
let fenceTimelineNew (dev: int) (bcAddr: int) : int =
    if fenceTl = 0 || fenceTlNext >= fenceTlMax then 0
    else
    let tl = fenceTlNext
    fenceTlNext <- fenceTlNext + 1
    let e = fenceTlE tl
    ptrWrite64 e bcAddr
    ptrWrite32 (e + 8) dev
    ptrWrite32 (e + 12) 0
    ptrWrite32 (e + 16) 0
    ptrWrite32 (e + 24) 1
    ptrWrite32 bcAddr 0
    tl

// Next fence on a timeline (the device writes its seqno when done).
let fenceNext (tl: int) : int =
    let e = fenceTlE tl
    let s = (ptrRead32 (e + 12) + 1) &&& 0xFFFFFF
    let s1 = if s = 0 then 1 else s
    ptrWrite32 (e + 12) s1
    (tl <<< 24) ||| s1

let fenceSeq (f: int) = f &&& 0xFFFFFF
let fenceTimeline (f: int) = (f >>> 24) &&& 0x7F
let fenceTlCurrent (tl: int) = (ptrRead32 (ptrRead64 (fenceTlE tl))) &&& 0xFFFFFF
let fenceTlLast (tl: int) = ptrRead32 (fenceTlE tl + 12)

// a is at or after b on a 24-bit wrapping counter.
let fenceSeqGe (a: int) (b: int) = if ((a - b) &&& 0xFFFFFF) < 0x800000 then 1 else 0

let gpuFenceDone (f: int) : int =
    if f = 0 || fenceTl = 0 then 1
    else
    let tl = fenceTimeline f
    if tl <= 0 || tl >= fenceTlNext then 1
    else fenceSeqGe (fenceTlCurrent tl) (fenceSeq f)

// 1 if the fence signalled because its context was banned (hang / fault).
let gpuFenceError (f: int) : int =
    if f = 0 || fenceTl = 0 then 0
    else
    let tl = fenceTimeline f
    if tl <= 0 || tl >= fenceTlNext then 0
    else
    let e = fenceTlE tl
    if ptrRead32 (e + 16) = 0 then 0
    else fenceSeqGe (fenceSeq f) (ptrRead32 (e + 20))

// Ban: every fence from `fromSeq` on errors; all issued ones signal now.
let fenceTimelineBan (tl: int) (fromSeq: int) =
    let e = fenceTlE tl
    if ptrRead32 (e + 16) = 0 then
        ptrWrite32 (e + 16) 1
        ptrWrite32 (e + 20) fromSeq
    fenceErrors <- fenceErrors + 1
    ptrWrite32 (ptrRead64 e) (ptrRead32 (e + 12))

// Signal (CPU side) everything issued so far, without an error: used after an
// engine reset for innocent contexts whose work completed but whose breadcrumb
// write was lost.  Never moves backwards.
let fenceTimelineSignalTo (tl: int) (seq: int) =
    let bc = ptrRead64 (fenceTlE tl)
    if fenceSeqGe seq (ptrRead32 bc) = 1 then ptrWrite32 bc seq

// ============================================================================
// Migration and eviction (fence-aware)
// ============================================================================
// boMigrate moves an idle, unpinned, CPU-unmapped BO between SYS and VRAM with
// the device's copy engine.  The new backing is live at once; the BO's write
// fence becomes the copy fence (every later user orders behind it), and the
// old backing is freed when that fence signals (gpuBoReap).  Returns 1 moved
// (or already there), 0 busy / no space (retry later), -1 bad handle.
let rpMax = 64
let rpKind : int[] = Array.zeroCreate 64    // 1 buf, 2 lmem
let rpDev : int[] = Array.zeroCreate 64
let rpVal : int[] = Array.zeroCreate 64
let rpSize : int[] = Array.zeroCreate 64
let rpFence : int[] = Array.zeroCreate 64
let mutable rpN = 0

let gpuBoReap () =
    let mutable i = 0
    while i < rpN do
        if gpuFenceDone rpFence.[i] = 1 then
            if rpKind.[i] = 1 then bufRelease rpVal.[i]
            else gpuLmemFree rpDev.[i] rpVal.[i] rpSize.[i]
            rpN <- rpN - 1
            rpKind.[i] <- rpKind.[rpN]
            rpDev.[i] <- rpDev.[rpN]
            rpVal.[i] <- rpVal.[rpN]
            rpSize.[i] <- rpSize.[rpN]
            rpFence.[i] <- rpFence.[rpN]
        else i <- i + 1

let gpuBoDefer (kind: int) (dev: int) (v: int) (size: int) (f: int) =
    rpKind.[rpN] <- kind
    rpDev.[rpN] <- dev
    rpVal.[rpN] <- v
    rpSize.[rpN] <- size
    rpFence.[rpN] <- f
    rpN <- rpN + 1
    gpuBoReap ()

let boIdle (e: int) =
    if ptrRead32 (e + boOPins) = 0 && ptrRead32 (e + boOCpuMaps) = 0
       && gpuFenceDone (ptrRead32 (e + boOWFence)) = 1
       && gpuFenceDone (ptrRead32 (e + boORFence)) = 1 then 1 else 0

let boMigrateToVram (ops: int -> int -> int -> int -> int -> int) (e: int) =
    let d = ptrRead32 (e + boODev)
    let sz = ptrRead64 (e + boOSize)
    let cpu = if (ptrRead32 (e + boOPlace) &&& BO_CPU_ACCESS) <> 0 then 1 else 0
    let off = gpuLmemAlloc d sz cpu
    if off < 0 then 0
    else
    let h = ptrRead32 (e + boOBuf)
    let f = ops GPU_OP_COPY d (gpuDmaMap d (bufAddr h)) (gpuLmemAddr d off) sz
    if f < 0 then
        gpuLmemFree d off sz
        0
    else
    ptrWrite64 (e + boOLmem) off
    ptrWrite32 (e + boOBuf) 0
    ptrWrite32 (e + boOCur) BO_VRAM
    ptrWrite32 (e + boOWFence) f
    gpuBoDefer 1 d h sz f
    gpuMigrations <- gpuMigrations + 1
    1

let boMigrateToSys (ops: int -> int -> int -> int -> int -> int) (e: int) =
    let d = ptrRead32 (e + boODev)
    let sz = ptrRead64 (e + boOSize)
    let h = if sz <= 2097152 then bufAlloc sz else 0
    if h = 0 then 0
    else
    let off = ptrRead64 (e + boOLmem)
    let f = ops GPU_OP_COPY d (gpuLmemAddr d off) (gpuDmaMap d (bufAddr h)) sz
    if f < 0 then
        bufRelease h
        0
    else
    ptrWrite32 (e + boOBuf) h
    ptrWrite64 (e + boOLmem) 0
    ptrWrite32 (e + boOCur) BO_SYS
    ptrWrite32 (e + boOCache) BO_CACHE_WB
    ptrWrite32 (e + boOWFence) f
    gpuBoDefer 2 d off sz f
    gpuMigrations <- gpuMigrations + 1
    1

let boMigrate (ops: int -> int -> int -> int -> int -> int) (bo: int) (target: int) =
    let e = boCheck bo
    if e = 0 then -1
    elif gpuDevIsOwner (ptrRead32 (e + boODev)) = 0 then -1   // GT_BO_MIGRATE msg
    elif ptrRead32 (e + boOCur) = target then 1
    elif ptrRead32 (e + boOChunks) <> 0 then -1             // chunked: SYS only
    elif boIdle e = 0 || rpN >= rpMax then 0
    elif target = BO_VRAM && gpuDevHasLmem (ptrRead32 (e + boODev)) = 0 then 0
    elif target = BO_VRAM then boMigrateToVram ops e
    else boMigrateToSys ops e

// Default eviction: move idle ANY/SYS-allowed VRAM BOs of `dev` to SYS until
// `bytes` of LMEM are free again; waits (bounded, 50 ms) for the copies.
// Returns the bytes evicted.
let boEvictable (e: int) (dev: int) =
    if (ptrRead32 (e + boOGen) &&& 0x10000) = 0 || ptrRead32 (e + boODev) <> dev then 0
    elif ptrRead32 (e + boOCur) <> BO_VRAM || (ptrRead32 (e + boOPlace) &&& BO_SYS) = 0 then 0
    else boIdle e

let boEvictOne (ops: int -> int -> int -> int -> int -> int) (e: int) (dev: int) =
    if boEvictable e dev = 0 || rpN >= rpMax then 0
    elif boMigrateToSys ops e = 1 then ptrRead64 (e + boOSize)
    else 0

let boEvict (ops: int -> int -> int -> int -> int -> int) (dev: int) (bytes: int) =
    let mutable got = 0
    let mutable last = 0
    let mutable idx = 1
    while got < bytes && idx < boNextIdx do
        let e = boE idx
        let n = boEvictOne ops e dev
        if n > 0 then
            got <- got + n
            last <- ptrRead32 (e + boOWFence)
        idx <- idx + 1
    let t0 = cpuRdtsc ()
    let lim = if tscPerUs > 0 then 50000 * tscPerUs else 100000000
    while gpuFenceDone last = 0 && cpuRdtsc () - t0 < lim do
        let _ = ops GPU_OP_POLL dev 0 0 0
        ()
    gpuBoReap ()
    if got > 0 then gpuEvictions <- gpuEvictions + 1
    if gpuFenceDone last = 1 then got else 0

// Run once, in kernel context (PID 0): the hook closure must live in the
// kernel heap, never in a proc's moving GC heap.
// Placement: VRAM only, SYS only, or ANY (VRAM first when the device has
// LMEM; SYS when it is full).  On a device without LMEM, VRAM == SYS.
let boCreate (ops: int -> int -> int -> int -> int -> int) (dev: int) (bytes: int) (place: int) : int =
    let want = place &&& BO_ANY
    if gpuDevHasLmem dev = 0 || want = BO_SYS then boCreateSys dev bytes place
    elif gpuDevIsOwner dev = 0 then 0         // VRAM: only the owner proc (BO_NEW msg)
    else
    let mutable bo = boCreateVram ops dev bytes place
    if bo = 0 && boEvict ops dev bytes > 0 then bo <- boCreateVram ops dev bytes place
    if bo = 0 && want = BO_ANY then bo <- boCreateSys dev bytes place
    bo

let gpuBoInit () =
    if boTable = 0 then
        boInit ()
        fenceInit ()

