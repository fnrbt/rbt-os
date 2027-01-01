module HvGpuVenus

// ============================================================================
// VirtIO 1.2 GPU CONTEXT_INIT + RESOURCE_BLOB + Venus (capset=4) +
// Cross-Domain (capset=5) Engine & PCI Transport Integration
// (services/virtualization/hv_gpu_venus.fs).
//
// OASIS VirtIO 1.2 §5.7 GPU Device with full non-special capabilities:
//   - Attenuable `GpuCap`: { Budget: MemBudgetCap; AllowedCapsets; MaxBlobs;
//     MaxContexts; RevNode }. A Venus-only compartment disables VirGL so
//     `VIRTIO_GPU_F_VIRGL` is NOT advertised and VirGL capset/ctx creation
//     is rejected fail-closed.
//   - Features: `VIRTIO_GPU_F_VIRGL` (gated!) | `VIRTIO_GPU_F_EDID` |
//     `VIRTIO_GPU_F_RESOURCE_UUID` | `VIRTIO_GPU_F_RESOURCE_BLOB` |
//     `VIRTIO_GPU_F_CONTEXT_INIT`.
//   - Commands:
//       * `CMD_RESOURCE_CREATE_BLOB` (0x010C): allocates host GPU
//         `MemRegionCap` with `MapGuest | GpuImport` from `GpuCap.Budget`.
//       * `CMD_RESOURCE_MAP_BLOB` (0x0208): maps host GPU `MemRegionCap`
//         straight into `PciSlotCap.ShmWindow` (PCI SHM `cap64` BAR4/5)!
//       * `CMD_RESOURCE_UNMAP_BLOB` (0x0209): atomic EPT/SHM unmap!
//       * `CMD_RESOURCE_ASSIGN_UUID` (0x010B): 16-byte resource UUID.
//       * `CMD_RESOURCE_UNREF` (0x0102): atomic unmap + MemRegionCap release.
//       * `CMD_GET_CAPSET_INFO` / `CMD_GET_CAPSET`: strictly filtered by
//         `GpuCap.AllowedCapsets` (`2=VirGL2`, `4=Venus`, `5=CrossDomain`).
//       * `CMD_CTX_CREATE` (with `context_init` capset_id), `CMD_CTX_DESTROY`,
//         `CMD_CTX_ATTACH_RESOURCE`, `CMD_CTX_DETACH_RESOURCE`.
//       * `CMD_SUBMIT_3D`: routes cleanly by `ctx.CapsetId` to:
//           - `2 = VirGL`       -> `HvGpuVirgl` (if allowed)
//           - `4 = Venus`       -> Venus ring/packet validator + executor
//           - `5 = CrossDomain` -> `HvGpuCross` -> `WaylandAdapter` ->
//                                  `SurfaceCap` (ZERO pixel copies!)
//
// Zero ambient authority, zero global mutable state, zero [<NoAlloc>].
// Compiles cleanly under both rbtc --kernel and dotnet fsi --define:HOST_TEST.
// ============================================================================

open MemRegionCap
open HvCaps
open HvVirtioPci
open CompositorCap
open HvGpuCross

// ============================================================================
// OASIS VirtIO 1.2 GPU Constants
// ============================================================================

[<Literal>]
let VIRTIO_ID_GPU = 16

[<Literal>]
let VIRTIO_GPU_PCI_CLASS = 0x038000

[<Literal>]
let VIRTIO_GPU_SHM_ID_HOST_VISIBLE = 1uy

/// Default 64-bit PCI SHM BAR4/5 aperture for virtio-gpu RESOURCE_BLOBs (32 MiB,
/// non-overlapping with BAR0s 0xD0000000, EDU 0xD1000000, PMEM 0xD8000000).
let HV_GPU_SHM_GPA = 0xD4000000L
let HV_GPU_SHM_BYTES = 33554432L

// Feature bits (OASIS VirtIO 1.2 §5.7.3)
let VIRTIO_GPU_F_VIRGL         = 1UL <<< 0
let VIRTIO_GPU_F_EDID          = 1UL <<< 1
let VIRTIO_GPU_F_RESOURCE_UUID = 1UL <<< 2
let VIRTIO_GPU_F_RESOURCE_BLOB = 1UL <<< 3
let VIRTIO_GPU_F_CONTEXT_INIT  = 1UL <<< 4

// Control command types
[<Literal>]
let VIRTIO_GPU_CMD_GET_DISPLAY_INFO        = 0x0100
[<Literal>]
let VIRTIO_GPU_CMD_RESOURCE_CREATE_2D      = 0x0101
[<Literal>]
let VIRTIO_GPU_CMD_RESOURCE_UNREF          = 0x0102
[<Literal>]
let VIRTIO_GPU_CMD_SET_SCANOUT             = 0x0103
[<Literal>]
let VIRTIO_GPU_CMD_RESOURCE_FLUSH          = 0x0104
[<Literal>]
let VIRTIO_GPU_CMD_TRANSFER_TO_HOST_2D     = 0x0105
[<Literal>]
let VIRTIO_GPU_CMD_RESOURCE_ATTACH_BACKING = 0x0106
[<Literal>]
let VIRTIO_GPU_CMD_RESOURCE_DETACH_BACKING = 0x0107
[<Literal>]
let VIRTIO_GPU_CMD_GET_CAPSET_INFO         = 0x0108
[<Literal>]
let VIRTIO_GPU_CMD_GET_CAPSET              = 0x0109
[<Literal>]
let VIRTIO_GPU_CMD_GET_EDID                = 0x010A
[<Literal>]
let VIRTIO_GPU_CMD_RESOURCE_ASSIGN_UUID    = 0x010B
[<Literal>]
let VIRTIO_GPU_CMD_RESOURCE_CREATE_BLOB    = 0x010C
[<Literal>]
let VIRTIO_GPU_CMD_SET_SCANOUT_BLOB        = 0x010D

[<Literal>]
let VIRTIO_GPU_CMD_CTX_CREATE              = 0x0200
[<Literal>]
let VIRTIO_GPU_CMD_CTX_DESTROY             = 0x0201
[<Literal>]
let VIRTIO_GPU_CMD_CTX_ATTACH_RESOURCE     = 0x0202
[<Literal>]
let VIRTIO_GPU_CMD_CTX_DETACH_RESOURCE     = 0x0203
[<Literal>]
let VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D     = 0x0205
[<Literal>]
let VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D   = 0x0206
[<Literal>]
let VIRTIO_GPU_CMD_SUBMIT_3D               = 0x0207
[<Literal>]
let VIRTIO_GPU_CMD_RESOURCE_MAP_BLOB       = 0x0208
[<Literal>]
let VIRTIO_GPU_CMD_RESOURCE_UNMAP_BLOB     = 0x0209

// Response types (exact OASIS VirtIO 1.2 / Linux uapi/linux/virtio_gpu.h values)
[<Literal>]
let VIRTIO_GPU_RESP_OK_NODATA              = 0x1100
[<Literal>]
let VIRTIO_GPU_RESP_OK_DISPLAY_INFO        = 0x1101
[<Literal>]
let VIRTIO_GPU_RESP_OK_CAPSET_INFO         = 0x1102
[<Literal>]
let VIRTIO_GPU_RESP_OK_CAPSET              = 0x1103
[<Literal>]
let VIRTIO_GPU_RESP_OK_EDID                = 0x1104
[<Literal>]
let VIRTIO_GPU_RESP_OK_RESOURCE_UUID       = 0x1105
[<Literal>]
let VIRTIO_GPU_RESP_OK_MAP_INFO            = 0x1106

[<Literal>]
let VIRTIO_GPU_RESP_ERR_UNSPEC             = 0x1200
[<Literal>]
let VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY      = 0x1201
[<Literal>]
let VIRTIO_GPU_RESP_ERR_INVALID_SCANOUT_ID = 0x1202
[<Literal>]
let VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID = 0x1203
[<Literal>]
let VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID = 0x1204
[<Literal>]
let VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER  = 0x1205

// Capset IDs
[<Literal>]
let VIRTIO_GPU_CAPSET_VIRGL                = 1u
[<Literal>]
let VIRTIO_GPU_CAPSET_VIRGL2               = 2u
[<Literal>]
let VIRTIO_GPU_CAPSET_VENUS                = 4u
// VIRTIO_GPU_CAPSET_CROSS_DOMAIN = 5u (from HvGpuCross)

// Blob memory types & flags (OASIS VirtIO 1.2 §5.7.6.7)
[<Literal>]
let VIRTIO_GPU_BLOB_MEM_GUEST              = 1u
[<Literal>]
let VIRTIO_GPU_BLOB_MEM_HOST3D             = 2u
[<Literal>]
let VIRTIO_GPU_BLOB_MEM_HOST3D_GUEST       = 3u

[<Literal>]
let VIRTIO_GPU_BLOB_FLAG_USE_MAPPABLE      = 1u
[<Literal>]
let VIRTIO_GPU_BLOB_FLAG_USE_SHAREABLE     = 2u
[<Literal>]
let VIRTIO_GPU_BLOB_FLAG_USE_CROSS_DEVICE  = 4u

[<Literal>]
let VIRTIO_GPU_MAP_CACHE_CACHED            = 1u

[<Literal>]
let VIRTIO_GPU_FLAG_FENCE                  = 1u
[<Literal>]
let VIRTIO_GPU_FLAG_INFO_RING_IDX          = 2u

[<Literal>]
let VENUS_CAPSET_SIZE                      = 64
[<Literal>]
let VENUS_WIRE_PROTOCOL_VERSION            = 100000u
[<Literal>]
let VENUS_SPIRV_MAGIC                      = 0x07230203u
[<Literal>]
let VENUS_VK_CMD_CREATE_SHADER_MODULE      = 51u

// ============================================================================
// Little-Endian Wire Helpers
// ============================================================================

let private rdU32 (b: byte[]) (off: int) : uint32 =
    uint32 (int b.[off] &&& 0xFF)
    ||| (uint32 (int b.[off + 1] &&& 0xFF) <<< 8)
    ||| (uint32 (int b.[off + 2] &&& 0xFF) <<< 16)
    ||| (uint32 (int b.[off + 3] &&& 0xFF) <<< 24)

let private rdU64 (b: byte[]) (off: int) : uint64 =
    uint64 (rdU32 b off) ||| (uint64 (rdU32 b (off + 4)) <<< 32)

let private wrU32 (b: byte[]) (off: int) (v: uint32) : unit =
    b.[off] <- byte (v &&& 0xFFu)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private wrU64 (b: byte[]) (off: int) (v: uint64) : unit =
    wrU32 b off (uint32 (v &&& 0xFFFFFFFFUL))
    wrU32 b (off + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFUL))

let private writeCtrlHdr (resp: byte[]) (respType: int) (req: byte[]) : unit =
    wrU32 resp 0 (uint32 respType)
    let reqFlags = if req.Length >= 24 then rdU32 req 4 else 0u
    let fenceFlag = reqFlags &&& (VIRTIO_GPU_FLAG_FENCE ||| VIRTIO_GPU_FLAG_INFO_RING_IDX)
    wrU32 resp 4 fenceFlag
    if (fenceFlag &&& VIRTIO_GPU_FLAG_FENCE) <> 0u && req.Length >= 24 then
        wrU64 resp 8 (rdU64 req 8)
        wrU32 resp 16 (rdU32 req 16)
        resp.[20] <- req.[20] // ring_idx
    else
        wrU64 resp 8 0UL
        wrU32 resp 16 0u
        resp.[20] <- 0uy

let private makeErrorResp (respType: int) (req: byte[]) : byte[] =
    let resp = Array.zeroCreate<byte> 24
    writeCtrlHdr resp respType req
    resp

// ============================================================================
// Attenuable GpuCap (strictly monotonic capset & memory budget gating)
// ============================================================================

type GpuCapsetMask = {
    AllowVirgl: bool
    AllowVenus: bool
    AllowCrossDomain: bool
}

let capsetsAll : GpuCapsetMask =
    { AllowVirgl = true; AllowVenus = true; AllowCrossDomain = true }

let capsetsVenusAndCrossOnly : GpuCapsetMask =
    { AllowVirgl = false; AllowVenus = true; AllowCrossDomain = true }

let capsetsVenusOnly : GpuCapsetMask =
    { AllowVirgl = false; AllowVenus = true; AllowCrossDomain = false }

let capsetMaskSubset (sub: GpuCapsetMask) (parent: GpuCapsetMask) : bool =
    (not sub.AllowVirgl || parent.AllowVirgl)
    && (not sub.AllowVenus || parent.AllowVenus)
    && (not sub.AllowCrossDomain || parent.AllowCrossDomain)

type GpuCap = {
    Budget: MemBudgetCap
    AllowedCapsets: GpuCapsetMask
    MaxBlobs: int
    MaxContexts: int
    RevNode: RevocationNode
}

let isGpuCapLive (cap: GpuCap) : bool =
    isNodeLive cap.RevNode && isBudgetLive cap.Budget

let createGpuCap
    (budget: MemBudgetCap)
    (allowedCapsets: GpuCapsetMask)
    (maxBlobs: int)
    (maxContexts: int)
    : HvCapResult<GpuCap> =
    if not (isBudgetLive budget) then HvCapResult.Err HvCapError.Revoked
    elif maxBlobs <= 0 || maxContexts <= 0 then HvCapResult.Err HvCapError.InvalidArg
    else
        match deriveRevocationChild budget.RevNode with
        | MemResult.Err e -> HvCapResult.Err (mapMemError e)
        | MemResult.Ok rev ->
            HvCapResult.Ok {
                Budget = budget
                AllowedCapsets = allowedCapsets
                MaxBlobs = maxBlobs
                MaxContexts = maxContexts
                RevNode = rev
            }

/// Strictly monotonic narrowing of GpuCap (e.g., disable VirGL for a Venus-only
/// compartment, tighten memory budget, reduce max blobs/contexts).
let attenuateGpuCap
    (parent: GpuCap)
    (subBudgetBytes: int64)
    (subCapsets: GpuCapsetMask)
    (subMaxBlobs: int)
    (subMaxContexts: int)
    : HvCapResult<GpuCap> =
    if not (isGpuCapLive parent) then HvCapResult.Err HvCapError.Revoked
    elif not (capsetMaskSubset subCapsets parent.AllowedCapsets) then HvCapResult.Err HvCapError.NonMonotonicAttenuation
    elif subMaxBlobs <= 0 || subMaxBlobs > parent.MaxBlobs || subMaxContexts <= 0 || subMaxContexts > parent.MaxContexts then
        HvCapResult.Err HvCapError.NonMonotonicAttenuation
    else
        match MemRegionCap.attenuate parent.Budget subBudgetBytes with
        | MemResult.Err e -> HvCapResult.Err (mapMemError e)
        | MemResult.Ok childBudget ->
            match deriveRevocationChild parent.RevNode with
            | MemResult.Err e ->
                MemRegionCap.revokeBudget childBudget
                HvCapResult.Err (mapMemError e)
            | MemResult.Ok childRev ->
                HvCapResult.Ok {
                    Budget = childBudget
                    AllowedCapsets = subCapsets
                    MaxBlobs = subMaxBlobs
                    MaxContexts = subMaxContexts
                    RevNode = childRev
                }

let revokeGpuCap (cap: GpuCap) : unit =
    revokeNode cap.RevNode

/// Compute the VirtIO-GPU feature bits allowed by `cap` (strictly gating
/// `VIRTIO_GPU_F_VIRGL` on `cap.AllowedCapsets.AllowVirgl`!).
let gpuCapFeatureBits (cap: GpuCap) : uint64 =
    let mutable f =
        VIRTIO_F_VERSION_1
        ||| VIRTIO_GPU_F_EDID
        ||| VIRTIO_GPU_F_RESOURCE_UUID
        ||| VIRTIO_GPU_F_RESOURCE_BLOB
        ||| VIRTIO_GPU_F_CONTEXT_INIT
    if cap.AllowedCapsets.AllowVirgl then f <- f ||| VIRTIO_GPU_F_VIRGL
    f

let capsetAllowed (cap: GpuCap) (capsetId: uint32) : bool =
    if capsetId = VIRTIO_GPU_CAPSET_VIRGL || capsetId = VIRTIO_GPU_CAPSET_VIRGL2 then
        cap.AllowedCapsets.AllowVirgl
    elif capsetId = VIRTIO_GPU_CAPSET_VENUS then
        cap.AllowedCapsets.AllowVenus
    elif capsetId = VIRTIO_GPU_CAPSET_CROSS_DOMAIN then
        cap.AllowedCapsets.AllowCrossDomain
    else false

let private advertisedCapsetIds (cap: GpuCap) : uint32[] =
    let acc = ResizeArray<uint32>()
    if cap.AllowedCapsets.AllowVirgl then acc.Add VIRTIO_GPU_CAPSET_VIRGL2
    if cap.AllowedCapsets.AllowVenus then acc.Add VIRTIO_GPU_CAPSET_VENUS
    if cap.AllowedCapsets.AllowCrossDomain then acc.Add VIRTIO_GPU_CAPSET_CROSS_DOMAIN
    Array.init acc.Count (fun i -> acc.[i])

let buildVenusCapset () : byte[] =
    let out = Array.zeroCreate<byte> VENUS_CAPSET_SIZE
    wrU32 out 0 VENUS_WIRE_PROTOCOL_VERSION // wire_format_version
    wrU32 out 4 0x00401000u                 // vk_xml_version (Vulkan 1.1)
    wrU32 out 8 1u                          // vk_ext_command_serialization_spec_version
    wrU32 out 12 1u                         // vk_mesa_venus_protocol_spec_version
    wrU32 out 16 1u                         // supports_blob_id_0
    wrU32 out 20 1u                         // allow_fences
    out

// ============================================================================
// Pure-F# Venus Wire Packet Validator (Freestanding Structural Check)
// ============================================================================

/// Validate a Venus command stream payload submitted via `CMD_SUBMIT_3D`:
/// checks 4-byte alignment, header bounds, and valid SPIR-V magic (`0x07230203`)
/// on every embedded `vkCreateShaderModule` packet. Returns decoded packet count.
let validateVenusPayload (bytes: byte[]) : Result<int, string> =
    if (bytes.Length &&& 3) <> 0 then Result.Error "venus_unaligned_stream"
    else
        let mutable off = 0
        let mutable count = 0
        let mutable err : string option = None
        while off < bytes.Length && err.IsNone do
            if off + 12 > bytes.Length then err <- Some "venus_truncated_header"
            else
                let cmdType = rdU32 bytes off
                let totalLen = int (rdU32 bytes (off + 8))
                if totalLen < 12 || (totalLen &&& 3) <> 0 || off + totalLen > bytes.Length then
                    err <- Some "venus_invalid_packet_len"
                else
                    if cmdType = VENUS_VK_CMD_CREATE_SHADER_MODULE then
                        if totalLen < 12 + 24 then err <- Some "venus_shader_truncated"
                        else
                            let wordCount = int (rdU32 bytes (off + 12 + 20))
                            if 12 + 24 + wordCount * 4 <> totalLen || wordCount < 5 then
                                err <- Some "venus_shader_word_count_mismatch"
                            elif rdU32 bytes (off + 12 + 24) <> VENUS_SPIRV_MAGIC then
                                err <- Some "venus_invalid_spirv_magic"
                    count <- count + 1
                    off <- off + totalLen
        match err with
        | Some e -> Result.Error e
        | None -> Result.Ok count

// ============================================================================
// VirtIO-GPU Device State (Blobs + Multi-Capset Contexts + Zero-Copy Cross)
// ============================================================================

type BlobResourceEntry = {
    ResourceId: uint32
    BlobId: uint64
    BlobMem: uint32
    BlobFlags: uint32
    RequestedSize: int64
    Region: MemRegionCap
    mutable MappedOffset: int64 option
    mutable MappedGpa: int64<guestpa> option
    mutable AttachedCtxId: uint32
}

type GpuContextKind =
    | VirglCtx
    | VenusCtx
    | CrossDomainCtx of CrossDomainContext

type GpuContextEntry = {
    ContextId: uint32
    CapsetId: uint32
    Kind: GpuContextKind
    AttachedResources: ResizeArray<uint32>
}

/// Optional host Venus command executor callback:
/// `(ctxId, venusPayloadBytes, resolveBlobByResourceId, resolveBlobByBlobId) -> Result<int, string>`
type VenusSubmitHook =
    uint32 -> byte[] -> (uint32 -> MemRegionCap option) -> (uint64 -> MemRegionCap option) -> Result<int, string>

type VirtioGpuState = {
    Cap: GpuCap
    Compositor: CompositorCap option
    VirglState: HvGpuVirgl.VirglState option
    VenusHook: VenusSubmitHook option
    Blobs: ResizeArray<BlobResourceEntry>
    Contexts: ResizeArray<GpuContextEntry>
    mutable NegotiatedFeatures: uint64
    mutable ActiveShmWindow: ShmWindowCap option
    mutable VenusSubmits: int64
    mutable VenusPacketsValidated: int64
    mutable CrossDomainSubmits: int64
    mutable VirglSubmits: int64
    mutable BlobsCreated: int64
    mutable BlobsMapped: int64
    mutable BlobsUnmapped: int64
    mutable VirglRejections: int64
    mutable Revoked: bool
}

let private findBlobByResId (st: VirtioGpuState) (resId: uint32) : BlobResourceEntry option =
    let mutable found = None
    let mutable i = 0
    while i < st.Blobs.Count && found.IsNone do
        if st.Blobs.[i].ResourceId = resId then found <- Some st.Blobs.[i]
        i <- i + 1
    found

let private findBlobByBlobId (st: VirtioGpuState) (blobId: uint64) : BlobResourceEntry option =
    let mutable found = None
    let mutable i = 0
    while i < st.Blobs.Count && found.IsNone do
        if st.Blobs.[i].BlobId = blobId then found <- Some st.Blobs.[i]
        i <- i + 1
    found

let private findContext (st: VirtioGpuState) (ctxId: uint32) : GpuContextEntry option =
    let mutable found = None
    let mutable i = 0
    while i < st.Contexts.Count && found.IsNone do
        if st.Contexts.[i].ContextId = ctxId then found <- Some st.Contexts.[i]
        i <- i + 1
    found

let resolveBlobRegion (st: VirtioGpuState) (resId: uint32) : MemRegionCap option =
    match findBlobByResId st resId with
    | Some b when MemRegionCap.isLive b.Region -> Some b.Region
    | _ -> None

let resolveBlobRegionByBlobId (st: VirtioGpuState) (blobId: uint64) : MemRegionCap option =
    match findBlobByBlobId st blobId with
    | Some b when MemRegionCap.isLive b.Region -> Some b.Region
    | _ -> None

let private unmapAndReleaseBlob (st: VirtioGpuState) (entry: BlobResourceEntry) : unit =
    match entry.MappedOffset, st.ActiveShmWindow with
    | Some winOff, Some shmWin ->
        HvCaps.shmUnmap shmWin winOff |> ignore
        entry.MappedOffset <- None
        entry.MappedGpa <- None
        st.BlobsUnmapped <- st.BlobsUnmapped + 1L
    | _ ->
        entry.MappedOffset <- None
        entry.MappedGpa <- None
    MemRegionCap.release entry.Region

/// Cleanly tear down all contexts, cross-domain adapters, SHM mappings, and blobs.
let resetGpuState (st: VirtioGpuState) : unit =
    let mutable ci = st.Contexts.Count - 1
    while ci >= 0 do
        match st.Contexts.[ci].Kind with
        | CrossDomainCtx cross -> HvGpuCross.destroyContext cross
        | _ -> ()
        ci <- ci - 1
    st.Contexts.Clear ()
    let mutable bi = st.Blobs.Count - 1
    while bi >= 0 do
        unmapAndReleaseBlob st st.Blobs.[bi]
        bi <- bi - 1
    st.Blobs.Clear ()

/// Create a capability-governed VirtIO-GPU state with optional CompositorCap
/// (for zero-copy cross-domain Wayland), optional VirGL state, and optional
/// Venus host executor hook.
let createGpuState
    (cap: GpuCap)
    (compositor: CompositorCap option)
    (virglState: HvGpuVirgl.VirglState option)
    (venusHook: VenusSubmitHook option)
    : HvCapResult<VirtioGpuState> =
    if not (isGpuCapLive cap) then HvCapResult.Err HvCapError.Revoked
    else
        let st : VirtioGpuState = {
            Cap = cap
            Compositor = compositor
            VirglState = virglState
            VenusHook = venusHook
            Blobs = ResizeArray<BlobResourceEntry>()
            Contexts = ResizeArray<GpuContextEntry>()
            NegotiatedFeatures = 0UL
            ActiveShmWindow = None
            VenusSubmits = 0L
            VenusPacketsValidated = 0L
            CrossDomainSubmits = 0L
            VirglSubmits = 0L
            BlobsCreated = 0L
            BlobsMapped = 0L
            BlobsUnmapped = 0L
            VirglRejections = 0L
            Revoked = false
        }
        match registerRevocationHook cap.RevNode (fun () ->
            st.Revoked <- true
            resetGpuState st) with
        | MemResult.Err e -> HvCapResult.Err (mapMemError e)
        | MemResult.Ok () -> HvCapResult.Ok st

// ============================================================================
// VirtIO-GPU Control Command Processor
// ============================================================================

let private handleGetCapsetInfo (st: VirtioGpuState) (req: byte[]) : byte[] =
    if req.Length < 32 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
    else
        let idx = int (rdU32 req 24)
        let ids = advertisedCapsetIds st.Cap
        if idx < 0 || idx >= ids.Length then
            makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
        else
            let cid = ids.[idx]
            let ver, sz =
                if cid = VIRTIO_GPU_CAPSET_VIRGL2 then 2u, uint32 HvGpuVirgl.VIRTIO_GPU_CAPSET_VIRGL2_SIZE
                elif cid = VIRTIO_GPU_CAPSET_VENUS then 1u, uint32 VENUS_CAPSET_SIZE
                else 1u, uint32 CROSS_DOMAIN_CAPSET_SIZE
            let resp = Array.zeroCreate<byte> 40
            writeCtrlHdr resp VIRTIO_GPU_RESP_OK_CAPSET_INFO req
            wrU32 resp 24 cid
            wrU32 resp 28 ver
            wrU32 resp 32 sz
            wrU32 resp 36 0u
            resp

let private handleGetCapset (st: VirtioGpuState) (req: byte[]) : byte[] =
    if req.Length < 32 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
    else
        let cid = rdU32 req 24
        if not (capsetAllowed st.Cap cid) then
            if cid = VIRTIO_GPU_CAPSET_VIRGL || cid = VIRTIO_GPU_CAPSET_VIRGL2 then
                st.VirglRejections <- st.VirglRejections + 1L
            makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
        elif cid = VIRTIO_GPU_CAPSET_VENUS then
            let payload = buildVenusCapset ()
            let resp = Array.zeroCreate<byte> (24 + payload.Length)
            writeCtrlHdr resp VIRTIO_GPU_RESP_OK_CAPSET req
            let mutable i = 0
            while i < payload.Length do resp.[24 + i] <- payload.[i]; i <- i + 1
            resp
        elif cid = VIRTIO_GPU_CAPSET_CROSS_DOMAIN then
            let payload = buildCrossDomainCapset ()
            let resp = Array.zeroCreate<byte> (24 + payload.Length)
            writeCtrlHdr resp VIRTIO_GPU_RESP_OK_CAPSET req
            let mutable i = 0
            while i < payload.Length do resp.[24 + i] <- payload.[i]; i <- i + 1
            resp
        elif cid = VIRTIO_GPU_CAPSET_VIRGL2 then
            match st.VirglState with
            | Some vs -> HvGpuVirgl.processControl vs req None
            | None -> makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
        else makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req

let private handleResourceCreateBlob (st: VirtioGpuState) (req: byte[]) : byte[] =
    // virtio_gpu_resource_create_blob: 24-byte hdr + resource_id(4) + blob_mem(4) +
    // blob_flags(4) + nr_entries(4) + blob_id(8) + size(8) = 56 bytes
    if req.Length < 56 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
    elif st.Blobs.Count >= st.Cap.MaxBlobs then makeErrorResp VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY req
    else
        let resId = rdU32 req 24
        let blobMem = rdU32 req 28
        let blobFlags = rdU32 req 32
        let blobId = rdU64 req 40
        let rawSize = int64 (rdU64 req 48)
        if resId = 0u || (findBlobByResId st resId).IsSome then
            makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID req
        elif rawSize <= 0L || rawSize > 268435456L then
            makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
        elif blobMem < VIRTIO_GPU_BLOB_MEM_GUEST || blobMem > VIRTIO_GPU_BLOB_MEM_HOST3D_GUEST then
            makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
        else
            // Page-align allocation so SHM BAR mapping via ShmWindowCap succeeds cleanly
            let alignedSize = ((rawSize + PageSize64 - 1L) / PageSize64) * PageSize64
            let rights =
                if (blobFlags &&& VIRTIO_GPU_BLOB_FLAG_USE_MAPPABLE) <> 0u then rightsGpuImportRw
                else { Read = true; Write = true; MapGuest = false; GpuImport = true; Revocable = true }
            match MemRegionCap.allocRegion st.Cap.Budget alignedSize rights with
            | MemResult.Err MemError.QuotaExceeded -> makeErrorResp VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY req
            | MemResult.Err _ -> makeErrorResp VIRTIO_GPU_RESP_ERR_UNSPEC req
            | MemResult.Ok region ->
                st.Blobs.Add {
                    ResourceId = resId
                    BlobId = blobId
                    BlobMem = blobMem
                    BlobFlags = blobFlags
                    RequestedSize = rawSize
                    Region = region
                    MappedOffset = None
                    MappedGpa = None
                    AttachedCtxId = rdU32 req 16
                }
                st.BlobsCreated <- st.BlobsCreated + 1L
                let resp = Array.zeroCreate<byte> 24
                writeCtrlHdr resp VIRTIO_GPU_RESP_OK_NODATA req
                resp

let private handleResourceMapBlob (st: VirtioGpuState) (req: byte[]) (shmOpt: ShmWindowCap option) : byte[] =
    // virtio_gpu_resource_map_blob: 24-byte hdr + resource_id(4) + padding(4) + offset(8) = 40 bytes
    if req.Length < 40 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
    else
        let resId = rdU32 req 24
        let winOffset = int64 (rdU64 req 32)
        match shmOpt, findBlobByResId st resId with
        | None, _ -> makeErrorResp VIRTIO_GPU_RESP_ERR_UNSPEC req
        | _, None -> makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID req
        | Some shmWin, Some entry ->
            if entry.MappedOffset.IsSome then
                makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
            elif not entry.Region.Rights.MapGuest || not entry.Region.Rights.GpuImport then
                makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
            else
                st.ActiveShmWindow <- Some shmWin
                match HvCaps.shmMap shmWin winOffset entry.Region with
                | HvCapResult.Err HvCapError.Overlap | HvCapResult.Err HvCapError.OutOfBounds | HvCapResult.Err HvCapError.InvalidArg ->
                    makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
                | HvCapResult.Err _ ->
                    makeErrorResp VIRTIO_GPU_RESP_ERR_UNSPEC req
                | HvCapResult.Ok mappedGpa ->
                    entry.MappedOffset <- Some winOffset
                    entry.MappedGpa <- Some mappedGpa
                    st.BlobsMapped <- st.BlobsMapped + 1L
                    let resp = Array.zeroCreate<byte> 32
                    writeCtrlHdr resp VIRTIO_GPU_RESP_OK_MAP_INFO req
                    wrU32 resp 24 VIRTIO_GPU_MAP_CACHE_CACHED
                    wrU32 resp 28 0u
                    resp

let private handleResourceUnmapBlob (st: VirtioGpuState) (req: byte[]) (shmOpt: ShmWindowCap option) : byte[] =
    // virtio_gpu_resource_unmap_blob: 24-byte hdr + resource_id(4) + padding(4) = 32 bytes
    if req.Length < 32 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
    else
        let resId = rdU32 req 24
        match shmOpt, findBlobByResId st resId with
        | None, _ -> makeErrorResp VIRTIO_GPU_RESP_ERR_UNSPEC req
        | _, None -> makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID req
        | Some shmWin, Some entry ->
            match entry.MappedOffset with
            | None -> makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
            | Some winOff ->
                match HvCaps.shmUnmap shmWin winOff with
                | HvCapResult.Err _ -> makeErrorResp VIRTIO_GPU_RESP_ERR_UNSPEC req
                | HvCapResult.Ok () ->
                    entry.MappedOffset <- None
                    entry.MappedGpa <- None
                    st.BlobsUnmapped <- st.BlobsUnmapped + 1L
                    let resp = Array.zeroCreate<byte> 24
                    writeCtrlHdr resp VIRTIO_GPU_RESP_OK_NODATA req
                    resp

let private handleResourceAssignUuid (st: VirtioGpuState) (req: byte[]) : byte[] =
    if req.Length < 32 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
    else
        let resId = rdU32 req 24
        match findBlobByResId st resId with
        | None -> makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID req
        | Some entry ->
            let resp = Array.zeroCreate<byte> 40
            writeCtrlHdr resp VIRTIO_GPU_RESP_OK_RESOURCE_UUID req
            wrU64 resp 24 (uint64 entry.ResourceId ||| (uint64 entry.Region.Core.Id <<< 32))
            wrU64 resp 32 (entry.BlobId ^^^ 0x5242544750555631UL)
            resp

let private handleResourceUnref (st: VirtioGpuState) (req: byte[]) : byte[] =
    if req.Length < 32 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
    else
        let resId = rdU32 req 24
        let mutable idx = -1
        let mutable i = 0
        while i < st.Blobs.Count && idx < 0 do
            if st.Blobs.[i].ResourceId = resId then idx <- i
            i <- i + 1
        if idx < 0 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID req
        else
            unmapAndReleaseBlob st st.Blobs.[idx]
            st.Blobs.RemoveAt idx
            let resp = Array.zeroCreate<byte> 24
            writeCtrlHdr resp VIRTIO_GPU_RESP_OK_NODATA req
            resp

let private handleCtxCreate (st: VirtioGpuState) (req: byte[]) : byte[] =
    // virtio_gpu_ctx_create: 24-byte hdr + nlen(4) + context_init(4) + debug_name[64] = 96 bytes
    if req.Length < 96 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
    elif st.Contexts.Count >= st.Cap.MaxContexts then makeErrorResp VIRTIO_GPU_RESP_ERR_OUT_OF_MEMORY req
    else
        let ctxId = rdU32 req 16
        let ctxInit = rdU32 req 28
        let capsetId =
            let raw = ctxInit &&& 0xFFu
            if raw = 0u then VIRTIO_GPU_CAPSET_VIRGL2 else raw
        if ctxId = 0u || (findContext st ctxId).IsSome then
            makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID req
        elif not (capsetAllowed st.Cap capsetId) then
            if capsetId = VIRTIO_GPU_CAPSET_VIRGL || capsetId = VIRTIO_GPU_CAPSET_VIRGL2 then
                st.VirglRejections <- st.VirglRejections + 1L
            makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
        else
            let kindRes =
                if capsetId = VIRTIO_GPU_CAPSET_VENUS then Result.Ok VenusCtx
                elif capsetId = VIRTIO_GPU_CAPSET_CROSS_DOMAIN then
                    match st.Compositor with
                    | Some comp when isCompositorLive comp ->
                        let cross = HvGpuCross.createContext ctxId comp (resolveBlobRegion st)
                        Result.Ok (CrossDomainCtx cross)
                    | _ -> Result.Error VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
                elif capsetId = VIRTIO_GPU_CAPSET_VIRGL || capsetId = VIRTIO_GPU_CAPSET_VIRGL2 then
                    match st.VirglState with
                    | Some vs ->
                        let vr = HvGpuVirgl.processControl vs req None
                        if vr.Length >= 4 && int (rdU32 vr 0) = VIRTIO_GPU_RESP_OK_NODATA then Result.Ok VirglCtx
                        else Result.Error VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
                    | None -> Result.Ok VirglCtx
                else Result.Error VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER
            match kindRes with
            | Result.Error errCode -> makeErrorResp errCode req
            | Result.Ok kind ->
                st.Contexts.Add {
                    ContextId = ctxId
                    CapsetId = capsetId
                    Kind = kind
                    AttachedResources = ResizeArray<uint32>()
                }
                let resp = Array.zeroCreate<byte> 24
                writeCtrlHdr resp VIRTIO_GPU_RESP_OK_NODATA req
                resp

let private handleCtxDestroy (st: VirtioGpuState) (req: byte[]) : byte[] =
    let ctxId = rdU32 req 16
    let mutable idx = -1
    let mutable i = 0
    while i < st.Contexts.Count && idx < 0 do
        if st.Contexts.[i].ContextId = ctxId then idx <- i
        i <- i + 1
    if idx < 0 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID req
    else
        match st.Contexts.[idx].Kind with
        | CrossDomainCtx cross -> HvGpuCross.destroyContext cross
        | VirglCtx ->
            match st.VirglState with
            | Some vs -> HvGpuVirgl.processControl vs req None |> ignore
            | None -> ()
        | VenusCtx -> ()
        st.Contexts.RemoveAt idx
        let resp = Array.zeroCreate<byte> 24
        writeCtrlHdr resp VIRTIO_GPU_RESP_OK_NODATA req
        resp

let private handleCtxAttachDetach (st: VirtioGpuState) (req: byte[]) (attach: bool) : byte[] =
    if req.Length < 32 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
    else
        let ctxId = rdU32 req 16
        let resId = rdU32 req 24
        match findContext st ctxId, findBlobByResId st resId with
        | None, _ -> makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID req
        | _, None -> makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_RESOURCE_ID req
        | Some ctx, Some blob ->
            if attach then
                blob.AttachedCtxId <- ctxId
                ctx.AttachedResources.Add resId
            else
                if blob.AttachedCtxId = ctxId then blob.AttachedCtxId <- 0u
                let mutable i = 0
                while i < ctx.AttachedResources.Count do
                    if ctx.AttachedResources.[i] = resId then
                        ctx.AttachedResources.RemoveAt i
                        i <- ctx.AttachedResources.Count
                    else i <- i + 1
            let resp = Array.zeroCreate<byte> 24
            writeCtrlHdr resp VIRTIO_GPU_RESP_OK_NODATA req
            resp

let private handleSubmit3d (st: VirtioGpuState) (req: byte[]) : byte[] =
    // virtio_gpu_cmd_submit: 24-byte hdr + size(4) + padding(4) + payload[size]
    if req.Length < 32 then makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
    else
        let ctxId = rdU32 req 16
        let payloadSize = int (rdU32 req 24)
        if payloadSize < 0 || 32 + payloadSize > req.Length then
            makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
        else
            match findContext st ctxId with
            | None -> makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_CONTEXT_ID req
            | Some ctx ->
                let payload = Array.zeroCreate<byte> payloadSize
                let mutable i = 0
                while i < payloadSize do
                    payload.[i] <- req.[32 + i]
                    i <- i + 1
                match ctx.Kind with
                | VenusCtx ->
                    match validateVenusPayload payload with
                    | Result.Error _ -> makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
                    | Result.Ok pktCount ->
                        st.VenusPacketsValidated <- st.VenusPacketsValidated + int64 pktCount
                        let execRes =
                            match st.VenusHook with
                            | Some hook -> hook ctxId payload (resolveBlobRegion st) (resolveBlobRegionByBlobId st)
                            | None -> Result.Ok pktCount
                        match execRes with
                        | Result.Error _ -> makeErrorResp VIRTIO_GPU_RESP_ERR_UNSPEC req
                        | Result.Ok _ ->
                            st.VenusSubmits <- st.VenusSubmits + 1L
                            let resp = Array.zeroCreate<byte> 24
                            writeCtrlHdr resp VIRTIO_GPU_RESP_OK_NODATA req
                            resp
                | CrossDomainCtx cross ->
                    match HvGpuCross.submitCommand cross payload with
                    | Result.Error _ -> makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
                    | Result.Ok _ ->
                        st.CrossDomainSubmits <- st.CrossDomainSubmits + 1L
                        let resp = Array.zeroCreate<byte> 24
                        writeCtrlHdr resp VIRTIO_GPU_RESP_OK_NODATA req
                        resp
                | VirglCtx ->
                    if not st.Cap.AllowedCapsets.AllowVirgl then
                        st.VirglRejections <- st.VirglRejections + 1L
                        makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
                    else
                        st.VirglSubmits <- st.VirglSubmits + 1L
                        match st.VirglState with
                        | Some vs -> HvGpuVirgl.processControl vs req None
                        | None ->
                            let resp = Array.zeroCreate<byte> 24
                            writeCtrlHdr resp VIRTIO_GPU_RESP_OK_NODATA req
                            resp

let private handleGetDisplayInfo (req: byte[]) : byte[] =
    // virtio_gpu_resp_display_info: 24-byte hdr + 16 x 24-byte pmodes = 408 bytes
    let resp = Array.zeroCreate<byte> 408
    writeCtrlHdr resp VIRTIO_GPU_RESP_OK_DISPLAY_INFO req
    // Scanout 0: 1024x768 enabled (rootless windows present via cross-domain capset=5)
    wrU32 resp 24 0u
    wrU32 resp 28 0u
    wrU32 resp 32 1024u
    wrU32 resp 36 768u
    wrU32 resp 40 1u
    wrU32 resp 44 0u
    resp

let private handleGetEdid (req: byte[]) : byte[] =
    // virtio_gpu_resp_edid: 24-byte hdr + size(4) + pad(4) + edid[1024] = 1056 bytes
    let resp = Array.zeroCreate<byte> 1056
    writeCtrlHdr resp VIRTIO_GPU_RESP_OK_EDID req
    wrU32 resp 24 128u
    // Standard 128-byte EDID 1.4 header (1024x768 preferred)
    resp.[33] <- 0xFFuy; resp.[34] <- 0xFFuy; resp.[35] <- 0xFFuy
    resp.[36] <- 0xFFuy; resp.[37] <- 0xFFuy; resp.[38] <- 0xFFuy
    resp.[40] <- 0x48uy; resp.[41] <- 0x44uy // manufacturer "RBT"
    resp.[50] <- 0x01uy; resp.[51] <- 0x04uy // EDID 1.4
    resp.[52] <- 0x80uy                      // digital input
    resp.[53] <- 30uy; resp.[54] <- 22uy     // screen cm
    resp.[55] <- 120uy                       // gamma 2.2
    resp.[56] <- 0x02uy                      // preferred timing mode
    // Checksum byte at 32 + 127 = 159
    let mutable sum = 0
    for i = 0 to 126 do sum <- sum + int resp.[32 + i]
    resp.[32 + 127] <- byte ((-sum) &&& 0xFF)
    resp

let private makeOkNoData (req: byte[]) : byte[] =
    let resp = Array.zeroCreate<byte> 24
    writeCtrlHdr resp VIRTIO_GPU_RESP_OK_NODATA req
    resp

/// Dispatch any VirtIO-GPU 1.2 control command (`CONTEXT_INIT`, `RESOURCE_BLOB`,
/// `MAP_BLOB`, `UNMAP_BLOB`, `Venus`, `cross-domain`, or gated `VirGL`).
let processControlCommand (st: VirtioGpuState) (req: byte[]) (shmOpt: ShmWindowCap option) : byte[] =
    if st.Revoked || not (isGpuCapLive st.Cap) then
        makeErrorResp VIRTIO_GPU_RESP_ERR_UNSPEC req
    elif req.Length < 24 then
        makeErrorResp VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER req
    else
        let cmdType = int (rdU32 req 0)
        if cmdType = VIRTIO_GPU_CMD_GET_DISPLAY_INFO then handleGetDisplayInfo req
        elif cmdType = VIRTIO_GPU_CMD_GET_EDID then handleGetEdid req
        elif cmdType = VIRTIO_GPU_CMD_GET_CAPSET_INFO then handleGetCapsetInfo st req
        elif cmdType = VIRTIO_GPU_CMD_GET_CAPSET then handleGetCapset st req
        elif cmdType = VIRTIO_GPU_CMD_RESOURCE_CREATE_BLOB then handleResourceCreateBlob st req
        elif cmdType = VIRTIO_GPU_CMD_RESOURCE_MAP_BLOB then handleResourceMapBlob st req shmOpt
        elif cmdType = VIRTIO_GPU_CMD_RESOURCE_UNMAP_BLOB then handleResourceUnmapBlob st req shmOpt
        elif cmdType = VIRTIO_GPU_CMD_RESOURCE_ASSIGN_UUID then handleResourceAssignUuid st req
        elif cmdType = VIRTIO_GPU_CMD_RESOURCE_UNREF then handleResourceUnref st req
        elif cmdType = VIRTIO_GPU_CMD_CTX_CREATE then handleCtxCreate st req
        elif cmdType = VIRTIO_GPU_CMD_CTX_DESTROY then handleCtxDestroy st req
        elif cmdType = VIRTIO_GPU_CMD_CTX_ATTACH_RESOURCE then handleCtxAttachDetach st req true
        elif cmdType = VIRTIO_GPU_CMD_CTX_DETACH_RESOURCE then handleCtxAttachDetach st req false
        elif cmdType = VIRTIO_GPU_CMD_SUBMIT_3D then handleSubmit3d st req
        elif cmdType = VIRTIO_GPU_CMD_TRANSFER_TO_HOST_3D || cmdType = VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D then
            // Host-visible RESOURCE_BLOBs are already coherent in host memory.
            makeOkNoData req
        elif cmdType = VIRTIO_GPU_CMD_RESOURCE_CREATE_2D || cmdType = VIRTIO_GPU_CMD_SET_SCANOUT ||
             cmdType = VIRTIO_GPU_CMD_RESOURCE_FLUSH || cmdType = VIRTIO_GPU_CMD_TRANSFER_TO_HOST_2D ||
             cmdType = VIRTIO_GPU_CMD_RESOURCE_ATTACH_BACKING || cmdType = VIRTIO_GPU_CMD_RESOURCE_DETACH_BACKING ||
             cmdType = VIRTIO_GPU_CMD_SET_SCANOUT_BLOB then
            makeOkNoData req
        else makeErrorResp VIRTIO_GPU_RESP_ERR_UNSPEC req

// ============================================================================
// VirtIO 1.2 PCI Transport Adapter (`HvVirtioPci.VirtioDeviceSpec` + SHM BAR)
// ============================================================================

let private handleControlChain (st: VirtioGpuState) (chain: VirtqChain) (dma: DmaViewCap) (shmOpt: ShmWindowCap option) : VirtioDeviceResponse =
    if st.Revoked || not (isGpuCapLive st.Cap) then DeviceFailed "gpu capability revoked"
    else
        let mutable reqTotal = 0
        for b in chain.Buffers do
            if not b.Writable then reqTotal <- reqTotal + int b.Len
        if reqTotal < 24 || reqTotal > 4 * 1024 * 1024 then DeviceFailed "invalid virtio-gpu request length"
        else
            let reqBytes = Array.zeroCreate<byte> reqTotal
            let mutable off = 0
            let mutable readOk = true
            for b in chain.Buffers do
                if not b.Writable && readOk then
                    match dmaRead dma b.Gpa reqBytes off (int b.Len) with
                    | HvCapResult.Ok () -> off <- off + int b.Len
                    | HvCapResult.Err _ -> readOk <- false
            if not readOk then DeviceFailed "virtio-gpu dma read failed"
            else
                let resp = processControlCommand st reqBytes shmOpt
                let mutable wrote = 0
                let mutable writeOk = true
                for b in chain.Buffers do
                    if b.Writable && writeOk && wrote < resp.Length then
                        let chunk = min (int b.Len) (resp.Length - wrote)
                        match dmaWrite dma b.Gpa resp wrote chunk with
                        | HvCapResult.Ok () -> wrote <- wrote + chunk
                        | HvCapResult.Err _ -> writeOk <- false
                if not writeOk then DeviceFailed "virtio-gpu dma write failed"
                else UsedBytes (uint32 wrote)

/// Construct a complete OASIS VirtIO 1.2 PCI `VirtioDeviceSpec` for virtio-gpu
/// (`VIRTIO_ID_GPU = 16`, PCI `0x1050`) with PCI SHM `cap64` BAR4/5 (`shmId=0`)
/// and capset-attenuated feature advertisement.
let createVirtioGpuPciSpec (st: VirtioGpuState) (shmBarBytes: int64) : VirtioDeviceSpec =
    let shmSpec : VirtioShmRegionSpec[] =
        if shmBarBytes > 0L then [| { ShmId = 0uy; Offset = 0L; Length = shmBarBytes } |]
        else [||]
    {
        VirtioDeviceId = VIRTIO_ID_GPU
        PciClassCode = VIRTIO_GPU_PCI_CLASS
        DeviceFeatures = gpuCapFeatureBits st.Cap
        QueueSizes = [| 64; 16 |]
        ConfigSpaceSize = 16
        ShmRegions = shmSpec
        Handle = fun req ->
            match req with
            | Reset ->
                resetGpuState st
                Ack
            | FeaturesNegotiated feats ->
                if (feats &&& VIRTIO_GPU_F_VIRGL) <> 0UL && not st.Cap.AllowedCapsets.AllowVirgl then
                    st.VirglRejections <- st.VirglRejections + 1L
                    DeviceFailed "virgl feature denied by GpuCap"
                else
                    st.NegotiatedFeatures <- feats
                    Ack
            | ConfigRead (offset, size) ->
                // virtio_gpu_config: events_read(0), events_clear(4), num_scanouts(8), num_capsets(12)
                let numCapsets = uint64 (advertisedCapsetIds st.Cap).Length
                let v =
                    if offset = 0 && size = 4 then 0UL
                    elif offset = 4 && size = 4 then 0UL
                    elif offset = 8 && size = 4 then 1UL
                    elif offset = 12 && size = 4 then numCapsets
                    else 0UL
                ConfigValue v
            | ConfigWrite _ -> Ack
            | QueueNotify (0, chain, dma, shmOpt) ->
                handleControlChain st chain dma shmOpt
            | QueueNotify (1, _, _, _) ->
                UsedBytes 0u
            | QueueNotify _ ->
                DeviceFailed "invalid virtio-gpu queue"
            | ShmMapRequest (0uy, winOff, region) ->
                match st.ActiveShmWindow with
                | Some win ->
                    match HvCaps.shmMap win winOff region with
                    | HvCapResult.Ok gpa -> ShmMapped gpa
                    | HvCapResult.Err _ -> DeviceFailed "shm map failed"
                | None -> DeviceFailed "no shm window"
            | ShmMapRequest _ -> DeviceFailed "unknown shm id"
            | ShmUnmapRequest (0uy, winOff) ->
                match st.ActiveShmWindow with
                | Some win ->
                    match HvCaps.shmUnmap win winOff with
                    | HvCapResult.Ok () -> Ack
                    | HvCapResult.Err _ -> DeviceFailed "shm unmap failed"
                | None -> DeviceFailed "no shm window"
            | ShmUnmapRequest _ -> DeviceFailed "unknown shm id"
    }

/// Attach a capability-governed VirtIO 1.2 GPU (with PCI SHM `cap64` BAR4/5)
/// straight onto a `PciSlotCap` + optional MSI-X vector IRQs.
let attachVirtioGpuToSlot
    (st: VirtioGpuState)
    (slotCap: PciSlotCap)
    (vectorIrqs: IrqInjectCap[])
    (bar0Base: int64)
    : HvCapResult<VirtioPciTransport> =
    if st.Revoked || not (isGpuCapLive st.Cap) then HvCapResult.Err HvCapError.Revoked
    else
        st.ActiveShmWindow <- slotCap.ShmWindow
        let shmLen =
            match slotCap.ShmWindow with
            | Some w -> int64 w.MaxBytes
            | None -> 0L
        let spec = createVirtioGpuPciSpec st shmLen
        createTransport spec slotCap vectorIrqs bar0Base

// ============================================================================
// Wire Request Builders (for guests and out-of-VMM tests)
// ============================================================================

let private initReqHdr (buf: byte[]) (cmdType: int) (fenceId: uint64) (ctxId: uint32) =
    wrU32 buf 0 (uint32 cmdType)
    wrU32 buf 4 (if fenceId <> 0UL then VIRTIO_GPU_FLAG_FENCE else 0u)
    wrU64 buf 8 fenceId
    wrU32 buf 16 ctxId
    buf.[20] <- 0uy

let encodeGetCapsetInfo (capsetIndex: uint32) : byte[] =
    let b = Array.zeroCreate<byte> 32
    initReqHdr b VIRTIO_GPU_CMD_GET_CAPSET_INFO 0UL 0u
    wrU32 b 24 capsetIndex
    b

let encodeGetCapset (capsetId: uint32) (capsetVersion: uint32) : byte[] =
    let b = Array.zeroCreate<byte> 32
    initReqHdr b VIRTIO_GPU_CMD_GET_CAPSET 0UL 0u
    wrU32 b 24 capsetId
    wrU32 b 28 capsetVersion
    b

let encodeResourceCreateBlob (resId: uint32) (blobMem: uint32) (blobFlags: uint32) (blobId: uint64) (sizeBytes: uint64) (fenceId: uint64) : byte[] =
    let b = Array.zeroCreate<byte> 56
    initReqHdr b VIRTIO_GPU_CMD_RESOURCE_CREATE_BLOB fenceId 0u
    wrU32 b 24 resId
    wrU32 b 28 blobMem
    wrU32 b 32 blobFlags
    wrU32 b 36 0u // nr_entries
    wrU64 b 40 blobId
    wrU64 b 48 sizeBytes
    b

let encodeResourceMapBlob (resId: uint32) (shmBarOffset: uint64) (fenceId: uint64) : byte[] =
    let b = Array.zeroCreate<byte> 40
    initReqHdr b VIRTIO_GPU_CMD_RESOURCE_MAP_BLOB fenceId 0u
    wrU32 b 24 resId
    wrU32 b 28 0u
    wrU64 b 32 shmBarOffset
    b

let encodeResourceUnmapBlob (resId: uint32) (fenceId: uint64) : byte[] =
    let b = Array.zeroCreate<byte> 32
    initReqHdr b VIRTIO_GPU_CMD_RESOURCE_UNMAP_BLOB fenceId 0u
    wrU32 b 24 resId
    wrU32 b 28 0u
    b

let encodeResourceUnref (resId: uint32) : byte[] =
    let b = Array.zeroCreate<byte> 32
    initReqHdr b VIRTIO_GPU_CMD_RESOURCE_UNREF 0UL 0u
    wrU32 b 24 resId
    b

let encodeResourceAssignUuid (resId: uint32) : byte[] =
    let b = Array.zeroCreate<byte> 32
    initReqHdr b VIRTIO_GPU_CMD_RESOURCE_ASSIGN_UUID 0UL 0u
    wrU32 b 24 resId
    b

let encodeCtxCreate (ctxId: uint32) (capsetId: uint32) (debugName: string) : byte[] =
    let b = Array.zeroCreate<byte> 96
    initReqHdr b VIRTIO_GPU_CMD_CTX_CREATE 0UL ctxId
    let nlen = min 64 debugName.Length
    wrU32 b 24 (uint32 nlen)
    wrU32 b 28 capsetId // context_init low 8 bits = capset_id
    let mutable i = 0
    while i < nlen do
        b.[32 + i] <- byte (int debugName.[i] &&& 0xFF)
        i <- i + 1
    b

let encodeCtxDestroy (ctxId: uint32) : byte[] =
    let b = Array.zeroCreate<byte> 24
    initReqHdr b VIRTIO_GPU_CMD_CTX_DESTROY 0UL ctxId
    b

let encodeCtxAttachResource (ctxId: uint32) (resId: uint32) : byte[] =
    let b = Array.zeroCreate<byte> 32
    initReqHdr b VIRTIO_GPU_CMD_CTX_ATTACH_RESOURCE 0UL ctxId
    wrU32 b 24 resId
    b

let encodeSubmit3d (ctxId: uint32) (fenceId: uint64) (payload: byte[]) : byte[] =
    let b = Array.zeroCreate<byte> (32 + payload.Length)
    initReqHdr b VIRTIO_GPU_CMD_SUBMIT_3D fenceId ctxId
    wrU32 b 24 (uint32 payload.Length)
    wrU32 b 28 0u
    let mutable i = 0
    while i < payload.Length do
        b.[32 + i] <- payload.[i]
        i <- i + 1
    b
