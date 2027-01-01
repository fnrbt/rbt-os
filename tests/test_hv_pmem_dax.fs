module TestHvPmemDax

// ============================================================================
// Phase 5 Non-Special Capability VMM Test Suite:
//   Zero-Copy Shared Read-Only Rootfs via virtio-pmem DAX & virtio-fs DAX
//   on ReadOnly MemRegionCap + ShmWindowCap + VfsScope
//
// Proves out-of-VMM (zero VMX/SVM):
//   1. OASIS VirtIO 1.2 virtio-pmem (Device ID 27, PCI 0x105B) over PciSlotCap
//      with SHARED_MEMORY_CFG (shmid=0, BAR4/BAR5 cap64), config space
//      (start/size), VIRTIO_PMEM_F_SHMEM_REGION, and flush virtqueue (q0) for
//      both ReadOnly no-op and writable backing flush delegates.
//   2. 2-VM Physical Sharing & Isolation: VM 1 and VM 2 map the EXACT same
//      physical MemRegionCap pages read-only via createSharedReadOnlyView;
//      write attempts fail closed; revoking VM 1's derived cap atomically
//      unmaps ONLY VM 1 while VM 2 continues reading bit-exact with 0 leaks.
//   3. Zero-Copy virtio-fs DAX Window (FUSE_SETUPMAPPING / FUSE_REMOVEMAPPING)
//      over VirtIO 1.2 PCI (0x105A) + ShmWindowCap: OOB/write/unpermitted
//      rejection, clean sub-slice mapping, overlap protection, batch unmap,
//      and atomic unmap of ALL active DAX windows on VfsScope revocation/retire.
// ============================================================================

open System
open System.Text
open MemRegionCap
open HvCaps
open HvVirtioPci
open HvPmem
open HvFs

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

let expectMemErr (name: string) (want: MemError) (r: MemResult<'T>) =
    match r with
    | MemResult.Err e when e = want -> passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected MemResult.Err %A, got %A" name want other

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

let expectScopeOk (name: string) (r: VfsScope.ScopeResult<'T>) : 'T =
    match r with
    | VfsScope.Ok v ->
        passed <- passed + 1
        v
    | VfsScope.Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected VfsScope.Ok, got Err %A" name e

// Little-endian & split-virtqueue guest RAM helpers
let putU32 (buf: byte[]) (off: int) (v: uint32) =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let putU64 (buf: byte[]) (off: int) (v: uint64) =
    putU32 buf off (uint32 (v &&& 0xFFFFFFFFUL))
    putU32 buf (off + 4) (uint32 (v >>> 32))

let getU16 (buf: byte[]) (off: int) : uint16 =
    uint16 buf.[off] ||| (uint16 buf.[off + 1] <<< 8)

let getU32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let getU64 (buf: byte[]) (off: int) : uint64 =
    uint64 (getU32 buf off) ||| (uint64 (getU32 buf (off + 4)) <<< 32)

let writeDesc (ram: byte[]) (descBase: int) (idx: int) (gpa: uint64) (len: uint32) (flags: uint16) (next: uint16) =
    let o = descBase + idx * 16
    putU64 ram o gpa
    putU32 ram (o + 8) len
    ram.[o + 12] <- byte (flags &&& 0xFFus)
    ram.[o + 13] <- byte ((flags >>> 8) &&& 0xFFus)
    ram.[o + 14] <- byte (next &&& 0xFFus)
    ram.[o + 15] <- byte ((next >>> 8) &&& 0xFFus)

let pushAvail (ram: byte[]) (availBase: int) (qSize: int) (headIdx: uint16) =
    let curIdx = getU16 ram (availBase + 2)
    let slot = int curIdx &&& (qSize - 1)
    let o = availBase + 4 + slot * 2
    ram.[o] <- byte (headIdx &&& 0xFFus)
    ram.[o + 1] <- byte ((headIdx >>> 8) &&& 0xFFus)
    let nextIdx = curIdx + 1us
    ram.[availBase + 2] <- byte (nextIdx &&& 0xFFus)
    ram.[availBase + 3] <- byte ((nextIdx >>> 8) &&& 0xFFus)

let readUsedIdx (ram: byte[]) (usedBase: int) : uint16 =
    getU16 ram (usedBase + 2)

let readUsedElem (ram: byte[]) (usedBase: int) (qSize: int) (slotNum: int) : uint32 * uint32 =
    let o = usedBase + 4 + (slotNum &&& (qSize - 1)) * 8
    (getU32 ram o, getU32 ram (o + 4))

let initVirtioDriver
    (t: VirtioPciTransport)
    (featuresLo: uint32)
    (featuresHi: uint32)
    (queues: (int * int * uint64 * uint64 * uint64 * uint16) list) =
    configWrite t 0x04 2 0x0006UL // Memory Space + Bus Master
    bar0Write t 0x14 1 0UL
    bar0Write t 0x14 1 (uint64 VIRTIO_STATUS_ACKNOWLEDGE)
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER))
    bar0Write t 0x08 4 0UL
    bar0Write t 0x0C 4 (uint64 featuresLo)
    bar0Write t 0x08 4 1UL
    bar0Write t 0x0C 4 (uint64 featuresHi)
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER ||| VIRTIO_STATUS_FEATURES_OK))
    configWrite t (CAP_OFF_MSIX + 2) 2 0x8000UL
    bar0Write t (BAR0_MSIX_TABLE_OFFSET + 12) 4 0UL
    bar0Write t 0x10 2 0UL
    for (qIdx, qSize, descGpa, availGpa, usedGpa, msixVec) in queues do
        if msixVec <> VIRTIO_MSI_NO_VECTOR then
            bar0Write t (BAR0_MSIX_TABLE_OFFSET + int msixVec * 16 + 12) 4 0UL
        bar0Write t 0x16 2 (uint64 qIdx)
        bar0Write t 0x18 2 (uint64 qSize)
        bar0Write t 0x1A 2 (uint64 msixVec)
        bar0Write t 0x20 8 descGpa
        bar0Write t 0x28 8 availGpa
        bar0Write t 0x30 8 usedGpa
        bar0Write t 0x1C 2 1UL
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER ||| VIRTIO_STATUS_FEATURES_OK ||| VIRTIO_STATUS_DRIVER_OK))

// Submit one virtio-pmem request over q0 and return (usedLen, respRet).
let submitPmemReq
    (t: VirtioPciTransport)
    (ram: byte[])
    (descBase: int)
    (availBase: int)
    (usedBase: int)
    (slotIdx: int)
    (reqType: uint32) : uint32 * uint32 =
    let reqGpa = 0x18000UL + uint64 (slotIdx * 64)
    let respGpa = reqGpa + 16UL
    putU32 ram (int reqGpa) reqType
    putU32 ram (int respGpa) 0xFFFFFFFFu
    let d0 = slotIdx * 2
    let d1 = d0 + 1
    writeDesc ram descBase d0 reqGpa 4u VRING_DESC_F_NEXT (uint16 d1)
    writeDesc ram descBase d1 respGpa 4u VRING_DESC_F_WRITE 0us
    let prevUsed = int (readUsedIdx ram usedBase)
    pushAvail ram availBase 16 (uint16 d0)
    bar0Write t BAR0_NOTIFY_OFFSET 2 0UL
    let (_, usedLen) = readUsedElem ram usedBase 16 prevUsed
    (usedLen, getU32 ram (int respGpa))

// Build FUSE request frame helpers
let mutable nextFuseUnique = 500UL
let makeFuseReq (opcode: uint32) (nodeId: uint64) (payload: byte[]) : uint64 * byte[] =
    let u = nextFuseUnique
    nextFuseUnique <- u + 1UL
    let total = FUSE_IN_HEADER_SIZE + payload.Length
    let hdr = encodeInHeader {
        Len = uint32 total
        Opcode = opcode
        Unique = u
        NodeId = nodeId
        Uid = 0u
        Gid = 0u
        Pid = 100u
        Padding = 0u
    }
    let frame = Array.zeroCreate<byte> total
    Array.blit hdr 0 frame 0 FUSE_IN_HEADER_SIZE
    if payload.Length > 0 then Array.blit payload 0 frame FUSE_IN_HEADER_SIZE payload.Length
    (u, frame)

let makeSetupMappingReq (nodeId: uint64) (fh: uint64) (foffset: uint64) (len: uint64) (flags: uint64) (moffset: uint64) =
    let p = Array.zeroCreate<byte> 40
    putU64 p 0 fh
    putU64 p 8 foffset
    putU64 p 16 len
    putU64 p 24 flags
    putU64 p 32 moffset
    makeFuseReq FUSE_SETUPMAPPING nodeId p

let makeRemoveMappingReq (entries: (uint64 * uint64) list) =
    let p = Array.zeroCreate<byte> (4 + entries.Length * 16)
    putU32 p 0 (uint32 entries.Length)
    let mutable i = 0
    for (moff, len) in entries do
        putU64 p (4 + i * 16) moff
        putU64 p (4 + i * 16 + 8) len
        i <- i + 1
    makeFuseReq FUSE_REMOVEMAPPING FUSE_ROOT_ID p

let cstr (s: string) : byte[] =
    let b = Encoding.ASCII.GetBytes s
    let out = Array.zeroCreate<byte> (b.Length + 1)
    Array.blit b 0 out 0 b.Length
    out

// Submit one FUSE request over virtio-fs PCI requestq (q1) and decode reply!
let submitFuseViaPci
    (t: VirtioPciTransport)
    (ram: byte[])
    (descBase: int)
    (availBase: int)
    (usedBase: int)
    (unique: uint64)
    (reqFrame: byte[]) : int * byte[] =
    let reqGpa = 0x28000UL
    let respGpa = 0x2C000UL
    let respCap = 4096u
    Array.blit reqFrame 0 ram (int reqGpa) reqFrame.Length
    Array.Clear(ram, int respGpa, int respCap)
    writeDesc ram descBase 0 reqGpa (uint32 reqFrame.Length) VRING_DESC_F_NEXT 1us
    writeDesc ram descBase 1 respGpa respCap VRING_DESC_F_WRITE 0us
    let prevUsed = int (readUsedIdx ram usedBase)
    pushAvail ram availBase 16 0us
    // q1 notify doorbell = BAR0_NOTIFY_OFFSET + 1 * BAR0_NOTIFY_MULTIPLIER
    bar0Write t (BAR0_NOTIFY_OFFSET + BAR0_NOTIFY_MULTIPLIER) 2 1UL
    let curUsed = int (readUsedIdx ram usedBase)
    check "virtio-fs PCI used idx advanced" (curUsed = prevUsed + 1)
    let (_, usedLen) = readUsedElem ram usedBase 16 prevUsed
    let rawResp = Array.sub ram (int respGpa) (int usedLen)
    match tryDecodeOutHeader rawResp with
    | None -> failwith "invalid FUSE out header"
    | Some h ->
        check "FUSE reply unique matches request" (h.Unique = unique)
        check "FUSE reply header len matches usedLen" (h.Len = usedLen)
        let body =
            if rawResp.Length > FUSE_OUT_HEADER_SIZE then
                Array.sub rawResp FUSE_OUT_HEADER_SIZE (rawResp.Length - FUSE_OUT_HEADER_SIZE)
            else [||]
        (h.Error, body)

// ============================================================================
// PART 1 & 2: virtio-pmem (0x105B) + 2-VM Physical Sharing & Isolation Proof
// ============================================================================
printfn "--- Part 1 & 2: virtio-pmem (0x105B) & 2-VM Physical Sharing Proof ---"

let mutable allocCount = 0
let mutable freeCount = 0
let rootBudget = expectMemOk "create root budget 256KiB" (createPageArrayBudget 0L 262144L (fun () -> allocCount <- allocCount + 1) (fun () -> freeCount <- freeCount + 1))

// Allocate ONE shared 32 KiB (8-page) physical rootfs MemRegionCap
let sharedRootfs = expectMemOk "alloc shared 32KiB rootfs region" (allocRegion rootBudget 32768L rightsAll)
let rootfsPayload = Array.init 32768 (fun i -> byte (((i * 73) ^^^ (i >>> 8) * 19 + 0xA5) &&& 0xFF))
expectMemOk "populate shared 32KiB rootfs pattern" (writeBytes sharedRootfs 0L rootfsPayload 0 rootfsPayload.Length)
check "only 1 physical allocation (32KiB)" (allocCount = 1 && rootBudget.CurrentBytes = 32768L)

// Derive independent ReadOnly | MapGuest views for VM 1 and VM 2
let vm1View = expectMemOk "derive VM1 ReadOnly|MapGuest view" (createSharedReadOnlyView sharedRootfs)
let vm2View = expectMemOk "derive VM2 ReadOnly|MapGuest view" (createSharedReadOnlyView sharedRootfs)
check "VM1 & VM2 have distinct monotonic generations" (generation sharedRootfs < generation vm1View && generation vm1View < generation vm2View)
check "VM1 view is strictly ReadOnly | MapGuest" (vm1View.Rights.Read && not vm1View.Rights.Write && vm1View.Rights.MapGuest && vm1View.Rights.Revocable)
check "VM2 view is strictly ReadOnly | MapGuest" (vm2View.Rights.Read && not vm2View.Rights.Write && vm2View.Rights.MapGuest && vm2View.Rights.Revocable)
expectMemErr "VM1 cannot write through ReadOnly view" MemError.Denied (writeBytes vm1View 0L [| 0xFFuy |] 0 1)
expectMemErr "VM1 cannot escalate ReadOnly -> ReadWrite" MemError.NonMonotonicAttenuation (attenuateRights vm1View rightsGuestMapRw)

// Create two isolated mock VMs (VM 1 and VM 2)
let (vmSpace1, mockHost1) = expectHvOk "create MockVmSpace VM1" (createMockVmSpace 1 (256 * 1024) rootBudget)
let (vmSpace2, mockHost2) = expectHvOk "create MockVmSpace VM2" (createMockVmSpace 2 (256 * 1024) rootBudget)

let pmemWin1 = expectHvOk "attenuate VM1 ShmWindow BAR4 32KiB" (attenuateShmWindow vmSpace1 4 (guestPA 0x200000000L) (32768L * 1L<bytes>))
let pmemWin2 = expectHvOk "attenuate VM2 ShmWindow BAR4 32KiB" (attenuateShmWindow vmSpace2 4 (guestPA 0x300000000L) (32768L * 1L<bytes>))

let dma1 = expectHvOk "attenuate VM1 DmaView" (attenuateDmaView vmSpace1 (guestPA 0L) (262144L * 1L<bytes>) dmaReadWrite None)
let dma2 = expectHvOk "attenuate VM2 DmaView" (attenuateDmaView vmSpace2 (guestPA 0L) (262144L * 1L<bytes>) dmaReadWrite None)
let irq1Cfg = expectHvOk "attenuate VM1 cfg IRQ 40" (attenuateIrq vmSpace1 40)
let irq1Q0 = expectHvOk "attenuate VM1 q0 IRQ 41" (attenuateIrq vmSpace1 41)
let irq2Cfg = expectHvOk "attenuate VM2 cfg IRQ 42" (attenuateIrq vmSpace2 42)
let irq2Q0 = expectHvOk "attenuate VM2 q0 IRQ 43" (attenuateIrq vmSpace2 43)

let slot1 = expectHvOk "create VM1 PciSlotCap with ShmWindow" (createPciSlotCap 0 { Bus = 0; Device = 6; Function = 0 } inertPciTrapPort dma1 (Some pmemWin1) irq1Cfg)
let slot2 = expectHvOk "create VM2 PciSlotCap with ShmWindow" (createPciSlotCap 0 { Bus = 0; Device = 6; Function = 0 } inertPciTrapPort dma2 (Some pmemWin2) irq2Cfg)

// Rejection checks: missing MapGuest right or missing ShmWindow
let noMapRegion = expectMemOk "alloc region without MapGuest" (allocRegion rootBudget 4096L rightsReadWrite)
expectHvErr "virtio-pmem rejects region lacking MapGuest" HvCapError.MissingRight (HvPmem.attachToSlot noMapRegion None slot1 [| irq1Cfg; irq1Q0 |] 0xD0050000L)
release noMapRegion
let slotNoShm = expectHvOk "create slot without ShmWindow" (createPciSlotCap 1 { Bus = 0; Device = 7; Function = 0 } inertPciTrapPort dma1 None irq1Cfg)
expectHvErr "virtio-pmem rejects PciSlotCap without ShmWindow" HvCapError.MissingRight (HvPmem.attachToSlot vm1View None slotNoShm [| irq1Cfg; irq1Q0 |] 0xD0060000L)

// Attach VM 1 and VM 2 virtio-pmem devices to the EXACT same physical pages!
let (pmemDev1, pmemT1) = expectHvOk "attach VM1 virtio-pmem" (HvPmem.attachToSlot vm1View None slot1 [| irq1Cfg; irq1Q0 |] 0xD0050000L)
let (pmemDev2, pmemT2) = expectHvOk "attach VM2 virtio-pmem" (HvPmem.attachToSlot vm2View None slot2 [| irq2Cfg; irq2Q0 |] 0xD0050000L)

// Verify zero physical duplication!
check "still only 1 live physical allocation for both VMs (zero duplication!)" (allocCount - freeCount = 1 && rootBudget.CurrentBytes = 32768L)
check "VM1 has 8 SHM pages mapped" (shmActiveMappings pmemWin1 = 1 && mockHost1.ShmPages.Count = 8)
check "VM2 has 8 SHM pages mapped" (shmActiveMappings pmemWin2 = 1 && mockHost2.ShmPages.Count = 8)
check "VM1 & VM2 share exact same physical page 0 frame reference" (Object.ReferenceEquals(mockHost1.ShmPages.[0].Frame, mockHost2.ShmPages.[0].Frame))
check "VM1 & VM2 share exact same physical page 7 frame reference" (Object.ReferenceEquals(mockHost1.ShmPages.[7].Frame, mockHost2.ShmPages.[7].Frame))

// Verify OASIS VirtIO 1.2 PCI identity, capability chain, BAR4/BAR5 sizing, config space
check "virtio-pmem Vendor ID = 0x1AF4" (configRead pmemT1 0x00 2 = 0x1AF4UL)
check "virtio-pmem Modern Device ID = 0x105B (0x1040 + 27)" (configRead pmemT1 0x02 2 = 0x105BUL)
check "virtio-pmem Revision ID = 1" (configRead pmemT1 0x08 1 = 1UL)
check "virtio-pmem Class Code = 0x058000" ((configRead pmemT1 0x08 4 >>> 8) = 0x058000UL)

let pmemCaps = parseCapabilityChain (configRead pmemT1)
check "virtio-pmem PCI cap chain has 7 capabilities (MSI-X + 5 VirtIO + SHM cap64)" (pmemCaps.Length = 7)
check "virtio-pmem cap chain advertises DEVICE_CFG len=16" (pmemCaps |> List.exists (function VirtioDeviceCfgCap (_, 0uy, 0x200u, 16u) -> true | _ -> false))
check "virtio-pmem cap chain advertises SHARED_MEMORY_CFG shmid=0 bar=4 len=32KiB" (pmemCaps |> List.exists (function VirtioShmCap64 (_, 4uy, 0uy, 0L, 32768L) -> true | _ -> false))

// BAR4/BAR5 64-bit prefetchable sizing probe
check "BAR4 reports 64-bit prefetchable flags (0x0C)" ((configRead pmemT1 0x20 4 &&& 0xFUL) = 0xCUL)
configWrite pmemT1 0x20 4 0xFFFFFFFFUL
configWrite pmemT1 0x24 4 0xFFFFFFFFUL
check "BAR4 lo sizing mask for 32KiB" (configRead pmemT1 0x20 4 = 0xFFFF800CUL)
check "BAR5 hi sizing mask all-ones" (configRead pmemT1 0x24 4 = 0xFFFFFFFFUL)
configWrite pmemT1 0x20 4 0x00000000UL
configWrite pmemT1 0x24 4 0x00000002UL

// Device config space: start (u64 @ 0) and size (u64 @ 8) at 1/2/4/8 byte widths
check "VM1 config start (u64) = 0x200000000" (bar0Read pmemT1 BAR0_DEVICE_CFG_OFFSET 8 = 0x200000000UL)
check "VM1 config size (u64) = 32768" (bar0Read pmemT1 (BAR0_DEVICE_CFG_OFFSET + 8) 8 = 32768UL)
check "VM1 config start lo32/hi32" (bar0Read pmemT1 BAR0_DEVICE_CFG_OFFSET 4 = 0UL && bar0Read pmemT1 (BAR0_DEVICE_CFG_OFFSET + 4) 4 = 2UL)
check "VM2 config start (u64) = 0x300000000" (bar0Read pmemT2 BAR0_DEVICE_CFG_OFFSET 8 = 0x300000000UL)
// Config space is read-only
bar0Write pmemT1 BAR0_DEVICE_CFG_OFFSET 8 0xDEADBEEFUL
check "virtio-pmem config space ignores writes" (bar0Read pmemT1 BAR0_DEVICE_CFG_OFFSET 8 = 0x200000000UL)

// Feature bit 0 (VIRTIO_PMEM_F_SHMEM_REGION) offered
bar0Write pmemT1 0x00 4 0UL
check "device offers VIRTIO_PMEM_F_SHMEM_REGION (bit 0)" ((bar0Read pmemT1 0x04 4 &&& 1UL) = 1UL)

// Verify bit-exact DAX reads on BOTH VM 1 and VM 2 across all 32 KiB
match mockShmReadBytes mockHost1 (guestPA 0x200000000L) 32768,
      mockShmReadBytes mockHost2 (guestPA 0x300000000L) 32768 with
| Some b1, Some b2 ->
    check "VM1 reads all 32KiB bit-exact from DAX BAR4" (b1 = rootfsPayload)
    check "VM2 reads all 32KiB bit-exact from DAX BAR4" (b2 = rootfsPayload)
| _ -> check "VM1/VM2 DAX reads succeeded" false

// Verify ReadOnly EPT write rejection on BOTH VMs (fail-closed!)
expectHvErr "VM1 guest write to ReadOnly PMEM BAR4 rejected fail-closed" HvCapError.Denied (mockShmWriteByte mockHost1 (guestPA 0x200000000L) 0x00uy)
expectHvErr "VM2 guest write to ReadOnly PMEM BAR4 rejected fail-closed" HvCapError.Denied (mockShmWriteByte mockHost2 (guestPA 0x300007FFFL) 0x00uy)
check "shared physical bytes completely unmodified after rejected writes" (
    mockShmReadByte mockHost1 (guestPA 0x200000000L) = Some rootfsPayload.[0] &&
    mockShmReadByte mockHost2 (guestPA 0x300007FFFL) = Some rootfsPayload.[32767])

// Bring up virtio-pmem driver on both VMs with VIRTIO_PMEM_F_SHMEM_REGION + VIRTIO_F_VERSION_1
initVirtioDriver pmemT1 1u 1u [ (0, 16, 0x10000UL, 0x11000UL, 0x12000UL, 1us) ]
initVirtioDriver pmemT2 1u 1u [ (0, 16, 0x10000UL, 0x11000UL, 0x12000UL, 1us) ]
check "VM1 virtio-pmem reached DRIVER_OK" ((bar0Read pmemT1 0x14 1 &&& uint64 VIRTIO_STATUS_DRIVER_OK) <> 0UL)
check "VM2 virtio-pmem reached DRIVER_OK" ((bar0Read pmemT2 0x14 1 &&& uint64 VIRTIO_STATUS_DRIVER_OK) <> 0UL)

// Flush virtqueue q0 tests on ReadOnly PMEM
let (fLen1, fRet1) = submitPmemReq pmemT1 mockHost1.Ram 0x10000 0x11000 0x12000 0 VIRTIO_PMEM_REQ_TYPE_FLUSH
check "VM1 ReadOnly PMEM FLUSH returns ret=0 (no-op success)" (fLen1 = 4u && fRet1 = VIRTIO_PMEM_RESP_OK && pmemDev1.FlushCount = 1L)
check "VM1 PMEM delivered MSI-X IRQ 41" (mockHost1.IrqCounts.[41] = 1)

let (badLen1, badRet1) = submitPmemReq pmemT1 mockHost1.Ram 0x10000 0x11000 0x12000 1 99u
check "VM1 PMEM unknown request type returns ret=1 (ERR)" (badLen1 = 4u && badRet1 = VIRTIO_PMEM_RESP_ERR && pmemDev1.RejectedFlushCount = 1L)

// ISOLATION PROOF: Revoke VM 1's derived MemRegionCap ONLY!
expectMemOk "revoke VM1 derived MemRegionCap" (MemRegionCap.revoke vm1View)
check "VM1 ShmWindow atomically unmapped all 8 pages on vm1View revoke" (shmActiveMappings pmemWin1 = 0 && mockHost1.ShmPages.Count = 0)
check "VM1 DAX GPA no longer mapped" (mockShmReadByte mockHost1 (guestPA 0x200000000L) = None)
let irqsBeforeVm1RevokedFlush = mockHost1.IrqCounts.[41]
let reqGpaRev = 0x18200UL
let respGpaRev = 0x18210UL
putU32 mockHost1.Ram (int reqGpaRev) VIRTIO_PMEM_REQ_TYPE_FLUSH
writeDesc mockHost1.Ram 0x10000 4 reqGpaRev 4u VRING_DESC_F_NEXT 5us
writeDesc mockHost1.Ram 0x10000 5 respGpaRev 4u VRING_DESC_F_WRITE 0us
pushAvail mockHost1.Ram 0x11000 16 4us
expectHvErr "VM1 flush fails closed after vm1View revoke" HvCapError.Revoked (processQueue pmemT1 0)
check "VM1 set NEEDS_RESET & raised 0 spurious IRQs" (
    (bar0Read pmemT1 0x14 1 &&& uint64 VIRTIO_STATUS_NEEDS_RESET) <> 0UL &&
    mockHost1.IrqCounts.[41] = irqsBeforeVm1RevokedFlush)

// VM 2 MUST remain 100% intact and operational!
check "VM2 ShmWindow completely undisturbed (8 pages live)" (shmActiveMappings pmemWin2 = 1 && mockHost2.ShmPages.Count = 8)
match mockShmReadBytes mockHost2 (guestPA 0x300000000L) 32768 with
| Some b2After -> check "VM2 still reads all 32KiB bit-exact after VM1 revoked" (b2After = rootfsPayload)
| None -> check "VM2 still readable after VM1 revoked" false
let (fLen2, fRet2) = submitPmemReq pmemT2 mockHost2.Ram 0x10000 0x11000 0x12000 0 VIRTIO_PMEM_REQ_TYPE_FLUSH
check "VM2 flush still succeeds cleanly (ret=0)" (fLen2 = 4u && fRet2 = VIRTIO_PMEM_RESP_OK && mockHost2.IrqCounts.[43] = 1)

// Cleanly detach VM 1 & VM 2 and verify writable PMEM flush backing delegate too!
HvPmem.detach pmemDev1
HvPmem.detach pmemDev2
check "VM2 unmapped cleanly on detach" (shmActiveMappings pmemWin2 = 0 && mockHost2.ShmPages.Count = 0)
release vm1View
release vm2View
check "sharedRootfs refCount back to 1 (0 leaked refs!)" (activeRefCount sharedRootfs = 1)
release sharedRootfs
check "rootBudget returned to 0 bytes & allocCount = freeCount" (rootBudget.CurrentBytes = 0L && allocCount = freeCount)

// Test writable persistent PMEM backing flush delegate
let rwPmemReg = expectMemOk "alloc writable 8KiB PMEM region" (allocRegion rootBudget 8192L rightsGuestMapRw)
let mutable backingFlushes = 0
let mutable allowBackingFlush = true
let rwWin = expectHvOk "attenuate RW PMEM ShmWindow" (attenuateShmWindow vmSpace1 5 (guestPA 0x210000000L) (8192L * 1L<bytes>))
let rwSlot = expectHvOk "create RW PMEM PciSlotCap" (createPciSlotCap 2 { Bus = 0; Device = 8; Function = 0 } inertPciTrapPort dma1 (Some rwWin) irq1Cfg)
let (rwPmemDev, rwPmemT) = expectHvOk "attach writable virtio-pmem" (
    HvPmem.attachToSlot rwPmemReg (Some (fun _ -> backingFlushes <- backingFlushes + 1; allowBackingFlush)) rwSlot [| irq1Cfg; irq1Q0 |] 0xD0070000L)
check "writable PMEM is not ReadOnly" (not rwPmemDev.ReadOnly)
expectHvOk "guest write to writable PMEM BAR4 succeeds" (mockShmWriteByte mockHost1 (guestPA 0x210000005L) 0x7Euy)
let verifyByte = Array.zeroCreate<byte> 1
expectMemOk "host observes guest DAX write in MemRegionCap" (readBytes rwPmemReg 5L verifyByte 0 1)
check "host read matches guest DAX write 0x7E" (verifyByte.[0] = 0x7Euy)
initVirtioDriver rwPmemT 1u 1u [ (0, 16, 0x19000UL, 0x1A000UL, 0x1B000UL, 1us) ]
let (_, rwFlushOk) = submitPmemReq rwPmemT mockHost1.Ram 0x19000 0x1A000 0x1B000 0 VIRTIO_PMEM_REQ_TYPE_FLUSH
check "writable PMEM invokes backing flush delegate -> ret=0" (rwFlushOk = VIRTIO_PMEM_RESP_OK && backingFlushes = 1)
allowBackingFlush <- false
let (_, rwFlushErr) = submitPmemReq rwPmemT mockHost1.Ram 0x19000 0x1A000 0x1B000 1 VIRTIO_PMEM_REQ_TYPE_FLUSH
check "writable PMEM propagates backing flush failure -> ret=1" (rwFlushErr = VIRTIO_PMEM_RESP_ERR && backingFlushes = 2)
HvPmem.detach rwPmemDev
release rwPmemReg
check "writable PMEM torn down with 0 leaks" (rootBudget.CurrentBytes = 0L && allocCount = freeCount)

// ============================================================================
// PART 3: Zero-Copy virtio-fs DAX Window (FUSE_SETUPMAPPING / REMOVEMAPPING)
//         + Live VfsScope Revocation Proof
// ============================================================================
printfn "--- Part 3: virtio-fs DAX (FUSE_SETUPMAPPING / REMOVEMAPPING) + VfsScope Revocation ---"

let (fsVmSpace, fsMockHost) = expectHvOk "create MockVmSpace for virtio-fs" (createMockVmSpace 3 (256 * 1024) rootBudget)
let fsDaxWin = expectHvOk "attenuate virtio-fs DAX ShmWindow 64KiB" (attenuateShmWindow fsVmSpace 4 (guestPA 0x400000000L) (65536L * 1L<bytes>))
let fsDma = expectHvOk "attenuate virtio-fs DmaView" (attenuateDmaView fsVmSpace (guestPA 0L) (262144L * 1L<bytes>) dmaReadWrite None)
let fsIrqCfg = expectHvOk "attenuate virtio-fs cfg IRQ 50" (attenuateIrq fsVmSpace 50)
let fsIrqHi = expectHvOk "attenuate virtio-fs hiprio IRQ 51" (attenuateIrq fsVmSpace 51)
let fsIrqReq = expectHvOk "attenuate virtio-fs req IRQ 52" (attenuateIrq fsVmSpace 52)
let fsSlotCap = expectHvOk "create virtio-fs PciSlotCap with DAX ShmWindow" (createPciSlotCap 0 { Bus = 0; Device = 4; Function = 0 } inertPciTrapPort fsDma (Some fsDaxWin) fsIrqCfg)

// Create backing MemRegionCap for a 16 KiB read-only file in VfsScope
let daxFileRegion = expectMemOk "alloc 16KiB file MemRegionCap" (allocRegion rootBudget 16384L rightsAll)
let daxFileData = Array.init 16384 (fun i -> byte (((i * 29) + (i >>> 12) * 0x41 + 7) &&& 0xFF))
expectMemOk "write 16KiB file pattern" (writeBytes daxFileRegion 0L daxFileData 0 daxFileData.Length)
let noMapFileRegion = expectMemOk "alloc 4KiB non-MapGuest region" (allocRegion rootBudget 4096L rightsReadWrite)

// Seed VfsScope MemProvider with "store/rootfs.img", "store/unmapped.txt", "store/nomap.bin"
let vfsProv = VfsScope.createMemProvider ()
let rootScopeGrant = expectScopeOk "issue root RW VfsScope grant" (VfsScope.issueRootGrant vfsProv 1L "" VfsScope.ReadWrite 1048576L 64)
expectScopeOk "mkdir store" (VfsScope.mkdir rootScopeGrant "store")
expectScopeOk "write store/rootfs.img" (VfsScope.write rootScopeGrant "store/rootfs.img" daxFileData)
expectScopeOk "write store/unmapped.txt" (VfsScope.write rootScopeGrant "store/unmapped.txt" (Encoding.ASCII.GetBytes "no-dax"))
expectScopeOk "write store/nomap.bin" (VfsScope.write rootScopeGrant "store/nomap.bin" (Array.zeroCreate<byte> 4096))

let guestScopeGrant = expectScopeOk "narrow RO VfsScope grant for guest" (VfsScope.narrow rootScopeGrant 2L "" VfsScope.ReadOnly 1048576L 64)

let daxResolver (path: string) : MemRegionCap option =
    if path = "store/rootfs.img" then Some daxFileRegion
    elif path = "store/nomap.bin" then Some noMapFileRegion
    else None

let fsMount = expectHvOk "create VfsScopeMount with DAX ShmWindow" (HvFs.createVfsScopeMountWithDax guestScopeGrant fsDaxWin daxResolver)
let fsTransport = expectHvOk "attach virtio-fs to VirtIO 1.2 PCI slot" (HvFs.attachToPciSlot "rbt-dax" fsMount fsSlotCap [| fsIrqCfg; fsIrqHi; fsIrqReq |] 0xD0040000L)

// Verify virtio-fs PCI identity (0x105A) and SHM cap64 (shmid=0, 64KiB)
check "virtio-fs Modern Device ID = 0x105A (0x1040 + 26)" (configRead fsTransport 0x02 2 = 0x105AUL)
let fsCaps = parseCapabilityChain (configRead fsTransport)
check "virtio-fs advertises SHM cap64 shmid=0 bar=4 len=64KiB" (fsCaps |> List.exists (function VirtioShmCap64 (_, 4uy, 0uy, 0L, 65536L) -> true | _ -> false))

// Initialize virtio-fs driver queues (q0=hiprio, q1=request)
initVirtioDriver fsTransport 0u 1u [
    (0, 16, 0x10000UL, 0x11000UL, 0x12000UL, 1us)
    (1, 16, 0x14000UL, 0x15000UL, 0x16000UL, 2us)
]
check "virtio-fs reached DRIVER_OK" ((bar0Read fsTransport 0x14 1 &&& uint64 VIRTIO_STATUS_DRIVER_OK) <> 0UL)

let runFuse (u: uint64, frame: byte[]) =
    submitFuseViaPci fsTransport fsMockHost.Ram 0x14000 0x15000 0x16000 u frame

// FUSE_INIT advertises FUSE_MAP_ALIGNMENT & map_alignment=12 (4 KiB)
let initPayload = Array.zeroCreate<byte> 64
putU32 initPayload 0 7u
putU32 initPayload 4 31u
putU32 initPayload 8 65536u
let (eInit, bInit) = runFuse (makeFuseReq FUSE_INIT 0UL initPayload)
check "FUSE_INIT succeeded over virtio-fs PCI" (eInit = 0 && bInit.Length = 64)
check "FUSE_INIT advertises FUSE_MAP_ALIGNMENT flag" ((getU32 bInit 12 &&& FUSE_MAP_ALIGNMENT) = FUSE_MAP_ALIGNMENT)
check "FUSE_INIT advertises map_alignment = 12 (4KiB)" (getU16 bInit 30 = 12us)

// Lookup store -> rootfs.img, unmapped.txt, nomap.bin and open them O_RDONLY
let (eDir, bDir) = runFuse (makeFuseReq FUSE_LOOKUP FUSE_ROOT_ID (cstr "store"))
check "LOOKUP store succeeded" (eDir = 0)
let storeIno = getU64 bDir 0

let (eImg, bImg) = runFuse (makeFuseReq FUSE_LOOKUP storeIno (cstr "rootfs.img"))
check "LOOKUP rootfs.img succeeded" (eImg = 0)
let imgIno = getU64 bImg 0

let (eUnm, bUnm) = runFuse (makeFuseReq FUSE_LOOKUP storeIno (cstr "unmapped.txt"))
check "LOOKUP unmapped.txt succeeded" (eUnm = 0)
let unmIno = getU64 bUnm 0

let (eNoM, bNoM) = runFuse (makeFuseReq FUSE_LOOKUP storeIno (cstr "nomap.bin"))
check "LOOKUP nomap.bin succeeded" (eNoM = 0)
let noMIno = getU64 bNoM 0

let openRo ino =
    let p = Array.zeroCreate<byte> 8
    putU32 p 0 0u // O_RDONLY
    let (err, body) = runFuse (makeFuseReq FUSE_OPEN ino p)
    check "OPEN O_RDONLY succeeded" (err = 0)
    getU64 body 0

let imgFh = openRo imgIno
let unmFh = openRo unmIno
let noMFh = openRo noMIno

// Negative tests: OOB, write-mapping, alignment, unpermitted file, missing MapGuest, bad fh
let (eWrMap, _) = runFuse (makeSetupMappingReq imgIno imgFh 0UL 4096UL (FUSE_SETUPMAPPING_FLAG_READ ||| FUSE_SETUPMAPPING_FLAG_WRITE) 0UL)
check "FUSE_SETUPMAPPING rejects WRITE flag fail-closed (-EROFS)" (eWrMap = EROFS)

let (eNoFlag, _) = runFuse (makeSetupMappingReq imgIno imgFh 0UL 4096UL 0UL 0UL)
check "FUSE_SETUPMAPPING rejects missing READ flag (-EINVAL)" (eNoFlag = EINVAL)

let (eUnalignF, _) = runFuse (makeSetupMappingReq imgIno imgFh 512UL 4096UL FUSE_SETUPMAPPING_FLAG_READ 0UL)
check "FUSE_SETUPMAPPING rejects unaligned foffset (-EINVAL)" (eUnalignF = EINVAL)

let (eUnalignM, _) = runFuse (makeSetupMappingReq imgIno imgFh 0UL 4096UL FUSE_SETUPMAPPING_FLAG_READ 1024UL)
check "FUSE_SETUPMAPPING rejects unaligned moffset (-EINVAL)" (eUnalignM = EINVAL)

let (eOobFile, _) = runFuse (makeSetupMappingReq imgIno imgFh 12288UL 8192UL FUSE_SETUPMAPPING_FLAG_READ 0UL)
check "FUSE_SETUPMAPPING rejects file OOB range (-EINVAL)" (eOobFile = EINVAL)

let (eOobWin, _) = runFuse (makeSetupMappingReq imgIno imgFh 0UL 8192UL FUSE_SETUPMAPPING_FLAG_READ 61440UL)
check "FUSE_SETUPMAPPING rejects DAX window OOB range (-EINVAL)" (eOobWin = EINVAL)

let (eUnperm, _) = runFuse (makeSetupMappingReq unmIno unmFh 0UL 4096UL FUSE_SETUPMAPPING_FLAG_READ 0UL)
check "FUSE_SETUPMAPPING rejects unpermitted file (-EACCES)" (eUnperm = EACCES)

let (eNoMapRight, _) = runFuse (makeSetupMappingReq noMIno noMFh 0UL 4096UL FUSE_SETUPMAPPING_FLAG_READ 0UL)
check "FUSE_SETUPMAPPING rejects region lacking MapGuest (-EACCES)" (eNoMapRight = EACCES)

let (eBadFh, _) = runFuse (makeSetupMappingReq imgIno 9999UL 0UL 4096UL FUSE_SETUPMAPPING_FLAG_READ 0UL)
check "FUSE_SETUPMAPPING rejects invalid fh (-EBADF)" (eBadFh = EBADF)

check "0 DAX mappings created after all rejected requests" (daxActiveMappingCount fsMount = 0 && shmActiveMappings fsDaxWin = 0 && fsMockHost.ShmPages.Count = 0)

// Valid sub-slice mapping 1: file [4096..12288) -> DAX window offset 0 (GPA 0x400000000)
let (eMap1, _) = runFuse (makeSetupMappingReq imgIno imgFh 4096UL 8192UL FUSE_SETUPMAPPING_FLAG_READ 0UL)
check "FUSE_SETUPMAPPING sub-slice 1 [4KiB..12KiB) -> moffset 0 succeeded" (eMap1 = 0)
check "1 active DAX mapping (8KiB, 2 pages)" (daxActiveMappingCount fsMount = 1 && daxMappedBytes fsMount = 8192L && fsMockHost.ShmPages.Count = 2)
match mockShmReadBytes fsMockHost (guestPA 0x400000000L) 8192 with
| Some got -> check "DAX sub-slice 1 matches file [4096..12288) bit-exact" (got = Array.sub daxFileData 4096 8192)
| None -> check "DAX sub-slice 1 readable" false
expectHvErr "guest write to virtio-fs ReadOnly DAX slice rejected fail-closed" HvCapError.Denied (mockShmWriteByte fsMockHost (guestPA 0x400000000L) 0xFFuy)

// Overlapping mapping rejected
let (eOverlap, _) = runFuse (makeSetupMappingReq imgIno imgFh 0UL 4096UL FUSE_SETUPMAPPING_FLAG_READ 4096UL)
check "FUSE_SETUPMAPPING rejects overlapping window slot (-EEXIST)" (eOverlap = EEXIST)

// Valid sub-slice mapping 2: file [0..4096) -> DAX window offset 16384 (GPA 0x400004000)
let (eMap2, _) = runFuse (makeSetupMappingReq imgIno imgFh 0UL 4096UL FUSE_SETUPMAPPING_FLAG_READ 16384UL)
check "FUSE_SETUPMAPPING sub-slice 2 [0..4KiB) -> moffset 16KiB succeeded" (eMap2 = 0)
check "2 active DAX mappings (12KiB, 3 pages)" (daxActiveMappingCount fsMount = 2 && daxMappedBytes fsMount = 12288L && fsMockHost.ShmPages.Count = 3)
match mockShmReadBytes fsMockHost (guestPA 0x400004000L) 4096 with
| Some got -> check "DAX sub-slice 2 matches file [0..4096) bit-exact" (got = Array.sub daxFileData 0 4096)
| None -> check "DAX sub-slice 2 readable" false

// FUSE_REMOVEMAPPING: invalid batch leaves state untouched; valid unmap removes slice 1 cleanly
let (eRmBad, _) = runFuse (makeRemoveMappingReq [ (0UL, 8192UL); (32768UL, 4096UL) ])
check "FUSE_REMOVEMAPPING rejects batch with unmapped entry atomically (-EINVAL)" (eRmBad = EINVAL && daxActiveMappingCount fsMount = 2 && fsMockHost.ShmPages.Count = 3)

let (eRm1, _) = runFuse (makeRemoveMappingReq [ (0UL, 8192UL) ])
check "FUSE_REMOVEMAPPING unmaps slice 1 cleanly" (eRm1 = 0 && daxActiveMappingCount fsMount = 1 && shmActiveMappings fsDaxWin = 1 && fsMockHost.ShmPages.Count = 1)
check "slice 1 GPA unmapped after FUSE_REMOVEMAPPING" (mockShmReadByte fsMockHost (guestPA 0x400000000L) = None)
check "slice 2 GPA remains readable bit-exact" (mockShmReadByte fsMockHost (guestPA 0x400004000L) = Some daxFileData.[0])

// Re-map slice 1 at offset 0 (proving slot reuse) before live VfsScope revocation!
let (eReMap1, _) = runFuse (makeSetupMappingReq imgIno imgFh 8192UL 8192UL FUSE_SETUPMAPPING_FLAG_READ 0UL)
check "FUSE_SETUPMAPPING reuses freed moffset 0 slot" (eReMap1 = 0 && daxActiveMappingCount fsMount = 2 && fsMockHost.ShmPages.Count = 3)

// LIVE VfsScope REVOCATION: atomically unmaps ALL active DAX mappings!
VfsScope.revoke guestScopeGrant
check "VfsScope.revoke ATOMICALLY unmapped all DAX entries (0 active)" (daxActiveMappingCount fsMount = 0 && daxMappedBytes fsMount = 0L)
check "VfsScope.revoke ATOMICALLY cleared ShmWindow (0 active, 0 EPT pages)" (shmActiveMappings fsDaxWin = 0 && fsMockHost.ShmPages.Count = 0)
check "previously mapped GPA 0x400000000 no longer accessible" (mockShmReadByte fsMockHost (guestPA 0x400000000L) = None)
check "previously mapped GPA 0x400004000 no longer accessible" (mockShmReadByte fsMockHost (guestPA 0x400004000L) = None)
check "daxFileRegion refCount back to 1 immediately on VfsScope.revoke (0 leaked refs!)" (activeRefCount daxFileRegion = 1)

// Subsequent FUSE operations fail closed with -ESTALE
let (ePostSetup, _) = runFuse (makeSetupMappingReq imgIno imgFh 0UL 4096UL FUSE_SETUPMAPPING_FLAG_READ 0UL)
check "post-revoke FUSE_SETUPMAPPING returns -ESTALE" (ePostSetup = ESTALE)
let (ePostRm, _) = runFuse (makeRemoveMappingReq [ (0UL, 4096UL) ])
check "post-revoke FUSE_REMOVEMAPPING returns -ESTALE" (ePostRm = ESTALE)

// Verify Provider retirement (VfsScope.retire) ALSO atomically unmaps DAX windows on child grants!
let fsDaxWin2 = expectHvOk "attenuate 2nd virtio-fs DAX ShmWindow" (attenuateShmWindow fsVmSpace 5 (guestPA 0x410000000L) (16384L * 1L<bytes>))
let childGrant2 = expectScopeOk "narrow 2nd RO VfsScope grant" (VfsScope.narrow rootScopeGrant 3L "" VfsScope.ReadOnly 1048576L 64)
let fsMount2 = expectHvOk "create 2nd VfsScopeMount with DAX" (HvFs.createVfsScopeMountWithDax childGrant2 fsDaxWin2 daxResolver)
let (_, rL1) = makeFuseReq FUSE_LOOKUP FUSE_ROOT_ID (cstr "store")
let s2Ino =
    match HvFs.dispatch fsMount2 rL1 with
    | Some resp -> getU64 resp FUSE_OUT_HEADER_SIZE
    | None -> failwith "lookup store failed"
let (_, rL2) = makeFuseReq FUSE_LOOKUP s2Ino (cstr "rootfs.img")
let f2Ino =
    match HvFs.dispatch fsMount2 rL2 with
    | Some resp -> getU64 resp FUSE_OUT_HEADER_SIZE
    | None -> failwith "lookup rootfs.img failed"
let openP = Array.zeroCreate<byte> 8
let (_, rO2) = makeFuseReq FUSE_OPEN f2Ino openP
let f2Fh =
    match HvFs.dispatch fsMount2 rO2 with
    | Some resp -> getU64 resp FUSE_OUT_HEADER_SIZE
    | None -> failwith "open rootfs.img failed"
let (_, rS2) = makeSetupMappingReq f2Ino f2Fh 0UL 4096UL FUSE_SETUPMAPPING_FLAG_READ 0UL
let eS2 = (tryDecodeOutHeader (HvFs.dispatch fsMount2 rS2).Value).Value.Error
check "2nd mount mapped 4KiB DAX slice" (eS2 = 0 && daxActiveMappingCount fsMount2 = 1 && fsMockHost.ShmPages.Count = 1)
VfsScope.retire vfsProv
check "VfsScope.retire ATOMICALLY unmapped child grant DAX window" (daxActiveMappingCount fsMount2 = 0 && shmActiveMappings fsDaxWin2 = 0 && fsMockHost.ShmPages.Count = 0)
check "daxFileRegion refCount back to 1 after provider retire" (activeRefCount daxFileRegion = 1)

// Final zero-leak verification across all VMs, windows, regions, and budgets!
revokeVmSpace vmSpace1
revokeVmSpace vmSpace2
revokeVmSpace fsVmSpace
release daxFileRegion
release noMapFileRegion
check "final rootBudget.CurrentBytes = 0 (ZERO leaked quota)" (rootBudget.CurrentBytes = 0L)
check "final allocCount = freeCount (ZERO leaked physical pages)" (allocCount = freeCount)

printfn "============================================================"
printfn "HV PMEM DAX & virtio-fs DAX Tests: %d passed, %d failed" passed failed
printfn "============================================================"
if failed > 0 then exit 1
