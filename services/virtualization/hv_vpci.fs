[<AutoOpen>]
module HvVpci

// Modern-only virtio PCI. Per-function transport state belongs to the VMM;
// workers receive the same queue setup and notification messages as virtio-mmio.
let private VP_VMM_STATE = 0x8000
let private VP_ISR = 0x40
let private VP_NOTIFY = 0x100
let private VP_NOTIFY_MULTIPLIER = 4
let private VP_CONFIG = 0x200
let private VP_NO_VECTOR = 0xFFFF
let private VP_BUS_MASTER = 4
let private VP_FEATURES_OK = 8
let private VP_DRIVER_OK = 4
let private VP_FAILED = 0x80
let private VP_VERSION_1 = 1L <<< 32
let private VP_ACCESS_PLATFORM = 1L <<< 33
let private VP_RING_RESET = 1L <<< 40
let private VP_QUEUE_RESET = 0x3A

// Per-function: table size, config vector, then one vector per queue.
let private vpState (vm: KPtr) (slot: int) = kAdd vm ((VP_VMM_STATE + slot * 16) * 1<bytes>)
let private vpAttached (vm: KPtr) (slot: int) = kRd16 (vpState vm slot) 0<bytes> <> 0
let private vpQueueVector (queue: int) = (4 + queue * 2) * 1<bytes>

let private vpConfigSize (device: int) =
    if device = 1 then 6        // net MAC
    elif device = 2 then 8      // blk capacity
    elif device = 3 then 12     // console
    elif device = HvRng.VIRTIO_ID_RNG then 0 // rng (no device-specific config)
    elif device = HvBalloon.VIRTIO_ID_BALLOON then HvBalloon.VIRTIO_BALLOON_CONFIG_SIZE // balloon num_pages + actual
    elif device = 16 then 16    // gpu
    elif device = 18 then 136   // input
    elif device = 19 then 8     // vsock (64-bit guest_cid)
    elif device = 23 then 40    // iommu
    elif device = 26 then 40    // virtio-fs (36B tag + 4B num_request_queues)
    elif device = HvVirtioMem.VIRTIO_ID_MEM then HvVirtioMem.VIRTIO_MEM_CONFIG_SIZE // virtio-mem 56B config
    elif device = HvPmem.VIRTIO_ID_PMEM then HvPmem.VIRTIO_PMEM_CONFIG_SIZE
    elif device = 44 then 40    // virtio-media (device_caps, device_type, card[32])
    elif device = hvSoundId then 12 // jacks, streams, channel maps (no control feature)
    else -1

let private vpClass (device: int) =
    if device = 1 then 0x020000
    elif device = 2 then 0x018000
    elif device = 3 then 0x078000
    elif device = HvRng.VIRTIO_ID_RNG then HvRng.VIRTIO_RNG_PCI_CLASS
    elif device = HvBalloon.VIRTIO_ID_BALLOON then HvBalloon.VIRTIO_BALLOON_PCI_CLASS
    elif device = 16 then 0x038000
    elif device = 19 then 0x078000
    elif device = 23 then 0x080600
    elif device = 26 then 0x018000
    elif device = HvVirtioMem.VIRTIO_ID_MEM then HvVirtioMem.VIRTIO_MEM_PCI_CLASS
    elif device = HvPmem.VIRTIO_ID_PMEM then HvPmem.VIRTIO_PMEM_PCI_CLASS
    elif device = 44 then 0x048000
    elif device = hvSoundId then 0x040100
    else 0x098000

let private vpCapability (vm: KPtr) (slot: int) (cap: int) (length: int) (kind: int) (off: int) (region: int) =
    pciAddCap vm slot cap 9
    pciCfgPut vm slot (cap + 2) 1 (int64 length)
    pciCfgPut vm slot (cap + 3) 1 (int64 kind)
    pciCfgPut vm slot (cap + 4) 4 0L      // BAR0, id and padding all zero
    pciCfgPut vm slot (cap + 8) 4 (int64 off)
    pciCfgPut vm slot (cap + 12) 4 (int64 region)

let private vpResetVectors (p: KPtr) =
    kWr16 p 2<bytes> VP_NO_VECTOR
    kWr64 p 4<bytes> -1L

let vPciVirtioInit (vm: KPtr) (slot: int) =
    let s = vioSlot vm slot
    let device = int (kRd64 s (VIO_DEVID * 1<bytes>))
    let configSize = vpConfigSize device
    if configSize >= 0 then
        let nq = int (kRd64 s (VIO_NQ * 1<bytes>))
        let p = vpState vm slot
        kWr16 p 0<bytes> (nq + 1)
        vpResetVectors p
        kWr32 s (VIO_DMA_BLOCKED * 1<bytes>) 1
        pciRegister vm slot 0x1AF4 (0x1040 + device) (vpClass device) 0
        pciCfgPut vm slot 0x2E 2 (int64 device)
        pciAttachMsix vm slot (nq + 1)
        // The network and block workers can retire an individual ring
        // without tearing down the link, disk, or another active queue.
        let ringReset = device = 1 || device = 2
        if ringReset then kWr64 s (VIO_DEVFEAT * 1<bytes>) (kRd64 s (VIO_DEVFEAT * 1<bytes>) ||| VP_RING_RESET)
        vpCapability vm slot 0xB0 16 1 0 (if ringReset then VP_QUEUE_RESET + 2 else 0x38)
        vpCapability vm slot 0xC0 20 2 VP_NOTIFY (nq * VP_NOTIFY_MULTIPLIER)
        pciCfgPut vm slot 0xD0 4 (int64 VP_NOTIFY_MULTIPLIER)
        vpCapability vm slot 0xD4 16 3 VP_ISR 1
        if configSize > 0 then vpCapability vm slot 0xE4 16 4 VP_CONFIG configSize
        if device = 16 then
            // Optional host-visible PCI SHM BAR4/5 (shmid = 1 = VIRTIO_GPU_SHM_ID_HOST_VISIBLE)
            // for VirtIO 1.2 RESOURCE_BLOB (Venus + cross-domain zero-copy).
            let gpuShmStart = kRd64 s ((VIO_CFG + 16) * 1<bytes>)
            let gpuShmSize = kRd64 s ((VIO_CFG + 24) * 1<bytes>)
            if gpuShmSize > 0L then
                pciRegisterShmBar vm slot gpuShmStart (int gpuShmSize)
                HvVirtioPci.vpciWriteShmCap64 vm slot 0x94 4 1 0L gpuShmSize
        elif device = 26 then
            // Optional virtio-fs DAX SHM BAR4/5 (shmid = 0) for FUSE_SETUPMAPPING.
            let fsDaxStart = kRd64 s ((VIO_CFG + 40) * 1<bytes>)
            let fsDaxSize = kRd64 s ((VIO_CFG + 48) * 1<bytes>)
            if fsDaxSize > 0L then
                pciRegisterShmBar vm slot fsDaxStart (int fsDaxSize)
                HvVirtioPci.vpciWriteShmCap64 vm slot 0x94 4 0 0L fsDaxSize
        elif device = HvPmem.VIRTIO_ID_PMEM then
            let pmemStart = kRd64 s (VIO_CFG * 1<bytes>)
            let pmemSize = kRd64 s ((VIO_CFG + 8) * 1<bytes>)
            if pmemSize > 0L then
                pciRegisterShmBar vm slot pmemStart (int pmemSize)
                HvVirtioPci.vpciWriteShmCap64 vm slot 0x94 4 (int HvPmem.VIRTIO_PMEM_SHMEM_REGION_ID) 0L pmemSize

let vPciVirtioSyncIntx (vm: KPtr) (slot: int) =
    if vpAttached vm slot then
        let pending = kRd64 (vioSlot vm slot) (VIO_ISR * 1<bytes>) <> 0L
        pciSetIntx vm slot (pending && not (hvMsixEnabled vm slot))

let private vpRaiseIntx (vm: KPtr) (slot: int) (s: KPtr) (cause: int64) =
    kWr64 s (VIO_ISR * 1<bytes>) (kRd64 s (VIO_ISR * 1<bytes>) ||| cause)
    vPciVirtioSyncIntx vm slot

let private vpOperational (status: int) = status &&& (VP_DRIVER_OK ||| VP_FAILED) = VP_DRIVER_OK

let vPciVirtioBackendEvent (vm: KPtr) (x: int) =
    let slot = x &&& 15
    let isConfig = x &&& 0xF000 = VIO_CODE_CFG
    if not (vpAttached vm slot) then vioMmioBackendEvent vm x
    else
        let s = vioSlot vm slot
        if isConfig then vioUpdateConfig s
        if vpOperational (int (kRd64 s (VIO_STATUS * 1<bytes>))) then
            if hvMsixEnabled vm slot then
                let p = vpState vm slot
                if isConfig then hvMsiRaise vm slot (kRd16 p 2<bytes>)
                else
                    let nq = int (kRd64 s (VIO_NQ * 1<bytes>))
                    let count = kRd16 p 0<bytes>
                    let mutable queues = (x >>> 4) &&& ((1 <<< nq) - 1)
                    let mutable vectors = 0
                    let mutable q = 0
                    while queues <> 0 do
                        if queues &&& 1 <> 0 then
                            let vector = kRd16 p (vpQueueVector q)
                            if vector < count then
                                let bit = 1 <<< vector
                                if vectors &&& bit = 0 then hvMsiRaise vm slot vector
                                vectors <- vectors ||| bit
                        queues <- queues >>> 1
                        q <- q + 1
            else vpRaiseIntx vm slot s (if isConfig then 2L else 1L)

// Keep the software gate shut until the worker acknowledges. The worker
// finishes any current batch before FREEZE, then accepts control traffic
// without touching guest buffers. Retain unsent setup and kicks across it.
let private vpDma (vm: KPtr) (slot: int) (s: KPtr) (enable: bool) =
    if enable <> (kRd32 s (VIO_DMA_BLOCKED * 1<bytes>) = 0) then
        let command = (if enable then VIO_CODE_THAW else VIO_CODE_FREEZE) ||| VIO_PAUSE_DMA
        let expected = (if enable then VIO_CODE_THAWED else VIO_CODE_FROZEN) ||| VIO_PAUSE_DMA
        kWr32 s (VIO_DMA_BLOCKED * 1<bytes>) 1
        if vioFence vm slot command expected vPciVirtioBackendEvent && enable then
            kWr32 s (VIO_DMA_BLOCKED * 1<bytes>) 0

let vPciVirtioCommand (vm: KPtr) (slot: int) (old: int) (command: int) =
    if vpAttached vm slot && (old ^^^ command) &&& VP_BUS_MASTER <> 0 then
        let s = vioSlot vm slot
        vpDma vm slot s (command &&& VP_BUS_MASTER <> 0 && vpOperational (int (kRd64 s (VIO_STATUS * 1<bytes>))))

let vPciVirtioDeviceReset (vm: KPtr) (slot: int) =
    let s = vioSlot vm slot
    kWr32 s (VIO_DMA_BLOCKED * 1<bytes>) 1
    if vioReset vm slot then
        vpResetVectors (vpState vm slot)
        hvMsiDiscardPending vm slot
        vPciVirtioSyncIntx vm slot
        let device = int (kRd64 s (VIO_DEVID * 1<bytes>))
        if device = 16 then kWr32 s (VIO_CFG * 1<bytes>) 0
        elif device = 18 then kZero (kAdd s (VIO_CFG * 1<bytes>)) (136 * 1<bytes>)
        true
    else false

let private vpStatusWrite (vm: KPtr) (slot: int) (s: KPtr) (value: int) =
    if value = 0 then vPciVirtioDeviceReset vm slot |> ignore
    else
        let old = int (kRd64 s (VIO_STATUS * 1<bytes>))
        // The driver may not clear status bits except by resetting. Accept
        // FEATURES_OK only for a subset containing all required features.
        let offered = kRd64 s (VIO_DEVFEAT * 1<bytes>)
        let accepted = kRd64 s (VIO_DRVFEAT * 1<bytes>)
        let required = offered &&& (VP_VERSION_1 ||| VP_ACCESS_PLATFORM)
        let mutable next = old ||| (value &&& 0x8F)
        if old &&& VP_FEATURES_OK = 0 && (next &&& 3 <> 3 || accepted &&& ~~~offered <> 0L || accepted &&& required <> required) then
            next <- next &&& ~~~VP_FEATURES_OK
        if next &&& VP_FEATURES_OK = 0 then next <- next &&& ~~~VP_DRIVER_OK
        kWr64 s (VIO_STATUS * 1<bytes>) (int64 next)
        if vpOperational old <> vpOperational next then
            vpDma vm slot s (pciCommand vm slot &&& VP_BUS_MASTER <> 0 && vpOperational next)

let private vpReadQueue (s: KPtr) (p: KPtr) (off: int) (size: int) =
    let q = int (kRd64 s (VIO_QSEL * 1<bytes>))
    if q >= int (kRd64 s (VIO_NQ * 1<bytes>)) then
        if off = 0x1A && size = 2 then int64 VP_NO_VECTOR else 0L
    else
        let a = vioQ s q
        if off = 0x18 && size = 2 then
            let n = kRd64 a 0<bytes>
            if n = 0L then kRd64 s (VIO_QMAX * 1<bytes>) else n
        elif off = 0x1A && size = 2 then int64 (kRd16 p (vpQueueVector q))
        elif off = 0x1C && size = 2 then kRd64 a 8<bytes>
        elif off = 0x1E && size = 2 then int64 q
        elif off >= 0x20 && off < 0x38 then
            let at = (16 + off - 0x20) * 1<bytes>
            if size = 8 && off &&& 7 = 0 then kRd64 a at
            elif size = 4 && off &&& 3 = 0 then int64 (kRd32 a at) &&& hvM32
            else 0L
        else 0L

let private vpWriteVector (p: KPtr) (at: int<bytes>) (value: int) =
    kWr16 p at (if value < kRd16 p 0<bytes> then value else VP_NO_VECTOR)

let private vpWriteQueue (s: KPtr) (p: KPtr) (off: int) (size: int) (value: int64) =
    let q = int (kRd64 s (VIO_QSEL * 1<bytes>))
    if q < int (kRd64 s (VIO_NQ * 1<bytes>)) then
        let a = vioQ s q
        if off = 0x1A && size = 2 then vpWriteVector p (vpQueueVector q) (int (value &&& 0xFFFFL))
        elif kRd64 a 8<bytes> = 0L then
            if off = 0x18 && size = 2 then
                let n = value &&& 0xFFFFL
                if n > 0L && n <= kRd64 s (VIO_QMAX * 1<bytes>) && n &&& (n - 1L) = 0L then kWr64 a 0<bytes> n
            elif off = 0x1C && size = 2 && value &&& 0xFFFFL = 1L then
                if kRd64 a 0<bytes> = 0L then kWr64 a 0<bytes> (kRd64 s (VIO_QMAX * 1<bytes>))
                vioQueueEnable s q
            elif off >= 0x20 && off < 0x38 then
                let at = (16 + off - 0x20) * 1<bytes>
                if size = 8 && off &&& 7 = 0 then kWr64 a at value
                elif size = 4 && off &&& 3 = 0 then kWr32 a at (int value)

// PCI BAR writes are fenced by the VMM. The worker must surrender the old
// buffers before this write returns, so queue_reset always reads back zero.
let private vpResetQueue (vm: KPtr) (slot: int) (s: KPtr) (p: KPtr) =
    let q = int (kRd64 s (VIO_QSEL * 1<bytes>))
    if q < int (kRd64 s (VIO_NQ * 1<bytes>)) &&
       kRd64 s (VIO_STATUS * 1<bytes>) &&& int64 VP_FEATURES_OK <> 0L &&
       kRd64 s (VIO_DRVFEAT * 1<bytes>) &&& VP_RING_RESET <> 0L then
        let a = vioQ s q
        if kRd64 a 8<bytes> = 0L || vioQueueDisable vm slot q vPciVirtioBackendEvent then
            kZero a 0x30<bytes>
            kWr16 p (vpQueueVector q) VP_NO_VECTOR

let vPciVirtioRead (vm: KPtr) (slot: int) (off: int) (size: int) : int64 =
    let s = vioSlot vm slot
    let p = vpState vm slot
    if off = 0 && size = 4 then kRd64 s (VIO_DEVFSEL * 1<bytes>)
    elif off = 4 && size = 4 then vioDeviceFeatureWord s
    elif off = 8 && size = 4 then kRd64 s (VIO_DRVFSEL * 1<bytes>)
    elif off = 0x0C && size = 4 then
        let sel = kRd64 s (VIO_DRVFSEL * 1<bytes>)
        let value = kRd64 s (VIO_DRVFEAT * 1<bytes>)
        if sel = 0L then value &&& hvM32 elif sel = 1L then (value >>> 32) &&& hvM32 else 0L
    elif off = 0x10 && size = 2 then int64 (kRd16 p 2<bytes>)
    elif off = 0x12 && size = 2 then kRd64 s (VIO_NQ * 1<bytes>)
    elif off = 0x14 && size = 1 then kRd64 s (VIO_STATUS * 1<bytes>)
    elif off = 0x15 && size = 1 then kRd64 s (VIO_CFGGEN * 1<bytes>) &&& 0xFFL
    elif off = 0x16 && size = 2 then kRd64 s (VIO_QSEL * 1<bytes>)
    elif off >= 0x18 && off < 0x38 then vpReadQueue s p off size
    elif off = VP_ISR && size = 1 then
        let pending = kRd64 s (VIO_ISR * 1<bytes>)
        kWr64 s (VIO_ISR * 1<bytes>) 0L
        vPciVirtioSyncIntx vm slot
        pending
    elif off >= VP_CONFIG && off + size <= VP_CONFIG + vpConfigSize (int (kRd64 s (VIO_DEVID * 1<bytes>))) then
        vioReadConfig s (off - VP_CONFIG) size
    else 0L

let vPciVirtioWrite (vm: KPtr) (slot: int) (off: int) (size: int) (value: int64) =
    let s = vioSlot vm slot
    let p = vpState vm slot
    if off = 0 && size = 4 then kWr64 s (VIO_DEVFSEL * 1<bytes>) (value &&& hvM32)
    elif off = 8 && size = 4 then kWr64 s (VIO_DRVFSEL * 1<bytes>) (value &&& hvM32)
    elif off = 0x0C && size = 4 then
        if kRd64 s (VIO_STATUS * 1<bytes>) &&& int64 VP_FEATURES_OK = 0L then vioWriteFeatureWord s value
    elif off = 0x10 && size = 2 then vpWriteVector p 2<bytes> (int (value &&& 0xFFFFL))
    elif off = 0x14 && size = 1 then vpStatusWrite vm slot s (int (value &&& 0xFFL))
    elif off = 0x16 && size = 2 then kWr64 s (VIO_QSEL * 1<bytes>) (value &&& 0xFFFFL)
    elif off >= 0x18 && off < 0x38 then vpWriteQueue s p off size value
    elif off = VP_QUEUE_RESET && size = 2 && value &&& 0xFFFFL = 1L then vpResetQueue vm slot s p
    elif off >= VP_NOTIFY && off < VP_CONFIG && size = 2 then
        let rel = off - VP_NOTIFY
        let q = rel / VP_NOTIFY_MULTIPLIER
        if rel % VP_NOTIFY_MULTIPLIER = 0 && int (value &&& 0xFFFFL) = q && vpOperational (int (kRd64 s (VIO_STATUS * 1<bytes>))) then
            vioQueueNotify s q
    elif off >= VP_CONFIG && off + size <= VP_CONFIG + vpConfigSize (int (kRd64 s (VIO_DEVID * 1<bytes>))) then
        vioWriteDeviceConfig s (off - VP_CONFIG) size value
