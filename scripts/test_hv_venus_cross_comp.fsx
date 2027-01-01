// ============================================================================
// Stream HV-VENUS-CROSS-COMP End-to-End Verification & Recursive Compositor
// Litmus Test #5 (scripts/test_hv_venus_cross_comp.fsx).
//
// Proves:
//   1. Litmus Test #5 (Recursive Compositor):
//        Root scanout SurfaceCap <- Root CompositorCap <- Nested Recursive
//        Compositor (ordinary F# app consuming 1 SurfaceCap & serving an
//        attenuated CompositorCap with ForcedBadge) <- WaylandAdapter (over
//        cross-domain) + Native F# client.
//        Verifies: zero-copy MemRegionCap pass-through (same Core.Id, 0 pixel
//        copies), unforgeable ForcedBadge, monotonic attenuation, input
//        routing, and cascading revocation with 0 leaked refs/surfaces/bytes!
//   2. ONE transport-agnostic WaylandAdapter running identically over:
//        (a) virtio-gpu cross-domain (capset=5) zero-copy dmabuf RESOURCE_BLOB
//        (b) Native IPC/socket zero-copy wl_shm_pool slice
//        (c) Legacy vsock RWL1 framing
//   3. Full OASIS VirtIO 1.2 PCI virtio-gpu + CONTEXT_INIT + RESOURCE_BLOB
//      SHM cap64 BAR map/unmap + Venus (capset=4) + cross-domain (capset=5)
//      end-to-end zero-copy frame delivery (0 pixel copies!), plus attenuated
//      Venus-only GpuCap rejecting VirGL feature & capset!
// ============================================================================

#r "../lib/protocols/bin/Debug/net10.0/Rbt.Contracts.dll"
#load "../os/mem_region_cap.fs"
#load "../services/virtualization/hv_caps.fs"
#load "../services/virtualization/hv_virtio_pci.fs"
#load "../lib/wayland/wire.fs"
#load "../services/graphics/compositor_cap.fs"
#load "../services/graphics/wayland_adapter.fs"
#load "../services/virtualization/hv_vsock.fs"
#load "../services/virtualization/hv_gpu_virgl.fs"
#load "../services/virtualization/hv_gpu_cross.fs"
#load "../services/virtualization/hv_gpu_venus.fs"

open System
open MemRegionCap
open HvCaps
open HvVirtioPci
open WaylandWire
open CompositorCap
open WaylandAdapter
open HvVsock
open HvGpuCross
open HvGpuVenus

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let checkEq (name: string) (expected: 'T) (actual: 'T) =
    if expected = actual then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected %A, got %A)" name expected actual

let expectMemOk name = function
    | MemResult.Ok v -> passed <- passed + 1; v
    | MemResult.Err e -> failed <- failed + 1; failwithf "FAIL %s: %A" name e

let expectHvOk name = function
    | HvCapResult.Ok v -> passed <- passed + 1; v
    | HvCapResult.Err e -> failed <- failed + 1; failwithf "FAIL %s: %A" name e

let expectCompOk name = function
    | CompositorResult.Ok v -> passed <- passed + 1; v
    | CompositorResult.Err e -> failed <- failed + 1; failwithf "FAIL %s: %A" name e

// ============================================================================
// Wayland & VirtIO Wire Helpers
// ============================================================================

let rdU32 (b: byte[]) (off: int) : uint32 =
    uint32 b.[off] ||| (uint32 b.[off + 1] <<< 8) ||| (uint32 b.[off + 2] <<< 16) ||| (uint32 b.[off + 3] <<< 24)

let wrU32 (b: byte[]) (off: int) (v: uint32) =
    b.[off] <- byte (v &&& 0xFFu)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let align4 (n: int) = (n + 3) &&& ~~~3

let wlStrBytes (s: string) : byte[] =
    let u = utf8Encode s
    let slen = u.Length + 1
    let padded = align4 slen
    let out = Array.zeroCreate<byte> (4 + padded)
    wrU32 out 0 (uint32 slen)
    for i = 0 to u.Length - 1 do out.[4 + i] <- u.[i]
    out

let mkWlMsg (objId: uint32) (op: uint16) (payload: byte[]) : byte[] =
    let sz = 8 + payload.Length
    let out = Array.zeroCreate<byte> sz
    wrU32 out 0 objId
    wrU32 out 4 ((uint32 sz <<< 16) ||| uint32 op)
    for i = 0 to payload.Length - 1 do out.[8 + i] <- payload.[i]
    out

let mkU32Args (vals: uint32[]) : byte[] =
    let out = Array.zeroCreate<byte> (vals.Length * 4)
    for i = 0 to vals.Length - 1 do wrU32 out (i * 4) vals.[i]
    out

let mkBindMsg (regId: uint32) (name: uint32) (iface: string) (ver: uint32) (newId: uint32) : byte[] =
    let s = wlStrBytes iface
    let payload = Array.zeroCreate<byte> (4 + s.Length + 8)
    wrU32 payload 0 name
    for i = 0 to s.Length - 1 do payload.[4 + i] <- s.[i]
    wrU32 payload (4 + s.Length) ver
    wrU32 payload (8 + s.Length) newId
    mkWlMsg regId WL_REGISTRY_OP_BIND payload

let concatBytes (chunks: byte[][]) : byte[] =
    let total = chunks |> Array.sumBy (fun c -> c.Length)
    let out = Array.zeroCreate<byte> total
    let mutable off = 0
    for c in chunks do
        Array.blit c 0 out off c.Length
        off <- off + c.Length
    out

let parseWlEvents (buf: byte[]) (startOff: int) (byteLen: int) : (uint32 * uint16 * byte[]) list =
    let acc = ResizeArray<uint32 * uint16 * byte[]>()
    let mutable off = startOff
    let stop = startOff + byteLen
    while off + 8 <= stop do
        let struct (objId, sz, op) = readHeader buf off
        if sz < 8 || off + sz > stop then off <- stop
        else
            let msg = Array.sub buf off sz
            acc.Add (objId, op, msg)
            off <- off + sz
    Seq.toList acc

// Guest split-virtqueue helpers for VirtIO 1.2 PCI controlq execution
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

let readUsedLen (ram: byte[]) (usedBase: int) (qSize: int) (slotNum: int) : uint32 =
    let o = usedBase + 4 + (slotNum &&& (qSize - 1)) * 8
    rdU32 ram (o + 4)

let setupVirtioGpuPciDriver (t: VirtioPciTransport) (wantedFeats: uint64) (qSize: int) (descGpa: uint64) (availGpa: uint64) (usedGpa: uint64) : byte =
    configWrite t 0x04 2 0x0006UL // Memory Space + Bus Master
    bar0Write t 0x14 1 0UL
    bar0Write t 0x14 1 (uint64 VIRTIO_STATUS_ACKNOWLEDGE)
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER))
    bar0Write t 0x08 4 0UL
    bar0Write t 0x0C 4 (wantedFeats &&& 0xFFFFFFFFUL)
    bar0Write t 0x08 4 1UL
    bar0Write t 0x0C 4 ((wantedFeats >>> 32) &&& 0xFFFFFFFFUL)
    bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER ||| VIRTIO_STATUS_FEATURES_OK))
    let status = byte (bar0Read t 0x14 1)
    if (int status &&& VIRTIO_STATUS_FEATURES_OK) <> 0 then
        // Enable MSI-X + unmask vectors 0 (config) and 1 (controlq)
        configWrite t (CAP_OFF_MSIX + 2) 2 0x8000UL
        bar0Write t (BAR0_MSIX_TABLE_OFFSET + 12) 4 0UL
        bar0Write t (BAR0_MSIX_TABLE_OFFSET + 16 + 12) 4 0UL
        bar0Write t 0x10 2 0UL
        // Configure controlq (queue 0)
        bar0Write t 0x16 2 0UL
        bar0Write t 0x18 2 (uint64 qSize)
        bar0Write t 0x1A 2 1UL
        bar0Write t 0x20 8 descGpa
        bar0Write t 0x28 8 availGpa
        bar0Write t 0x30 8 usedGpa
        bar0Write t 0x1C 2 1UL
        bar0Write t 0x14 1 (uint64 (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER ||| VIRTIO_STATUS_FEATURES_OK ||| VIRTIO_STATUS_DRIVER_OK))
    byte (bar0Read t 0x14 1)

// ============================================================================
// PART 1: LITMUS TEST #5 — RECURSIVE COMPOSITOR + ZERO-COPY + FORCED BADGE +
//         INPUT ROUTING + CASCADING REVOCATION
// ============================================================================
printfn "--- Litmus Test #5: Recursive Compositor (Root <- Nested <- Wayland + Native) ---"

let mutable allocCount = 0
let mutable freeCount = 0
let memBudget = expectMemOk "create 4MiB page budget" (createPageArrayBudget 0L (4L * 1024L * 1024L) (fun () -> allocCount <- allocCount + 1) (fun () -> freeCount <- freeCount + 1))

let mutable rootScanoutFrames = ResizeArray<CommittedSurfaceFrame>()
let mutable rootClosedSurfaces = ResizeArray<int64>()

let rootPolicy : CompositorPolicy = {
    MaxSurfaces = 16
    MaxPixels = 4096L * 4096L
    ForcedBadge = None
    AllowOverlays = true
}

let rootComp = expectCompOk "create root compositor" (createRootCompositor rootPolicy (fun f -> rootScanoutFrames.Add f) (fun sid -> rootClosedSurfaces.Add sid))

// Mint ONE ordinary SurfaceCap from Root Compositor -> handed to Nested Recursive Compositor
let outerSurf, outerHost = expectCompOk "mint outer surface for nested compositor" (createSurface rootComp)
checkEq "root active surfaces = 1" 1 rootComp.ActiveSurfaces

// Policy monotonicity checks on CompositorCap
let badgedPolicy : CompositorPolicy = {
    MaxSurfaces = 4
    MaxPixels = 1920L * 1080L
    ForcedBadge = Some "nested-sandbox"
    AllowOverlays = false
}
let nestedComp = expectCompOk "create nested recursive compositor on 1 SurfaceCap" (createNestedCompositor outerSurf badgedPolicy)
check "nested compositor live" (isNestedCompositorLive nestedComp)

// Attempt non-monotonic attenuation of nested ChildCompositor (dropping ForcedBadge or widening limits)
match attenuateCompositor nestedComp.ChildCompositor { badgedPolicy with ForcedBadge = None } with
| CompositorResult.Err CompositorError.NonMonotonicAttenuation -> check "dropping ForcedBadge rejected" true
| other -> check (sprintf "dropping ForcedBadge rejected (got %A)" other) false

match attenuateCompositor nestedComp.ChildCompositor { badgedPolicy with ForcedBadge = Some "spoofed-badge" } with
| CompositorResult.Err CompositorError.NonMonotonicAttenuation -> check "forging unrelated ForcedBadge rejected" true
| other -> check (sprintf "forging unrelated ForcedBadge rejected (got %A)" other) false

match attenuateCompositor nestedComp.ChildCompositor { badgedPolicy with AllowOverlays = true } with
| CompositorResult.Err CompositorError.NonMonotonicAttenuation -> check "widening AllowOverlays rejected" true
| other -> check (sprintf "widening AllowOverlays rejected (got %A)" other) false

match attenuateCompositor nestedComp.ChildCompositor { badgedPolicy with MaxSurfaces = 8 } with
| CompositorResult.Err CompositorError.NonMonotonicAttenuation -> check "widening MaxSurfaces rejected" true
| other -> check (sprintf "widening MaxSurfaces rejected (got %A)" other) false

// Valid monotonic sub-badge refinement (nested-sandbox -> nested-sandbox/wayland-vm)
let wlSubPolicy : CompositorPolicy = {
    MaxSurfaces = 2
    MaxPixels = 1280L * 800L
    ForcedBadge = Some "nested-sandbox/wayland-vm"
    AllowOverlays = false
}
let wlSubComp = expectCompOk "monotonic attenuate nested compositor for Wayland child" (attenuateCompositor nestedComp.ChildCompositor wlSubPolicy)

// Child 1: Native F# client minted directly from NestedCompositor
let nativeSurf, _nativeHost = expectCompOk "mint native child surface" (createNestedChildSurface nestedComp)
checkEq "native child sees enforced ForcedBadge" (Some "nested-sandbox") (surfaceEffectiveBadge nativeSurf)

// Overlay denied on non-overlay policy
match setSurfaceMeta nativeSurf { defaultSurfaceMeta with Title = "native-app"; Overlay = true } with
| CompositorResult.Err CompositorError.OverlayDenied -> check "native child overlay denied" true
| other -> check (sprintf "native child overlay denied (got %A)" other) false

expectCompOk "native child set normal meta" (setSurfaceMeta nativeSurf { defaultSurfaceMeta with Title = "native-app"; AppId = "org.rbt.native" }) |> ignore

// Native client allocates a 16x16 RGBA8 off-heap MemRegionCap and commits ZERO-COPY through Nested -> Root!
let nativeBuf = expectMemOk "alloc native frame MemRegionCap" (allocRegion memBudget 4096L rightsGpuImportRw)
let nativePixels = Array.init (16 * 16 * 4) (fun i -> byte ((i * 13 + 7) &&& 0xFF))
expectMemOk "write native pixels" (writeBytes nativeBuf 0L nativePixels 0 nativePixels.Length)

let nativeSerial = expectCompOk "native zero-copy commit" (commitSurface nativeSurf nativeBuf Rgba8888 16 16 (16 * 4) (fullDamage 16 16) Immediate)
checkEq "native commit serial = 1" 1UL nativeSerial
checkEq "root scanout received 1 frame via nested pass-through" 1 rootScanoutFrames.Count
let rootNativeFrame = rootScanoutFrames.[0]
checkEq "ZERO-COPY proof (native -> nested -> root): exact same MemRegionCore.Id!" nativeBuf.Core.Id rootNativeFrame.Buffer.Core.Id
checkEq "nested enforced ForcedBadge propagated to outer meta AppId" "nested-sandbox" rootNativeFrame.Meta.AppId
check "root frame buffer is read-only attenuated" (rootNativeFrame.Buffer.Rights.Read && not rootNativeFrame.Buffer.Rights.Write)
let readNativeAtRoot = Array.zeroCreate<byte> nativePixels.Length
expectMemOk "root reads zero-copy native pixels" (readBytes rootNativeFrame.Buffer 0L readNativeAtRoot 0 readNativeAtRoot.Length)
check "root reads bit-exact native pixels (0 copies)" (readNativeAtRoot = nativePixels)

// Child 2: WaylandAdapter (driven over cross-domain transport) inside the SAME NestedCompositor!
let dmabufBlob = expectMemOk "alloc Venus dmabuf RESOURCE_BLOB" (allocRegion memBudget 4096L rightsGpuImportRw)
let dmabufPixels = Array.init (16 * 16 * 4) (fun i -> byte ((i * 29 + 55) &&& 0xFF))
expectMemOk "write Venus rendered pixels into blob" (writeBytes dmabufBlob 0L dmabufPixels 0 dmabufPixels.Length)

let crossCtx = HvGpuCross.createContext 10u wlSubComp (fun rid -> if rid = 42u then Some dmabufBlob else None)
// Also register the Wayland surface with NestedCompositor input routing once created!
let wlHandshake = concatBytes [|
    mkWlMsg WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY (mkU32Args [| 2u |])
    mkBindMsg 2u GLOBAL_COMPOSITOR "wl_compositor" VER_COMPOSITOR 3u
    mkBindMsg 2u GLOBAL_XDG_WM_BASE "xdg_wm_base" VER_XDG_WM_BASE 4u
    mkBindMsg 2u GLOBAL_LINUX_DMABUF "zwp_linux_dmabuf_v1" VER_LINUX_DMABUF 5u
    mkBindMsg 2u GLOBAL_SEAT "wl_seat" VER_SEAT 6u
    mkWlMsg 6u WL_SEAT_OP_GET_POINTER (mkU32Args [| 7u |])
    mkWlMsg 6u WL_SEAT_OP_GET_KEYBOARD (mkU32Args [| 8u |])
    mkWlMsg 3u WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| 10u |])
    mkWlMsg 4u XDG_WM_BASE_OP_GET_XDG_SURFACE (mkU32Args [| 11u; 10u |])
    mkWlMsg 11u XDG_SURFACE_OP_GET_TOPLEVEL (mkU32Args [| 12u |])
    mkWlMsg 12u XDG_TOPLEVEL_OP_SET_TITLE (wlStrBytes "guest-wayland-app")
    mkWlMsg 10u WL_SURFACE_OP_COMMIT [||]
|]
let crossChanBlob = expectMemOk "alloc cross-domain channel ring blob" (allocRegion memBudget 16384L rightsGpuImportRw)
let crossQueryBlob = expectMemOk "alloc cross-domain query ring blob" (allocRegion memBudget 4096L rightsGpuImportRw)
let crossCtxFull =
    HvGpuCross.createContext 11u wlSubComp (fun rid ->
        if rid = 42u then Some dmabufBlob
        elif rid = 90u then Some crossQueryBlob
        elif rid = 91u then Some crossChanBlob
        else None)

check "cross-domain INIT succeeds" (match HvGpuCross.submitCommand crossCtxFull (encodeInitCmd 90u 91u) with Result.Ok _ -> true | _ -> false)
check "cross-domain GET_IMAGE_REQUIREMENTS succeeds" (match HvGpuCross.submitCommand crossCtxFull (encodeGetImageRequirementsCmd 16 16 DRM_FORMAT_ABGR8888) with Result.Ok _ -> true | _ -> false)
let imgReqReply = Array.zeroCreate<byte> 24
expectMemOk "read query ring image requirements" (readBytes crossQueryBlob 0L imgReqReply 0 24)
checkEq "image requirements linear stride = 64" 64u (rdU32 imgReqReply 0)

check "cross-domain SEND Wayland handshake succeeds" (match HvGpuCross.submitCommand crossCtxFull (encodeSendCmd [||] wlHandshake) with Result.Ok n when n > 0 -> true | _ -> false)

// Wire Wayland surface host handle into NestedCompositor focus table so input routes to it!
checkEq "WaylandAdapter created 1 SurfaceCap" 1 crossCtxFull.Wayland.Surfaces.Count
let wlSurfEntry = crossCtxFull.Wayland.Surfaces.[0]
checkEq "Wayland child inherits refined ForcedBadge" (Some "nested-sandbox/wayland-vm") (surfaceEffectiveBadge wlSurfEntry.Cap)
nestedComp.ChildHandles.Add (surfaceId wlSurfEntry.Cap, wlSurfEntry.Host)

// Now Wayland guest imports Venus RESOURCE_BLOB (resId=42) via zwp_linux_dmabuf_v1 + commits!
let wlDmabufCommit = concatBytes [|
    mkWlMsg 5u ZWP_LINUX_DMABUF_OP_CREATE_PARAMS (mkU32Args [| 20u |])
    // add: plane_idx=0, offset=0, stride=64, mod_hi=0, mod_lo=0, resource_id=42
    mkWlMsg 20u ZWP_LINUX_BUFFER_PARAMS_OP_ADD (mkU32Args [| 0u; 0u; 64u; 0u; 0u; 42u |])
    // create_immed: buf_id=21, w=16, h=16, format=ABGR8888, flags=0
    mkWlMsg 20u ZWP_LINUX_BUFFER_PARAMS_OP_CREATE_IMMED (mkU32Args [| 21u; 16u; 16u; DRM_FORMAT_ABGR8888; 0u |])
    mkWlMsg 10u WL_SURFACE_OP_ATTACH (mkU32Args [| 21u; 0u; 0u |])
    mkWlMsg 10u WL_SURFACE_OP_DAMAGE_BUFFER (mkU32Args [| 0u; 0u; 16u; 16u |])
    mkWlMsg 10u WL_SURFACE_OP_FRAME (mkU32Args [| 22u |])
    mkWlMsg 10u WL_SURFACE_OP_COMMIT [||]
|]
check "cross-domain SEND dmabuf commit succeeds" (match HvGpuCross.submitCommand crossCtxFull (encodeSendCmd [| 42u |] wlDmabufCommit) with Result.Ok n when n >= 2 -> true | _ -> false)

checkEq "cross-domain recorded 1 zero-copy frame" 1L crossCtxFull.ZeroCopyFramesDelivered
checkEq "WaylandAdapter recorded 1 dmabuf commit" 1L crossCtxFull.Wayland.ZeroCopyExtBufferCommits
checkEq "root scanout now has 2 frames (native + wayland)" 2 rootScanoutFrames.Count
let rootWlFrame = rootScanoutFrames.[1]
checkEq "ZERO-COPY proof (Venus RESOURCE_BLOB -> cross-domain -> WaylandAdapter -> Nested -> Root): exact same MemRegionCore.Id!" dmabufBlob.Core.Id rootWlFrame.Buffer.Core.Id
checkEq "Nested Compositor ForcedBadge enforced on Wayland frame at root" "nested-sandbox" rootWlFrame.Meta.AppId
checkEq "Wayland title preserved through Nested -> Root" "guest-wayland-app" rootWlFrame.Meta.Title
let readWlAtRoot = Array.zeroCreate<byte> dmabufPixels.Length
expectMemOk "root reads zero-copy Wayland/Venus pixels" (readBytes rootWlFrame.Buffer 0L readWlAtRoot 0 readWlAtRoot.Length)
check "root reads bit-exact Venus RESOURCE_BLOB pixels (0 copies!)" (readWlAtRoot = dmabufPixels)

// Input routing proof: Root -> Nested -> focused child (first Native, then Wayland!)
check "focus native child" (focusNestedChild nestedComp (surfaceId nativeSurf))
expectCompOk "root pushes pointer event" (pushHostEvent outerHost (Pointer (120, 80, 1u, 1000u))) |> ignore
expectCompOk "root pushes key event" (pushHostEvent outerHost (Key (30u, true, 0u, 1005u))) |> ignore
checkEq "nested routed 2 events to native child" 2 (pumpNestedInput nestedComp)
let nativeEvs = drainSurfaceEvents nativeSurf
checkEq "native child received 2 events" 2 nativeEvs.Length

check "switch focus to Wayland child" (focusNestedChild nestedComp (surfaceId wlSurfEntry.Cap))
expectCompOk "root pushes pointer event for Wayland" (pushHostEvent outerHost (Pointer (240, 160, 2u, 2000u))) |> ignore
expectCompOk "root pushes key event for Wayland" (pushHostEvent outerHost (Key (45u, true, 1u, 2010u))) |> ignore
checkEq "nested routed 2 events to Wayland child" 2 (pumpNestedInput nestedComp)
// Guest polls cross-domain to receive encoded wl_pointer + wl_keyboard wire events!
let polled = match HvGpuCross.submitCommand crossCtxFull (encodePollCmd ()) with Result.Ok n -> n | Result.Error _ -> 0
check "cross-domain POLL flushed >= 6 Wayland input wire events" (polled >= 6)
let chanHdr = Array.zeroCreate<byte> 8
expectMemOk "read cross-domain channel header" (readBytes crossChanBlob 0L chanHdr 0 8)
let evBytesLen = int (rdU32 chanHdr 4)
let evPayload = Array.zeroCreate<byte> evBytesLen
expectMemOk "read cross-domain channel wire events" (readBytes crossChanBlob 8L evPayload 0 evBytesLen)
let decodedEvs = parseWlEvents evPayload 0 evBytesLen
check "Wayland guest received wl_pointer.motion" (decodedEvs |> List.exists (fun (id, op, _) -> id = 7u && op = WL_POINTER_EV_MOTION))
check "Wayland guest received wl_keyboard.key" (decodedEvs |> List.exists (fun (id, op, _) -> id = 8u && op = WL_KEYBOARD_EV_KEY))

// CASCADING REVOCATION PROOF: revoke Root CompositorCap -> entire nested tree tears down with 0 leaks!
revokeCompositor rootComp
check "root compositor revoked" (not (isCompositorLive rootComp))
check "outer surface revoked" (not (isSurfaceLive outerSurf))
check "nested compositor revoked" (not (isNestedCompositorLive nestedComp))
check "attenuated Wayland sub-compositor revoked" (not (isCompositorLive wlSubComp))
check "native child surface revoked" (not (isSurfaceLive nativeSurf))
check "Wayland child surface revoked" (not (isSurfaceLive wlSurfEntry.Cap))
checkEq "root ActiveSurfaces = 0 after cascading revocation" 0 rootComp.ActiveSurfaces
checkEq "nested ActiveSurfaces = 0 after cascading revocation" 0 nestedComp.ChildCompositor.ActiveSurfaces
checkEq "wlSubComp ActiveSurfaces = 0 after cascading revocation" 0 wlSubComp.ActiveSurfaces

// Post-revocation commits & creates fail closed
match commitSurface nativeSurf nativeBuf Rgba8888 16 16 64 (fullDamage 16 16) Immediate with
| CompositorResult.Err CompositorError.SurfaceClosed -> check "commit after cascading revocation rejected" true
| other -> check (sprintf "commit after cascading revocation rejected (got %A)" other) false

// Close adapter's buffer table & caller's own blob handles -> verify 0 leaked refs and 0 leaked budget bytes!
HvGpuCross.destroyContext crossCtx
HvGpuCross.destroyContext crossCtxFull
MemRegionCap.release nativeBuf
MemRegionCap.release dmabufBlob
MemRegionCap.release crossChanBlob
MemRegionCap.release crossQueryBlob
checkEq "ZERO leaked refs: budget.CurrentBytes = 0" 0L memBudget.CurrentBytes
checkEq "ZERO leaked backings: freeCount = allocCount" allocCount freeCount

// ============================================================================
// PART 2: ONE TRANSPORT-AGNOSTIC WaylandAdapter OVER ALL 3 TRANSPORTS
//         (cross-domain already proved above; now Native IPC/socket + Legacy vsock!)
// ============================================================================
printfn "--- Part 2: ONE Transport-Agnostic WaylandAdapter (Native IPC/Socket + Legacy Vsock) ---"

let mutable t2Frames = ResizeArray<CommittedSurfaceFrame>()
let t2Comp = expectCompOk "create transport test compositor" (createRootCompositor rootPolicy (fun f -> t2Frames.Add f) (fun _ -> ()))

// 2A: Native IPC / Socket Transport with zero-copy wl_shm_pool slice
let shmPoolRegion = expectMemOk "alloc 8KiB wl_shm_pool region" (allocRegion memBudget 8192L rightsGpuImportRw)
let shmPixels = Array.init (8 * 8 * 4) (fun i -> byte ((i * 7 + 3) &&& 0xFF))
expectMemOk "write shm pixels at offset 256" (writeBytes shmPoolRegion 256L shmPixels 0 shmPixels.Length)
let ipcTransport = createQueuedTransport (fun _ -> None) (fun pid -> if pid = 30u then Some shmPoolRegion else None)
let ipcAdapter = createAdapter t2Comp ipcTransport.Transport

let shmWire = concatBytes [|
    mkWlMsg WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY (mkU32Args [| 2u |])
    mkBindMsg 2u GLOBAL_COMPOSITOR "wl_compositor" VER_COMPOSITOR 3u
    mkBindMsg 2u GLOBAL_SHM "wl_shm" VER_SHM 4u
    mkWlMsg 3u WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| 10u |])
    mkWlMsg 4u WL_SHM_OP_CREATE_POOL (mkU32Args [| 30u; 8192u |])
    // create_buffer: buf_id=31, offset=256, w=8, h=8, stride=32, format=ARGB8888(0)
    mkWlMsg 30u WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| 31u; 256u; 8u; 8u; 32u; WL_SHM_FORMAT_ARGB8888 |])
    mkWlMsg 10u WL_SURFACE_OP_ATTACH (mkU32Args [| 31u; 0u; 0u |])
    mkWlMsg 10u WL_SURFACE_OP_COMMIT [||]
|]
enqueueInbound ipcTransport shmWire
check "Native IPC/socket WaylandAdapter pumped messages" (match pumpTransport ipcAdapter with Result.Ok n when n >= 7 -> true | _ -> false)
checkEq "Native IPC/socket zero-copy wl_shm commit" 1L ipcAdapter.ZeroCopyShmCommits
checkEq "Native IPC/socket frame Core.Id matches shmPoolRegion (0 copies!)" shmPoolRegion.Core.Id t2Frames.[0].Buffer.Core.Id
let ipcRead = Array.zeroCreate<byte> shmPixels.Length
expectMemOk "read native IPC/socket sliced frame" (readBytes t2Frames.[0].Buffer 0L ipcRead 0 ipcRead.Length)
check "native IPC/socket pixels bit-exact" (ipcRead = shmPixels)
closeAdapter ipcAdapter
MemRegionCap.release shmPoolRegion

// 2B: Legacy Vsock RWL1 Transport feeding the EXACT SAME WaylandAdapter
let vsockPoolRegion = expectMemOk "alloc 4KiB vsock shm region" (allocRegion memBudget 4096L rightsGpuImportRw)
let vsockPixels = Array.init (4 * 4 * 4) (fun i -> byte ((i * 19 + 11) &&& 0xFF))
expectMemOk "write vsock shm pixels" (writeBytes vsockPoolRegion 0L vsockPixels 0 vsockPixels.Length)
let vsockWireMsg = concatBytes [|
    mkWlMsg WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY (mkU32Args [| 2u |])
    mkBindMsg 2u GLOBAL_COMPOSITOR "wl_compositor" VER_COMPOSITOR 3u
    mkBindMsg 2u GLOBAL_SHM "wl_shm" VER_SHM 4u
    mkWlMsg 3u WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| 10u |])
    mkWlMsg 4u WL_SHM_OP_CREATE_POOL (mkU32Args [| 40u; 4096u |])
    mkWlMsg 40u WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| 41u; 0u; 4u; 4u; 16u; WL_SHM_FORMAT_XRGB8888 |])
    mkWlMsg 10u WL_SURFACE_OP_ATTACH (mkU32Args [| 41u; 0u; 0u |])
    mkWlMsg 10u WL_SURFACE_OP_COMMIT [||]
|]
let rwl1Frame =
    match encodeRwl1Wire vsockWireMsg with
    | Some f -> f
    | None -> failwith "encodeRwl1Wire failed"
let rwl1Sess = createRwl1Session { Label = "legacy-vsock"; AccentRgb = 0x2266FFu; ForceSsd = true } 8 65536UL 131072UL true (RWL1_HEADER_SIZE + RWL1_MAX_PAYLOAD)
let vsockQt = createQueuedTransport (fun _ -> None) (fun pid -> if pid = 40u then Some vsockPoolRegion else None)
let vsockAdapter = createAdapter t2Comp vsockQt.Transport
let feedRes =
    rwl1FeedOrdered rwl1Sess rwl1Frame 0 rwl1Frame.Length (fun frame ->
        match frame with
        | Rwl1Wire wireBytes ->
            enqueueInbound vsockQt wireBytes
            match pumpTransport vsockAdapter with
            | Result.Ok _ -> Result.Ok ()
            | Result.Error e -> Result.Error e
        | _ -> Result.Ok ())
check "Legacy vsock RWL1 -> WaylandAdapter succeeded" (feedRes = Rwl1FeedOk)
checkEq "Legacy vsock delivered frame 2 with 0 copies" vsockPoolRegion.Core.Id t2Frames.[1].Buffer.Core.Id
closeAdapter vsockAdapter
MemRegionCap.release vsockPoolRegion
revokeCompositor t2Comp
checkEq "Part 2 budget clean (0 leaked bytes)" 0L memBudget.CurrentBytes

// ============================================================================
// PART 3: FULL VIRTIO-GPU 1.2 PCI + CONTEXT_INIT + RESOURCE_BLOB SHM CAP64 BAR
//         + VENUS (capset=4) + CROSS-DOMAIN (capset=5) + ATTENUATED VENUS-ONLY
//         GpuCap REJECTING VIRGL!
// ============================================================================
printfn "--- Part 3: VirtIO-GPU 1.2 PCI + RESOURCE_BLOB SHM BAR + Venus + Cross-Domain ---"

let vmRamBytes = 256 * 1024
let vmSpace, mockHost = expectHvOk "create mock VmSpace" (createMockVmSpace 7 vmRamBytes memBudget)
let dmaView = expectHvOk "attenuate DmaViewCap" (attenuateDmaView vmSpace (guestPA 0L) (int64 vmRamBytes * 1L<bytes>) dmaReadWrite None)
let shmBaseGpa = guestPA 0x200000000L
let shmWindowBytes = 256L * 1024L
let shmWindow = expectHvOk "attenuate ShmWindowCap 256KiB" (attenuateShmWindow vmSpace 4 shmBaseGpa (shmWindowBytes * 1L<bytes>))
let irqCfg = expectHvOk "attenuate MSI-X vector 0" (attenuateIrq vmSpace 0)
let irqCtrlQ = expectHvOk "attenuate MSI-X vector 1" (attenuateIrq vmSpace 1)
let slotCap = expectHvOk "create PciSlotCap for virtio-gpu" (createPciSlotCap 3 { Bus = 0; Device = 3; Function = 0 } inertPciTrapPort dmaView (Some shmWindow) irqCfg)

// Create root GpuCap (all capsets) and attenuate into a Venus+CrossDomain-only compartment (NO VirGL!)
let rootGpuCap = expectHvOk "create root GpuCap (all capsets)" (HvGpuVenus.createGpuCap memBudget capsetsAll 32 16)
let venusOnlyCompCap = expectHvOk "attenuate GpuCap to Venus+CrossDomain ONLY (VirGL disabled!)" (HvGpuVenus.attenuateGpuCap rootGpuCap (1024L * 1024L) capsetsVenusAndCrossOnly 16 8)

// Verify non-monotonic re-enabling of VirGL is rejected!
match HvGpuVenus.attenuateGpuCap venusOnlyCompCap (512L * 1024L) capsetsAll 8 4 with
| HvCapResult.Err HvCapError.NonMonotonicAttenuation -> check "re-enabling VirGL via attenuation rejected" true
| other -> check (sprintf "re-enabling VirGL rejected (got %A)" other) false

// Wire end-to-end Root Compositor -> Nested Compositor -> VirtIO-GPU Cross-Domain!
let mutable pciScanoutFrames = ResizeArray<CommittedSurfaceFrame>()
let pciRootComp = expectCompOk "create PCI root compositor" (createRootCompositor rootPolicy (fun f -> pciScanoutFrames.Add f) (fun _ -> ()))
let pciOuterSurf, _pciOuterHost = expectCompOk "mint PCI outer surface" (createSurface pciRootComp)
let pciNested = expectCompOk "create PCI nested compositor (ForcedBadge=venus-guest)" (createNestedCompositor pciOuterSurf {
    MaxSurfaces = 4; MaxPixels = 1920L * 1080L; ForcedBadge = Some "venus-guest"; AllowOverlays = false
})

// Pluggable Venus host executor hook: validates SPIR-V & renders a deterministic
// GPU gradient directly into the guest's Venus RESOURCE_BLOB (resId = 100)!
let mutable venusHostExecCalls = 0
let venusHook : VenusSubmitHook =
    fun _ctxId _payload resolveByRes _resolveByBlob ->
        venusHostExecCalls <- venusHostExecCalls + 1
        match resolveByRes 100u with
        | None -> Result.Error "missing_venus_target_blob"
        | Some targetRegion ->
            let pixels = Array.zeroCreate<byte> (16 * 16 * 4)
            for y = 0 to 15 do
                for x = 0 to 15 do
                    let off = (y * 16 + x) * 4
                    pixels.[off] <- byte (x * 16)       // R
                    pixels.[off + 1] <- byte (y * 16)   // G
                    pixels.[off + 2] <- 0xCCuy          // B
                    pixels.[off + 3] <- 0xFFuy          // A
            match writeBytes targetRegion 0L pixels 0 pixels.Length with
            | MemResult.Ok () -> Result.Ok 1
            | MemResult.Err _ -> Result.Error "write_failed"

let gpuState = expectHvOk "create VirtioGpuState (Venus+CrossDomain only)" (HvGpuVenus.createGpuState venusOnlyCompCap (Some pciNested.ChildCompositor) None (Some venusHook))
let gpuPci = expectHvOk "attach virtio-gpu to PciSlotCap with SHM BAR64" (HvGpuVenus.attachVirtioGpuToSlot gpuState slotCap [| irqCfg; irqCtrlQ |] 0xFE000000L)

// Verify OASIS VirtIO 1.2 PCI IDs + Capability Chain (including SHM cap64 on BAR4!)
checkEq "PCI Vendor 0x1AF4" 0x1AF4UL (configRead gpuPci 0x00 2)
checkEq "PCI Modern virtio-gpu Device ID 0x1050" 0x1050UL (configRead gpuPci 0x02 2)
let caps = parseCapabilityChain (fun o s -> configRead gpuPci o s)
check "PCI capability chain includes MSI-X" (caps |> List.exists (function MsixCap _ -> true | _ -> false))
check "PCI capability chain includes SHM cap64 BAR4 256KiB" (caps |> List.exists (function VirtioShmCap64 (_, 4uy, 0uy, 0L, len) when len = shmWindowBytes -> true | _ -> false))

// Verify Device Features strictly advertise CONTEXT_INIT + RESOURCE_BLOB + RESOURCE_UUID and DO NOT advertise VIRGL!
bar0Write gpuPci 0x00 4 0UL
let featsLo = bar0Read gpuPci 0x04 4
check "VIRTIO_GPU_F_VIRGL NOT advertised on Venus-only GpuCap!" ((featsLo &&& VIRTIO_GPU_F_VIRGL) = 0UL)
check "VIRTIO_GPU_F_RESOURCE_UUID advertised" ((featsLo &&& VIRTIO_GPU_F_RESOURCE_UUID) <> 0UL)
check "VIRTIO_GPU_F_RESOURCE_BLOB advertised" ((featsLo &&& VIRTIO_GPU_F_RESOURCE_BLOB) <> 0UL)
check "VIRTIO_GPU_F_CONTEXT_INIT advertised" ((featsLo &&& VIRTIO_GPU_F_CONTEXT_INIT) <> 0UL)
checkEq "device config num_capsets = 2 (Venus + CrossDomain only)" 2UL (bar0Read gpuPci (BAR0_DEVICE_CFG_OFFSET + 12) 4)

// Attempting to negotiate VIRTIO_GPU_F_VIRGL fails FEATURES_OK!
let descGpa = 0x1000UL
let availGpa = 0x2000UL
let usedGpa = 0x3000UL
let reqBufGpa = 0x8000UL
let respBufGpa = 0x10000UL
let badStatus = setupVirtioGpuPciDriver gpuPci (VIRTIO_F_VERSION_1 ||| VIRTIO_GPU_F_VIRGL) 64 descGpa availGpa usedGpa
check "negotiating disallowed VIRTIO_GPU_F_VIRGL fails FEATURES_OK" ((int badStatus &&& VIRTIO_STATUS_FEATURES_OK) = 0)

// Valid feature negotiation succeeds!
let goodFeats = VIRTIO_F_VERSION_1 ||| VIRTIO_GPU_F_RESOURCE_UUID ||| VIRTIO_GPU_F_RESOURCE_BLOB ||| VIRTIO_GPU_F_CONTEXT_INIT
let okStatus = setupVirtioGpuPciDriver gpuPci goodFeats 64 descGpa availGpa usedGpa
check "valid Venus+CrossDomain feature negotiation reaches DRIVER_OK" ((int okStatus &&& VIRTIO_STATUS_DRIVER_OK) <> 0)

// Helper: execute a virtio-gpu controlq command strictly over split-virtqueue + BAR0 doorbell!
let mutable nextDescPair = 0
let sendCtrlCmd (cmdBytes: byte[]) : byte[] =
    let ram = mockHost.Ram
    let reqOff = int reqBufGpa
    let respOff = int respBufGpa
    Array.blit cmdBytes 0 ram reqOff cmdBytes.Length
    Array.Clear(ram, respOff, 2048)
    let d0 = (nextDescPair * 2) &&& 63
    let d1 = (d0 + 1) &&& 63
    nextDescPair <- nextDescPair + 1
    writeDesc ram (int descGpa) d0 reqBufGpa (uint32 cmdBytes.Length) VRING_DESC_F_NEXT (uint16 d1)
    writeDesc ram (int descGpa) d1 respBufGpa 2048u VRING_DESC_F_WRITE 0us
    let usedBefore = int (readUsedIdx ram (int usedGpa))
    pushAvail ram (int availGpa) 64 (uint16 d0)
    // Ring BAR0 queue 0 doorbell!
    bar0Write gpuPci BAR0_NOTIFY_OFFSET 2 0UL
    let usedAfter = int (readUsedIdx ram (int usedGpa))
    if usedAfter <> usedBefore + 1 then failwithf "controlq used idx did not advance (%d -> %d)" usedBefore usedAfter
    let written = int (readUsedLen ram (int usedGpa) 64 usedBefore)
    Array.sub ram respOff written

// 1. Verify capset discovery & VirGL rejection over PCI controlq!
let ci0 = sendCtrlCmd (encodeGetCapsetInfo 0u)
let ci1 = sendCtrlCmd (encodeGetCapsetInfo 1u)
let ci2 = sendCtrlCmd (encodeGetCapsetInfo 2u)
checkEq "capset[0] = Venus (4)" VIRTIO_GPU_CAPSET_VENUS (rdU32 ci0 24)
checkEq "capset[1] = CrossDomain (5)" VIRTIO_GPU_CAPSET_CROSS_DOMAIN (rdU32 ci1 24)
checkEq "capset[2] out of range rejected" (uint32 VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER) (rdU32 ci2 0)

let getVirglResp = sendCtrlCmd (encodeGetCapset VIRTIO_GPU_CAPSET_VIRGL2 2u)
checkEq "GET_CAPSET(VirGL2) rejected on Venus-only GpuCap" (uint32 VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER) (rdU32 getVirglResp 0)
let getVenusResp = sendCtrlCmd (encodeGetCapset VIRTIO_GPU_CAPSET_VENUS 1u)
checkEq "GET_CAPSET(Venus) succeeds" (uint32 VIRTIO_GPU_RESP_OK_CAPSET) (rdU32 getVenusResp 0)
let getCrossResp = sendCtrlCmd (encodeGetCapset VIRTIO_GPU_CAPSET_CROSS_DOMAIN 1u)
checkEq "GET_CAPSET(CrossDomain) succeeds" (uint32 VIRTIO_GPU_RESP_OK_CAPSET) (rdU32 getCrossResp 0)

let ctxVirglResp = sendCtrlCmd (encodeCtxCreate 99u VIRTIO_GPU_CAPSET_VIRGL2 "bad-virgl")
checkEq "CMD_CTX_CREATE(VirGL2) rejected on Venus-only GpuCap" (uint32 VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER) (rdU32 ctxVirglResp 0)
check "VirGL rejections recorded (>= 2)" (gpuState.VirglRejections >= 2L)

// 2. Create RESOURCE_BLOBs: res 100 (Venus render target), res 200 (query ring), res 201 (channel ring)
let blobFlags = VIRTIO_GPU_BLOB_FLAG_USE_MAPPABLE ||| VIRTIO_GPU_BLOB_FLAG_USE_SHAREABLE ||| VIRTIO_GPU_BLOB_FLAG_USE_CROSS_DEVICE
let cb100 = sendCtrlCmd (encodeResourceCreateBlob 100u VIRTIO_GPU_BLOB_MEM_HOST3D blobFlags 1000UL 4096UL 1UL)
checkEq "CMD_RESOURCE_CREATE_BLOB(100) OK + fence echoed" (uint32 VIRTIO_GPU_RESP_OK_NODATA) (rdU32 cb100 0)
checkEq "fence id 1 echoed in ctrl hdr" 1u (rdU32 cb100 8)
let cb200 = sendCtrlCmd (encodeResourceCreateBlob 200u VIRTIO_GPU_BLOB_MEM_HOST3D blobFlags 2000UL 4096UL 0UL)
let cb201 = sendCtrlCmd (encodeResourceCreateBlob 201u VIRTIO_GPU_BLOB_MEM_HOST3D blobFlags 2001UL 16384UL 0UL)
checkEq "CMD_RESOURCE_CREATE_BLOB(200) OK" (uint32 VIRTIO_GPU_RESP_OK_NODATA) (rdU32 cb200 0)
checkEq "CMD_RESOURCE_CREATE_BLOB(201) OK" (uint32 VIRTIO_GPU_RESP_OK_NODATA) (rdU32 cb201 0)

let uuidResp = sendCtrlCmd (encodeResourceAssignUuid 100u)
checkEq "CMD_RESOURCE_ASSIGN_UUID(100) OK" (uint32 VIRTIO_GPU_RESP_OK_RESOURCE_UUID) (rdU32 uuidResp 0)

// 3. Map & Unmap RESOURCE_BLOB straight into PCI SHM cap64 BAR4/5 via ShmWindowCap!
let mapResp = sendCtrlCmd (encodeResourceMapBlob 100u 0x1000UL 2UL)
checkEq "CMD_RESOURCE_MAP_BLOB(100) -> RESP_OK_MAP_INFO" (uint32 VIRTIO_GPU_RESP_OK_MAP_INFO) (rdU32 mapResp 0)
checkEq "MAP_INFO cached=1" VIRTIO_GPU_MAP_CACHE_CACHED (rdU32 mapResp 24)
checkEq "ShmWindowCap has 1 active mapping (4KiB)" 1 (shmActiveMappings shmWindow)
checkEq "MockVmSpace mapped 1 host GPU page into EPT SHM BAR" 1 mockHost.ShmPages.Count

// Overlap map rejected
let mapOverlapResp = sendCtrlCmd (encodeResourceMapBlob 200u 0x1000UL 0UL)
checkEq "overlapping MAP_BLOB rejected" (uint32 VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER) (rdU32 mapOverlapResp 0)

// Unmap blob atomically!
let unmapResp = sendCtrlCmd (encodeResourceUnmapBlob 100u 3UL)
checkEq "CMD_RESOURCE_UNMAP_BLOB(100) OK" (uint32 VIRTIO_GPU_RESP_OK_NODATA) (rdU32 unmapResp 0)
checkEq "ShmWindowCap has 0 active mappings after UNMAP_BLOB" 0 (shmActiveMappings shmWindow)
checkEq "MockVmSpace atomically unmapped SHM BAR page" 0 mockHost.ShmPages.Count

// Re-map blob at offset 0x2000 for coherent Venus + cross-domain inspection!
let mapAgainResp = sendCtrlCmd (encodeResourceMapBlob 100u 0x2000UL 0UL)
checkEq "re-map blob 100 at 0x2000 OK" (uint32 VIRTIO_GPU_RESP_OK_MAP_INFO) (rdU32 mapAgainResp 0)

// 4. Create Venus (capset=4) & Cross-Domain (capset=5) contexts via CMD_CTX_CREATE!
let ctxVenusResp = sendCtrlCmd (encodeCtxCreate 1u VIRTIO_GPU_CAPSET_VENUS "venus-vk")
let ctxCrossResp = sendCtrlCmd (encodeCtxCreate 2u VIRTIO_GPU_CAPSET_CROSS_DOMAIN "cross-wl")
checkEq "CMD_CTX_CREATE(ctx=1, Venus) OK" (uint32 VIRTIO_GPU_RESP_OK_NODATA) (rdU32 ctxVenusResp 0)
checkEq "CMD_CTX_CREATE(ctx=2, CrossDomain) OK" (uint32 VIRTIO_GPU_RESP_OK_NODATA) (rdU32 ctxCrossResp 0)
checkEq "attach blob 100 to Venus ctx" (uint32 VIRTIO_GPU_RESP_OK_NODATA) (rdU32 (sendCtrlCmd (encodeCtxAttachResource 1u 100u)) 0)
checkEq "attach blob 100 to CrossDomain ctx" (uint32 VIRTIO_GPU_RESP_OK_NODATA) (rdU32 (sendCtrlCmd (encodeCtxAttachResource 2u 100u)) 0)

// 5. Submit valid Venus command stream (vkCreateInstance + vkCreateShaderModule with valid SPIR-V magic 0x07230203)
let mkVenusCreateInstance () =
    let p = Array.zeroCreate<byte> 28
    wrU32 p 0 0u   // VkCmd.CreateInstance
    wrU32 p 4 0u
    wrU32 p 8 28u
    wrU32 p 12 1u  // instanceId lo
    wrU32 p 20 (1u <<< 22)
    wrU32 p 24 VENUS_WIRE_PROTOCOL_VERSION
    p

let mkVenusShaderModule (magic: uint32) =
    let wordCount = 5
    let total = 12 + 24 + wordCount * 4
    let p = Array.zeroCreate<byte> total
    wrU32 p 0 VENUS_VK_CMD_CREATE_SHADER_MODULE
    wrU32 p 4 0u
    wrU32 p 8 (uint32 total)
    wrU32 p (12 + 20) (uint32 wordCount)
    wrU32 p (12 + 24) magic
    p

// Corrupt SPIR-V magic rejected fail-closed!
let badVenusResp = sendCtrlCmd (encodeSubmit3d 1u 10UL (mkVenusShaderModule 0xDEADBEEFu))
checkEq "corrupt SPIR-V magic in Venus SUBMIT_3D rejected" (uint32 VIRTIO_GPU_RESP_ERR_INVALID_PARAMETER) (rdU32 badVenusResp 0)

// Valid Venus submit executes & renders into RESOURCE_BLOB 100!
let goodVenusPayload = concatBytes [| mkVenusCreateInstance (); mkVenusShaderModule VENUS_SPIRV_MAGIC |]
let goodVenusResp = sendCtrlCmd (encodeSubmit3d 1u 11UL goodVenusPayload)
checkEq "valid Venus SUBMIT_3D OK" (uint32 VIRTIO_GPU_RESP_OK_NODATA) (rdU32 goodVenusResp 0)
checkEq "Venus host hook executed 1 time" 1 venusHostExecCalls
checkEq "Venus validated 2 packets" 2L gpuState.VenusPacketsValidated

// 6. Cross-Domain (capset=5) presents THAT EXACT Venus RESOURCE_BLOB (resId=100) via WaylandAdapter -> NestedCompositor -> Root Scanout with 0 PIXEL COPIES!
let cdInit = sendCtrlCmd (encodeSubmit3d 2u 12UL (encodeInitCmd 200u 201u))
checkEq "CrossDomain INIT over PCI controlq OK" (uint32 VIRTIO_GPU_RESP_OK_NODATA) (rdU32 cdInit 0)

let guestWlFull = concatBytes [|
    mkWlMsg WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY (mkU32Args [| 2u |])
    mkBindMsg 2u GLOBAL_COMPOSITOR "wl_compositor" VER_COMPOSITOR 3u
    mkBindMsg 2u GLOBAL_XDG_WM_BASE "xdg_wm_base" VER_XDG_WM_BASE 4u
    mkBindMsg 2u GLOBAL_LINUX_DMABUF "zwp_linux_dmabuf_v1" VER_LINUX_DMABUF 5u
    mkWlMsg 3u WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| 10u |])
    mkWlMsg 4u XDG_WM_BASE_OP_GET_XDG_SURFACE (mkU32Args [| 11u; 10u |])
    mkWlMsg 11u XDG_SURFACE_OP_GET_TOPLEVEL (mkU32Args [| 12u |])
    mkWlMsg 12u XDG_TOPLEVEL_OP_SET_TITLE (wlStrBytes "venus-vulkan-cube")
    mkWlMsg 10u WL_SURFACE_OP_COMMIT [||]
    mkWlMsg 5u ZWP_LINUX_DMABUF_OP_CREATE_PARAMS (mkU32Args [| 20u |])
    mkWlMsg 20u ZWP_LINUX_BUFFER_PARAMS_OP_ADD (mkU32Args [| 0u; 0u; 64u; 0u; 0u; 100u |])
    mkWlMsg 20u ZWP_LINUX_BUFFER_PARAMS_OP_CREATE_IMMED (mkU32Args [| 21u; 16u; 16u; DRM_FORMAT_ABGR8888; 0u |])
    mkWlMsg 10u WL_SURFACE_OP_ATTACH (mkU32Args [| 21u; 0u; 0u |])
    mkWlMsg 10u WL_SURFACE_OP_DAMAGE_BUFFER (mkU32Args [| 0u; 0u; 16u; 16u |])
    mkWlMsg 10u WL_SURFACE_OP_COMMIT [||]
|]
let cdSend = sendCtrlCmd (encodeSubmit3d 2u 13UL (encodeSendCmd [| 100u |] guestWlFull))
checkEq "CrossDomain SEND (Wayland + Venus blob 100) over PCI controlq OK" (uint32 VIRTIO_GPU_RESP_OK_NODATA) (rdU32 cdSend 0)

checkEq "Root scanout received 1 end-to-end Venus+CrossDomain frame!" 1 pciScanoutFrames.Count
let endToEndFrame = pciScanoutFrames.[0]
let venusBlobRegion =
    match HvGpuVenus.resolveBlobRegion gpuState 100u with
    | Some r -> r
    | None -> failwith "blob 100 missing"
checkEq "END-TO-END ZERO-COPY PROOF (Venus RESOURCE_BLOB 100 -> CrossDomain -> WaylandAdapter -> NestedCompositor -> Root Scanout): exact same MemRegionCore.Id (0 pixel copies!)" venusBlobRegion.Core.Id endToEndFrame.Buffer.Core.Id
checkEq "End-to-end frame enforced ForcedBadge = venus-guest" "venus-guest" endToEndFrame.Meta.AppId
checkEq "End-to-end frame title = venus-vulkan-cube" "venus-vulkan-cube" endToEndFrame.Meta.Title

// Verify exact Venus-rendered gradient pixels straight at Root Scanout!
let scanoutPx = Array.zeroCreate<byte> (16 * 16 * 4)
expectMemOk "root scanout reads Venus gradient directly from zero-copy MemRegionCap" (readBytes endToEndFrame.Buffer 0L scanoutPx 0 scanoutPx.Length)
let mutable gradMismatch = 0
for y = 0 to 15 do
    for x = 0 to 15 do
        let off = (y * 16 + x) * 4
        if scanoutPx.[off] <> byte (x * 16) || scanoutPx.[off + 1] <> byte (y * 16) || scanoutPx.[off + 2] <> 0xCCuy || scanoutPx.[off + 3] <> 0xFFuy then
            gradMismatch <- gradMismatch + 1
checkEq "Root scanout Venus gradient pixel mismatches = 0/256" 0 gradMismatch
check "MSI-X vector 1 delivered interrupts for controlq" (mockHost.IrqCounts.[1] >= 10)

// 7. Live revocation teardown of GpuCap + PciSlotCap + Root Compositor -> 0 leaks!
revokeGpuCap venusOnlyCompCap
revokeCompositor pciRootComp
pciSlotRevoke slotCap
checkEq "SHM BAR unmapped atomically on revocation (0 mappings)" 0 (shmActiveMappings shmWindow)
checkEq "MockVmSpace SHM pages = 0 after revocation" 0 mockHost.ShmPages.Count
checkEq "ZERO leaked refs across entire stack: memBudget.CurrentBytes = 0" 0L memBudget.CurrentBytes
checkEq "ZERO leaked backings across entire stack: freeCount = allocCount" allocCount freeCount

printfn "======================================================================"
printfn "HV-VENUS-CROSS-COMP & Recursive Compositor Litmus #5: %d passed, %d failed" passed failed
printfn "  Zero-Copy Metric: 0 pixel copies (exact MemRegionCore.Id end-to-end)"
printfn "  Memory Leaks    : 0 bytes, 0 active refs (%d allocs == %d frees)" allocCount freeCount
printfn "======================================================================"
if failed > 0 then exit 1
