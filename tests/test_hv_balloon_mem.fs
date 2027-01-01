module TestHvBalloonMem

// ============================================================================
// Phase 4 Elastic VM RAM Test Suite: virtio-balloon (FREE_PAGE_REPORTING) +
// virtio-mem on Shared MemBudgetCap + VmSpaceReclaimCap + PciSlotCap.
//
// Proves out-of-VMM (zero VMX/SVM):
//   1. Out-of-VMM execution of BOTH virtio-balloon (dev 5, PCI 0x1045) and
//      virtio-mem (dev 24, PCI 0x1058) against mock PciSlotCap + MemBudgetCap
//      + VmSpaceReclaimCap.
//   2. FREE_PAGE_REPORTING whole 2 MiB hugepage reclaim (Linux MAX_ORDER
//      2-4 MiB buddy chunks without fragmenting hugepages) + 4 KiB unmap
//      reclaim + inflate/deflate/stats crediting MemBudgetCap.CurrentBytes.
//   3. Host MemoryPressure(SoftShrink / UrgentShrink / Relieved) propagating
//      down a hierarchical MemBudgetCap tree and driving BOTH virtio-balloon
//      inflate and virtio-mem unplug identically within [MinBytes, MaxBytes].
//   4. Bounds & security: OOB GPA spoofing rejected, duplicate reporting does
//      not double-credit quota, inflate/deflate/plug cannot exceed MaxBytes,
//      and live PciSlotCap revocation cleanly stops both devices with 0 leaks.
// ============================================================================

open System
open MemRegionCap
open HvCaps
open HvVirtioPci
open HvBalloon
open HvVirtioMem

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let expectMemOk (name: string) (r: MemResult<'T>) : 'T =
    match r with
    | MemResult.Ok v ->
        passed <- passed + 1
        v
    | MemResult.Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected MemResult.Ok, got Err %A" name e

let expectHvOk (name: string) (r: HvCapResult<'T>) : 'T =
    match r with
    | HvCapResult.Ok v ->
        passed <- passed + 1
        v
    | HvCapResult.Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected HvCapResult.Ok, got Err %A" name e

let expectHvErr (name: string) (want: HvCapError) (r: HvCapResult<'T>) =
    match r with
    | HvCapResult.Err e when e = want -> passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected HvCapResult.Err %A, got %A" name want other

let MiB (n: int64) = n * 1024L * 1024L
let KiB (n: int64) = n * 1024L

// Split virtqueue guest-RAM helpers
let writeU16 (ram: byte[]) (off: int) (v: uint16) =
    ram.[off] <- byte (v &&& 0xFFus)
    ram.[off + 1] <- byte ((v >>> 8) &&& 0xFFus)

let writeU32 (ram: byte[]) (off: int) (v: uint32) =
    ram.[off] <- byte (v &&& 0xFFu)
    ram.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    ram.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    ram.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let writeU64 (ram: byte[]) (off: int) (v: uint64) =
    for i = 0 to 7 do ram.[off + i] <- byte ((v >>> (i * 8)) &&& 0xFFUL)

let readU16 (ram: byte[]) (off: int) : uint16 =
    uint16 ram.[off] ||| (uint16 ram.[off + 1] <<< 8)

let readU32 (ram: byte[]) (off: int) : uint32 =
    uint32 ram.[off]
    ||| (uint32 ram.[off + 1] <<< 8)
    ||| (uint32 ram.[off + 2] <<< 16)
    ||| (uint32 ram.[off + 3] <<< 24)

let writeDesc (ram: byte[]) (descBase: int) (idx: int) (gpa: uint64) (len: uint32) (flags: uint16) (next: uint16) =
    let o = descBase + idx * 16
    writeU64 ram o gpa
    writeU32 ram (o + 8) len
    writeU16 ram (o + 12) flags
    writeU16 ram (o + 14) next

let pushAvail (ram: byte[]) (availBase: int) (qSize: int) (headIdx: uint16) =
    let curIdx = readU16 ram (availBase + 2)
    let slot = int curIdx &&& (qSize - 1)
    writeU16 ram (availBase + 4 + slot * 2) headIdx
    writeU16 ram (availBase + 2) (curIdx + 1us)

let readUsedIdx (ram: byte[]) (usedBase: int) : uint16 =
    readU16 ram (usedBase + 2)

let setupVirtioDriver
    (t: VirtioPciTransport)
    (features: uint64)
    (queues: (int * int * uint64 * uint64 * uint64 * uint16)[]) =
    // Enable PCI Memory Space + Bus Master
    configWrite t 0x04 2 0x0006UL
    // Reset -> ACKNOWLEDGE -> DRIVER
    bar0Write t 0x14 1 0UL
    bar0Write t 0x14 1 (uint64 VIRTIO_STATUS_ACKNOWLEDGE)
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER))
    // Negotiate features
    bar0Write t 0x08 4 0UL
    bar0Write t 0x0C 4 (features &&& 0xFFFFFFFFUL)
    bar0Write t 0x08 4 1UL
    bar0Write t 0x0C 4 ((features >>> 32) &&& 0xFFFFFFFFUL)
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER ||| VIRTIO_STATUS_FEATURES_OK))
    // Enable MSI-X + unmask all vectors
    configWrite t (CAP_OFF_MSIX + 2) 2 0x8000UL
    for v = 0 to t.MsixTable.Length - 1 do
        bar0Write t (BAR0_MSIX_TABLE_OFFSET + v * 16 + 12) 4 0UL
    bar0Write t 0x10 2 0UL // config_msix_vector = 0
    // Program each virtqueue
    for (qIdx, qSize, descGpa, availGpa, usedGpa, msixVec) in queues do
        bar0Write t 0x16 2 (uint64 qIdx)
        bar0Write t 0x18 2 (uint64 qSize)
        bar0Write t 0x1A 2 (uint64 msixVec)
        bar0Write t 0x20 8 descGpa
        bar0Write t 0x28 8 availGpa
        bar0Write t 0x30 8 usedGpa
        bar0Write t 0x1C 2 1UL
    // DRIVER_OK
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER ||| VIRTIO_STATUS_FEATURES_OK ||| VIRTIO_STATUS_DRIVER_OK))

// Write a 24-byte struct virtio_mem_req into guest RAM
let writeMemReq (ram: byte[]) (gpa: int) (reqType: uint16) (addr: uint64) (nbBlocks: uint16) =
    for i = 0 to 23 do ram.[gpa + i] <- 0uy
    writeU16 ram gpa reqType
    writeU64 ram (gpa + 8) addr
    writeU16 ram (gpa + 16) nbBlocks

// ============================================================================
// Setup Shared Host MemBudgetCap Tree with Two Child VM Budgets:
//   - Host Root Budget: Min = 4 MiB, Max = 32 MiB
//   - VM1 (virtio-balloon): 16 MiB RAM (all resident), Min = 4 MiB, Max = 16 MiB
//   - VM2 (virtio-mem): 16 MiB RAM (4 MiB base resident + 12 MiB virtio-mem
//     unplugged hotplug window), Min = 4 MiB, Max = 16 MiB
// ============================================================================
printfn "--- Section 1: Out-of-VMM virtio-balloon + virtio-mem Setup ---"

let rootBudget = expectMemOk "create host root budget 32MiB" (createPageArrayBudget (MiB 4L) (MiB 32L) (fun () -> ()) (fun () -> ()))
let balloonBudget = expectMemOk "attenuate VM1 balloon budget [4..16MiB]" (attenuateBudget rootBudget (MiB 4L) (MiB 16L))
let memBudget = expectMemOk "attenuate VM2 virtio-mem budget [4..16MiB]" (attenuateBudget rootBudget (MiB 4L) (MiB 16L))

// VM1: 16 MiB total, all 16 MiB initially resident -> charges 16 MiB
let (vm1Space, vm1Host) = expectHvOk "create elastic VM1 (16MiB resident)" (createElasticMockVmSpace 1 (int (MiB 16L)) (int (MiB 16L)) balloonBudget)
check "VM1 charged 16MiB to balloonBudget" (balloonBudget.CurrentBytes = MiB 16L)
check "VM1 charged 16MiB to host rootBudget" (rootBudget.CurrentBytes = MiB 16L)

// VM2: 16 MiB address space: [0..4MiB) base resident (4 MiB), [4MiB..16MiB) virtio-mem unplugged (12 MiB)
let (vm2Space, vm2Host) = expectHvOk "create elastic VM2 (4MiB resident + 12MiB hotplug)" (createElasticMockVmSpace 2 (int (MiB 16L)) (int (MiB 4L)) memBudget)
check "VM2 charged 4MiB to memBudget" (memBudget.CurrentBytes = MiB 4L)
check "host rootBudget = 20MiB (16 + 4)" (rootBudget.CurrentBytes = MiB 20L)

// Attach virtio-balloon to VM1 via PciSlotCap + MemBudgetCap + VmSpaceReclaimCap
let vm1Reclaim = expectHvOk "attenuate VM1 reclaim cap" (attenuateReclaim vm1Space balloonBudget)
let vm1Dma = expectHvOk "attenuate VM1 DmaView" (attenuateDmaView vm1Space (guestPA 0L) (MiB 16L * 1L<bytes>) dmaReadWrite None)
let vm1IrqIntx = expectHvOk "VM1 INTx IRQ 16" (attenuateIrq vm1Space 16)
let vm1IrqCfg = expectHvOk "VM1 MSI-X cfg IRQ 40" (attenuateIrq vm1Space 40)
let vm1IrqQ0 = expectHvOk "VM1 MSI-X q0 IRQ 41" (attenuateIrq vm1Space 41)
let vm1IrqQ1 = expectHvOk "VM1 MSI-X q1 IRQ 42" (attenuateIrq vm1Space 42)
let vm1IrqQ2 = expectHvOk "VM1 MSI-X q2 IRQ 43" (attenuateIrq vm1Space 43)
let vm1IrqQ3 = expectHvOk "VM1 MSI-X q3 IRQ 44" (attenuateIrq vm1Space 44)
let vm1Slot = expectHvOk "create VM1 PciSlotCap" (createPciSlotCap 5 { Bus = 0; Device = 6; Function = 0 } inertPciTrapPort vm1Dma None vm1IrqIntx)
let (balloonTx, balloonSt) =
    expectHvOk "attach virtio-balloon to VM1 slot"
        (HvBalloon.attachToSlot balloonBudget vm1Reclaim vm1Slot [| vm1IrqCfg; vm1IrqQ0; vm1IrqQ1; vm1IrqQ2; vm1IrqQ3 |] 0xD0050000L)

// Verify virtio-balloon PCI identity & features
check "virtio-balloon Vendor = 0x1AF4" (configRead balloonTx 0x00 2 = 0x1AF4UL)
check "virtio-balloon PCI Device ID = 0x1045 (dev 5)" (configRead balloonTx 0x02 2 = 0x1045UL)
check "virtio-balloon Revision = 1" (configRead balloonTx 0x08 1 = 1UL)
check "virtio-balloon num_queues = 4" (bar0Read balloonTx 0x12 2 = 4UL)
bar0Write balloonTx 0x00 4 0UL
let balloonFeatLo = bar0Read balloonTx 0x04 4
check "balloon offers MUST_TELL_HOST|STATS_VQ|DEFLATE_ON_OOM|FREE_PAGE_REPORTING"
    ((balloonFeatLo &&& 0x27UL) = 0x27UL)
bar0Write balloonTx 0x00 4 1UL
check "balloon offers VIRTIO_F_VERSION_1" ((bar0Read balloonTx 0x04 4 &&& 1UL) = 1UL)

// Setup virtio-balloon driver with all 4 queues (rings live in first 1 MiB of VM1 RAM)
let bQ0Desc, bQ0Avail, bQ0Used = 0x10000UL, 0x11000UL, 0x12000UL
let bQ1Desc, bQ1Avail, bQ1Used = 0x14000UL, 0x15000UL, 0x16000UL
let bQ2Desc, bQ2Avail, bQ2Used = 0x18000UL, 0x19000UL, 0x1A000UL
let bQ3Desc, bQ3Avail, bQ3Used = 0x1C000UL, 0x1D000UL, 0x1E000UL
setupVirtioDriver balloonTx VIRTIO_BALLOON_FEATURES_DEFAULT [|
    (VIRTIO_BALLOON_VQ_INFLATE,   16, bQ0Desc, bQ0Avail, bQ0Used, 1us)
    (VIRTIO_BALLOON_VQ_DEFLATE,   16, bQ1Desc, bQ1Avail, bQ1Used, 2us)
    (VIRTIO_BALLOON_VQ_STATS,     16, bQ2Desc, bQ2Avail, bQ2Used, 3us)
    (VIRTIO_BALLOON_VQ_REPORTING, 16, bQ3Desc, bQ3Avail, bQ3Used, 4us)
|]
check "virtio-balloon reached DRIVER_OK" ((bar0Read balloonTx 0x14 1 &&& uint64 VIRTIO_STATUS_DRIVER_OK) <> 0UL)

// Attach virtio-mem to VM2 via PciSlotCap + MemBudgetCap + VmSpaceReclaimCap
// Region: [4MiB .. 16MiB) = 12 MiB region, 12 MiB usable, 8 MiB initial requested_size
let vm2Reclaim = expectHvOk "attenuate VM2 reclaim cap" (attenuateReclaim vm2Space memBudget)
let vm2Dma = expectHvOk "attenuate VM2 DmaView" (attenuateDmaView vm2Space (guestPA 0L) (MiB 16L * 1L<bytes>) dmaReadWrite None)
let vm2IrqIntx = expectHvOk "VM2 INTx IRQ 17" (attenuateIrq vm2Space 17)
let vm2IrqCfg = expectHvOk "VM2 MSI-X cfg IRQ 50" (attenuateIrq vm2Space 50)
let vm2IrqQ0 = expectHvOk "VM2 MSI-X q0 IRQ 51" (attenuateIrq vm2Space 51)
let vm2Slot = expectHvOk "create VM2 PciSlotCap" (createPciSlotCap 4 { Bus = 0; Device = 5; Function = 0 } inertPciTrapPort vm2Dma None vm2IrqIntx)
let (memTx, memSt) =
    expectHvOk "attach virtio-mem to VM2 slot"
        (HvVirtioMem.attachToSlot memBudget vm2Reclaim vm2Slot [| vm2IrqCfg; vm2IrqQ0 |] 0xD0040000L 0us (guestPA (MiB 4L)) (MiB 12L) (MiB 12L) (MiB 8L))

// Verify virtio-mem PCI identity & 56-byte config space
check "virtio-mem Vendor = 0x1AF4" (configRead memTx 0x00 2 = 0x1AF4UL)
check "virtio-mem PCI Device ID = 0x1058 (dev 24)" (configRead memTx 0x02 2 = 0x1058UL)
check "virtio-mem Revision = 1" (configRead memTx 0x08 1 = 1UL)
check "virtio-mem num_queues = 1" (bar0Read memTx 0x12 2 = 1UL)
check "virtio-mem config block_size = 2MiB" (bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x00) 8 = uint64 (MiB 2L))
check "virtio-mem config node_id = 0" (bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x08) 2 = 0UL)
check "virtio-mem config addr = 4MiB" (bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x10) 8 = uint64 (MiB 4L))
check "virtio-mem config region_size = 12MiB" (bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x18) 8 = uint64 (MiB 12L))
check "virtio-mem config usable_region_size = 12MiB" (bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x20) 8 = uint64 (MiB 12L))
check "virtio-mem config plugged_size = 0" (bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x28) 8 = 0UL)
check "virtio-mem config requested_size = 8MiB" (bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x30) 8 = uint64 (MiB 8L))
// Also verify split 32-bit config read matches 64-bit value
let reqLo = bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x30) 4
let reqHi = bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x34) 4
check "virtio-mem 32-bit LE config reads match 64-bit requested_size" ((reqLo ||| (reqHi <<< 32)) = uint64 (MiB 8L))

let mQ0Desc, mQ0Avail, mQ0Used = 0x10000UL, 0x11000UL, 0x12000UL
setupVirtioDriver memTx VIRTIO_MEM_FEATURES_DEFAULT [|
    (0, 16, mQ0Desc, mQ0Avail, mQ0Used, 1us)
|]
check "virtio-mem reached DRIVER_OK" ((bar0Read memTx 0x14 1 &&& uint64 VIRTIO_STATUS_DRIVER_OK) <> 0UL)

// ============================================================================
// Section 2: FREE_PAGE_REPORTING (Whole 2 MiB Hugepages + 4 KiB Ranges) +
//            Inflate / Deflate / Statsq Crediting MemBudgetCap Accurately
// ============================================================================
printfn "--- Section 2: FREE_PAGE_REPORTING 2 MiB Hugepage + 4 KiB Reclaim ---"

// Poison sentinel bytes inside VM1 RAM to prove security scrub on reclaim
vm1Host.Ram.[int (MiB 2L) + 123] <- 0xAAuy
vm1Host.Ram.[int (MiB 4L) + 456] <- 0xBBuy
vm1Host.Ram.[int (MiB 6L) + 0x2000] <- 0xCCuy
vm1Host.Ram.[int (MiB 8L) + 789] <- 0xDDuy

// 2a. Linux buddy MAX_ORDER 4 MiB chunk at [2MiB .. 6MiB) via reporting_vq (vq 3)
writeDesc vm1Host.Ram (int bQ3Desc) 0 (uint64 (MiB 2L)) (uint32 (MiB 4L)) VRING_DESC_F_WRITE 0us
pushAvail vm1Host.Ram (int bQ3Avail) 16 0us
bar0Write balloonTx (BAR0_NOTIFY_OFFSET + VIRTIO_BALLOON_VQ_REPORTING * BAR0_NOTIFY_MULTIPLIER) 2 (uint64 VIRTIO_BALLOON_VQ_REPORTING)

check "reporting_vq used idx = 1" (readUsedIdx vm1Host.Ram (int bQ3Used) = 1us)
check "4 MiB buddy chunk reclaimed as 2 whole 2 MiB hugepages (0 4K splits!)"
    (vm1Host.ReclaimedHugepages = 2 && vm1Reclaim.ReclaimedHugepages = 2 && vm1Host.Reclaimed4KPages = 0)
check "4 MiB RAM scrubbed to 0" (vm1Host.Ram.[int (MiB 2L) + 123] = 0uy && vm1Host.Ram.[int (MiB 4L) + 456] = 0uy)
check "balloonBudget credited 4 MiB (16 -> 12 MiB)" (balloonBudget.CurrentBytes = MiB 12L)
check "rootBudget credited 4 MiB (20 -> 16 MiB)" (rootBudget.CurrentBytes = MiB 16L)
check "reporting_vq delivered MSI-X vector 44" (vm1Host.IrqCounts.[44] = 1)

// 2b. Arbitrary 4 KiB range (16 KiB = 4 pages at 0x602000) via reporting_vq
writeDesc vm1Host.Ram (int bQ3Desc) 1 (uint64 (MiB 6L + KiB 8L)) (uint32 (KiB 16L)) VRING_DESC_F_WRITE 0us
pushAvail vm1Host.Ram (int bQ3Avail) 16 1us
bar0Write balloonTx (BAR0_NOTIFY_OFFSET + VIRTIO_BALLOON_VQ_REPORTING * BAR0_NOTIFY_MULTIPLIER) 2 (uint64 VIRTIO_BALLOON_VQ_REPORTING)

check "16 KiB unaligned range reclaimed via 4 KiB path (4 pages)"
    (vm1Host.Reclaimed4KPages = 4 && vm1Host.ReclaimedHugepages = 2)
check "4 KiB reported page scrubbed" (vm1Host.Ram.[int (MiB 6L) + 0x2000] = 0uy)
check "balloonBudget credited 16 KiB accurately" (balloonBudget.CurrentBytes = MiB 12L - KiB 16L)
check "rootBudget credited 16 KiB accurately" (rootBudget.CurrentBytes = MiB 16L - KiB 16L)

// 2c. Mixed range spanning leading 4 KiB + whole 2 MiB hugepage [8MiB..10MiB) + trailing 4 KiB
//     Range: [0x7FC000 .. 0xA04000) = 16 KiB leading + 2 MiB hugepage + 16 KiB trailing = 2 MiB + 32 KiB
writeDesc vm1Host.Ram (int bQ3Desc) 2 (uint64 (MiB 8L - KiB 16L)) (uint32 (MiB 2L + KiB 32L)) VRING_DESC_F_WRITE 0us
pushAvail vm1Host.Ram (int bQ3Avail) 16 2us
bar0Write balloonTx (BAR0_NOTIFY_OFFSET + VIRTIO_BALLOON_VQ_REPORTING * BAR0_NOTIFY_MULTIPLIER) 2 (uint64 VIRTIO_BALLOON_VQ_REPORTING)

check "mixed range reclaimed middle 2 MiB as whole hugepage + 8 edge 4K pages"
    (vm1Host.ReclaimedHugepages = 3 && vm1Host.Reclaimed4KPages = 12)
check "middle 2 MiB hugepage scrubbed" (vm1Host.Ram.[int (MiB 8L) + 789] = 0uy)
check "balloonBudget exact after mixed range (10MiB - 48KiB)" (balloonBudget.CurrentBytes = MiB 10L - KiB 48L)

// 2d. Duplicate reporting of already-reclaimed [2MiB..4MiB) MUST NOT double-credit budget!
let beforeDupBudget = balloonBudget.CurrentBytes
let beforeDupHuge = vm1Host.ReclaimedHugepages
writeDesc vm1Host.Ram (int bQ3Desc) 3 (uint64 (MiB 2L)) (uint32 (MiB 2L)) VRING_DESC_F_WRITE 0us
pushAvail vm1Host.Ram (int bQ3Avail) 16 3us
bar0Write balloonTx (BAR0_NOTIFY_OFFSET + VIRTIO_BALLOON_VQ_REPORTING * BAR0_NOTIFY_MULTIPLIER) 2 (uint64 VIRTIO_BALLOON_VQ_REPORTING)
check "duplicate reporting does NOT double-credit MemBudgetCap"
    (balloonBudget.CurrentBytes = beforeDupBudget && vm1Host.ReclaimedHugepages = beforeDupHuge)

// 2e. inflateq (vq 0): 512 contiguous 2 MiB-aligned PFNs at [12MiB..14MiB) coalesce into whole 2 MiB hugepage!
let pfnBufGpa = 0x20000
let startPfn12M = uint32 (MiB 12L / PageSize64)
for i = 0 to 511 do
    writeU32 vm1Host.Ram (pfnBufGpa + i * 4) (startPfn12M + uint32 i)
writeDesc vm1Host.Ram (int bQ0Desc) 0 (uint64 pfnBufGpa) (512u * 4u) 0us 0us
pushAvail vm1Host.Ram (int bQ0Avail) 16 0us
bar0Write balloonTx (BAR0_NOTIFY_OFFSET + VIRTIO_BALLOON_VQ_INFLATE * BAR0_NOTIFY_MULTIPLIER) 2 (uint64 VIRTIO_BALLOON_VQ_INFLATE)

check "inflateq 512 contiguous 2MiB-aligned PFNs coalesced to whole 2 MiB hugepage"
    (vm1Host.ReclaimedHugepages = 4 && balloonSt.InflatedBytes = MiB 2L)
check "balloonBudget credited 2 MiB by inflateq (8MiB - 48KiB)" (balloonBudget.CurrentBytes = MiB 8L - KiB 48L)
check "inflateq delivered MSI-X vector 41" (vm1Host.IrqCounts.[41] = 1)

// Guest writes `actual` config field (offset 4); verify read-only `num_pages` ignores writes
bar0Write balloonTx (BAR0_DEVICE_CFG_OFFSET + 4) 4 512UL
bar0Write balloonTx (BAR0_DEVICE_CFG_OFFSET + 0) 4 9999UL // read-only, must be ignored!
check "balloon `actual` updated to 512" (bar0Read balloonTx (BAR0_DEVICE_CFG_OFFSET + 4) 4 = 512UL)
check "balloon `num_pages` read-only to guest (still 0)" (bar0Read balloonTx (BAR0_DEVICE_CFG_OFFSET + 0) 4 = 0UL)

// 2f. deflateq (vq 1): restore 512 PFNs at [12MiB..14MiB) -> charges 2 MiB back!
writeDesc vm1Host.Ram (int bQ1Desc) 0 (uint64 pfnBufGpa) (512u * 4u) 0us 0us
pushAvail vm1Host.Ram (int bQ1Avail) 16 0us
bar0Write balloonTx (BAR0_NOTIFY_OFFSET + VIRTIO_BALLOON_VQ_DEFLATE * BAR0_NOTIFY_MULTIPLIER) 2 (uint64 VIRTIO_BALLOON_VQ_DEFLATE)

check "deflateq restored 2 MiB hugepage" (vm1Host.RestoredHugepages = 1 && balloonSt.DeflatedBytes = MiB 2L)
check "balloonBudget charged 2 MiB back (10MiB - 48KiB)" (balloonBudget.CurrentBytes = MiB 10L - KiB 48L)
check "deflateq delivered MSI-X vector 42" (vm1Host.IrqCounts.[42] = 1)

// 2g. statsq (vq 2): send packed 10-byte stats entries
let statsBufGpa = 0x24000
let writeStat (slot: int) (tag: uint16) (value: uint64) =
    let o = statsBufGpa + slot * 10
    writeU16 vm1Host.Ram o tag
    writeU64 vm1Host.Ram (o + 2) value
writeStat 0 VIRTIO_BALLOON_S_MEMFREE (MiB 6L |> uint64)
writeStat 1 VIRTIO_BALLOON_S_MEMTOT (MiB 16L |> uint64)
writeStat 2 VIRTIO_BALLOON_S_AVAIL (MiB 8L |> uint64)
writeStat 3 VIRTIO_BALLOON_S_CACHES (MiB 2L |> uint64)
writeDesc vm1Host.Ram (int bQ2Desc) 0 (uint64 statsBufGpa) 40u 0us 0us
pushAvail vm1Host.Ram (int bQ2Avail) 16 0us
bar0Write balloonTx (BAR0_NOTIFY_OFFSET + VIRTIO_BALLOON_VQ_STATS * BAR0_NOTIFY_MULTIPLIER) 2 (uint64 VIRTIO_BALLOON_VQ_STATS)

check "statsq parsed MEMFREE/MEMTOT/AVAIL/CACHES accurately"
    (balloonSt.Stats.MemFree = uint64 (MiB 6L) &&
     balloonSt.Stats.MemTot = uint64 (MiB 16L) &&
     balloonSt.Stats.Avail = uint64 (MiB 8L) &&
     balloonSt.Stats.Caches = uint64 (MiB 2L) &&
     balloonSt.Stats.SamplesReceived = 4)
check "statsq delivered MSI-X vector 43" (vm1Host.IrqCounts.[43] = 1)

// ============================================================================
// Section 3: virtio-mem Protocol (PLUG, UNPLUG, UNPLUG_ALL, STATE)
// ============================================================================
printfn "--- Section 3: virtio-mem PLUG / UNPLUG / UNPLUG_ALL / STATE ---"

let mutable memDescNext = 0
let sendVirtioMemReq (reqType: uint16) (addr: uint64) (nbBlocks: uint16) : uint16 * uint16 =
    let reqGpa = 0x20000
    let respGpa = 0x20100
    writeMemReq vm2Host.Ram reqGpa reqType addr nbBlocks
    for i = 0 to 15 do vm2Host.Ram.[respGpa + i] <- 0xFFuy
    let d0 = memDescNext % 16
    let d1 = (memDescNext + 1) % 16
    memDescNext <- memDescNext + 2
    writeDesc vm2Host.Ram (int mQ0Desc) d0 (uint64 reqGpa) 24u VRING_DESC_F_NEXT (uint16 d1)
    writeDesc vm2Host.Ram (int mQ0Desc) d1 (uint64 respGpa) 16u VRING_DESC_F_WRITE 0us
    pushAvail vm2Host.Ram (int mQ0Avail) 16 (uint16 d0)
    bar0Write memTx BAR0_NOTIFY_OFFSET 2 0UL
    let respType = readU16 vm2Host.Ram respGpa
    let respState = readU16 vm2Host.Ram (respGpa + 8)
    (respType, respState)

// STATE before plug -> UNPLUGGED
let (rTy0, rSt0) = sendVirtioMemReq VIRTIO_MEM_REQ_STATE (uint64 (MiB 4L)) 4us
check "virtio-mem initial STATE = UNPLUGGED" (rTy0 = VIRTIO_MEM_RESP_ACK && rSt0 = VIRTIO_MEM_STATE_UNPLUGGED)

// PLUG 4 blocks (8 MiB at [4MiB..12MiB)) — matches requested_size = 8 MiB!
let memBeforePlug = memBudget.CurrentBytes
let (rTy1, _) = sendVirtioMemReq VIRTIO_MEM_REQ_PLUG (uint64 (MiB 4L)) 4us
check "virtio-mem PLUG 8 MiB returned ACK" (rTy1 = VIRTIO_MEM_RESP_ACK)
check "virtio-mem plugged_size = 8 MiB" (bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x28) 8 = uint64 (MiB 8L))
check "virtio-mem PLUG restored 4 whole 2 MiB hugepages" (vm2Host.RestoredHugepages = 4)
check "virtio-mem PLUG charged 8 MiB to memBudget (4 -> 12 MiB)" (memBudget.CurrentBytes = memBeforePlug + MiB 8L)
check "virtio-mem MSI-X q0 vector 51 fired" (vm2Host.IrqCounts.[51] = 2)

// STATE queries: plugged / unplugged / mixed
let (rTy2, rSt2) = sendVirtioMemReq VIRTIO_MEM_REQ_STATE (uint64 (MiB 4L)) 4us
let (rTy3, rSt3) = sendVirtioMemReq VIRTIO_MEM_REQ_STATE (uint64 (MiB 12L)) 2us
let (rTy4, rSt4) = sendVirtioMemReq VIRTIO_MEM_REQ_STATE (uint64 (MiB 10L)) 2us
check "STATE [4..12MiB) = PLUGGED" (rTy2 = VIRTIO_MEM_RESP_ACK && rSt2 = VIRTIO_MEM_STATE_PLUGGED)
check "STATE [12..16MiB) = UNPLUGGED" (rTy3 = VIRTIO_MEM_RESP_ACK && rSt3 = VIRTIO_MEM_STATE_UNPLUGGED)
check "STATE [10..14MiB) = MIXED" (rTy4 = VIRTIO_MEM_RESP_ACK && rSt4 = VIRTIO_MEM_STATE_MIXED)

// UNPLUG 1 block (2 MiB at [10MiB..12MiB))
let (rTy5, _) = sendVirtioMemReq VIRTIO_MEM_REQ_UNPLUG (uint64 (MiB 10L)) 1us
check "virtio-mem UNPLUG 2 MiB returned ACK" (rTy5 = VIRTIO_MEM_RESP_ACK)
check "virtio-mem plugged_size = 6 MiB" (bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x28) 8 = uint64 (MiB 6L))
check "virtio-mem UNPLUG reclaimed 1 whole 2 MiB hugepage" (vm2Host.ReclaimedHugepages = 1)
check "virtio-mem UNPLUG credited 2 MiB to memBudget (12 -> 10 MiB)" (memBudget.CurrentBytes = MiB 10L)

// ============================================================================
// Section 4: Generic Host MemoryPressure Propagating Down MemBudgetCap Tree
//            Driving BOTH virtio-balloon AND virtio-mem Identically!
// ============================================================================
printfn "--- Section 4: Host MemoryPressure Tree -> Balloon + Virtio-Mem ---"

// Record baseline IRQ counts and ConfigGenerations
let bCfgIrq0 = vm1Host.IrqCounts.[40]
let mCfgIrq0 = vm2Host.IrqCounts.[50]
let bCfgGen0 = bar0Read balloonTx 0x15 1
let mCfgGen0 = bar0Read memTx 0x15 1
let mReqBefore = bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x30) 8 // 8 MiB

// 4a. Host emits MemoryPressure(SoftShrink) on rootBudget!
notifyPressure rootBudget SoftShrink

let bNumAfterSoft = bar0Read balloonTx (BAR0_DEVICE_CFG_OFFSET + 0) 4
let mReqAfterSoft = bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x30) 8
check "SoftShrink increased virtio-balloon num_pages > 0" (bNumAfterSoft > 0UL)
check "SoftShrink respects VM1 MinBytes (num_pages <= 12MiB/4K)" (int64 bNumAfterSoft * PageSize64 <= MiB 12L)
check "SoftShrink fired virtio-balloon config-change MSI-X IRQ + bumped ConfigGen"
    (vm1Host.IrqCounts.[40] = bCfgIrq0 + 1 && bar0Read balloonTx 0x15 1 = ((bCfgGen0 + 1UL) &&& 0xFFUL))
check "SoftShrink decreased virtio-mem requested_size in 2 MiB multiples"
    (mReqAfterSoft < mReqBefore && (mReqAfterSoft % uint64 (MiB 2L)) = 0UL && mReqAfterSoft >= uint64 (MiB 4L))
check "SoftShrink fired virtio-mem config-change MSI-X IRQ + bumped ConfigGen"
    (vm2Host.IrqCounts.[50] = mCfgIrq0 + 1 && bar0Read memTx 0x15 1 = ((mCfgGen0 + 1UL) &&& 0xFFUL))

// Both VMs cooperatively respond to SoftShrink:
// VM1 inflates 2 MiB [14MiB..16MiB), VM2 unplugs 2 MiB [8MiB..10MiB)
let rootBeforeCoop = rootBudget.CurrentBytes
let startPfn14M = uint32 (MiB 14L / PageSize64)
for i = 0 to 511 do writeU32 vm1Host.Ram (pfnBufGpa + i * 4) (startPfn14M + uint32 i)
writeDesc vm1Host.Ram (int bQ0Desc) 1 (uint64 pfnBufGpa) (512u * 4u) 0us 0us
pushAvail vm1Host.Ram (int bQ0Avail) 16 1us
bar0Write balloonTx (BAR0_NOTIFY_OFFSET + VIRTIO_BALLOON_VQ_INFLATE * BAR0_NOTIFY_MULTIPLIER) 2 (uint64 VIRTIO_BALLOON_VQ_INFLATE)
let (rTyCoop, _) = sendVirtioMemReq VIRTIO_MEM_REQ_UNPLUG (uint64 (MiB 8L)) 1us
check "VM2 cooperative unplug succeeded" (rTyCoop = VIRTIO_MEM_RESP_ACK)
check "Host rootBudget dropped by 4 MiB (2 MiB balloon + 2 MiB virtio-mem)"
    (rootBudget.CurrentBytes = rootBeforeCoop - MiB 4L)

// 4b. Host emits MemoryPressure(UrgentShrink) on rootBudget!
notifyPressure rootBudget UrgentShrink
let bNumAfterUrgent = bar0Read balloonTx (BAR0_DEVICE_CFG_OFFSET + 0) 4
let mReqAfterUrgent = bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x30) 8
check "UrgentShrink clamped virtio-balloon to exact MinBytes floor (num_pages = 12MiB/4K)"
    (int64 bNumAfterUrgent * PageSize64 = MiB 12L)
check "UrgentShrink clamped virtio-mem requested_size to exact MinBytes floor (4 MiB)"
    (mReqAfterUrgent = uint64 (MiB 4L))

// 4c. Host emits MemoryPressure(Relieved) on rootBudget!
notifyPressure rootBudget Relieved
let bNumAfterRelieved = bar0Read balloonTx (BAR0_DEVICE_CFG_OFFSET + 0) 4
let mReqAfterRelieved = bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x30) 8
check "Relieved returned virtio-balloon num_pages to 0" (bNumAfterRelieved = 0UL)
check "Relieved restored virtio-mem requested_size to baseline 8 MiB" (mReqAfterRelieved = uint64 (MiB 8L))

// UNPLUG_ALL on virtio-mem cleanly returns all remaining plugged memory!
let (rTyAll, _) = sendVirtioMemReq VIRTIO_MEM_REQ_UNPLUG_ALL 0UL 0us
check "virtio-mem UNPLUG_ALL returned ACK" (rTyAll = VIRTIO_MEM_RESP_ACK)
check "virtio-mem plugged_size = 0 after UNPLUG_ALL" (bar0Read memTx (BAR0_DEVICE_CFG_OFFSET + 0x28) 8 = 0UL)
check "memBudget returned to base 4 MiB after UNPLUG_ALL" (memBudget.CurrentBytes = MiB 4L)

// ============================================================================
// Section 5: Bounds, Quota Enforcement & Live PciSlotCap Revocation (0 Leaks)
// ============================================================================
printfn "--- Section 5: Security Bounds, Quota Ceiling & Live Revocation ---"

// 5a. Malicious guest spoofs OOB GPAs via reporting_vq (beyond RamBytes, negative, wraparound)
let oobBeforeB = balloonSt.OobRejected
let budgetBeforeOob = balloonBudget.CurrentBytes
writeDesc vm1Host.Ram (int bQ3Desc) 4 (uint64 (MiB 16L)) (uint32 (MiB 2L)) VRING_DESC_F_WRITE 0us
pushAvail vm1Host.Ram (int bQ3Avail) 16 4us
writeDesc vm1Host.Ram (int bQ3Desc) 5 0xFFFFFFFFFFFF0000UL (uint32 (MiB 2L)) VRING_DESC_F_WRITE 0us
pushAvail vm1Host.Ram (int bQ3Avail) 16 5us
writeDesc vm1Host.Ram (int bQ3Desc) 6 (uint64 (MiB 15L)) (uint32 (MiB 2L)) VRING_DESC_F_WRITE 0us
pushAvail vm1Host.Ram (int bQ3Avail) 16 6us
bar0Write balloonTx (BAR0_NOTIFY_OFFSET + VIRTIO_BALLOON_VQ_REPORTING * BAR0_NOTIFY_MULTIPLIER) 2 (uint64 VIRTIO_BALLOON_VQ_REPORTING)
check "reporting_vq rejected all 3 spoofed OOB GPAs without touching budget"
    (balloonSt.OobRejected = oobBeforeB + 3 && balloonBudget.CurrentBytes = budgetBeforeOob)

// 5b. Malicious guest spoofs OOB PFNs via inflateq (0xFFFFFFFFu and RamBytes/4096)
writeU32 vm1Host.Ram pfnBufGpa 0xFFFFFFFFu
writeU32 vm1Host.Ram (pfnBufGpa + 4) (uint32 (MiB 16L / PageSize64))
writeDesc vm1Host.Ram (int bQ0Desc) 2 (uint64 pfnBufGpa) 8u 0us 0us
pushAvail vm1Host.Ram (int bQ0Avail) 16 2us
bar0Write balloonTx (BAR0_NOTIFY_OFFSET + VIRTIO_BALLOON_VQ_INFLATE * BAR0_NOTIFY_MULTIPLIER) 2 (uint64 VIRTIO_BALLOON_VQ_INFLATE)
check "inflateq rejected both OOB PFNs without touching budget"
    (balloonSt.OobRejected = oobBeforeB + 5 && balloonBudget.CurrentBytes = budgetBeforeOob)

// 5c. Malicious guest tries to deflateq beyond MemBudgetCap.MaxBytes!
// Create a tight child budget (MaxBytes = 4 MiB) with 4 MiB already used + 2 MiB reclaimed on another VM
let tightBudget = expectMemOk "create tight 6MiB budget" (createPageArrayBudget (MiB 2L) (MiB 6L) (fun () -> ()) (fun () -> ()))
let (tightSpace, tightHost) = expectHvOk "create tight VM (6MiB resident)" (createElasticMockVmSpace 3 (int (MiB 6L)) (int (MiB 6L)) tightBudget)
let tightReclaim = expectHvOk "attenuate tight reclaim" (attenuateReclaim tightSpace tightBudget)
let tightDma = expectHvOk "attenuate tight DmaView" (attenuateDmaView tightSpace (guestPA 0L) (MiB 6L * 1L<bytes>) dmaReadWrite None)
let tightIrq = expectHvOk "tight IRQ 60" (attenuateIrq tightSpace 60)
let tightSlot = expectHvOk "tight PciSlotCap" (createPciSlotCap 3 { Bus = 0; Device = 4; Function = 0 } inertPciTrapPort tightDma None tightIrq)
let (tightTx, tightSt) = expectHvOk "attach tight balloon" (HvBalloon.attachToSlot tightBudget tightReclaim tightSlot [| tightIrq |] 0xD0030000L)
setupVirtioDriver tightTx VIRTIO_BALLOON_FEATURES_DEFAULT [|
    (0, 16, 0x10000UL, 0x11000UL, 0x12000UL, 0us)
    (1, 16, 0x14000UL, 0x15000UL, 0x16000UL, 0us)
    (2, 16, 0x18000UL, 0x19000UL, 0x1A000UL, 0us)
    (3, 16, 0x1C000UL, 0x1D000UL, 0x1E000UL, 0us)
|]
// Reclaim 2 MiB at [2MiB..4MiB) -> tightBudget.CurrentBytes = 4 MiB
writeDesc tightHost.Ram 0x1C000 0 (uint64 (MiB 2L)) (uint32 (MiB 2L)) VRING_DESC_F_WRITE 0us
pushAvail tightHost.Ram 0x1D000 16 0us
bar0Write tightTx (BAR0_NOTIFY_OFFSET + 3 * BAR0_NOTIFY_MULTIPLIER) 2 3UL
check "tightBudget dropped 6 -> 4 MiB" (tightBudget.CurrentBytes = MiB 4L)
// Another consumer (e.g. GPU buffer) allocates 2 MiB from tightBudget -> tightBudget is now FULL (6/6 MiB)!
let hogReg = expectMemOk "sibling consumer allocates remaining 2 MiB" (allocRegion tightBudget (MiB 2L) rightsReadWrite)
check "tightBudget now at MaxBytes (6/6 MiB)" (tightBudget.CurrentBytes = MiB 6L)
// Now guest attempts deflateq on [2MiB..4MiB) -> MUST be rejected (cannot exceed MaxBytes!)
let tightStartPfn = uint32 (MiB 2L / PageSize64)
for i = 0 to 511 do writeU32 tightHost.Ram (0x20000 + i * 4) (tightStartPfn + uint32 i)
writeDesc tightHost.Ram 0x14000 0 0x20000UL (512u * 4u) 0us 0us
pushAvail tightHost.Ram 0x15000 16 0us
bar0Write tightTx (BAR0_NOTIFY_OFFSET + 1 * BAR0_NOTIFY_MULTIPLIER) 2 1UL
check "deflateq beyond MemBudgetCap.MaxBytes rejected" (tightSt.QuotaRejected = 1 && tightBudget.CurrentBytes = MiB 6L && tightSt.DeflatedBytes = 0L)
release hogReg
pciSlotRevoke tightSlot
revokeVmSpace tightSpace

// 5d. Malicious guest tries OOB, unaligned, over-requested_size, and over-MaxBytes virtio-mem ops
let (rOob1, _) = sendVirtioMemReq VIRTIO_MEM_REQ_PLUG (uint64 (MiB 16L)) 1us // past end
let (rOob2, _) = sendVirtioMemReq VIRTIO_MEM_REQ_PLUG (uint64 (MiB 4L + KiB 4L)) 1us // unaligned
let (rOob3, _) = sendVirtioMemReq VIRTIO_MEM_REQ_UNPLUG (uint64 (MiB 4L)) 1us // already unplugged
let (rOob4, _) = sendVirtioMemReq VIRTIO_MEM_REQ_STATE (uint64 (MiB 2L)) 1us // below region addr
check "virtio-mem rejected OOB PLUG" (rOob1 = VIRTIO_MEM_RESP_ERROR)
check "virtio-mem rejected unaligned PLUG" (rOob2 = VIRTIO_MEM_RESP_ERROR)
check "virtio-mem rejected UNPLUG of already-unplugged block" (rOob3 = VIRTIO_MEM_RESP_ERROR)
check "virtio-mem rejected below-region STATE" (rOob4 = VIRTIO_MEM_RESP_ERROR)
// Exceed requested_size (requested_size = 8 MiB, try plugging 10 MiB = 5 blocks)
let (rOverReq, _) = sendVirtioMemReq VIRTIO_MEM_REQ_PLUG (uint64 (MiB 4L)) 5us
check "virtio-mem rejected PLUG > requested_size with NACK" (rOverReq = VIRTIO_MEM_RESP_NACK && memSt.PluggedSize = 0UL)
// Exceed MemBudgetCap.MaxBytes (fill memBudget from 4 -> 14 MiB with a sibling region, then try plugging 4 MiB!)
let memHog = expectMemOk "allocate 10 MiB sibling region in memBudget" (allocRegion memBudget (MiB 10L) rightsReadWrite)
check "memBudget now 14/16 MiB" (memBudget.CurrentBytes = MiB 14L)
let (rOverMax, _) = sendVirtioMemReq VIRTIO_MEM_REQ_PLUG (uint64 (MiB 4L)) 2us // 4 MiB > 2 MiB remaining!
check "virtio-mem rejected PLUG > MemBudgetCap.MaxBytes with NACK"
    (rOverMax = VIRTIO_MEM_RESP_NACK && memSt.PluggedSize = 0UL && memBudget.CurrentBytes = MiB 14L)
release memHog
check "memBudget returned to 4 MiB after sibling release" (memBudget.CurrentBytes = MiB 4L)

// 5e. Live PciSlotCap revocation cleanly stops BOTH virtio-balloon AND virtio-mem with 0 leaks!
let bIrqsBeforeRev = vm1Host.IrqCounts.[40] + vm1Host.IrqCounts.[41] + vm1Host.IrqCounts.[44]
let mIrqsBeforeRev = vm2Host.IrqCounts.[50] + vm2Host.IrqCounts.[51]
let bPressBeforeRev = balloonSt.PressureEventsHandled
let mPressBeforeRev = memSt.PressureEventsHandled

pciSlotRevoke vm1Slot
pciSlotRevoke vm2Slot

check "VM1 balloon PciSlotCap revoked" (not (pciSlotIsLive vm1Slot) && not (reclaimIsLive vm1Reclaim))
check "VM2 virtio-mem PciSlotCap revoked" (not (pciSlotIsLive vm2Slot) && not (reclaimIsLive vm2Reclaim))
check "balloon configRead returns all-ones after revoke" (configRead balloonTx 0x00 4 = 0xFFFFFFFFUL)
check "balloon bar0Read returns all-ones after revoke" (bar0Read balloonTx 0x00 4 = 0xFFFFFFFFUL)
check "virtio-mem configRead returns all-ones after revoke" (configRead memTx 0x00 4 = 0xFFFFFFFFUL)
check "virtio-mem bar0Read returns all-ones after revoke" (bar0Read memTx 0x00 4 = 0xFFFFFFFFUL)
expectHvErr "balloon processQueue fails closed after revoke" HvCapError.Revoked (processQueue balloonTx 0)
expectHvErr "balloon reporting_vq fails closed after revoke" HvCapError.Revoked (processQueue balloonTx 3)
expectHvErr "virtio-mem processQueue fails closed after revoke" HvCapError.Revoked (processQueue memTx 0)

// Emit host pressure after revocation -> 0 callbacks, 0 spurious IRQs!
notifyPressure rootBudget UrgentShrink
check "0 pressure callbacks delivered to revoked balloon & virtio-mem"
    (balloonSt.PressureEventsHandled = bPressBeforeRev && memSt.PressureEventsHandled = mPressBeforeRev)
check "0 spurious IRQs after revocation"
    ((vm1Host.IrqCounts.[40] + vm1Host.IrqCounts.[41] + vm1Host.IrqCounts.[44]) = bIrqsBeforeRev &&
     (vm2Host.IrqCounts.[50] + vm2Host.IrqCounts.[51]) = mIrqsBeforeRev)

// Verify pressure subscriptions were cleanly deactivated (0 leaked subscriptions!)
let bSubInactive = match balloonSt.PressureSub with Some s -> not s.Active | None -> false
let mSubInactive = match memSt.PressureSub with Some s -> not s.Active | None -> false
check "pressure subscriptions cleanly unsubscribed on revoke" (bSubInactive && mSubInactive)

revokeVmSpace vm1Space
revokeVmSpace vm2Space
revokeBudget rootBudget
check "rootBudget revoked cleanly" (not (isBudgetLive rootBudget))

printfn "============================================================"
printfn "Elastic VM RAM (virtio-balloon + virtio-mem) Tests: %d passed, %d failed" passed failed
printfn "============================================================"
if failed > 0 then exit 1
