[<AutoOpen>]
module Virtio

// ============================================================================
// Virtio-blk PCI discovery + initialization
// ============================================================================
// int32 port (track V, RC.md 9.1): every address here is typed (os/addr.fs).
// Ring memory and the per-queue context table are KPtr raw pages; descriptor
// addresses are DmaAddr; modern-transport registers are MmioBase. The int-
// address entry points (vqSetDesc, vqSetDescChain, virtioBlkRead,
// virtioPciFindCfg, virtioModernInit*, vqInitQueueModern, vqNotifyModern,
// vqCtxGet/vqCtxSet, bgaFbAddr) stay as thin wrappers for callers that are
// not yet ported (net, gpu, vmx, kernel); new code uses the typed twins.

// Virtio PCI vendor ID = 0x1AF4, block device ID = 0x1001
let mutable vblkBar0 = 0          // legacy I/O port base
let mutable vblkBus = 0
let mutable vblkDev = 0
let mutable vblkFunc = 0
let mutable vblkFound = 0

let virtioBlkFind () =
    let i = pciFindId 0x1AF4 0x1001 0
    if vblkFound = 0 && i >= 0 then
        vblkBar0 <- pciEntRead32 i 0x10 &&& ~~~3
        vblkBus <- pciBusOf i
        vblkDev <- pciDevOf i
        vblkFunc <- pciFnOf i
        vblkFound <- 1

// Page count -> contiguous zeroed pages (KPtr; kptrNull when out of memory).
// (addr_k.fs's pageAllocContiguousK comes later in files.txt.)
let vqAllocPages (pages: int) : KPtr =
    let mem = kptrOf (int64 (pageAllocContiguous pages))
    if mem <> kptrNull then kZero mem (pages * 4096)
    mem

// Page frame number of a ring page, for the legacy QUEUE_PFN register.
let vqPfn (k: KPtr) : int = int (dmaRaw (dmaOfKva k) >>> 12)

// Virtqueue layout for a single queue (queue 0, size 128)
// We allocate contiguous pages for descriptors + avail + used rings.
let mutable vqDescBase : KPtr = kptrNull     // descriptor table base address
let mutable vqAvailBase : KPtr = kptrNull    // available ring base
let mutable vqUsedBase : KPtr = kptrNull     // used ring base
let mutable vqSize = 0         // queue size
let mutable vqFreeHead = 0     // head of free descriptor list
let mutable vqAvailIdx = 0     // next available ring index
let mutable vqLastUsed = 0     // last processed used ring index

// Descriptor: 16 bytes each: addr(8) + len(4) + flags(2) + next(2)
// Available ring: flags(2) + idx(2) + ring[size](2 each) + used_event(2)
// Used ring: flags(2) + idx(2) + ring[size](elem=id(4)+len(4)) + avail_event(2)

// Byte offset of the used ring: after desc + avail, rounded up to 4096.
let vqUsedOff (size: int) = (16 * size + 6 + 2 * size + 4095) &&& ~~~4095
let vqPages (size: int) = (16 * size + 6 + 2 * size + 6 + 8 * size + 4096 + 4095) / 4096

let virtioBlkInitQueue () =
    let nb = vblkBar0
    // Select queue 0
    portOut16 (nb + 0x0E) 0
    vqSize <- portIn16 (nb + 0x0C) &&& 0xFFFF
    if vqSize = 0 then ()
    else
        let mem = vqAllocPages (vqPages vqSize)
        if mem <> kptrNull then
            vqDescBase <- mem
            vqAvailBase <- kAdd mem (16 * vqSize)
            vqUsedBase <- kAdd mem (vqUsedOff vqSize)

            // Initialize free list: each descriptor's next points to i+1
            let mutable i = 0
            while i < vqSize - 1 do
                // next field at offset 14 in each 16-byte descriptor
                kWr16 vqDescBase (i * 16 + 14) (i + 1)
                i <- i + 1
            kWr16 vqDescBase ((vqSize - 1) * 16 + 14) 0xFFFF  // end of list
            vqFreeHead <- 0
            vqAvailIdx <- 0
            vqLastUsed <- 0

            // Tell device the queue address (page-aligned PFN)
            portOut32 (nb + 0x08) (vqPfn mem)

// ============================================================================
// Virtio-blk I/O
// ============================================================================

// Virtio block request header: type(4) + reserved(4) + sector(8) = 16 bytes
// We need 3 descriptors chained: header → data → status

// Allocate a descriptor from free list
let vqAllocDesc () =
    if vqFreeHead = 0xFFFF then -1
    else
        let idx = vqFreeHead
        vqFreeHead <- kRd16 vqDescBase (idx * 16 + 14) &&& 0xFFFF
        idx

// Free a descriptor back to free list
let vqFreeDesc (idx: int) =
    kWr16 vqDescBase (idx * 16 + 14) vqFreeHead
    vqFreeHead <- idx

// One 16-byte descriptor in table `tbl`.
let vqWriteDesc (tbl: KPtr) (idx: int) (a: DmaAddr) (len: int) (flags: int) (next: int) =
    let d = kAdd tbl (idx * 16)
    kWr64 d 0 (dmaRaw a)
    kWr32 d 8 len
    kWr16 d 12 flags
    kWr16 d 14 next

// Submit a read request for one 512-byte sector
// Returns 1 on success, 0 on failure
let mutable blkReqBuf : KPtr = kptrNull   // 16 bytes for request header
let mutable blkStatusBuf : KPtr = kptrNull // 1 byte for status

let virtioBlkReadK (sector: int64) (dataBuf: KPtr) =
    if blkReqBuf = kptrNull then
        blkReqBuf <- kptrOf (int64 (pageAlloc ()))
        blkStatusBuf <- kAdd blkReqBuf 512  // reuse same page
    // Write request header: type=0 (read), reserved=0, sector
    kWr32 blkReqBuf 0 0          // type = VIRTIO_BLK_T_IN (read)
    kWr32 blkReqBuf 4 0          // reserved
    kWr64 blkReqBuf 8 sector     // sector number

    // Write status byte = 0xFF (will be overwritten by device)
    kWr8 blkStatusBuf 0 0xFF

    // Allocate 3 descriptors
    let d0 = vqAllocDesc ()
    let d1 = vqAllocDesc ()
    let d2 = vqAllocDesc ()
    if d0 < 0 || d1 < 0 || d2 < 0 then 0
    else
        // header (device-readable) -> data (NEXT | WRITE) -> status (WRITE)
        vqWriteDesc vqDescBase d0 (dmaOfKva blkReqBuf) 16 1 d1
        vqWriteDesc vqDescBase d1 (dmaOfKva dataBuf) 512 3 d2
        vqWriteDesc vqDescBase d2 (dmaOfKva blkStatusBuf) 1 2 0

        // Add to available ring
        let availRingOff = 4 + (vqAvailIdx &&& (vqSize - 1)) * 2
        kWr16 vqAvailBase availRingOff d0
        cpuMfence ()
        vqAvailIdx <- vqAvailIdx + 1
        kWr16 vqAvailBase 2 vqAvailIdx  // update avail idx
        cpuMfence ()

        // Notify device (queue 0)
        portOut16 (vblkBar0 + 0x10) 0

        // Poll for completion
        let mutable done_ = 0
        let mutable timeout = 1000000
        while done_ = 0 && timeout > 0 do
            cpuMfence ()
            let usedIdx = kRd16 vqUsedBase 2 &&& 0xFFFF
            if usedIdx <> vqLastUsed then
                done_ <- 1
            else
                timeout <- timeout - 1
                cpuPause ()

        if done_ = 1 then
            vqLastUsed <- vqLastUsed + 1
            // Free descriptors
            vqFreeDesc d2
            vqFreeDesc d1
            vqFreeDesc d0
            // Check status
            let status = kRd8 blkStatusBuf 0
            if status = 0 then 1 else 0
        else
            vqFreeDesc d2
            vqFreeDesc d1
            vqFreeDesc d0
            0

// Unported callers (kernel.fs, vmx.fs): int sector, int buffer address.
let virtioBlkRead (sector: int) (dataBuf: int) =
    virtioBlkReadK (int64 sector) (kptrOf (int64 dataBuf))


// ============================================================================
// Generalized virtqueue (multi-queue support)
// ============================================================================

// Per-queue context: one raw page (shared kernel table, RC.md 9.3), 64 bytes
// per queue, every field a 64-bit word:
// [+0]  descBase(KPtr) [+8]  availBase(KPtr) [+16] usedBase(KPtr)
// [+24] size [+32] freeHead [+40] availIdx [+48] lastUsed [+56] last used len
let vqCtxStride = 64
let mutable vqCtxBase : KPtr = kptrNull

let vqfDescBase = 0
let vqfAvailBase = 8
let vqfUsedBase = 16
let vqfSize = 24
let vqfFreeHead = 32
let vqfAvailIdx = 40
let vqfLastUsed = 48
let vqfLastLen = 56

// Allocate the table once (kernel init, before any vqInitQueue*).
let vqCtxInit () =
    if vqCtxBase = kptrNull then
        vqCtxBase <- vqAllocPages 1

let vqCtxK (qi: int) : KPtr = kAdd vqCtxBase (qi * vqCtxStride)
let vqGetK (qi: int) (field: int) : KPtr = kRdPtr (vqCtxK qi) field
let vqGetI (qi: int) (field: int) : int = int (kRd64 (vqCtxK qi) field)
let vqSetI (qi: int) (field: int) (v: int) = kWr64 (vqCtxK qi) field (int64 v)

// Unported callers (N2's net.fs): raw int view of a field. Ring bases read
// back as plain addresses; prefer vqGetK / vqGetI.
let vqCtxGet (qi: int) (field: int) = int (kRd64 (vqCtxK qi) field)
let vqCtxSet (qi: int) (field: int) (v: int) = kWr64 (vqCtxK qi) field (int64 v)

// Ring memory for queue qi of `size` entries; returns the KPtr (kptrNull = no
// memory). Shared by the legacy and the modern transport.
let vqSetupRing (qi: int) (size: int) : KPtr =
    let mem = vqAllocPages (vqPages size)
    if mem <> kptrNull then
        let c = vqCtxK qi
        vqSetI qi vqfSize size
        kWrPtr c vqfDescBase mem
        kWrPtr c vqfAvailBase (kAdd mem (16 * size))
        kWrPtr c vqfUsedBase (kAdd mem (vqUsedOff size))
        // Init free list: each descriptor next points to i+1
        let mutable i = 0
        while i < size - 1 do
            kWr16 mem (i * 16 + 14) (i + 1)
            i <- i + 1
        kWr16 mem ((size - 1) * 16 + 14) 0xFFFF
        vqSetI qi vqfFreeHead 0
        vqSetI qi vqfAvailIdx 0
        vqSetI qi vqfLastUsed 0
        vqSetI qi vqfLastLen 0
    mem

// Initialize a virtqueue for a device. Returns queue size or 0.
let vqInitQueue (qi: int) (bar0: int) (queueIdx: int) =
    portOut16 (bar0 + 0x0E) queueIdx
    let size = portIn16 (bar0 + 0x0C) &&& 0xFFFF
    if size = 0 then 0
    else
        let mem = vqSetupRing qi size
        if mem = kptrNull then 0
        else
            // Tell device the queue PFN
            portOut32 (bar0 + 0x08) (vqPfn mem)
            size

let vqAllocDescQ (qi: int) =
    let freeHead = vqGetI qi vqfFreeHead
    if freeHead = 0xFFFF then -1
    else
        let next = kRd16 (vqGetK qi vqfDescBase) (freeHead * 16 + 14) &&& 0xFFFF
        vqSetI qi vqfFreeHead next
        freeHead

let vqFreeDescQ (qi: int) (idx: int) =
    kWr16 (vqGetK qi vqfDescBase) (idx * 16 + 14) (vqGetI qi vqfFreeHead)
    vqSetI qi vqfFreeHead idx

// Typed descriptor writers (device address).
let vqSetDescD (qi: int) (idx: int) (a: DmaAddr) (len: int) (flags: int) =
    vqWriteDesc (vqGetK qi vqfDescBase) idx a len flags 0  // next (no chaining)

let vqSetDescChainD (qi: int) (idx: int) (a: DmaAddr) (len: int) (flags: int) (next: int) =
    vqWriteDesc (vqGetK qi vqfDescBase) idx a len (flags ||| 1) next  // NEXT flag

// Unported callers (net, gpu): int buffer address.
let vqSetDesc (qi: int) (idx: int) (addr: int) (len: int) (flags: int) =
    vqSetDescD qi idx (dmaOfKva (kptrOf (int64 addr))) len flags

let vqSetDescChain (qi: int) (idx: int) (addr: int) (len: int) (flags: int) (next: int) =
    vqSetDescChainD qi idx (dmaOfKva (kptrOf (int64 addr))) len flags next

let vqPushAvail (qi: int) (descIdx: int) =
    let availBase = vqGetK qi vqfAvailBase
    let size = vqGetI qi vqfSize
    let idx = vqGetI qi vqfAvailIdx
    let ringOff = 4 + (idx &&& (size - 1)) * 2
    kWr16 availBase ringOff descIdx
    cpuMfence ()
    let newIdx = idx + 1
    vqSetI qi vqfAvailIdx newIdx
    kWr16 availBase 2 newIdx
    cpuMfence ()

// Last polled used ring entry length (set by vqPollUsed). Global, kept for
// unported callers; vqUsedLenQ qi is the per-queue copy.
let mutable vqLastUsedLen = 0

// 1 when queue qi has a used entry not yet consumed.
let vqUsedPending (qi: int) =
    let usedIdx = kRd16 (vqGetK qi vqfUsedBase) 2 &&& 0xFFFF
    if usedIdx <> (vqGetI qi vqfLastUsed &&& 0xFFFF) then 1 else 0

// Length of the entry the last vqPollUsed on queue qi returned.
let vqUsedLenQ (qi: int) = vqGetI qi vqfLastLen

// Poll used ring. Returns descriptor index or -1. Sets vqLastUsedLen and the
// queue's own last-length slot (vqUsedLenQ).
let vqPollUsed (qi: int) =
    let usedBase = vqGetK qi vqfUsedBase
    let lastUsed = vqGetI qi vqfLastUsed
    cpuMfence ()
    let usedIdx = kRd16 usedBase 2 &&& 0xFFFF
    if usedIdx = (lastUsed &&& 0xFFFF) then -1
    else
        let size = vqGetI qi vqfSize
        let ringOff = 4 + (lastUsed &&& (size - 1)) * 8
        let descIdx = kRd32 usedBase ringOff
        let len = kRd32 usedBase (ringOff + 4)
        vqLastUsedLen <- len
        vqSetI qi vqfLastLen len
        vqSetI qi vqfLastUsed (lastUsed + 1)
        descIdx

// ============================================================================
// BGA (Bochs Graphics Adapter) framebuffer
// ============================================================================

let mutable bgaFb : MmioBase = mmioOf 0L
// Raw copy of bgaFb for unported readers (kernel.fs, gpu_virtio.fs).
let mutable bgaFbAddr = 0
let mutable bgaFbWidth = 0
let mutable bgaFbHeight = 0
let mutable bgaFound = 0

let bgaWriteReg (index: int) (value: int) =
    portOut16 0x01CE index
    portOut16 0x01CF value

let bgaSetModeM (fb: MmioBase) (w: int) (h: int) =
    bgaWriteReg 0x04 0x00    // disable
    bgaWriteReg 0x01 w       // xres
    bgaWriteReg 0x02 h       // yres
    bgaWriteReg 0x03 32      // bpp
    bgaWriteReg 0x04 0x41    // enable + LFB + no clear
    bgaFb <- fb
    bgaFbAddr <- int (int64 fb)
    bgaFbWidth <- w
    bgaFbHeight <- h

let bgaSetMode (fb: int) (w: int) (h: int) = bgaSetModeM (mmioOf (int64 fb)) w h

let bgaFind () =
    let i = pciFindId 0x1234 0x1111 0
    if bgaFound = 0 && i >= 0 then
        // 32-bit prefetchable BAR: bits 31:4 are the base (zero-extended)
        bgaFb <- mmioOf (int64 (pciEntRead32 i 0x10) &&& 0xFFFFFFF0L)
        bgaFbAddr <- int (int64 bgaFb)
        bgaFound <- 1

let bgaDrawTestBars () =
    if bgaFb = mmioOf 0L then ()
    else
    let w = bgaFbWidth
    let h = bgaFbHeight
    let barW = w / 8
    let colors = [| 0x00FF0000; 0x0000FF00; 0x000000FF; 0x00FFFF00;
                    0x0000FFFF; 0x00FF00FF; 0x00FFFFFF; 0x00808080 |]
    let mutable y = 0
    while y < h do
        let mutable x = 0
        while x < w do
            let barIdx = x / barW
            let ci = if barIdx < 8 then barIdx else 7
            mmioWr32 bgaFb ((y * w + x) * 4) colors.[ci]
            x <- x + 1
        y <- y + 1

// ============================================================================
// Modern virtio PCI transport (for modern-only devices)
// ============================================================================

// Base of the BAR a capability points at (32- or 64-bit memory BAR, or I/O).
let virtioBarBase (bus: int) (dev: int) (func: int) (barIdx: int) : int64 =
    let barReg = 0x10 + barIdx * 4
    let barVal = pciRead32 bus dev func barReg
    if barVal &&& 1 = 0 then
        let lo = int64 barVal &&& 0xFFFFFFF0L
        if (barVal >>> 1) &&& 3 = 2 then
            let hi = int64 (pciRead32 bus dev func (barReg + 4)) &&& 0xFFFFFFFFL
            lo ||| (hi <<< 32)
        else lo
    else int64 barVal &&& 0xFFFFFFFCL

// Address of the virtio capability of type cfgType (1 common, 2 notify,
// 3 ISR, 4 device); mmioOf 0L when absent.
let virtioPciFindCfgM (bus: int) (dev: int) (func: int) (cfgType: int) : MmioBase =
    let status = pciRead16 bus dev func 0x06
    if status &&& 0x10 = 0 then mmioOf 0L
    else
        let mutable ptr = pciRead8 bus dev func 0x34 &&& 0xFC
        let mutable result = 0L
        let mutable safety = 48
        while ptr <> 0 && result = 0L && safety > 0 do
            let capId = pciRead8 bus dev func ptr
            if capId = 0x09 then
                let ct = pciRead8 bus dev func (ptr + 3)
                if ct = cfgType then
                    let barIdx = pciRead8 bus dev func (ptr + 4)
                    let offset = int64 (pciRead32 bus dev func (ptr + 8)) &&& 0xFFFFFFFFL
                    result <- virtioBarBase bus dev func barIdx + offset
            ptr <- pciRead8 bus dev func (ptr + 1) &&& 0xFC
            safety <- safety - 1
        mmioOf result

// Unported callers (gpu): raw int.
let virtioPciFindCfg (bus: int) (dev: int) (func: int) (cfgType: int) =
    int (int64 (virtioPciFindCfgM bus dev func cfgType))

let virtioNotifyMul (bus: int) (dev: int) (func: int) =
    let status = pciRead16 bus dev func 0x06
    if status &&& 0x10 = 0 then 0
    else
        let mutable ptr = pciRead8 bus dev func 0x34 &&& 0xFC
        let mutable result = 0
        let mutable safety = 48
        while ptr <> 0 && result = 0 && safety > 0 do
            let capId = pciRead8 bus dev func ptr
            if capId = 0x09 then
                let ct = pciRead8 bus dev func (ptr + 3)
                if ct = 2 then
                    result <- pciRead32 bus dev func (ptr + 16)
            ptr <- pciRead8 bus dev func (ptr + 1) &&& 0xFC
            safety <- safety - 1
        result

// Virtio modern PCI common configuration structure
[<Struct; RawOverlay>]
type VirtioCommonCfg = {
    mutable deviceFeatureSelect: int    // offset 0, 4 bytes
    mutable deviceFeature: int          // offset 4
    mutable driverFeatureSelect: int    // offset 8
    mutable driverFeature: int          // offset 12
    mutable msixConfig: int16           // offset 16
    mutable numQueues: int16            // offset 18
    mutable deviceStatus: byte          // offset 20
    mutable configGeneration: byte      // offset 21
    mutable queueSelect: int16          // offset 22
    mutable queueSize: int16            // offset 24
    mutable queueMsixVector: int16      // offset 26
    mutable queueEnable: int16          // offset 28
    mutable queueNotifyOff: int16       // offset 30
    mutable queueDescLo: int            // offset 32
    mutable queueDescHi: int            // offset 36
    mutable queueDriverLo: int          // offset 40
    mutable queueDriverHi: int          // offset 44
    mutable queueDeviceLo: int          // offset 48
    mutable queueDeviceHi: int          // offset 52
}

// Feature-aware init. Caller passes the bits it wants in the low (0-31) and
// high (32-63) feature words; the function ANDs against device-advertised
// features and writes the intersection back. Returns the accepted low word so
// the driver can inspect which optional features (e.g. VIRGL) ended up on.
// driverFeatHi should at minimum include bit 0 (= VIRTIO_F_VERSION_1) for
// modern devices.
let virtioModernInitWithFeaturesM (common: MmioBase) (driverFeatLo: int) (driverFeatHi: int) : int =
    let mutable cfg = mmioStruct<VirtioCommonCfg> common
    cfg.deviceStatus <- 0uy             // reset
    cfg.deviceStatus <- 1uy             // ACKNOWLEDGE
    cfg.deviceStatus <- 3uy             // DRIVER
    cfg.deviceFeatureSelect <- 0
    let devLo = cfg.deviceFeature
    cfg.deviceFeatureSelect <- 1
    let devHi = cfg.deviceFeature
    let acceptedLo = devLo &&& driverFeatLo
    let acceptedHi = devHi &&& driverFeatHi
    cfg.driverFeatureSelect <- 0
    cfg.driverFeature <- acceptedLo
    cfg.driverFeatureSelect <- 1
    cfg.driverFeature <- acceptedHi
    cfg.deviceStatus <- 11uy            // FEATURES_OK
    let st = cfg.deviceStatus
    if st &&& 8uy = 0uy then ()         // device rejected features (ignored)
    cfg.deviceStatus <- 15uy            // DRIVER_OK
    acceptedLo

// No optional features.
let virtioModernInitM (common: MmioBase) =
    virtioModernInitWithFeaturesM common 0 0 |> ignore

// Unported callers (gpu): raw int common-config address.
let virtioModernInit (commonBase: int) = virtioModernInitM (mmioOf (int64 commonBase))
let virtioModernInitWithFeatures (commonBase: int) (driverFeatLo: int) (driverFeatHi: int) : int =
    virtioModernInitWithFeaturesM (mmioOf (int64 commonBase)) driverFeatLo driverFeatHi

let vqInitQueueModernM (qi: int) (common: MmioBase) (queueIdx: int) =
    let mutable cfg = mmioStruct<VirtioCommonCfg> common
    cfg.queueSelect <- int16 queueIdx
    let size = int cfg.queueSize &&& 0xFFFF
    if size = 0 then 0
    else
        let mem = vqSetupRing qi size
        if mem = kptrNull then 0
        else
            let desc = dmaOfKva mem
            let avail = dmaOfKva (vqGetK qi vqfAvailBase)
            let used = dmaOfKva (vqGetK qi vqfUsedBase)
            cfg.queueDescLo <- dmaLo32 desc
            cfg.queueDescHi <- dmaHi32 desc
            cfg.queueDriverLo <- dmaLo32 avail
            cfg.queueDriverHi <- dmaHi32 avail
            cfg.queueDeviceLo <- dmaLo32 used
            cfg.queueDeviceHi <- dmaHi32 used
            cfg.queueEnable <- 1s
            size

let vqNotifyModernM (common: MmioBase) (notify: MmioBase) (notifyMul: int) (queueIdx: int) =
    let mutable cfg = mmioStruct<VirtioCommonCfg> common
    cfg.queueSelect <- int16 queueIdx
    let notifyOff = int cfg.queueNotifyOff &&& 0xFFFF
    mmioWr16 notify (notifyOff * notifyMul) queueIdx

// Unported callers (gpu): raw int addresses.
let vqInitQueueModern (qi: int) (commonBase: int) (queueIdx: int) =
    vqInitQueueModernM qi (mmioOf (int64 commonBase)) queueIdx
let vqNotifyModern (commonBase: int) (notifyBase: int) (notifyMul: int) (queueIdx: int) =
    vqNotifyModernM (mmioOf (int64 commonBase)) (mmioOf (int64 notifyBase)) notifyMul queueIdx
