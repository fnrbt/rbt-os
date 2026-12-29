// Host unit tests for Track 2: real-hardware GPU capability seam & zero-copy
// presentation planning (services/graphics/gpu_render_seam.fs).
// Run: dotnet fsi --exec scripts/test_gpu_hw_cap.fsx
#load "../services/graphics/gpu_render_seam.fs"

open GpuRenderSeam

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let checkEq (name: string) (expected: 'T) (actual: 'T) =
    if expected = actual then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected %A, got %A)" name expected actual

let mkPm4 (op: int) (bodyCount: int) =
    (3 <<< 30) ||| (((bodyCount - 1) &&& 0x3FFF) <<< 16) ||| ((op &&& 0xFF) <<< 8)

// ============================================================================
// 1. Per-client PPGTT/VMID BO allocation & strict ownership isolation
// ============================================================================
do
    let caps = hwDefaultCapsForBackend GPU_HW_INTEL_GEN12
    let t = hwCapTableCreate 2 GPU_HW_INTEL_GEN12 caps
    let execFlags = HW_BO_FLAG_CPU_ACCESS ||| HW_BO_FLAG_EXEC
    let scanFlags = HW_BO_FLAG_CPU_ACCESS ||| HW_BO_FLAG_SCANOUT

    let struct (rc0a, b0a) = hwAllocBo t 0 { SizeBytes = 4096L; Alignment = 4096L; Flags = execFlags }
    let struct (rc0b, b0b) = hwAllocBo t 0 { SizeBytes = 8192L; Alignment = 65536L; Flags = scanFlags }
    let struct (rc1a, b1a) = hwAllocBo t 1 { SizeBytes = 4096L; Alignment = 4096L; Flags = execFlags }

    checkEq "alloc c0a ok" HW_OK rc0a
    checkEq "alloc c0b ok" HW_OK rc0b
    checkEq "alloc c1a ok" HW_OK rc1a
    check "distinct VmIds" (b0a.VmId <> b1a.VmId)
    check "distinct backing ids" (b0a.BackingBoId <> b1a.BackingBoId && b0a.BackingBoId <> b0b.BackingBoId)
    check "VA starts at 4 GiB" (b0a.GpuVaBase = HW_MIN_VA_BASE)
    check "64 KiB alignment + guard gap honored" (b0b.GpuVaBase >= b0a.GpuVaBase + b0a.SizeBytes + HW_VA_GUARD_BYTES && (b0b.GpuVaBase &&& 0xFFFFL) = 0L)
    checkEq "liveBos = 3" 3 t.LiveBos

    // Cross-client isolation: force a unique generation on client 0 slot 0.
    checkEq "free c0a" HW_OK (hwFreeBo t 0 b0a.Handle)
    let struct (rc0c, b0c) = hwAllocBo t 0 { SizeBytes = 4096L; Alignment = 4096L; Flags = execFlags }
    checkEq "realloc c0c ok" HW_OK rc0c
    check "monotonic handle after free+realloc" (b0c.Handle <> b0a.Handle)

    let struct (lkCross, _) = hwLookupBo t 1 b0c.Handle
    checkEq "cross-client lookup denied" HW_ERR_OWNERSHIP lkCross
    checkEq "cross-client free denied" HW_ERR_OWNERSHIP (hwFreeBo t 1 b0c.Handle)
    checkEq "cross-client fence release denied" HW_ERR_OWNERSHIP (hwReleaseFence t 1 b0c.Handle 1L)
    let struct (lkStale, _) = hwLookupBo t 0 b0a.Handle
    checkEq "stale BO handle denied" HW_ERR_OWNERSHIP lkStale
    checkEq "double free stale denied" HW_ERR_OWNERSHIP (hwFreeBo t 0 b0a.Handle)

    // Invalid allocation parameters rejected with zero side effects.
    let liveBefore = t.LiveBos
    let bytesBefore = t.TotalBytes
    let struct (rcZero, _) = hwAllocBo t 0 { SizeBytes = 0L; Alignment = 4096L; Flags = execFlags }
    let struct (rcNeg, _) = hwAllocBo t 0 { SizeBytes = -4096L; Alignment = 4096L; Flags = execFlags }
    let struct (rcHuge, _) = hwAllocBo t 0 { SizeBytes = HW_MAX_BO_BYTES + 1L; Alignment = 4096L; Flags = execFlags }
    let struct (rcBadAlign, _) = hwAllocBo t 0 { SizeBytes = 4096L; Alignment = 6144L; Flags = execFlags }
    let struct (rcSmallAlign, _) = hwAllocBo t 0 { SizeBytes = 4096L; Alignment = 2048L; Flags = execFlags }
    let struct (rcBadFlag, _) = hwAllocBo t 0 { SizeBytes = 4096L; Alignment = 4096L; Flags = 0x100 }
    let struct (rcBadCli, _) = hwAllocBo t 9 { SizeBytes = 4096L; Alignment = 4096L; Flags = execFlags }
    checkEq "zero size rejected" HW_ERR_BAD_BOUNDS rcZero
    checkEq "neg size rejected" HW_ERR_BAD_BOUNDS rcNeg
    checkEq "oversized BO rejected" HW_ERR_BAD_BOUNDS rcHuge
    checkEq "non-pow2 alignment rejected" HW_ERR_BAD_ALIGNMENT rcBadAlign
    checkEq "sub-page alignment rejected" HW_ERR_BAD_ALIGNMENT rcSmallAlign
    checkEq "unknown BO flag rejected" HW_ERR_BAD_ARG rcBadFlag
    checkEq "bad client id rejected" HW_ERR_BAD_CLIENT rcBadCli
    checkEq "no side effects liveBos" liveBefore t.LiveBos
    checkEq "no side effects totalBytes" bytesBefore t.TotalBytes

    // Per-client quota enforcement (256 MiB max; allocate 64 MiB chunks -> 5th fails).
    let tq = hwCapTableCreate 2 GPU_HW_INTEL_GEN12 caps
    for _ = 1 to 4 do
        let struct (rc, _) = hwAllocBo tq 0 { SizeBytes = HW_MAX_BO_BYTES; Alignment = 4096L; Flags = execFlags }
        checkEq "quota chunk ok" HW_OK rc
    let struct (rcQuota, _) = hwAllocBo tq 0 { SizeBytes = 4096L; Alignment = 4096L; Flags = execFlags }
    checkEq "per-client quota enforced" HW_ERR_QUOTA rcQuota
    // Sibling client 1 still has full quota.
    let struct (rcSib, _) = hwAllocBo tq 1 { SizeBytes = HW_MAX_BO_BYTES; Alignment = 4096L; Flags = execFlags }
    checkEq "sibling quota independent" HW_OK rcSib

    // Table full bound (32 slots per client).
    let tf = hwCapTableCreate 1 GPU_HW_INTEL_GEN12 caps
    for _ = 1 to HW_BO_SLOTS_PER_CLIENT do
        let struct (rc, _) = hwAllocBo tf 0 { SizeBytes = 4096L; Alignment = 4096L; Flags = 0 }
        checkEq "fill BO slot ok" HW_OK rc
    let struct (rcFull, _) = hwAllocBo tf 0 { SizeBytes = 4096L; Alignment = 4096L; Flags = 0 }
    checkEq "BO table full enforced" HW_ERR_TABLE_FULL rcFull

    // Retire client 0 without disturbing client 1.
    checkEq "retire c0 frees 2 BOs" 2 (hwRetireClient t 0)
    checkEq "retire c0 idempotent" 0 (hwRetireClient t 0)
    checkEq "c1 BO still live after c0 retire" HW_OK (let struct (r, _) = hwLookupBo t 1 b1a.Handle in r)
    checkEq "retired c0 alloc denied" HW_ERR_RETIRED (let struct (r, _) = hwAllocBo t 0 { SizeBytes = 4096L; Alignment = 4096L; Flags = 0 } in r)

// ============================================================================
// 2. Intel Gen12 raw batch validation & submission (rbt-gpu IntelGen12Device)
// ============================================================================
do
    let t = hwCapTableCreate 2 GPU_HW_INTEL_GEN12 (hwDefaultCapsForBackend GPU_HW_INTEL_GEN12)
    let struct (_, batchBo) = hwAllocBo t 0 { SizeBytes = 4096L; Alignment = 4096L; Flags = HW_BO_FLAG_EXEC ||| HW_BO_FLAG_CPU_ACCESS }
    let struct (_, dataBo) = hwAllocBo t 0 { SizeBytes = 4096L; Alignment = 4096L; Flags = HW_BO_FLAG_CPU_ACCESS }
    let struct (_, c1Tmp) = hwAllocBo t 1 { SizeBytes = 4096L; Alignment = 4096L; Flags = HW_BO_FLAG_EXEC }
    checkEq "free c1Tmp to bump gen" HW_OK (hwFreeBo t 1 c1Tmp.Handle)
    let struct (_, c1Bo) = hwAllocBo t 1 { SizeBytes = 4096L; Alignment = 4096L; Flags = HW_BO_FLAG_EXEC }
    check "c1Bo has distinct handle and backingId from c0 BOs" (c1Bo.Handle <> batchBo.Handle && c1Bo.Handle <> dataBo.Handle && c1Bo.BackingBoId <> batchBo.BackingBoId)
    // Also verify identical numeric handle (0) resolves independently per client VM/VMID.
    let struct (rcLk0, lk0) = hwLookupBo t 0 batchBo.Handle
    let struct (rcLk1, lk1) = hwLookupBo t 1 c1Tmp.Handle
    check "same-slot handles isolated across VmIds" (rcLk0 = HW_OK && rcLk1 = HW_ERR_OWNERSHIP && lk0.VmId <> c1Bo.VmId)

    // Valid compute dispatch batch matching drivers/graphics/intel/gt_compute.fs layout.
    let validCompute =
        [| 0x69040302                                 // PIPELINE_SELECT GPGPU
           0x7A000004; 0x00100C04; 0; 0; 0; 0         // PIPE_CONTROL
           0x70040000; 0                              // MEDIA_STATE_FLUSH
           0x0A <<< 23                                // MI_BATCH_BUFFER_END
           0 |]                                       // MI_NOOP pad
    let req : HwBatchSubmitReq =
        { BatchBo = batchBo.Handle
          BatchOffset = 0L
          BatchBytes = validCompute.Length * 4
          StreamKind = HW_STREAM_INTEL_BATCH
          BoundBos = [| dataBo.Handle |]
          BoundCount = 1 }
    let res = hwSubmitBatch t 0 req validCompute
    checkEq "intel compute batch ok" HW_OK res.Status
    check "intel batch fence > 0" (res.FenceCookie > 0L)
    checkEq "intel batch vmId" batchBo.VmId res.VmId
    checkEq "intel batch gpuVa" batchBo.GpuVaBase res.BatchGpuVa

    // Fence busy blocks free and double-submit until released.
    checkEq "free busy batch BO denied" HW_ERR_FENCE_BUSY (hwFreeBo t 0 batchBo.Handle)
    checkEq "resubmit busy batch BO denied" HW_ERR_FENCE_BUSY (hwSubmitBatch t 0 req validCompute).Status
    checkEq "bad fence rejected" HW_ERR_BAD_FENCE (hwReleaseFence t 0 batchBo.Handle (res.FenceCookie + 1L))
    checkEq "zero fence rejected" HW_ERR_BAD_FENCE (hwReleaseFence t 0 batchBo.Handle 0L)
    checkEq "matching fence released" HW_OK (hwReleaseFence t 0 batchBo.Handle res.FenceCookie)

    // Valid 2D blitter batch.
    let validBlit =
        [| 0x05 <<< 23                                // MI_ARB_CHECK
           (2 <<< 29) ||| (0x44 <<< 22) ||| 9         // XY_FAST_COLOR_BLT (11 dwords)
           0; 0; 0; 0; 0; 0; 0; 0; 0; 0
           0x0A <<< 23 |]                             // MI_BATCH_BUFFER_END
    checkEq "intel blit batch ok" HW_OK (hwValidateIntelBatch validBlit (validBlit.Length * 4))

    // Rejections (fail-closed, zero side effects).
    let subs0 = t.Submissions
    checkEq "non-EXEC BO rejected" HW_ERR_OWNERSHIP (hwSubmitBatch t 0 { req with BatchBo = dataBo.Handle } validCompute).Status
    checkEq "cross-client batch BO rejected" HW_ERR_OWNERSHIP (hwSubmitBatch t 0 { req with BatchBo = c1Bo.Handle } validCompute).Status
    checkEq "cross-client bound BO rejected" HW_ERR_OWNERSHIP (hwSubmitBatch t 0 { req with BoundBos = [| c1Bo.Handle |]; BoundCount = 1 } validCompute).Status
    checkEq "OOB batch offset rejected" HW_ERR_BAD_BOUNDS (hwSubmitBatch t 0 { req with BatchOffset = 4096L } validCompute).Status
    checkEq "unaligned batch offset rejected" HW_ERR_BAD_ALIGNMENT (hwSubmitBatch t 0 { req with BatchOffset = 2L } validCompute).Status
    checkEq "privileged MI_LRI rejected" HW_ERR_BAD_OPCODE (hwSubmitBatch t 0 { req with BatchBytes = 16 } [| (0x22 <<< 23) ||| 1; 0x2000; 1; 0x0A <<< 23 |]).Status
    checkEq "unvalidated MI_BB_START rejected" HW_ERR_BAD_OPCODE (hwSubmitBatch t 0 { req with BatchBytes = 16 } [| (0x31 <<< 23) ||| 1; 0; 0; 0x0A <<< 23 |]).Status
    checkEq "missing MI_BB_END rejected" HW_ERR_BAD_STREAM (hwValidateIntelBatch [| 0; 0 |] 8)
    checkEq "nonzero trailing after MI_BB_END rejected" HW_ERR_BAD_STREAM (hwValidateIntelBatch [| 0x0A <<< 23; 0x05 <<< 23 |] 8)
    checkEq "truncated PIPE_CONTROL rejected" HW_ERR_BAD_STREAM (hwValidateIntelBatch [| 0x7A000004; 0 |] 8)
    checkEq "AMD PM4 on Intel table rejected" HW_ERR_UNSUPPORTED (hwSubmitBatch t 0 { req with StreamKind = HW_STREAM_AMD_PM4 } [| mkPm4 0x10 1; 0 |]).Status
    checkEq "no submissions recorded on failure" subs0 t.Submissions

// ============================================================================
// 3. AMD GCN3 PM4 raw packet validation & submission (rbt-gpu AmdGcn3Device)
// ============================================================================
do
    let t = hwCapTableCreate 2 GPU_HW_AMD_GCN3 (hwDefaultCapsForBackend GPU_HW_AMD_GCN3)
    let struct (_, pm4Bo) = hwAllocBo t 0 { SizeBytes = 4096L; Alignment = 4096L; Flags = HW_BO_FLAG_EXEC }
    let validPm4 =
        [| mkPm4 0x28 2; 0x80000000; 0x80000000              // CONTEXT_CONTROL
           mkPm4 0x76 3; 0x0204; 0x10000; 0                  // SET_SH_REG COMPUTE_PGM_LO/HI (in [0x0200,0x0300))
           mkPm4 0x15 4; 64; 1; 1; 1                         // DISPATCH_DIRECT
           mkPm4 0x47 5; 0; 0; 0; 0; 1                       // EVENT_WRITE_EOP
           mkPm4 0x10 1; 0 |]                                // NOP
    let req : HwBatchSubmitReq =
        { BatchBo = pm4Bo.Handle
          BatchOffset = 0L
          BatchBytes = validPm4.Length * 4
          StreamKind = HW_STREAM_AMD_PM4
          BoundBos = [||]
          BoundCount = 0 }
    let res = hwSubmitBatch t 0 req validPm4
    checkEq "amd pm4 compute submit ok" HW_OK res.Status
    checkEq "release amd pm4 fence" HW_OK (hwReleaseFence t 0 pm4Bo.Handle res.FenceCookie)

    // Fail-closed PM4 checks.
    checkEq "PM4 type-0 rejected" HW_ERR_BAD_OPCODE (hwValidateAmdPm4 [| 0x00000200; 1 |] 8)
    checkEq "PM4 WRITE_DATA(0x37) rejected" HW_ERR_BAD_OPCODE (hwValidateAmdPm4 [| mkPm4 0x37 3; 0; 0; 0 |] 16)
    checkEq "PM4 SET_SH_REG below compute window rejected" HW_ERR_BAD_BOUNDS (hwValidateAmdPm4 [| mkPm4 0x76 2; 0x0100; 0 |] 12)
    checkEq "PM4 SET_SH_REG past compute window rejected" HW_ERR_BAD_BOUNDS (hwValidateAmdPm4 [| mkPm4 0x76 3; 0x02FF; 0; 0 |] 16)
    checkEq "PM4 truncated DISPATCH_DIRECT rejected" HW_ERR_BAD_STREAM (hwValidateAmdPm4 [| mkPm4 0x15 2; 1; 1 |] 12)
    checkEq "PM4 truncated packet body rejected" HW_ERR_BAD_STREAM (hwValidateAmdPm4 [| mkPm4 0x10 4; 0 |] 8)
    checkEq "Intel batch on AMD table rejected" HW_ERR_UNSUPPORTED (hwSubmitBatch t 0 { req with StreamKind = HW_STREAM_INTEL_BATCH } [| 0x0A <<< 23 |]).Status

// ============================================================================
// 4. Zero-copy GPU texture/BO -> compositor presentation path
// ============================================================================
do
    let tZc = hwCapTableCreate 2 GPU_HW_VIRTIO (hwDefaultCapsForBackend GPU_HW_VIRTIO)
    let fbBytes = int64 (320 * 240 * 4)
    let struct (_, scanBo) = hwAllocBo tZc 0 { SizeBytes = fbBytes; Alignment = 4096L; Flags = HW_BO_FLAG_SCANOUT }
    let struct (_, plainBo) = hwAllocBo tZc 0 { SizeBytes = fbBytes; Alignment = 4096L; Flags = HW_BO_FLAG_CPU_ACCESS }
    let struct (_, tinyBo) = hwAllocBo tZc 0 { SizeBytes = 4096L; Alignment = 4096L; Flags = HW_BO_FLAG_SCANOUT }

    // Direct zero-copy scanout plan: zero CPU readback!
    let pOk =
        hwPlanZeroCopyPresent tZc 0
            { BoHandle = scanBo.Handle
              ResourceId = 7
              Width = 320
              Height = 240
              Stride = 320 * 4
              Format = RENDER_FMT_BGRA8_UNORM
              BackendKind = HW_ZC_VIRTIO_VIRGL
              HasShmFallback = true }
    checkEq "zero-copy plan ok" HW_OK pOk.Status
    check "zero-copy enabled" pOk.UseZeroCopy
    check "zero CPU readback" (not pOk.UsedReadback)
    check "no fallback when zero-copy ready" (not pOk.FallbackBgra32)
    checkEq "zero-copy resourceId preserved" 7 pOk.ResourceId
    checkEq "zero-copy gpuVa preserved" scanBo.GpuVaBase pOk.GpuVaBase

    // Fallback to BGRA32 present when backend has no zero-copy scanout.
    let pFb =
        hwPlanZeroCopyPresent tZc 0
            { BoHandle = scanBo.Handle
              ResourceId = 7
              Width = 320
              Height = 240
              Stride = 320 * 4
              Format = RENDER_FMT_BGRA8_UNORM
              BackendKind = HW_ZC_NONE
              HasShmFallback = true }
    checkEq "fallback plan ok" HW_OK pFb.Status
    check "fallback disables zero-copy" (not pFb.UseZeroCopy)
    check "fallback uses zero readback" (not pFb.UsedReadback)
    check "fallback sets BGRA32 flag" pFb.FallbackBgra32

    // Without SHM fallback, HW_ZC_NONE denies cleanly.
    let pNoFb =
        hwPlanZeroCopyPresent tZc 0
            { BoHandle = scanBo.Handle
              ResourceId = 7
              Width = 320
              Height = 240
              Stride = 320 * 4
              Format = RENDER_FMT_BGRA8_UNORM
              BackendKind = HW_ZC_NONE
              HasShmFallback = false }
    checkEq "no fallback denied" HW_ERR_UNSUPPORTED pNoFb.Status

    // Reject invalid / cross-client / non-scanout / undersized BOs.
    let baseReq =
        { BoHandle = scanBo.Handle; ResourceId = 7; Width = 320; Height = 240
          Stride = 320 * 4; Format = RENDER_FMT_BGRA8_UNORM; BackendKind = HW_ZC_VIRTIO_VIRGL; HasShmFallback = true }
    checkEq "non-scanout BO denied" HW_ERR_OWNERSHIP (hwPlanZeroCopyPresent tZc 0 { baseReq with BoHandle = plainBo.Handle }).Status
    checkEq "undersized BO denied" HW_ERR_BAD_BOUNDS (hwPlanZeroCopyPresent tZc 0 { baseReq with BoHandle = tinyBo.Handle }).Status
    checkEq "cross-client BO present denied" HW_ERR_OWNERSHIP (hwPlanZeroCopyPresent tZc 1 baseReq).Status
    checkEq "DEPTH32F present denied" RENDER_ERR_BAD_FORMAT (hwPlanZeroCopyPresent tZc 0 { baseReq with Format = RENDER_FMT_DEPTH32F }).Status
    checkEq "short stride denied" HW_ERR_BAD_ALIGNMENT (hwPlanZeroCopyPresent tZc 0 { baseReq with Stride = 320 * 4 - 4 }).Status
    checkEq "unaligned stride denied" HW_ERR_BAD_ALIGNMENT (hwPlanZeroCopyPresent tZc 0 { baseReq with Stride = 320 * 4 + 2 }).Status
    checkEq "oversized width denied" HW_ERR_BAD_BOUNDS (hwPlanZeroCopyPresent tZc 0 { baseReq with Width = RENDER_MAX_WIDTH + 1 }).Status

    // No BO handle + SHM fallback routes directly to BGRA32.
    let pShmOnly = hwPlanZeroCopyPresent tZc 0 { baseReq with BoHandle = -1; ResourceId = 0 }
    checkEq "shm-only fallback ok" HW_OK pShmOnly.Status
    check "shm-only uses fallback" (not pShmOnly.UseZeroCopy && pShmOnly.FallbackBgra32 && not pShmOnly.UsedReadback)

printfn "PASS: %d  FAIL: %d" passed failed
if failed > 0 then exit 1
