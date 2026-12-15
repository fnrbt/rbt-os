[<AutoOpen>]
module Virtio

// ============================================================================
// Virtio-blk PCI discovery + initialization
// ============================================================================

// Virtio PCI vendor ID = 0x1AF4, block device ID = 0x1001
let mutable vblkBar0 = 0
let mutable vblkBus = 0
let mutable vblkDev = 0
let mutable vblkFunc = 0
let mutable vblkFound = 0

let virtioBlkFind () =
    let mutable dev = 0
    while dev < 32 do
        let mutable func = 0
        while func < 8 do
            if vblkFound = 0 then
                let id = pciRead32 0 dev func 0x00
                let vid = id &&& 0xFFFF
                let did = (id >>> 16) &&& 0xFFFF
                if vid = 0x1AF4 && did = 0x1001 then
                    vblkBar0 <- pciRead32 0 dev func 0x10 &&& ~~~3
                    vblkBus <- 0
                    vblkDev <- dev
                    vblkFunc <- func
                    vblkFound <- 1
            func <- func + 1
        dev <- dev + 1

// Virtqueue layout for a single queue (queue 0, size 128)
// We allocate contiguous pages for descriptors + avail + used rings.
let mutable vqDescBase = 0     // descriptor table base address
let mutable vqAvailBase = 0    // available ring base
let mutable vqUsedBase = 0     // used ring base
let mutable vqSize = 0         // queue size
let mutable vqFreeHead = 0     // head of free descriptor list
let mutable vqAvailIdx = 0     // next available ring index
let mutable vqLastUsed = 0     // last processed used ring index

// Descriptor: 16 bytes each: addr(8) + len(4) + flags(2) + next(2)
// Available ring: flags(2) + idx(2) + ring[size](2 each) + used_event(2)
// Used ring: flags(2) + idx(2) + ring[size](elem=id(4)+len(4)) + avail_event(2)

let virtioBlkInitQueue () =
    let nb = vblkBar0
    // Select queue 0
    portOut16 (nb + 0x0E) 0
    vqSize <- portIn16 (nb + 0x0C) &&& 0xFFFF
    if vqSize = 0 then ()
    else
        // Allocate aligned memory for virtqueue
        // Desc table: 16 * size, Avail ring: 6 + 2*size, Used ring: 6 + 8*size
        let descBytes = 16 * vqSize
        let availBytes = 6 + 2 * vqSize
        let usedBytes = 6 + 8 * vqSize
        let totalBytes = descBytes + availBytes + usedBytes + 4096  // extra padding
        let pages = (totalBytes + 4095) / 4096
        let mem = pageAllocContiguous pages
        if mem <> 0 then
            // Zero the memory
            let mutable off = 0
            while off < pages * 4096 do
                ptrWrite64 (mem + off) 0
                off <- off + 8

            vqDescBase <- mem
            vqAvailBase <- mem + descBytes
            vqUsedBase <- vqAvailBase + availBytes
            // Align used ring to 4096
            vqUsedBase <- (vqUsedBase + 4095) &&& ~~~4095

            // Initialize free list: each descriptor's next points to i+1
            let mutable i = 0
            while i < vqSize - 1 do
                // next field at offset 14 in each 16-byte descriptor
                ptrWrite16 (vqDescBase + i * 16 + 14) (i + 1)
                i <- i + 1
            ptrWrite16 (vqDescBase + (vqSize - 1) * 16 + 14) 0xFFFF  // end of list
            vqFreeHead <- 0
            vqAvailIdx <- 0
            vqLastUsed <- 0

            // Tell device the queue address (page-aligned PFN)
            portOut32 (nb + 0x08) (mem / 4096)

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
        vqFreeHead <- ptrRead16 (vqDescBase + idx * 16 + 14) &&& 0xFFFF
        idx

// Free a descriptor back to free list
let vqFreeDesc (idx: int) =
    ptrWrite16 (vqDescBase + idx * 16 + 14) vqFreeHead
    vqFreeHead <- idx

// Submit a read request for one 512-byte sector
// Returns 1 on success, 0 on failure
let mutable blkReqBuf = 0   // 16 bytes for request header
let mutable blkStatusBuf = 0 // 1 byte for status

let virtioBlkRead (sector: int) (dataBuf: int) =
    if blkReqBuf = 0 then
        blkReqBuf <- pageAlloc ()
        blkStatusBuf <- blkReqBuf + 512  // reuse same page
    // Write request header: type=0 (read), reserved=0, sector
    ptrWrite32 blkReqBuf 0          // type = VIRTIO_BLK_T_IN (read)
    ptrWrite32 (blkReqBuf + 4) 0    // reserved
    ptrWrite64 (blkReqBuf + 8) sector  // sector number

    // Write status byte = 0xFF (will be overwritten by device)
    ptrWrite8 blkStatusBuf 0xFF

    // Allocate 3 descriptors
    let d0 = vqAllocDesc ()
    let d1 = vqAllocDesc ()
    let d2 = vqAllocDesc ()
    if d0 < 0 || d1 < 0 || d2 < 0 then 0
    else
        // Descriptor 0: request header (device-readable)
        ptrWrite64 (vqDescBase + d0 * 16) blkReqBuf      // addr
        ptrWrite32 (vqDescBase + d0 * 16 + 8) 16          // len
        ptrWrite16 (vqDescBase + d0 * 16 + 12) 1          // flags: NEXT
        ptrWrite16 (vqDescBase + d0 * 16 + 14) d1         // next

        // Descriptor 1: data buffer (device-writable)
        ptrWrite64 (vqDescBase + d1 * 16) dataBuf          // addr
        ptrWrite32 (vqDescBase + d1 * 16 + 8) 512          // len
        ptrWrite16 (vqDescBase + d1 * 16 + 12) 3           // flags: NEXT | WRITE
        ptrWrite16 (vqDescBase + d1 * 16 + 14) d2          // next

        // Descriptor 2: status byte (device-writable)
        ptrWrite64 (vqDescBase + d2 * 16) blkStatusBuf     // addr
        ptrWrite32 (vqDescBase + d2 * 16 + 8) 1            // len
        ptrWrite16 (vqDescBase + d2 * 16 + 12) 2           // flags: WRITE (no NEXT)
        ptrWrite16 (vqDescBase + d2 * 16 + 14) 0           // next (unused)

        // Add to available ring
        let availRingOff = 4 + (vqAvailIdx &&& (vqSize - 1)) * 2
        ptrWrite16 (vqAvailBase + availRingOff) d0
        cpuMfence ()
        vqAvailIdx <- vqAvailIdx + 1
        ptrWrite16 (vqAvailBase + 2) vqAvailIdx  // update avail idx
        cpuMfence ()

        // Notify device (queue 0)
        portOut16 (vblkBar0 + 0x10) 0

        // Poll for completion
        let mutable done_ = 0
        let mutable timeout = 1000000
        while done_ = 0 && timeout > 0 do
            cpuMfence ()
            let usedIdx = ptrRead16 (vqUsedBase + 2) &&& 0xFFFF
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
            let status = ptrRead8 blkStatusBuf
            if status = 0 then 1 else 0
        else
            vqFreeDesc d2
            vqFreeDesc d1
            vqFreeDesc d0
            0


// ============================================================================
// Generalized virtqueue (multi-queue support)
// ============================================================================

// Per-queue context stored in raw memory, 64 bytes each:
// [+0]  descBase(i64) [+8]  availBase(i64) [+16] usedBase(i64)
// [+24] size(i64) [+32] freeHead(i64) [+40] availIdx(i64) [+48] lastUsed(i64)
let vqCtxStride = 64
let mutable vqCtxBase = 0

let vqCtxGet (qi: int) (field: int) = ptrRead64 (vqCtxBase + qi * vqCtxStride + field)
let vqCtxSet (qi: int) (field: int) (v: int) = ptrWrite64 (vqCtxBase + qi * vqCtxStride + field) v

let vqfDescBase = 0
let vqfAvailBase = 8
let vqfUsedBase = 16
let vqfSize = 24
let vqfFreeHead = 32
let vqfAvailIdx = 40
let vqfLastUsed = 48

// Initialize a virtqueue for a device. Returns queue size or 0.
let vqInitQueue (qi: int) (bar0: int) (queueIdx: int) =
    portOut16 (bar0 + 0x0E) queueIdx
    let size = portIn16 (bar0 + 0x0C) &&& 0xFFFF
    if size = 0 then 0
    else
        vqCtxSet qi vqfSize size
        let descBytes = 16 * size
        let availBytes = 6 + 2 * size
        let usedBytes = 6 + 8 * size
        let totalBytes = descBytes + availBytes + usedBytes + 4096
        let pages = (totalBytes + 4095) / 4096
        let mem = pageAllocContiguous pages
        if mem = 0 then 0
        else
            memzero mem (pages * 4096)
            vqCtxSet qi vqfDescBase mem
            vqCtxSet qi vqfAvailBase (mem + descBytes)
            let usedBase = ((mem + descBytes + availBytes) + 4095) &&& ~~~4095
            vqCtxSet qi vqfUsedBase usedBase
            // Init free list: each descriptor next points to i+1
            let mutable i = 0
            while i < size - 1 do
                ptrWrite16 (mem + i * 16 + 14) (i + 1)
                i <- i + 1
            ptrWrite16 (mem + (size - 1) * 16 + 14) 0xFFFF
            vqCtxSet qi vqfFreeHead 0
            vqCtxSet qi vqfAvailIdx 0
            vqCtxSet qi vqfLastUsed 0
            // Tell device the queue PFN
            portOut32 (bar0 + 0x08) (mem / 4096)
            size

let vqAllocDescQ (qi: int) =
    let freeHead = vqCtxGet qi vqfFreeHead
    if freeHead = 0xFFFF then -1
    else
        let descBase = vqCtxGet qi vqfDescBase
        let next = ptrRead16 (descBase + freeHead * 16 + 14) &&& 0xFFFF
        vqCtxSet qi vqfFreeHead next
        freeHead

let vqFreeDescQ (qi: int) (idx: int) =
    let descBase = vqCtxGet qi vqfDescBase
    let freeHead = vqCtxGet qi vqfFreeHead
    ptrWrite16 (descBase + idx * 16 + 14) freeHead
    vqCtxSet qi vqfFreeHead idx

let vqSetDesc (qi: int) (idx: int) (addr: int) (len: int) (flags: int) =
    let descBase = vqCtxGet qi vqfDescBase
    let d = descBase + idx * 16
    ptrWrite64 d addr
    ptrWrite32 (d + 8) len
    ptrWrite16 (d + 12) flags
    ptrWrite16 (d + 14) 0  // next (no chaining)

let vqSetDescChain (qi: int) (idx: int) (addr: int) (len: int) (flags: int) (next: int) =
    let descBase = vqCtxGet qi vqfDescBase
    let d = descBase + idx * 16
    ptrWrite64 d addr
    ptrWrite32 (d + 8) len
    ptrWrite16 (d + 12) (flags ||| 1)  // NEXT flag
    ptrWrite16 (d + 14) next

let vqPushAvail (qi: int) (descIdx: int) =
    let availBase = vqCtxGet qi vqfAvailBase
    let size = vqCtxGet qi vqfSize
    let idx = vqCtxGet qi vqfAvailIdx
    let ringOff = 4 + (idx &&& (size - 1)) * 2
    ptrWrite16 (availBase + ringOff) descIdx
    cpuMfence ()
    let newIdx = idx + 1
    vqCtxSet qi vqfAvailIdx newIdx
    ptrWrite16 (availBase + 2) newIdx
    cpuMfence ()

// Last polled used ring entry length (set by vqPollUsed)
let mutable vqLastUsedLen = 0

// Poll used ring. Returns descriptor index or -1. Sets vqLastUsedLen.
let vqPollUsed (qi: int) =
    let usedBase = vqCtxGet qi vqfUsedBase
    let lastUsed = vqCtxGet qi vqfLastUsed
    cpuMfence ()
    let usedIdx = ptrRead16 (usedBase + 2) &&& 0xFFFF
    if usedIdx = (lastUsed &&& 0xFFFF) then -1
    else
        let size = vqCtxGet qi vqfSize
        let ringOff = 4 + (lastUsed &&& (size - 1)) * 8
        let descIdx = ptrRead32 (usedBase + ringOff)
        vqLastUsedLen <- ptrRead32 (usedBase + ringOff + 4)
        vqCtxSet qi vqfLastUsed (lastUsed + 1)
        descIdx

// ============================================================================
// BGA (Bochs Graphics Adapter) framebuffer
// ============================================================================

let mutable bgaFbAddr = 0
let mutable bgaFbWidth = 0
let mutable bgaFbHeight = 0
let mutable bgaFound = 0

let bgaWriteReg (index: int) (value: int) =
    portOut16 0x01CE index
    portOut16 0x01CF value

let bgaSetMode (fb: int) (w: int) (h: int) =
    bgaWriteReg 0x04 0x00    // disable
    bgaWriteReg 0x01 w       // xres
    bgaWriteReg 0x02 h       // yres
    bgaWriteReg 0x03 32      // bpp
    bgaWriteReg 0x04 0x41    // enable + LFB + no clear
    bgaFbAddr <- fb
    bgaFbWidth <- w
    bgaFbHeight <- h

let bgaFind () =
    let mutable dev = 0
    while dev < 32 do
        let mutable func = 0
        while func < 8 do
            if bgaFound = 0 then
                let id = pciRead32 0 dev func 0x00
                let vid = id &&& 0xFFFF
                let did = (id >>> 16) &&& 0xFFFF
                if vid = 0x1234 && did = 0x1111 then
                    let bar0raw = pciRead32 0 dev func 0x10
                    bgaFbAddr <- bar0raw &&& ~~~0xF
                    bgaFound <- 1
            func <- func + 1
        dev <- dev + 1

let bgaDrawTestBars () =
    if bgaFbAddr = 0 then ()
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
            ptrWrite32 (bgaFbAddr + (y * w + x) * 4) colors.[ci]
            x <- x + 1
        y <- y + 1

// ============================================================================
// Modern virtio PCI transport (for modern-only devices)
// ============================================================================

let virtioPciFindCfg (bus: int) (dev: int) (func: int) (cfgType: int) =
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
                if ct = cfgType then
                    let barIdx = pciRead8 bus dev func (ptr + 4)
                    let offset = pciRead32 bus dev func (ptr + 8)
                    let barReg = 0x10 + barIdx * 4
                    let barVal = pciRead32 bus dev func barReg
                    let barBase =
                        if barVal &&& 1 = 0 then
                            let typ = (barVal >>> 1) &&& 3
                            if typ = 2 then
                                let lo = barVal &&& ~~~0xF
                                let hi = pciRead32 bus dev func (barReg + 4)
                                lo ||| (hi <<< 32)
                            else
                                barVal &&& ~~~0xF
                        else
                            barVal &&& ~~~3
                    result <- barBase + offset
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
[<Struct>]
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

let virtioModernInit (commonBase: int) =
    let mutable cfg = structAt<VirtioCommonCfg> commonBase
    cfg.deviceStatus <- 0uy             // reset
    cfg.deviceStatus <- 1uy             // ACKNOWLEDGE
    cfg.deviceStatus <- 3uy             // DRIVER
    cfg.deviceFeatureSelect <- 0
    let _ = cfg.deviceFeature
    cfg.driverFeatureSelect <- 0
    cfg.driverFeature <- 0
    cfg.deviceStatus <- 11uy            // FEATURES_OK
    let st = cfg.deviceStatus
    if st &&& 8uy = 0uy then ()
    cfg.deviceStatus <- 15uy            // DRIVER_OK

// Feature-aware init. Caller passes the bits it wants in the low (0-31) and
// high (32-63) feature words; the function ANDs against device-advertised
// features and writes the intersection back. Returns the accepted low word so
// the driver can inspect which optional features (e.g. VIRGL) ended up on.
// driverFeatHi should at minimum include bit 0 (= VIRTIO_F_VERSION_1) for
// modern devices.
let virtioModernInitWithFeatures (commonBase: int) (driverFeatLo: int) (driverFeatHi: int) : int =
    let mutable cfg = structAt<VirtioCommonCfg> commonBase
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

let vqInitQueueModern (qi: int) (commonBase: int) (queueIdx: int) =
    let mutable cfg = structAt<VirtioCommonCfg> commonBase
    cfg.queueSelect <- int16 queueIdx
    let size = int cfg.queueSize &&& 0xFFFF
    if size = 0 then 0
    else
        vqCtxSet qi vqfSize size
        let descBytes = 16 * size
        let availBytes = 6 + 2 * size
        let usedBytes = 6 + 8 * size
        let totalBytes = descBytes + availBytes + usedBytes + 4096
        let pages = (totalBytes + 4095) / 4096
        let mem = pageAllocContiguous pages
        if mem = 0 then 0
        else
            memzero mem (pages * 4096)
            vqCtxSet qi vqfDescBase mem
            vqCtxSet qi vqfAvailBase (mem + descBytes)
            let usedBase = ((mem + descBytes + availBytes) + 4095) &&& ~~~4095
            vqCtxSet qi vqfUsedBase usedBase
            let mutable i = 0
            while i < size - 1 do
                ptrWrite16 (mem + i * 16 + 14) (i + 1)
                i <- i + 1
            ptrWrite16 (mem + (size - 1) * 16 + 14) 0xFFFF
            vqCtxSet qi vqfFreeHead 0
            vqCtxSet qi vqfAvailIdx 0
            vqCtxSet qi vqfLastUsed 0
            cfg.queueDescLo <- mem
            cfg.queueDescHi <- 0
            cfg.queueDriverLo <- mem + descBytes
            cfg.queueDriverHi <- 0
            cfg.queueDeviceLo <- usedBase
            cfg.queueDeviceHi <- 0
            cfg.queueEnable <- 1s
            size

let vqNotifyModern (commonBase: int) (notifyBase: int) (notifyMul: int) (queueIdx: int) =
    let mutable cfg = structAt<VirtioCommonCfg> commonBase
    cfg.queueSelect <- int16 queueIdx
    let notifyOff = int cfg.queueNotifyOff &&& 0xFFFF
    ptrWrite16 (notifyBase + notifyOff * notifyMul) queueIdx
