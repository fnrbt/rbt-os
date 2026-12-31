module TestHvVirtioPciCaps

// ============================================================================
// Non-Special Capability VMM & VirtIO 1.2 PCI Litmus Test Suite
//
// Proves all 4 architectural litmus tests out-of-VMM (zero VMX/SVM):
//   Litmus 1: Out-of-VMM execution of virtio-rng + a test SHM-BAR device purely
//             against in-memory mock PciSlotCap + DmaViewCap + ShmWindowCap.
//   Litmus 2: Strict monotonic attenuation, bounds, independent child revocation,
//             hierarchical MemBudgetCap + MemoryPressure port, ShmWindowCap
//             overlap/OOB/missing-right rejection & atomic unmap.
//   Litmus 3: Live revocation mid-stream (EntropyCap and PciSlotCap) failing
//             closed with 0 leaked refs, 0 leaked pages, and 0 spurious IRQs.
//   Litmus 4: Full OASIS VirtIO 1.2 PCI config space + capability chain (1,2,3,
//             4,5,8 cap64 + MSI-X 0x11) + MSI-X PBA masking/unmasking + INTx
//             ISR fallback + PCI_CFG indirect window + ring reset round-trip.
// ============================================================================

open System
open MemRegionCap
open HvCaps
open HvVirtioPci
open HvRng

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

// Guest RAM split-virtqueue helpers for out-of-VMM driver simulation
let writeDesc (ram: byte[]) (descBase: int) (idx: int) (gpa: uint64) (len: uint32) (flags: uint16) (next: uint16) =
    let o = descBase + idx * 16
    for i = 0 to 7 do ram.[o + i] <- byte ((gpa >>> (i * 8)) &&& 0xFFUL)
    for i = 0 to 3 do ram.[o + 8 + i] <- byte ((len >>> (i * 8)) &&& 0xFFu)
    ram.[o + 12] <- byte (flags &&& 0xFFus)
    ram.[o + 13] <- byte ((flags >>> 8) &&& 0xFFus)
    ram.[o + 14] <- byte (next &&& 0xFFus)
    ram.[o + 15] <- byte ((next >>> 8) &&& 0xFFus)

let pushAvail (ram: byte[]) (availBase: int) (qSize: int) (headIdx: uint16) =
    let curIdx = uint16 ram.[availBase + 2] ||| (uint16 ram.[availBase + 3] <<< 8)
    let slot = int curIdx &&& (qSize - 1)
    let o = availBase + 4 + slot * 2
    ram.[o] <- byte (headIdx &&& 0xFFus)
    ram.[o + 1] <- byte ((headIdx >>> 8) &&& 0xFFus)
    let nextIdx = curIdx + 1us
    ram.[availBase + 2] <- byte (nextIdx &&& 0xFFus)
    ram.[availBase + 3] <- byte ((nextIdx >>> 8) &&& 0xFFus)

let readUsedIdx (ram: byte[]) (usedBase: int) : uint16 =
    uint16 ram.[usedBase + 2] ||| (uint16 ram.[usedBase + 3] <<< 8)

let readUsedElem (ram: byte[]) (usedBase: int) (qSize: int) (slotNum: int) : uint32 * uint32 =
    let o = usedBase + 4 + (slotNum &&& (qSize - 1)) * 8
    let id =
        uint32 ram.[o] ||| (uint32 ram.[o + 1] <<< 8)
        ||| (uint32 ram.[o + 2] <<< 16) ||| (uint32 ram.[o + 3] <<< 24)
    let len =
        uint32 ram.[o + 4] ||| (uint32 ram.[o + 5] <<< 8)
        ||| (uint32 ram.[o + 6] <<< 16) ||| (uint32 ram.[o + 7] <<< 24)
    (id, len)

let setupVirtioDeviceDriver (t: VirtioPciTransport) (qIdx: int) (qSize: int) (descGpa: uint64) (availGpa: uint64) (usedGpa: uint64) (msixVec: uint16) (enableMsix: bool) =
    // Enable PCI Memory Space + Bus Master (bits 1 and 2)
    configWrite t 0x04 2 0x0006UL
    // Reset then ACKNOWLEDGE | DRIVER
    bar0Write t 0x14 1 0UL
    bar0Write t 0x14 1 (uint64 VIRTIO_STATUS_ACKNOWLEDGE)
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER))
    // Negotiate VIRTIO_F_VERSION_1 | VIRTIO_F_RING_RESET
    bar0Write t 0x08 4 0UL
    bar0Write t 0x0C 4 0UL
    bar0Write t 0x08 4 1UL
    bar0Write t 0x0C 4 0x00000101UL // bits 32 (VERSION_1) and 40 (RING_RESET)
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER ||| VIRTIO_STATUS_FEATURES_OK))
    // Configure MSI-X if requested
    if enableMsix then
        configWrite t (CAP_OFF_MSIX + 2) 2 0x8000UL
        // Unmask vector 0 and msixVec
        bar0Write t (BAR0_MSIX_TABLE_OFFSET + 12) 4 0UL
        if msixVec <> VIRTIO_MSI_NO_VECTOR then
            bar0Write t (BAR0_MSIX_TABLE_OFFSET + int msixVec * 16 + 12) 4 0UL
        bar0Write t 0x10 2 0UL // config vector = 0
    // Program queue geometry
    bar0Write t 0x16 2 (uint64 qIdx)
    bar0Write t 0x18 2 (uint64 qSize)
    bar0Write t 0x1A 2 (uint64 msixVec)
    bar0Write t 0x20 8 descGpa
    bar0Write t 0x28 8 availGpa
    bar0Write t 0x30 8 usedGpa
    bar0Write t 0x1C 2 1UL // queue_enable = 1
    // DRIVER_OK
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER ||| VIRTIO_STATUS_FEATURES_OK ||| VIRTIO_STATUS_DRIVER_OK))

// ============================================================================
// LITMUS 2: OS-Wide MemRegionCap + Hierarchical MemBudgetCap + Pressure +
//           ShmWindowCap + DmaViewCap + IrqInjectCap + VmSpaceReclaimCap
// ============================================================================
printfn "--- Litmus 2: Strict Attenuation, Bounds, Budget Tree & Pressure ---"

let mutable allocCount = 0
let mutable freeCount = 0
let rootBudget = expectMemOk "create root budget 64KiB" (createPageArrayBudget 4096L 65536L (fun () -> allocCount <- allocCount + 1) (fun () -> freeCount <- freeCount + 1))

// Non-monotonic budget attenuation rejected
expectMemErr "attenuate > parent.MaxBytes rejected" MemError.NonMonotonicAttenuation (attenuateBudget rootBudget 0L (65536L + 4096L))
expectMemErr "attenuate negative min rejected" MemError.NonMonotonicAttenuation (attenuateBudget rootBudget -4096L 32768L)
expectMemErr "attenuate max < min rejected" MemError.NonMonotonicAttenuation (attenuateBudget rootBudget 16384L 8192L)

let childBudget = expectMemOk "attenuate child budget 32KiB" (attenuateBudget rootBudget 4096L 32768L)
let grandBudget = expectMemOk "attenuate grandchild budget 16KiB" (attenuate childBudget 16384L)
expectMemErr "grandchild cannot widen beyond child" MemError.NonMonotonicAttenuation (attenuate grandBudget 20480L)

// Allocation charges grandchild, child, AND root simultaneously
let reg1 = expectMemOk "alloc 12KiB from grandchild" (allocRegion grandBudget 12288L rightsAll)
check "grandchild charged 12KiB" (grandBudget.CurrentBytes = 12288L)
check "child charged 12KiB" (childBudget.CurrentBytes = 12288L)
check "root charged 12KiB" (rootBudget.CurrentBytes = 12288L)

// Over-quota rejected with zero accounting drift
expectMemErr "over-quota 8KiB from grandchild rejected" MemError.QuotaExceeded (allocRegion grandBudget 8192L rightsAll)
check "grandchild unchanged after quota failure" (grandBudget.CurrentBytes = 12288L)
check "root unchanged after quota failure" (rootBudget.CurrentBytes = 12288L)

// Generic MemoryPressure notification propagates down budget tree (cache + balloon)
let mutable rootPressureEvents = 0
let mutable childPressureEvents = 0
let mutable lastReclaimRequested = 0L
let subRoot = expectMemOk "subscribe root pressure" (subscribePressure rootBudget (fun ev -> rootPressureEvents <- rootPressureEvents + 1; lastReclaimRequested <- ev.RequestedReclaimBytes))
let subChild = expectMemOk "subscribe child pressure" (subscribePressure childBudget (fun _ -> childPressureEvents <- childPressureEvents + 1))
notifyPressure rootBudget Moderate
check "root received Moderate pressure" (rootPressureEvents = 1)
check "child received propagated Moderate pressure" (childPressureEvents = 1)
check "moderate reclaim bytes > 0" (lastReclaimRequested > 0L)

// Reactive pressure-driven reclaim: balloon/cache subscriber frees reg1 on ReclaimTarget
let mutable autoReclaimed = false
let _subAuto = expectMemOk "subscribe grandchild reactive reclaim" (subscribePressure grandBudget (fun ev ->
    match ev.Level with
    | ReclaimTarget _ when not autoReclaimed ->
        autoReclaimed <- true
        returnRegion grandBudget reg1 |> ignore
    | _ -> ()))
let regAfterReclaim = expectMemOk "alloc 16KiB succeeds after reactive pressure reclaim" (allocRegion grandBudget 16384L rightsAll)
check "reactive pressure reclaim fired" autoReclaimed
check "grandchild now at 16KiB" (grandBudget.CurrentBytes = 16384L)
check "root now at 16KiB" (rootBudget.CurrentBytes = 16384L)
unsubscribePressure subRoot
unsubscribePressure subChild

// OS-wide MemRegionCap monotonic attenuation: slice, attenuateRights, deriveRevocable
let pat = Array.init 16384 (fun i -> byte ((i * 37 + 13) &&& 0xFF))
expectMemOk "write 16KiB pattern" (writeBytes regAfterReclaim 0L pat 0 pat.Length)

// 1. slice (offset, len)
let sliceMid = expectMemOk "slice middle 4KiB [4096..8192)" (slice regAfterReclaim 4096L 4096L)
expectMemErr "slice OOB rejected" MemError.OutOfBounds (slice regAfterReclaim 12288L 8192L)
expectMemErr "slice negative offset rejected" MemError.OutOfBounds (slice regAfterReclaim -1L 4096L)
let sliceBuf = Array.zeroCreate<byte> 16
expectMemOk "read from slice" (readBytes sliceMid 0L sliceBuf 0 16)
check "slice sees exact parent offset bytes" (sliceBuf.[0] = pat.[4096] && sliceBuf.[15] = pat.[4111])
expectMemErr "slice read OOB rejected" MemError.OutOfBounds (readBytes sliceMid 4090L sliceBuf 0 16)

// 2. attenuateRights (RW -> ReadOnly; non-monotonic escalation rejected)
let roCap = expectMemOk "attenuate RW -> ReadOnly" (attenuateRights sliceMid rightsReadOnly)
expectMemErr "write on ReadOnly rejected" MemError.Denied (writeBytes roCap 0L sliceBuf 0 4)
expectMemOk "read on ReadOnly allowed" (readBytes roCap 0L sliceBuf 0 4)
expectMemErr "escalate ReadOnly -> ReadWrite rejected" MemError.NonMonotonicAttenuation (attenuateRights roCap rightsReadWrite)
expectMemErr "escalate ReadOnly -> MapGuest rejected" MemError.NonMonotonicAttenuation (attenuateRights roCap rightsGuestMapRo)

// 3. deriveRevocable: independent child revocation without disturbing parent or sibling!
let childA = expectMemOk "deriveRevocable childA" (deriveRevocable regAfterReclaim)
let childB = expectMemOk "deriveRevocable childB" (deriveRevocable regAfterReclaim)
check "distinct monotonic generations" (generation regAfterReclaim < generation childA && generation childA < generation childB)
expectMemOk "revoke childA independently" (revoke childA)
check "childA is revoked" (not (isLive childA))
expectMemErr "read on revoked childA fails" MemError.Revoked (readBytes childA 0L sliceBuf 0 4)
check "parent remains live after childA revoke" (isLive regAfterReclaim)
check "sibling childB remains live after childA revoke" (isLive childB)
expectMemOk "sibling childB still readable" (readBytes childB 0L sliceBuf 0 4)

// 4. deriveRevocableWithControl: child cannot self-revoke, issuer token can revoke child only
let (childControlled, ctrlToken) = expectMemOk "deriveRevocableWithControl" (deriveRevocableWithControl regAfterReclaim rightsReadOnly)
expectMemErr "child without Revocable right cannot self-revoke" MemError.Denied (revoke childControlled)
check "controlled child still live" (isLive childControlled)
revokeWithToken ctrlToken
check "controlled child revoked by issuer token" (not (isLive childControlled))
check "parent still live after issuer revokes controlled child" (isLive regAfterReclaim)

// Release all handles and confirm deterministic backing release + quota return to 0
release childControlled
release childA
release childB
release roCap
release sliceMid
expectMemOk "return regAfterReclaim to root budget" (returnRegion rootBudget regAfterReclaim)
check "root budget returned to 0 bytes" (rootBudget.CurrentBytes = 0L)
check "child budget returned to 0 bytes" (childBudget.CurrentBytes = 0L)
check "grandchild budget returned to 0 bytes" (grandBudget.CurrentBytes = 0L)
check "zero leaked backing allocations" (allocCount = freeCount)

// ShmWindowCap + DmaViewCap + IrqInjectCap + VmSpaceReclaimCap strict tests
let (vmSpace, mockHost) = expectHvOk "create MockVmSpace 256KiB" (createMockVmSpace 1 (256 * 1024) rootBudget)
let shmWin = expectHvOk "attenuate ShmWindow BAR4 64KiB" (attenuateShmWindow vmSpace 4 (guestPA 0x200000000L) (65536L * 1L<bytes>))
expectHvErr "overlapping ShmWindow on VmSpace rejected" HvCapError.Overlap (attenuateShmWindow vmSpace 5 (guestPA 0x200008000L) (16384L * 1L<bytes>))

let noMapReg = expectMemOk "alloc region without MapGuest" (allocRegion rootBudget 4096L rightsReadWrite)
expectHvErr "ShmWindow rejects region lacking MapGuest" HvCapError.MissingRight (shmMap shmWin 0L noMapReg)
release noMapReg

let mapReg1 = expectMemOk "alloc 8KiB MapGuest region 1" (allocRegion rootBudget 8192L rightsGuestMapRw)
let mapReg2 = expectMemOk "alloc 8KiB MapGuest region 2" (allocRegion rootBudget 8192L rightsGuestMapRw)
expectHvErr "ShmWindow rejects unaligned offset" HvCapError.InvalidArg (shmMap shmWin 512L mapReg1)
expectHvErr "ShmWindow rejects OOB mapping" HvCapError.OutOfBounds (shmMap shmWin 61440L mapReg1)
let gpa1 = expectHvOk "ShmWindow maps 8KiB at offset 0" (shmMap shmWin 0L mapReg1)
check "mapped GPA equals BaseGpa" (gpa1 = guestPA 0x200000000L)
expectHvErr "ShmWindow rejects exact overlap" HvCapError.Overlap (shmMap shmWin 0L mapReg2)
expectHvErr "ShmWindow rejects partial overlap" HvCapError.Overlap (shmMap shmWin 4096L mapReg2)
let gpa2 = expectHvOk "ShmWindow maps non-overlapping at offset 8192" (shmMap shmWin 8192L mapReg2)
check "second mapped GPA exact" (gpa2 = guestPA 0x200002000L)
check "2 active SHM mappings, 4 mock pages" (shmActiveMappings shmWin = 2 && mockHost.ShmPages.Count = 4)

// Write through MemRegionCap and observe directly at guest SHM GPA
expectMemOk "write sentinel into mapReg1" (writeBytes mapReg1 7L [| 0xABuy |] 0 1)
check "guest SHM GPA observes MemRegionCap bytes" (mockShmReadByte mockHost (guestPA 0x200000007L) = Some 0xABuy)

// Revoking mapReg1 atomically unmaps ONLY mapReg1 while mapReg2 stays mapped!
expectMemOk "revoke mapReg1 while mapped" (revoke mapReg1)
check "mapReg1 atomically unmapped on region revoke" (shmActiveMappings shmWin = 1 && mockHost.ShmPages.Count = 2)
check "mapReg1 GPA no longer present" (mockShmReadByte mockHost (guestPA 0x200000007L) = None)

// Revoking shmWin atomically unmaps remaining mapReg2!
shmRevoke shmWin
check "all SHM mappings unmapped on window revoke" (shmActiveMappings shmWin = 0 && mockHost.ShmPages.Count = 0)
expectHvErr "map into revoked ShmWindow fails" HvCapError.Revoked (shmMap shmWin 0L mapReg2)
release mapReg1
release mapReg2
check "root budget back to 0 after SHM revoke & release" (rootBudget.CurrentBytes = 0L && allocCount = freeCount)

// DmaViewCap bounds & monotonic narrowing
let dmaFull = expectHvOk "attenuate DmaView [0..128KiB) RW" (attenuateDmaView vmSpace (guestPA 0L) (131072L * 1L<bytes>) dmaReadWrite None)
let dmaSubRo = expectHvOk "attenuate sub DmaView [4KiB..8KiB) RO" (attenuateExistingDmaView dmaFull (guestPA 4096L) (4096L * 1L<bytes>) dmaReadOnly)
expectHvErr "DmaView rejects non-monotonic rights escalation" HvCapError.NonMonotonicAttenuation (attenuateExistingDmaView dmaSubRo (guestPA 4096L) (4096L * 1L<bytes>) dmaReadWrite)
expectHvErr "DmaView rejects non-monotonic range widening" HvCapError.NonMonotonicAttenuation (attenuateExistingDmaView dmaSubRo (guestPA 0L) (8192L * 1L<bytes>) dmaReadOnly)
expectHvErr "DmaView RO rejects write" HvCapError.MissingRight (dmaWrite dmaSubRo (guestPA 4096L) [| 1uy |] 0 1)
expectHvErr "DmaView rejects OOB read" HvCapError.OutOfBounds (dmaRead dmaSubRo (guestPA 8192L) (Array.zeroCreate<byte> 1) 0 1)

// IrqInjectCap raises ONLY its own vector
let irqVec42 = expectHvOk "attenuate IrqInjectCap vec 42" (attenuateIrq vmSpace 42)
expectHvOk "raise vec 42" (irqRaise irqVec42)
check "only vector 42 raised" (mockHost.IrqCounts.[42] = 1 && mockHost.IrqCounts.[41] = 0 && mockHost.IrqCounts.[43] = 0)
irqRevoke irqVec42
expectHvErr "revoked IrqInjectCap fails closed" HvCapError.Revoked (irqRaise irqVec42)
check "vector 42 count unchanged after revoke" (mockHost.IrqCounts.[42] = 1)

// VmSpaceReclaimCap balloon/virtio-mem reclaim
mockHost.Ram.[0x10000] <- 0x77uy
let reclaimCap = expectHvOk "attenuate VmSpaceReclaimCap" (attenuateReclaim vmSpace rootBudget)
let reclaimed = expectHvOk "reclaim 4 guest pages" (reclaimGuestPages reclaimCap (guestPA 0x10000L) 4)
check "reclaimed 16KiB & scrubbed RAM" (reclaimed = 16384L && mockHost.Ram.[0x10000] = 0uy && mockHost.ReclaimedPages = 4)
let restored = expectHvOk "restore 2 guest pages" (restoreGuestPages reclaimCap (guestPA 0x10000L) 2)
check "restored 8KiB" (restored = 8192L && reclaimCap.ReclaimedBytes = 8192L && mockHost.RestoredPages = 2)
expectHvErr "reclaim unaligned GPA rejected" HvCapError.InvalidArg (reclaimGuestPages reclaimCap (guestPA 0x10003L) 1)

// ============================================================================
// LITMUS 1 + LITMUS 4: Out-of-VMM virtio-rng + SHM-BAR VirtIO 1.2 PCI Device
//   Config Space, Full Capability Chain (1,2,3,4,5,8 cap64 + MSI-X),
//   MSI-X PBA Masking/Unmasking, INTx ISR Fallback, PCI_CFG, Ring Reset
// ============================================================================
printfn "--- Litmus 1 & 4: Out-of-VMM virtio-rng + SHM-BAR VirtIO 1.2 PCI ---"

let rngDma = expectHvOk "attenuate rng DmaView" (attenuateDmaView vmSpace (guestPA 0L) (262144L * 1L<bytes>) dmaReadWrite None)
let rngIrqIntx = expectHvOk "attenuate rng INTx vec 16" (attenuateIrq vmSpace 16)
let rngIrqCfg = expectHvOk "attenuate rng MSI-X vec 50" (attenuateIrq vmSpace 50)
let rngIrqQ0 = expectHvOk "attenuate rng MSI-X vec 51" (attenuateIrq vmSpace 51)
let rngSlotCap = expectHvOk "create rng PciSlotCap" (createPciSlotCap 0 { Bus = 0; Device = 1; Function = 0 } inertPciTrapPort rngDma None rngIrqIntx)
let rngEntropy = expectHvOk "create EntropyCap (max 256B/fill, 1024B quota)" (createStreamEntropyCap 0xCAFEBABE12345678UL 256 1024L)
let rngTransport = expectHvOk "attach virtio-rng to PciSlotCap" (attachToSlot rngEntropy rngSlotCap [| rngIrqCfg; rngIrqQ0 |] 0xD0000000L)

// Verify PCI identity & Revision 1
check "virtio-rng Vendor ID = 0x1AF4" (configRead rngTransport 0x00 2 = 0x1AF4UL)
check "virtio-rng Modern Device ID = 0x1044" (configRead rngTransport 0x02 2 = 0x1044UL)
check "virtio-rng Revision ID = 1" (configRead rngTransport 0x08 1 = 1UL)
check "virtio-rng Status has CapList bit" ((configRead rngTransport 0x06 2 &&& 0x10UL) <> 0UL)

// BAR0 sizing probe
configWrite rngTransport 0x10 4 0xFFFFFFFFUL
check "BAR0 sizing probe returns 64KiB mask" (configRead rngTransport 0x10 4 = 0xFFFF0000UL)
configWrite rngTransport 0x10 4 0xD0000000UL
check "BAR0 restored to 0xD0000000" (configRead rngTransport 0x10 4 = 0xD0000000UL)

// Strict feature negotiation: rejecting missing VIRTIO_F_VERSION_1
bar0Write rngTransport 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER))
bar0Write rngTransport 0x08 4 1UL
bar0Write rngTransport 0x0C 4 0UL // omit VERSION_1!
bar0Write rngTransport 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER ||| VIRTIO_STATUS_FEATURES_OK))
check "missing VIRTIO_F_VERSION_1 clears FEATURES_OK" ((bar0Read rngTransport 0x14 1 &&& uint64 VIRTIO_STATUS_FEATURES_OK) = 0UL)

// Full driver init with MSI-X enabled on vector 1 (IRQ 51)
let descGpa = 0x10000UL
let availGpa = 0x11000UL
let usedGpa = 0x12000UL
let outBuf1 = 0x13000UL
let outBuf2 = 0x13100UL
let roBuf = 0x13200UL
mockHost.Ram.[int roBuf] <- 0x55uy

setupVirtioDeviceDriver rngTransport 0 16 descGpa availGpa usedGpa 1us true
check "virtio-rng reached DRIVER_OK" ((bar0Read rngTransport 0x14 1 &&& uint64 VIRTIO_STATUS_DRIVER_OK) <> 0UL)

// Test VIRTIO_PCI_CAP_PCI_CFG (5) indirect read of num_queues (BAR0 off 0x12, len 2)
configWrite rngTransport (CAP_OFF_PCI_CFG + 4) 1 0UL
configWrite rngTransport (CAP_OFF_PCI_CFG + 8) 4 0x12UL
configWrite rngTransport (CAP_OFF_PCI_CFG + 12) 4 2UL
check "PCI_CFG indirect read of num_queues = 1" (configRead rngTransport (CAP_OFF_PCI_CFG + 16) 2 = 1UL)

// Submit chained descriptor: 64B writable -> 32B writable -> 16B read-only (must be untouched)
writeDesc mockHost.Ram (int descGpa) 0 outBuf1 64u (VRING_DESC_F_WRITE ||| VRING_DESC_F_NEXT) 1us
writeDesc mockHost.Ram (int descGpa) 1 outBuf2 32u (VRING_DESC_F_WRITE ||| VRING_DESC_F_NEXT) 2us
writeDesc mockHost.Ram (int descGpa) 2 roBuf 16u 0us 0us
pushAvail mockHost.Ram (int availGpa) 16 0us

// Ring Notify doorbell at BAR0_NOTIFY_OFFSET
bar0Write rngTransport BAR0_NOTIFY_OFFSET 2 0UL
check "virtio-rng used idx advanced to 1" (readUsedIdx mockHost.Ram (int usedGpa) = 1us)
let (usedId1, usedLen1) = readUsedElem mockHost.Ram (int usedGpa) 16 0
check "virtio-rng wrote 96 random bytes (64+32)" (usedId1 = 0u && usedLen1 = 96u)
let mutable nzCount = 0
for i = 0 to 63 do if mockHost.Ram.[int outBuf1 + i] <> 0uy then nzCount <- nzCount + 1
for i = 0 to 31 do if mockHost.Ram.[int outBuf2 + i] <> 0uy then nzCount <- nzCount + 1
check "virtio-rng buffers contain high-entropy non-zero data" (nzCount > 80)
check "virtio-rng did not overwrite read-only descriptor" (mockHost.Ram.[int roBuf] = 0x55uy)
check "virtio-rng delivered MSI-X vector 51 only" (mockHost.IrqCounts.[51] = 1 && mockHost.IrqCounts.[50] = 0 && mockHost.IrqCounts.[16] = 0)

// MSI-X Masking & PBA Deferral Test
bar0Write rngTransport (BAR0_MSIX_TABLE_OFFSET + 1 * 16 + 12) 4 1UL // mask vector 1
writeDesc mockHost.Ram (int descGpa) 3 0x13300UL 32u VRING_DESC_F_WRITE 0us
pushAvail mockHost.Ram (int availGpa) 16 3us
bar0Write rngTransport BAR0_NOTIFY_OFFSET 2 0UL
check "masked MSI-X vector does not fire immediately" (mockHost.IrqCounts.[51] = 1)
check "MSI-X PBA bit 1 latched while masked" ((bar0Read rngTransport BAR0_MSIX_PBA_OFFSET 8 &&& 2UL) = 2UL)
bar0Write rngTransport (BAR0_MSIX_TABLE_OFFSET + 1 * 16 + 12) 4 0UL // unmask vector 1
check "unmasking MSI-X flushes PBA and fires vector 51" (mockHost.IrqCounts.[51] = 2 && (bar0Read rngTransport BAR0_MSIX_PBA_OFFSET 8 &&& 2UL) = 0UL)

// INTx ISR Fallback Test (disable MSI-X)
configWrite rngTransport (CAP_OFF_MSIX + 2) 2 0x0000UL
writeDesc mockHost.Ram (int descGpa) 4 0x13400UL 16u VRING_DESC_F_WRITE 0us
pushAvail mockHost.Ram (int availGpa) 16 4us
bar0Write rngTransport BAR0_NOTIFY_OFFSET 2 0UL
check "INTx fallback fired vector 16 when MSI-X disabled" (mockHost.IrqCounts.[16] = 1 && mockHost.IrqCounts.[51] = 2)
let isr1 = bar0Read rngTransport BAR0_ISR_OFFSET 1
let isr2 = bar0Read rngTransport BAR0_ISR_OFFSET 1
check "ISR read returned 1 and cleared-on-read to 0" (isr1 = 1UL && isr2 = 0UL)

// VIRTIO_F_RING_RESET Round-Trip Test
bar0Write rngTransport 0x16 2 0UL
bar0Write rngTransport 0x3A 2 1UL // queue_reset = 1
check "queue disabled after VIRTIO_F_RING_RESET" (bar0Read rngTransport 0x1C 2 = 0UL)
check "queue vector reset to NO_VECTOR" (bar0Read rngTransport 0x1A 2 = uint64 VIRTIO_MSI_NO_VECTOR)
// Re-enable queue at fresh ring addresses with MSI-X
configWrite rngTransport (CAP_OFF_MSIX + 2) 2 0x8000UL
bar0Write rngTransport 0x1A 2 1UL
bar0Write rngTransport 0x20 8 0x14000UL
bar0Write rngTransport 0x28 8 0x15000UL
bar0Write rngTransport 0x30 8 0x16000UL
bar0Write rngTransport 0x1C 2 1UL
writeDesc mockHost.Ram 0x14000 0 0x17000UL 24u VRING_DESC_F_WRITE 0us
pushAvail mockHost.Ram 0x15000 16 0us
bar0Write rngTransport BAR0_NOTIFY_OFFSET 2 0UL
let (_, usedLenReset) = readUsedElem mockHost.Ram 0x16000 16 0
check "queue operational again after RING_RESET (24 bytes)" (usedLenReset = 24u && mockHost.IrqCounts.[51] = 3)

// Test SHM-BAR VirtIO 1.2 PCI Device (with cap64 >4GiB offset test + live SHM mapping!)
let shmWinDev = expectHvOk "attenuate SHM window for test device (128KiB)" (attenuateShmWindow vmSpace 4 (guestPA 0x300000000L) (131072L * 1L<bytes>))
let shmDevDma = expectHvOk "attenuate SHM device DmaView" (attenuateDmaView vmSpace (guestPA 0L) (262144L * 1L<bytes>) dmaReadWrite None)
let shmDevIrq0 = expectHvOk "attenuate SHM device cfg IRQ 60" (attenuateIrq vmSpace 60)
let shmDevIrq1 = expectHvOk "attenuate SHM device q0 IRQ 61" (attenuateIrq vmSpace 61)
let shmSlotCap = expectHvOk "create SHM device PciSlotCap" (createPciSlotCap 1 { Bus = 0; Device = 2; Function = 0 } inertPciTrapPort shmDevDma (Some shmWinDev) shmDevIrq0)

let mutable devCfgReg = 0x12345678UL
let shmDeviceSpec : VirtioDeviceSpec = {
    VirtioDeviceId = 26 // virtio-fs-style SHM device -> PCI 0x105A
    PciClassCode = 0x018000
    DeviceFeatures = VIRTIO_F_VERSION_1
    QueueSizes = [| 16 |]
    ConfigSpaceSize = 8
    ShmRegions = [|
        { ShmId = 0uy; Offset = 0L; Length = 65536L }
        { ShmId = 1uy; Offset = 0x1_0001_0000L; Length = 0x1_0000_0000L } // >4GiB proves cap64 hi32!
    |]
    Handle = fun req ->
        match req with
        | Reset | FeaturesNegotiated _ -> Ack
        | ConfigRead (0, 4) -> ConfigValue devCfgReg
        | ConfigWrite (0, 4, v) -> devCfgReg <- v; Ack
        | ConfigRead _ -> ConfigValue 0UL
        | ConfigWrite _ -> Ack
        | QueueNotify (0, chain, dma, _) ->
            // Echo input descriptor into output descriptor with XOR 0x5A
            match chain.Buffers with
            | [ inBuf; outBuf ] when not inBuf.Writable && outBuf.Writable && inBuf.Len = outBuf.Len ->
                let tmp = Array.zeroCreate<byte> (int inBuf.Len)
                match dmaRead dma inBuf.Gpa tmp 0 tmp.Length with
                | HvCapResult.Err _ -> DeviceFailed "dma read error"
                | HvCapResult.Ok () ->
                    for i = 0 to tmp.Length - 1 do tmp.[i] <- tmp.[i] ^^^ 0x5Auy
                    match dmaWrite dma outBuf.Gpa tmp 0 tmp.Length with
                    | HvCapResult.Ok () -> UsedBytes (uint32 tmp.Length)
                    | HvCapResult.Err _ -> DeviceFailed "dma write error"
            | _ -> DeviceFailed "unexpected chain"
        | QueueNotify _ -> DeviceFailed "bad queue"
        | ShmMapRequest (_, winOff, region) ->
            match shmMap shmWinDev winOff region with
            | HvCapResult.Ok gpa -> ShmMapped gpa
            | HvCapResult.Err _ -> DeviceFailed "shmMap rejected"
        | ShmUnmapRequest (_, winOff) ->
            match shmUnmap shmWinDev winOff with
            | HvCapResult.Ok () -> Ack
            | HvCapResult.Err _ -> DeviceFailed "shmUnmap failed"
}

let shmTransport = expectHvOk "create SHM-BAR VirtIO 1.2 PCI transport" (createTransport shmDeviceSpec shmSlotCap [| shmDevIrq0; shmDevIrq1 |] 0xD0010000L)

// Parse complete PCI capability chain via guest configRead
let caps = parseCapabilityChain (configRead shmTransport)
check "parsed 8 PCI capabilities (MSI-X + 5 VirtIO + 2 SHM cap64)" (caps.Length = 8)
let hasMsix = caps |> List.exists (function MsixCap (_, 2, 0, 0x8000, 0, 0x9000) -> true | _ -> false)
let hasCommon = caps |> List.exists (function VirtioCommonCap (_, 0uy, 0u, 0x3Cu) -> true | _ -> false)
let hasNotify = caps |> List.exists (function VirtioNotifyCap (_, 0uy, 0x100u, 4u, 4u) -> true | _ -> false)
let hasIsr = caps |> List.exists (function VirtioIsrCap (_, 0uy, 0x40u, 4u) -> true | _ -> false)
let hasDevCfg = caps |> List.exists (function VirtioDeviceCfgCap (_, 0uy, 0x200u, 8u) -> true | _ -> false)
let hasPciCfg = caps |> List.exists (function VirtioPciCfgCap (_, 0uy) -> true | _ -> false)
let hasShm0 = caps |> List.exists (function VirtioShmCap64 (_, 4uy, 0uy, 0L, 65536L) -> true | _ -> false)
let hasShm1 = caps |> List.exists (function VirtioShmCap64 (_, 4uy, 1uy, 0x1_0001_0000L, 0x1_0000_0000L) -> true | _ -> false)
check "cap chain has MSI-X" hasMsix
check "cap chain has COMMON_CFG (1)" hasCommon
check "cap chain has NOTIFY_CFG (2) mul=4" hasNotify
check "cap chain has ISR_CFG (3)" hasIsr
check "cap chain has DEVICE_CFG (4)" hasDevCfg
check "cap chain has PCI_CFG (5)" hasPciCfg
check "cap chain has SHM cap64 id=0" hasShm0
check "cap chain has SHM cap64 id=1 (>4GiB hi32 exact)" hasShm1

// BAR4/BAR5 64-bit prefetchable sizing probe
check "BAR4 reports 64-bit prefetchable flags (0x0C)" ((configRead shmTransport 0x20 4 &&& 0xFUL) = 0xCUL)
configWrite shmTransport 0x20 4 0xFFFFFFFFUL
configWrite shmTransport 0x24 4 0xFFFFFFFFUL
check "BAR4 lo sizing mask for 128KiB" (configRead shmTransport 0x20 4 = 0xFFFE000CUL)
check "BAR5 hi sizing mask all-ones" (configRead shmTransport 0x24 4 = 0xFFFFFFFFUL)
configWrite shmTransport 0x20 4 0x00000000UL
configWrite shmTransport 0x24 4 0x00000003UL

// Device-specific config space read/write via BAR0
check "device config read = 0x12345678" (bar0Read shmTransport BAR0_DEVICE_CFG_OFFSET 4 = 0x12345678UL)
bar0Write shmTransport BAR0_DEVICE_CFG_OFFSET 4 0xCAFEBABEUL
check "device config write observed" (bar0Read shmTransport BAR0_DEVICE_CFG_OFFSET 4 = 0xCAFEBABEUL)

// Map 2 regions via SHM-BAR device + run ring round-trip!
let shmRegA = expectMemOk "alloc SHM regA 8KiB" (allocRegion rootBudget 8192L rightsGuestMapRw)
let shmRegB = expectMemOk "alloc SHM regB 4KiB" (allocRegion rootBudget 4096L rightsGuestMapRw)
expectMemOk "write marker to shmRegA" (writeBytes shmRegA 0L [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |] 0 4)
let mappedGpaA = expectHvOk "SHM device maps regA at offset 0" (requestShmMap shmTransport 0uy 0L shmRegA)
let _mappedGpaB = expectHvOk "SHM device maps regB at offset 8192" (requestShmMap shmTransport 0uy 8192L shmRegB)
check "SHM regA visible at guest BAR4 GPA" (mockShmReadByte mockHost mappedGpaA = Some 0xDEuy)

setupVirtioDeviceDriver shmTransport 0 16 0x20000UL 0x21000UL 0x22000UL 1us true
mockHost.Ram.[0x23000] <- 0x11uy
mockHost.Ram.[0x23001] <- 0x22uy
mockHost.Ram.[0x23002] <- 0x33uy
mockHost.Ram.[0x23003] <- 0x44uy
writeDesc mockHost.Ram 0x20000 0 0x23000UL 4u VRING_DESC_F_NEXT 1us
writeDesc mockHost.Ram 0x20000 1 0x23100UL 4u VRING_DESC_F_WRITE 0us
pushAvail mockHost.Ram 0x21000 16 0us
bar0Write shmTransport BAR0_NOTIFY_OFFSET 2 0UL
let (_, shmUsedLen) = readUsedElem mockHost.Ram 0x22000 16 0
check "SHM device ring round-trip XOR echo matches" (
    shmUsedLen = 4u &&
    mockHost.Ram.[0x23100] = (0x11uy ^^^ 0x5Auy) &&
    mockHost.Ram.[0x23103] = (0x44uy ^^^ 0x5Auy) &&
    mockHost.IrqCounts.[61] = 1)

// ============================================================================
// LITMUS 3: Live Revocation Mid-Stream (0 Leaked Refs, 0 Leaked Pages!)
// ============================================================================
printfn "--- Litmus 3: Live Revocation Mid-Stream ---"

// 3a. Revoke EntropyCap mid-stream while virtio-rng is active
revokeEntropy rngEntropy
check "EntropyCap is revoked" (not (entropyIsLive rngEntropy))
let irqsBeforeEntropyRevoke = mockHost.IrqCounts.[51]
mockHost.Ram.[0x17100] <- 0x00uy
writeDesc mockHost.Ram 0x14000 1 0x17100UL 32u VRING_DESC_F_WRITE 0us
pushAvail mockHost.Ram 0x15000 16 1us
expectHvErr "virtio-rng fails closed after EntropyCap revoke" HvCapError.Revoked (processQueue rngTransport 0)
check "virtio-rng set NEEDS_RESET on revoked entropy" ((bar0Read rngTransport 0x14 1 &&& uint64 VIRTIO_STATUS_NEEDS_RESET) <> 0UL)
check "virtio-rng wrote 0 bytes after revoke" (mockHost.Ram.[0x17100] = 0x00uy)
check "virtio-rng raised 0 spurious IRQs after revoke" (mockHost.IrqCounts.[51] = irqsBeforeEntropyRevoke)

// 3b. Revoke PciSlotCap mid-stream on SHM-BAR device with 2 active mapped SHM regions!
check "2 active SHM mappings before PciSlotCap revoke" (shmActiveMappings shmWinDev = 2 && mockHost.ShmPages.Count = 3)
let irqsBeforeSlotRevoke = mockHost.IrqCounts.[61]
pciSlotRevoke shmSlotCap
check "PciSlotCap no longer live" (not (pciSlotIsLive shmSlotCap))
check "DmaView revoked by PciSlotCap revoke" (not (dmaIsLive shmSlotCap.DmaView))
check "ShmWindow revoked by PciSlotCap revoke" (not (shmWindowIsLive shmWinDev))
check "ALL SHM mappings atomically unmapped on PciSlotCap revoke" (shmActiveMappings shmWinDev = 0 && mockHost.ShmPages.Count = 0)
check "guest SHM GPA no longer readable after revoke" (mockShmReadByte mockHost mappedGpaA = None)
check "configRead returns all-ones after PciSlotCap revoke" (configRead shmTransport 0x00 4 = 0xFFFFFFFFUL)
check "bar0Read returns all-ones after PciSlotCap revoke" (bar0Read shmTransport 0x00 4 = 0xFFFFFFFFUL)
expectHvErr "processQueue fails closed after PciSlotCap revoke" HvCapError.Revoked (processQueue shmTransport 0)
expectHvErr "requestShmMap fails closed after PciSlotCap revoke" HvCapError.Revoked (requestShmMap shmTransport 0uy 0L shmRegA)
check "0 spurious IRQs after PciSlotCap revoke" (mockHost.IrqCounts.[61] = irqsBeforeSlotRevoke)

// Verify zero leaked refs & zero leaked pages/quota!
check "shmRegA refCount back to 1 (window ref released)" (activeRefCount shmRegA = 1)
check "shmRegB refCount back to 1 (window ref released)" (activeRefCount shmRegB = 1)
release shmRegA
release shmRegB
check "rootBudget CurrentBytes = 0 (0 leaked quota)" (rootBudget.CurrentBytes = 0L)
check "allocCount = freeCount (0 leaked pages)" (allocCount = freeCount)

// Cleanly revoke remaining VmSpace and confirm cascading revocation
revokeVmSpace vmSpace
check "VmSpace revocation cascades to rng DmaView" (not (dmaIsLive rngDma))
check "VmSpace revocation cascades to rng IRQ" (not (irqIsLive rngIrqQ0))
check "VmSpace revocation cascades to reclaim cap" (not (reclaimIsLive reclaimCap))

// ============================================================================
// ProtocolGen Wire Contract Verification (MemBudget + VirtioPci + Device)
// ============================================================================
printfn "--- ProtocolGen Wire Contracts (MemBudget / VirtioPci / Device) ---"

let qFrame = MemBudget.RequestCodec.encode MemBudget.QueryBudget
match MemBudget.RequestCodec.tryDecode qFrame with
| Some decoded ->
    let resp = dispatchBudgetWire rootBudget decoded
    let rFrame = MemBudget.ResponseCodec.encode resp
    match MemBudget.ResponseCodec.tryDecode rFrame with
    | Some (MemBudget.BudgetStatus (minB, maxB, curB)) ->
        check "MemBudget wire QueryBudget round-trip exact" (minB = 4096L && maxB = 65536L && curB = 0L)
    | other -> check (sprintf "MemBudget BudgetStatus decode failed: %A" other) false
| None -> check "MemBudget QueryBudget decode failed" false

let pNotice = pressureEventToWire { BudgetId = 1L; Level = Critical; CurrentBytes = 60000L; MaxBytes = 65536L; RequestedReclaimBytes = 55904L }
let evFrame = MemBudget.EventCodec.encode (MemBudget.Pressure pNotice)
match MemBudget.EventCodec.tryDecode evFrame with
| Some (MemBudget.Pressure decoded) ->
    check "MemBudget wire PressureNotice round-trip exact" (decoded = pNotice)
| _ -> check "MemBudget PressureNotice decode failed" false

let wireBudget = expectMemOk "create wire-test budget" (createPageArrayBudget 0L 32768L (fun () -> ()) (fun () -> ()))
let (wireSpace, _) = expectHvOk "create wire-test space" (createMockVmSpace 2 65536 wireBudget)
let wireDma = expectHvOk "wire DmaView" (attenuateDmaView wireSpace (guestPA 0L) (65536L * 1L<bytes>) dmaReadWrite None)
let wireIrq = expectHvOk "wire Irq" (attenuateIrq wireSpace 70)
let wireSlot = expectHvOk "wire PciSlotCap" (createPciSlotCap 0 { Bus = 0; Device = 1; Function = 0 } inertPciTrapPort wireDma None wireIrq)
let wireEntropy = expectHvOk "wire EntropyCap" (createStreamEntropyCap 0x12345UL 128 512L)
let wireTransport = expectHvOk "wire virtio-rng" (attachToSlot wireEntropy wireSlot [| wireIrq |] 0xD0000000L)

// Reuse Device.protocol.fs (Device.Message) for BAR0 scalar register access
let devReadFrame = Device.MessageCodec.encode (Device.Read32 0x04) // device_feature word 0
match Device.MessageCodec.tryDecode devReadFrame with
| Some msg ->
    let reply = dispatchDeviceMessage wireTransport msg
    let replyFrame = Device.MessageCodec.encode reply
    match Device.MessageCodec.tryDecode replyFrame with
    | Some (Device.Result (0, _)) -> check "Device.protocol.fs Read32 round-trip PASS" true
    | _ -> check "Device.protocol.fs Read32 round-trip failed" false
| None -> check "Device.Message decode failed" false

// VirtioPci.protocol.fs wire request/response round-trip
let vReqFrame = VirtioPci.RequestCodec.encode (VirtioPci.QueueEnable { QueueIndex = 0; QueueSize = 16; DescGpa = 0x1000L; DriverGpa = 0x2000L; DeviceGpa = 0x3000L })
match VirtioPci.RequestCodec.tryDecode vReqFrame with
| Some req ->
    let resp = dispatchVirtioPciWire wireTransport req
    let respFrame = VirtioPci.ResponseCodec.encode resp
    match VirtioPci.ResponseCodec.tryDecode respFrame with
    | Some VirtioPci.Ack -> check "VirtioPci.protocol.fs QueueEnable round-trip PASS" wireTransport.Queues.[0].Enabled
    | _ -> check "VirtioPci.protocol.fs QueueEnable response failed" false
| None -> check "VirtioPci.Request decode failed" false

let freezeFrame = VirtioPci.RequestCodec.encode (VirtioPci.Freeze 0x300)
match VirtioPci.RequestCodec.tryDecode freezeFrame with
| Some req ->
    let respFrame = VirtioPci.ResponseCodec.encode (dispatchVirtioPciWire wireTransport req)
    match VirtioPci.ResponseCodec.tryDecode respFrame with
    | Some (VirtioPci.Frozen 0x300) -> check "VirtioPci.protocol.fs Freeze/Frozen round-trip PASS" true
    | _ -> check "VirtioPci.Frozen decode failed" false
| None -> check "VirtioPci.Freeze decode failed" false

revokeVmSpace wireSpace

printfn "============================================================"
printfn "VirtIO 1.2 PCI & Non-Special Capability Litmus Tests: %d passed, %d failed" passed failed
printfn "============================================================"
if failed > 0 then exit 1
