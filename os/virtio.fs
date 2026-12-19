[<AutoOpen>]
module Virtio

// ============================================================================
// Virtio-blk PCI discovery + initialization
// ============================================================================
// int32 port (track V, RC.md 9.1): every address here is typed (os/addr.fs).
// Ring memory and the per-queue context table are KPtr raw pages; descriptor
// addresses are DmaAddr; modern-transport registers are MmioBase.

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

// Contiguous zeroed queue pages (kptrNull when out of memory).
let vqAllocPages (count: int<pages>) : KPtr =
    let mem = pageAllocContiguousK (int count)
    if mem <> kptrNull then kZero mem (bytesI32 (pagesToBytes count))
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

let vqDescOff (idx: int) = idx * 16<bytes>
let vqDescNextOff (idx: int) = (idx * 16 + 14) * 1<bytes>
let vqAvailOff (idx: int) = (4 + idx * 2) * 1<bytes>
let vqUsedElemOff (idx: int) = (4 + idx * 8) * 1<bytes>

// Split ring: the legacy transport requires the used ring to start on a page boundary.
let vqUsedOff (size: int) =
    let mask = int pageBytes - 1
    ((int (vqDescOff size) + int (vqAvailOff size) + 2 + mask) &&& ~~~mask) * 1<bytes>
let vqPages (size: int) (usedOff: int<bytes>) =
    let n = (int usedOff + int (vqUsedElemOff size) + 2) * 1<bytes>
    bytesToPagesCeil (bytesI64 n)

let virtioBlkInitQueue () =
    let io = ioPortOf vblkBar0
    // Select queue 0
    ioWr16 io 0x0E<regoff> 0
    vqSize <- ioRd16 io 0x0C<regoff> &&& 0xFFFF
    if vqSize = 0 then ()
    else
        let usedOff = vqUsedOff vqSize
        let mem = vqAllocPages (vqPages vqSize usedOff)
        if mem <> kptrNull then
            vqDescBase <- mem
            vqAvailBase <- kAdd mem (vqDescOff vqSize)
            vqUsedBase <- kAdd mem usedOff

            // Initialize free list: each descriptor's next points to i+1
            let mutable i = 0
            while i < vqSize - 1 do
                kWr16 vqDescBase (vqDescNextOff i) (i + 1)
                i <- i + 1
            kWr16 vqDescBase (vqDescNextOff (vqSize - 1)) 0xFFFF
            vqFreeHead <- 0
            vqAvailIdx <- 0
            vqLastUsed <- 0

            // Tell device the queue address (page-aligned PFN)
            ioWr32 io 0x08<regoff> (vqPfn mem)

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
        vqFreeHead <- kRd16 vqDescBase (vqDescNextOff idx) &&& 0xFFFF
        idx

// Free a descriptor back to free list
let vqFreeDesc (idx: int) =
    kWr16 vqDescBase (vqDescNextOff idx) vqFreeHead
    vqFreeHead <- idx

// One 16-byte descriptor in table `tbl`.
let vqWriteDesc (tbl: KPtr) (idx: int) (a: DmaAddr) (len: int<bytes>) (flags: int) (next: int) =
    let d = kAdd tbl (vqDescOff idx)
    kWr64 d 0<bytes> (dmaRaw a)
    kWr32 d 8<bytes> (int len)
    kWr16 d 12<bytes> flags
    kWr16 d 14<bytes> next

// Submit a read request for one 512-byte sector
// Returns 1 on success, 0 on failure
let mutable blkReqBuf : KPtr = kptrNull   // 16 bytes for request header
let mutable blkStatusBuf : KPtr = kptrNull // 1 byte for status

let virtioBlkReadK (sector: int64) (dataBuf: KPtr) =
    if blkReqBuf = kptrNull then
        blkReqBuf <- pageAllocK ()
        blkStatusBuf <- kAdd blkReqBuf sectorBytes  // reuse same page
    // Write request header: type=0 (read), reserved=0, sector
    kWr32 blkReqBuf 0<bytes> 0          // type = VIRTIO_BLK_T_IN (read)
    kWr32 blkReqBuf 4<bytes> 0          // reserved
    kWr64 blkReqBuf 8<bytes> sector     // sector number

    // Write status byte = 0xFF (will be overwritten by device)
    kWr8 blkStatusBuf 0<bytes> 0xFF

    // Allocate 3 descriptors
    let d0 = vqAllocDesc ()
    let d1 = vqAllocDesc ()
    let d2 = vqAllocDesc ()
    if d0 < 0 || d1 < 0 || d2 < 0 then 0
    else
        // header (device-readable) -> data (NEXT | WRITE) -> status (WRITE)
        vqWriteDesc vqDescBase d0 (dmaOfKva blkReqBuf) 16<bytes> 1 d1
        vqWriteDesc vqDescBase d1 (dmaOfKva dataBuf) sectorBytes 3 d2
        vqWriteDesc vqDescBase d2 (dmaOfKva blkStatusBuf) 1<bytes> 2 0

        // Add to available ring
        kWr16 vqAvailBase (vqAvailOff (vqAvailIdx &&& (vqSize - 1))) d0
        dmaWmb ()
        vqAvailIdx <- vqAvailIdx + 1
        kWr16 vqAvailBase 2<bytes> vqAvailIdx
        dmaWmb ()

        // Notify device (queue 0)
        ioWr16 (ioPortOf vblkBar0) 0x10<regoff> 0

        // Poll for completion
        let mutable done_ = 0
        let mutable timeout = 1000000
        while done_ = 0 && timeout > 0 do
            let usedIdx = kRd16 vqUsedBase 2<bytes> &&& 0xFFFF
            if usedIdx <> vqLastUsed then
                done_ <- 1
            else
                timeout <- timeout - 1
                cpuRelax ()

        if done_ = 1 then
            dmaRmb ()
            vqLastUsed <- vqLastUsed + 1
            // Free descriptors
            vqFreeDesc d2
            vqFreeDesc d1
            vqFreeDesc d0
            // Check status
            let status = kRd8 blkStatusBuf 0<bytes>
            if status = 0 then 1 else 0
        else
            vqFreeDesc d2
            vqFreeDesc d1
            vqFreeDesc d0
            0



// ============================================================================
// Generalized virtqueue (multi-queue support)
// ============================================================================

// Per-queue context: one raw page (shared kernel table, RC.md 9.3), 64 bytes
// per queue, every field a 64-bit word:
// [+0]  descBase(KPtr) [+8]  availBase(KPtr) [+16] usedBase(KPtr)
// [+24] size [+32] freeHead [+40] availIdx [+48] lastUsed [+56] last used len
let vqCtxStride = 64<bytes>
let mutable vqCtxBase : KPtr = kptrNull

let vqfDescBase = 0<bytes>
let vqfAvailBase = 8<bytes>
let vqfUsedBase = 16<bytes>
let vqfSize = 24<bytes>
let vqfFreeHead = 32<bytes>
let vqfAvailIdx = 40<bytes>
let vqfLastUsed = 48<bytes>
let vqfLastLen = 56<bytes>

// Allocate the table once (kernel init, before any vqInitQueue*).
let vqCtxInit () =
    if vqCtxBase = kptrNull then
        vqCtxBase <- vqAllocPages 1<pages>

let vqCtxK (qi: int) : KPtr = kAdd vqCtxBase (qi * vqCtxStride)
let vqGetK (qi: int) (field: int<bytes>) : KPtr = kRdPtr (vqCtxK qi) field
let vqGetI (qi: int) (field: int<bytes>) : int = int (kRd64 (vqCtxK qi) field)
let vqSetI (qi: int) (field: int<bytes>) (v: int) = kWr64 (vqCtxK qi) field (int64 v)


// Ring memory for queue qi of `size` entries; returns the KPtr (kptrNull = no
// memory). Shared by the legacy and the modern transport.
let vqSetupRing (qi: int) (size: int) : KPtr =
    let usedOff = vqUsedOff size
    let mem = vqAllocPages (vqPages size usedOff)
    if mem <> kptrNull then
        let c = vqCtxK qi
        vqSetI qi vqfSize size
        kWrPtr c vqfDescBase mem
        kWrPtr c vqfAvailBase (kAdd mem (vqDescOff size))
        kWrPtr c vqfUsedBase (kAdd mem usedOff)
        // Init free list: each descriptor next points to i+1
        let mutable i = 0
        while i < size - 1 do
            kWr16 mem (vqDescNextOff i) (i + 1)
            i <- i + 1
        kWr16 mem (vqDescNextOff (size - 1)) 0xFFFF
        vqSetI qi vqfFreeHead 0
        vqSetI qi vqfAvailIdx 0
        vqSetI qi vqfLastUsed 0
        vqSetI qi vqfLastLen 0
    mem

// Initialize a virtqueue for a device. Returns queue size or 0.
let vqInitQueue (qi: int) (bar0: int) (queueIdx: int) =
    let io = ioPortOf bar0
    ioWr16 io 0x0E<regoff> queueIdx
    let size = ioRd16 io 0x0C<regoff> &&& 0xFFFF
    if size = 0 then 0
    else
        let mem = vqSetupRing qi size
        if mem = kptrNull then 0
        else
            // Tell device the queue PFN
            ioWr32 io 0x08<regoff> (vqPfn mem)
            size

let vqAllocDescQ (qi: int) =
    let freeHead = vqGetI qi vqfFreeHead
    if freeHead = 0xFFFF then -1
    else
        let next = kRd16 (vqGetK qi vqfDescBase) (vqDescNextOff freeHead) &&& 0xFFFF
        vqSetI qi vqfFreeHead next
        freeHead

let vqFreeDescQ (qi: int) (idx: int) =
    kWr16 (vqGetK qi vqfDescBase) (vqDescNextOff idx) (vqGetI qi vqfFreeHead)
    vqSetI qi vqfFreeHead idx

// Typed descriptor writers (device address).
let vqSetDescD (qi: int) (idx: int) (a: DmaAddr) (len: int<bytes>) (flags: int) =
    vqWriteDesc (vqGetK qi vqfDescBase) idx a len flags 0  // next (no chaining)

let vqSetDescChainD (qi: int) (idx: int) (a: DmaAddr) (len: int<bytes>) (flags: int) (next: int) =
    vqWriteDesc (vqGetK qi vqfDescBase) idx a len (flags ||| 1) next  // NEXT flag


let vqPushAvail (qi: int) (descIdx: int) =
    let availBase = vqGetK qi vqfAvailBase
    let size = vqGetI qi vqfSize
    let idx = vqGetI qi vqfAvailIdx
    kWr16 availBase (vqAvailOff (idx &&& (size - 1))) descIdx
    dmaWmb ()
    let newIdx = idx + 1
    vqSetI qi vqfAvailIdx newIdx
    kWr16 availBase 2<bytes> newIdx
    dmaWmb ()

// Last polled used ring entry length (set by vqPollUsed). Global, kept for
// unported callers; vqUsedLenQ qi is the per-queue copy.
let mutable vqLastUsedLen = 0

// 1 when queue qi has a used entry not yet consumed.
let vqUsedPending (qi: int) =
    let usedIdx = kRd16 (vqGetK qi vqfUsedBase) 2<bytes> &&& 0xFFFF
    if usedIdx <> (vqGetI qi vqfLastUsed &&& 0xFFFF) then 1 else 0

// Length of the entry the last vqPollUsed on queue qi returned.
let vqUsedLenQ (qi: int) = vqGetI qi vqfLastLen

// Poll used ring. Returns descriptor index or -1. Sets vqLastUsedLen and the
// queue's own last-length slot (vqUsedLenQ).
let vqPollUsed (qi: int) =
    let usedBase = vqGetK qi vqfUsedBase
    let lastUsed = vqGetI qi vqfLastUsed
    let usedIdx = kRd16 usedBase 2<bytes> &&& 0xFFFF
    if usedIdx = (lastUsed &&& 0xFFFF) then -1
    else
        dmaRmb ()
        let size = vqGetI qi vqfSize
        let elem = kAdd usedBase (vqUsedElemOff (lastUsed &&& (size - 1)))
        let descIdx = kRd32 elem 0<bytes>
        let len = kRd32 elem 4<bytes>
        vqLastUsedLen <- len
        vqSetI qi vqfLastLen len
        vqSetI qi vqfLastUsed (lastUsed + 1)
        descIdx

// ============================================================================
// BGA (Bochs Graphics Adapter) framebuffer
// ============================================================================

let mutable bgaFb : MmioBase = mmioOf 0L
let mutable bgaFbWidth = 0
let mutable bgaFbHeight = 0
let mutable bgaFound = 0

let bgaWriteReg (index: int) (value: int) =
    ioWr16 (ioPortOf 0x01CE) 0<regoff> index
    ioWr16 (ioPortOf 0x01CF) 0<regoff> value

let bgaSetModeM (fb: MmioBase) (w: int) (h: int) =
    bgaWriteReg 0x04 0x00    // disable
    bgaWriteReg 0x01 w       // xres
    bgaWriteReg 0x02 h       // yres
    bgaWriteReg 0x03 32      // bpp
    bgaWriteReg 0x04 0x41    // enable + LFB + no clear
    bgaFb <- fb
    bgaFbWidth <- w
    bgaFbHeight <- h


let bgaFind () =
    let i = pciFindId 0x1234 0x1111 0
    if bgaFound = 0 && i >= 0 then
        // 32-bit prefetchable BAR: bits 31:4 are the base (zero-extended)
        bgaFb <- mmioOf (int64 (pciEntRead32 i 0x10) &&& 0xFFFFFFF0L)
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
            regWr32 bgaFb ((y * w + x) * 4<regoff>) colors.[ci]
            x <- x + 1
        y <- y + 1

// ============================================================================
// Modern virtio PCI transport (for modern-only devices)
// ============================================================================

// Firmware may place the modern BAR above the initial identity map. Map
// just the advertised window, before enabling any queues on this device.
let private virtioMapCap (bdf: Bdf) (cap: int<regoff>) (cfgType: int) =
    let index = pciRd8 bdf (cap + 4<regoff>)
    let offset = u32ToI64 (pciRd32 bdf (cap + 8<regoff>))
    let length = pciRd32 bdf (cap + 12<regoff>)
    let minimum = if cfgType = 1 then 56 elif cfgType = 2 then 2 else 1
    let bar = pciBarOf bdf index
    if index >= 6 || not (barIsMem bar) || length < minimum then mmioOf 0L
    else
        let baseAddr = int64 (barPhys bar)
        let start = paddrOf (baseAddr + offset)
        if baseAddr <= 0L || offset + int64 length > int64 (barBytes bar) ||
           pageMapIdentityRangeP start length = 0 then mmioOf 0L
        else mmioOf (int64 (kvaOfPaddr start))

// Address of the virtio capability of type cfgType (1 common, 2 notify,
// 3 ISR, 4 device); mmioOf 0L when absent.
let virtioPciFindCfgM (bus: int) (dev: int) (func: int) (cfgType: int) : MmioBase =
    let status = pciRead16 bus dev func 0x06
    if status &&& 0x10 = 0 then mmioOf 0L
    else
        let mutable ptr = pciRead8 bus dev func 0x34 &&& 0xFC
        let mutable result = mmioOf 0L
        let mutable safety = 48
        while ptr <> 0 && result = mmioOf 0L && safety > 0 do
            let capId = pciRead8 bus dev func ptr
            if capId = 0x09 then
                let ct = pciRead8 bus dev func (ptr + 3)
                let capLen = pciRead8 bus dev func (ptr + 2)
                if ct = cfgType && capLen >= (if ct = 2 then 20 else 16) then
                    result <- virtioMapCap (bdfOf bus dev func) (ptr * 1<regoff>) cfgType
            ptr <- pciRead8 bus dev func (ptr + 1) &&& 0xFC
            safety <- safety - 1
        result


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

// Start after reset. Leave DRIVER_OK to the driver so it can finish setting
// up its queues first. An empty low word is valid (e.g. a 2D-only GPU).
let virtioModernNegotiateM (common: MmioBase) (driverFeatLo: int) (driverFeatHi: int) =
    let mutable cfg = regStruct<VirtioCommonCfg> common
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
    if acceptedHi &&& 1 <> 0 then cfg.deviceStatus <- 11uy // VERSION_1, FEATURES_OK
    let ok = cfg.deviceStatus &&& 0xC8uy = 8uy
    if not ok then cfg.deviceStatus <- 0x83uy // FAILED
    struct (ok, acceptedLo)

let virtioModernInitWithFeaturesM (common: MmioBase) (driverFeatLo: int) (driverFeatHi: int) : int =
    let mutable cfg = regStruct<VirtioCommonCfg> common
    cfg.deviceStatus <- 0uy
    let struct (ok, acceptedLo) = virtioModernNegotiateM common driverFeatLo driverFeatHi
    if not ok then 0
    else
        cfg.deviceStatus <- 15uy
        acceptedLo

// The queue's MSI-X route must be accepted before queue_enable. A negative
// vector leaves the default NO_VECTOR route in place for polled devices.
let vqInitQueueModernVectorM (qi: int) (common: MmioBase) (queueIdx: int) (vector: int) =
    let mutable cfg = regStruct<VirtioCommonCfg> common
    cfg.queueSelect <- int16 queueIdx
    let size = int cfg.queueSize &&& 0xFFFF
    if vector >= 0 then cfg.queueMsixVector <- int16 vector
    if size = 0 || cfg.deviceStatus &&& 0xC8uy <> 8uy ||
       (vector >= 0 && int cfg.queueMsixVector <> vector) then 0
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

let vqInitQueueModernM (qi: int) (common: MmioBase) (queueIdx: int) =
    vqInitQueueModernVectorM qi common queueIdx -1

// Cache this at queue setup to kick without a queue-select write and read.
let vqSelectedNotifyM (common: MmioBase) (notify: MmioBase) (notifyMul: int) =
    let cfg = regStruct<VirtioCommonCfg> common
    let notifyOff = int cfg.queueNotifyOff &&& 0xFFFF
    regSub notify ((notifyOff * notifyMul) * 1<regoff>)

let vqNotifyModernM (common: MmioBase) (notify: MmioBase) (notifyMul: int) (queueIdx: int) =
    let mutable cfg = regStruct<VirtioCommonCfg> common
    cfg.queueSelect <- int16 queueIdx
    regWr16 (vqSelectedNotifyM common notify notifyMul) 0<regoff> queueIdx

