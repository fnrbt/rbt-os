// Host unit tests for the VirGL / 3D render-grant seam (services/graphics/gpu_render_seam.fs).
// Run: dotnet fsi --exec scripts/test_gpu_render_seam.fsx
#load "../services/graphics/gpu_render_seam.fs"
#load "../lib/protocols/Presentation.fs"

open System
open GpuRenderSeam

let check cond msg =
    if not cond then failwithf "FAIL: %s" msg

let texReq w h fmt bind =
    { Target = RENDER_TARGET_TEX2D
      Format = fmt
      Bind = bind
      Width = w
      Height = h
      ByteSize = w * h * 4 }

let bufReq bytes =
    { Target = RENDER_TARGET_BUFFER
      Format = RENDER_FMT_R8_UNORM
      Bind = RENDER_BIND_VERTEX_BUFFER
      Width = bytes
      Height = 1
      ByteSize = bytes }

let uploadReq handle offset length srcBytes stride w h =
    { Handle = handle
      Offset = offset
      Length = length
      SrcBytes = srcBytes
      RowStride = stride
      Width = w
      Height = h }

let presentReq handle offset length stride fmt =
    { Handle = handle
      Offset = offset
      Length = length
      Stride = stride
      Format = fmt }

// Gpu/1 submission descriptors.
let res id target fmt bind w h bytes off up : RenderUser3dResource =
    { ClientResId = id
      Target = target
      Format = fmt
      Bind = bind
      Width = w
      Height = h
      ByteSize = bytes
      UploadOffset = off
      UploadBytes = up }

let tex id fmt bind w h off up = res id RENDER_TARGET_TEX2D fmt bind w h (w * h * 4) off up
let color id key w h = tex id RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW) w h -key 0
let depth id key w h = tex id RENDER_FMT_DEPTH32F RENDER_BIND_DEPTH_STENCIL w h -key 0
let buffer id bind bytes off up = res id RENDER_TARGET_BUFFER RENDER_FMT_R8_UNORM bind bytes 1 bytes off up

// 1. Two independent client slots; cross-client resource ID denied with no side effects.
do
    let t = renderTableCreate 2
    let struct (rc0, h0) = renderCreate t 0 (texReq 32 16 RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW)) 101
    let struct (rc0b, h0Only) = renderCreate t 0 (texReq 32 16 RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW)) 102
    let struct (rc1, h1) = renderCreate t 1 (texReq 32 16 RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW)) 202
    let struct (vrc1, v1) = renderCreate t 1 (bufReq 512) 203
    check (rc0 = RENDER_OK && rc0b = RENDER_OK && rc1 = RENDER_OK && vrc1 = RENDER_OK) "create on independent clients"
    check (renderDeviceId t 0 h0 <> renderDeviceId t 1 h1) "distinct private device IDs even for identical local handle"
    // Advance client 1's slot 0 to a different generation so even slot-0 handle values differ too.
    check (t.LiveResources = 4) "live resource count"

    // Client 1 cannot resolve, upload, present, fence-release, or destroy client 0's unique handle (h0Only).
    let mutable released = 0
    let onRel _ = released <- released + 1
    // v1 occupies slot 1 on client 1 with gen 1, so destroy+recreate on client 0 gives h0Only a generation client 1 never held.
    let struct (rc0c, h0Foreign) =
        if renderDestroy t 0 h0Only onRel = RENDER_OK then
            renderCreate t 0 (texReq 32 16 RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW)) 103
        else struct (RENDER_ERR_BAD_ARG, -1)
    check (rc0c = RENDER_OK && released = 1 && h0Foreign <> v1) "prepare foreign handle on client 0"
    let struct (vrc0, v0) = renderCreate t 0 (bufReq 512) 104
    check (vrc0 = RENDER_OK) "prepare foreign vertex buffer on client 0"
    check (renderDeviceId t 1 h0Foreign = 0) "cross-client deviceId denied"
    check (not (renderCanReuse t 1 h0Foreign)) "cross-client canReuse denied"
    check (renderFenceState t 1 h0Foreign = RENDER_ERR_BAD_HANDLE) "cross-client fenceState denied"
    check (renderBeginUpload t 1 (uploadReq h0Foreign 0 2048 2048 128 32 16) = RENDER_ERR_BAD_HANDLE) "cross-client upload denied"
    check (renderBeginUpload t 1 (uploadReq v0 0 512 512 512 512 1) = RENDER_ERR_BAD_HANDLE) "cross-client vertex upload denied"
    check (renderAcquirePresent t 1 (presentReq h0Foreign 0 2048 128 RENDER_FMT_BGRA8_UNORM) = struct (RENDER_ERR_BAD_HANDLE, 0L)) "cross-client present denied"
    check (renderDestroy t 1 h0Foreign onRel = RENDER_ERR_BAD_HANDLE) "cross-client destroy denied"
    check (released = 1 && t.LiveResources = 5 && t.PendingOps = 0) "cross-client denials had no side effects"
    check (renderBeginUpload t 0 (uploadReq v0 0 512 512 512 512 1) = RENDER_OK && renderEndUpload t 0 v0 = RENDER_OK) "owner can upload the same vertices"
    check (renderDeviceId t 0 h0 > 0 && renderDeviceId t 0 h0Foreign > 0 && renderCanReuse t 0 h0Foreign) "client 0 unaffected by denied cross-client calls"
    // Also verify identical local handle values stay isolated to each client's own backing/device ID.
    let dev0 = renderDeviceId t 0 h0
    let dev1 = renderDeviceId t 1 h1
    check (h0 = h1 && dev0 <> dev1) "same numeric handle resolves independently per connection"
    check (renderCreate t -1 (bufReq 64) 1 = struct (RENDER_ERR_BAD_CLIENT, -1)) "negative client denied"
    check (renderCreate t 2 (bufReq 64) 1 = struct (RENDER_ERR_BAD_CLIENT, -1)) "out-of-range client denied"
    printfn "PASS: 1. two independent client slots (cross-client denied)"

// 2. Stale generation after destroy/recreate denied; slot exhaustion enforced.
do
    let t = renderTableCreate 1
    let mutable released = 0
    let onRel _ = released <- released + 1
    let struct (rc1, h1) = renderCreate t 0 (texReq 8 8 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW) 1
    check (rc1 = RENDER_OK) "initial create"
    let genBefore = t.Clients.[0].Slots.[h1 &&& (RENDER_SLOTS_PER_CLIENT - 1)].Generation
    check (renderDestroy t 0 h1 onRel = RENDER_OK && released = 1) "destroy first handle"
    let genAfterDestroy = t.Clients.[0].Slots.[h1 &&& (RENDER_SLOTS_PER_CLIENT - 1)].Generation
    check (genAfterDestroy = genBefore + 1) "generation incremented on destroy"

    // Stale handle denied before recreate.
    check (renderDestroy t 0 h1 onRel = RENDER_ERR_BAD_HANDLE && released = 1) "double destroy denied"
    check (renderBeginUpload t 0 (uploadReq h1 0 256 256 32 8 8) = RENDER_ERR_BAD_HANDLE) "upload on destroyed handle denied"

    // Recreate reuses slot 0 with strictly higher generation.
    let struct (rc2, h2) = renderCreate t 0 (texReq 8 8 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW) 2
    check (rc2 = RENDER_OK && h2 <> h1) "recreate produces distinct handle"
    check ((h2 &&& (RENDER_SLOTS_PER_CLIENT - 1)) = (h1 &&& (RENDER_SLOTS_PER_CLIENT - 1))) "slot index reused"
    check (t.Clients.[0].Slots.[h2 &&& (RENDER_SLOTS_PER_CLIENT - 1)].Generation > genAfterDestroy) "generation strictly monotonic"
    check (renderDeviceId t 0 h1 = 0 && renderDestroy t 0 h1 onRel = RENDER_ERR_BAD_HANDLE) "stale handle denied after recreate"
    check (renderAcquirePresent t 0 (presentReq h1 0 256 32 RENDER_FMT_BGRA8_UNORM) = struct (RENDER_ERR_BAD_HANDLE, 0L)) "stale present denied"
    check (released = 1 && renderDeviceId t 0 h2 > 0) "recreated handle remains valid"

    // Table full bound.
    for _ = 1 to RENDER_SLOTS_PER_CLIENT - 1 do
        let struct (rc, _) = renderCreate t 0 (bufReq 64) 3
        check (rc = RENDER_OK) "fill remaining slots"
    check (renderCreate t 0 (bufReq 64) 4 = struct (RENDER_ERR_TABLE_FULL, -1)) "table full denied"

    // Exhausted generation permanently retires slot; report GEN_EXHAUSTED when all slots exhausted.
    check (renderDestroy t 0 h2 onRel = RENDER_OK) "free slot 0"
    t.Clients.[0].Slots.[0].Generation <- RENDER_MAX_GENERATION
    check (renderCreate t 0 (bufReq 64) 5 = struct (RENDER_ERR_TABLE_FULL, -1)) "15 live + 1 exhausted denied"
    for i = 0 to RENDER_SLOTS_PER_CLIENT - 1 do
        t.Clients.[0].Slots.[i].Live <- false
        t.Clients.[0].Slots.[i].Generation <- RENDER_MAX_GENERATION
    check (renderCreate t 0 (bufReq 64) 5 = struct (RENDER_ERR_GEN_EXHAUSTED, -1)) "all slots exhausted denied"
    printfn "PASS: 2. stale generation after destroy/recreate denied"

// 3. Out-of-bounds upload / invalid format / oversized dimensions / bad bind denied with no side effects.
do
    let t = renderTableCreate 1
    let struct (_, tex) = renderCreate t 0 (texReq 16 12 RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW)) 10
    let struct (_, vbuf) = renderCreate t 0 (bufReq 256) 11
    let live0 = t.LiveResources
    let dev0 = t.NextDeviceId
    let fence0 = t.NextFence
    let dma0 = t.PendingOps

    // Invalid formats / binds / dimensions / sizes on create.
    check (renderCreate t 0 (texReq 16 16 0 RENDER_BIND_SAMPLER_VIEW) 1 = struct (RENDER_ERR_BAD_FORMAT, -1)) "format 0 denied"
    check (renderCreate t 0 (texReq 16 16 99 RENDER_BIND_SAMPLER_VIEW) 1 = struct (RENDER_ERR_BAD_FORMAT, -1)) "unknown format denied"
    check (renderCreate t 0 (texReq 16 16 RENDER_FMT_R8_UNORM RENDER_BIND_SAMPLER_VIEW) 1 = struct (RENDER_ERR_BAD_FORMAT, -1)) "R8 tex2d denied"
    check (renderCreate t 0 { bufReq 64 with Format = RENDER_FMT_BGRA8_UNORM } 1 = struct (RENDER_ERR_BAD_FORMAT, -1)) "BGRA buffer denied"
    check (renderCreate t 0 (texReq 16 16 RENDER_FMT_BGRA8_UNORM 0) 1 = struct (RENDER_ERR_BAD_BIND, -1)) "zero bind denied"
    check (renderCreate t 0 (texReq 16 16 RENDER_FMT_BGRA8_UNORM 0x80000) 1 = struct (RENDER_ERR_BAD_BIND, -1)) "unknown bind bit denied"
    check (renderCreate t 0 (texReq 16 16 RENDER_FMT_BGRA8_UNORM RENDER_BIND_VERTEX_BUFFER) 1 = struct (RENDER_ERR_BAD_BIND, -1)) "tex2d vertex bind denied"
    check (renderCreate t 0 { bufReq 64 with Bind = RENDER_BIND_SAMPLER_VIEW } 1 = struct (RENDER_ERR_BAD_BIND, -1)) "buffer sampler bind denied"
    check (renderCreate t 0 (texReq 0 16 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW) 1 = struct (RENDER_ERR_BAD_DIMS, -1)) "zero width denied"
    check (renderCreate t 0 (texReq -4 16 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW) 1 = struct (RENDER_ERR_BAD_DIMS, -1)) "negative width denied"
    check (renderCreate t 0 (texReq (RENDER_MAX_WIDTH + 1) 16 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW) 1 = struct (RENDER_ERR_BAD_DIMS, -1)) "oversized width denied"
    check (renderCreate t 0 (texReq 16 (RENDER_MAX_HEIGHT + 1) RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW) 1 = struct (RENDER_ERR_BAD_DIMS, -1)) "oversized height denied"
    check (renderCreate t 0 { texReq 16 16 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW with ByteSize = 100 } 1 = struct (RENDER_ERR_BAD_BOUNDS, -1)) "undersized backing denied"
    check (renderCreate t 0 { texReq 16 16 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW with ByteSize = RENDER_MAX_BYTES + 1 } 1 = struct (RENDER_ERR_BAD_BOUNDS, -1)) "oversized backing denied"
    check (renderCreate t 0 { bufReq 64 with Height = 2 } 1 = struct (RENDER_ERR_BAD_DIMS, -1)) "buffer height != 1 denied"
    check (renderCreate t 0 (bufReq (RENDER_MAX_VERTEX_BYTES + 1)) 1 = struct (RENDER_ERR_BAD_DIMS, -1)) "oversized vertex buffer denied"
    check (renderCreate t 0 { texReq 16 16 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW with Target = 99 } 1 = struct (RENDER_ERR_BAD_ARG, -1)) "unknown target denied"

    // Out-of-bounds / overflow / unaligned upload parameters.
    let texBytes = 16 * 12 * 4
    check (renderBeginUpload t 0 (uploadReq tex -1 64 64 64 16 1) = RENDER_ERR_BAD_BOUNDS) "negative offset denied"
    check (renderBeginUpload t 0 (uploadReq tex 0 0 64 64 16 1) = RENDER_ERR_BAD_BOUNDS) "zero length denied"
    check (renderBeginUpload t 0 (uploadReq tex 0 64 32 64 16 1) = RENDER_ERR_BAD_BOUNDS) "length > srcBytes denied"
    check (renderBeginUpload t 0 (uploadReq tex texBytes 4 4 4 1 1) = RENDER_ERR_BAD_BOUNDS) "offset past end denied"
    check (renderBeginUpload t 0 (uploadReq tex Int32.MaxValue 1 1 4 1 1) = RENDER_ERR_BAD_BOUNDS) "int32 offset+len overflow denied"
    check (renderBeginUpload t 0 (uploadReq tex 0 64 64 62 16 1) = RENDER_ERR_BAD_BOUNDS) "short stride denied"
    check (renderBeginUpload t 0 (uploadReq tex 0 68 68 65 16 1) = RENDER_ERR_BAD_BOUNDS) "unaligned stride denied"
    check (renderBeginUpload t 0 (uploadReq tex 0 texBytes texBytes 0x7FFFFFFC 16 2) = RENDER_ERR_BAD_BOUNDS) "stride*h overflow denied"
    check (renderBeginUpload t 0 (uploadReq tex 0 texBytes texBytes 68 17 1) = RENDER_ERR_BAD_DIMS) "upload width > slot width denied"
    check (renderBeginUpload t 0 (uploadReq tex 0 texBytes texBytes 64 16 13) = RENDER_ERR_BAD_DIMS) "upload height > slot height denied"

    check (renderBeginUpload t 0 (uploadReq vbuf 0 260 260 260 260 1) = RENDER_ERR_BAD_BOUNDS) "vertex upload past end denied"
    check (renderBeginUpload t 0 (uploadReq vbuf 0 256 256 128 128 2) = RENDER_ERR_BAD_DIMS) "vertex upload height != 1 denied"

    // Invalid present parameters.
    check (renderAcquirePresent t 0 (presentReq tex 0 texBytes 64 RENDER_FMT_RGBA8_UNORM) = struct (RENDER_ERR_BAD_FORMAT, 0L)) "present format mismatch denied"
    check (renderAcquirePresent t 0 (presentReq tex 4 texBytes 64 RENDER_FMT_BGRA8_UNORM) = struct (RENDER_ERR_BAD_BOUNDS, 0L)) "present range overflow denied"
    check (renderAcquirePresent t 0 (presentReq tex 0 texBytes 60 RENDER_FMT_BGRA8_UNORM) = struct (RENDER_ERR_BAD_BOUNDS, 0L)) "present short stride denied"
    check (renderAcquirePresent t 0 (presentReq vbuf 0 256 256 RENDER_FMT_R8_UNORM) = struct (RENDER_ERR_BAD_BIND, 0L)) "present vertex buffer denied"

    // Zero side effects verified.
    check (t.LiveResources = live0 && t.NextDeviceId = dev0 && t.NextFence = fence0 && t.PendingOps = dma0) "no side effects from rejected ops"
    check (renderFenceState t 0 tex = RENDER_FENCE_IDLE && renderCanReuse t 0 tex) "target slot untouched"
    printfn "PASS: 3. invalid format / oversized dims / OOB upload / bad present denied with no side effects"

// 4. Acquire/release fence lifecycle: reuse denied while active, allowed once released.
do
    let t = renderTableCreate 1
    let size = 16 * 12 * 4
    let struct (_, tex) = renderCreate t 0 (texReq 16 12 RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SCANOUT)) 30
    let struct (prc, fence1) = renderAcquirePresent t 0 (presentReq tex 0 size 64 RENDER_FMT_BGRA8_UNORM)
    check (prc = RENDER_OK && fence1 > 0L) "acquire present fence"
    check (renderFenceState t 0 tex = RENDER_FENCE_ACQUIRE_ACTIVE && not (renderCanReuse t 0 tex) && t.PendingOps = 1) "acquire fence active"

    // Every mutating/reuse operation denied while acquire fence is active.
    let mutable released = 0
    check (renderBeginUpload t 0 (uploadReq tex 0 size size 64 16 12) = RENDER_ERR_FENCE_BUSY) "upload denied while fence active"
    check (renderEndUpload t 0 tex = RENDER_ERR_BAD_FENCE) "end upload cannot clear a present fence"
    check (renderAcquirePresent t 0 (presentReq tex 0 size 64 RENDER_FMT_BGRA8_UNORM) = struct (RENDER_ERR_FENCE_BUSY, 0L)) "re-present denied while fence active"
    check (renderDestroy t 0 tex (fun _ -> released <- released + 1) = RENDER_ERR_FENCE_BUSY && released = 0) "destroy denied while fence active"

    // Wrong or zero fence cookie rejected without releasing.
    check (renderReleaseFence t 0 tex 0L = RENDER_ERR_BAD_FENCE) "zero fence rejected"
    check (renderReleaseFence t 0 tex (fence1 + 1L) = RENDER_ERR_BAD_FENCE) "mismatched fence rejected"
    check (renderFenceState t 0 tex = RENDER_FENCE_ACQUIRE_ACTIVE && t.PendingOps = 1) "still fenced after bad release"

    // Matching release fence clears state and enables reuse.
    check (renderReleaseFence t 0 tex fence1 = RENDER_OK) "matching release succeeds"
    check (renderFenceState t 0 tex = RENDER_FENCE_RELEASED && renderCanReuse t 0 tex && t.PendingOps = 0) "buffer reusable after release"
    check (renderReleaseFence t 0 tex fence1 = RENDER_ERR_BAD_FENCE) "double release rejected"

    // Reuse via upload -> second acquire fence (strictly newer cookie) -> release -> destroy.
    check (renderBeginUpload t 0 (uploadReq tex 0 size size 64 16 12) = RENDER_OK && t.PendingOps = 1) "upload after release"
    check (renderAcquirePresent t 0 (presentReq tex 0 size 64 RENDER_FMT_BGRA8_UNORM) = struct (RENDER_ERR_FENCE_BUSY, 0L)) "present denied during upload"
    check (renderDestroy t 0 tex (fun _ -> released <- released + 1) = RENDER_ERR_FENCE_BUSY && released = 0) "destroy denied during upload"
    check (renderEndUpload t 0 tex = RENDER_OK && t.PendingOps = 0) "end upload"
    let struct (prc2, fence2) = renderAcquirePresent t 0 (presentReq tex 0 size 64 RENDER_FMT_BGRA8_UNORM)
    check (prc2 = RENDER_OK && fence2 > fence1) "second fence strictly newer"
    check (renderReleaseFence t 0 tex fence1 = RENDER_ERR_BAD_FENCE) "stale fence1 rejected on cycle 2"
    check (renderReleaseFence t 0 tex fence2 = RENDER_OK) "release fence2"
    check (renderDestroy t 0 tex (fun _ -> released <- released + 1) = RENDER_OK && released = 1) "destroy after release"

    // 32-bit wrap skips 0.
    t.NextFence <- 0xFFFFFFFFL
    let struct (_, tex2) = renderCreate t 0 (texReq 4 4 RENDER_FMT_BGRA8_UNORM RENDER_BIND_RENDER_TARGET) 32
    let struct (prcW, fenceW) = renderAcquirePresent t 0 (presentReq tex2 0 64 16 RENDER_FMT_BGRA8_UNORM)
    check (prcW = RENDER_OK && fenceW = 1L) "32-bit fence wrap skips 0"
    printfn "PASS: 4. acquire/release fence lifecycle enforced"

// 5. Peer disconnect retires client 0 (pending DMA + active fence released once) without affecting client 1.
do
    let t = renderTableCreate 2
    let size = 8 * 8 * 4
    let struct (_, c0a) = renderCreate t 0 (texReq 8 8 RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW)) 100
    let struct (_, c0b) = renderCreate t 0 (texReq 8 8 RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW)) 101
    let struct (_, c0c) = renderCreate t 0 (bufReq 256) 102
    let struct (_, c1a) = renderCreate t 1 (texReq 8 8 RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW)) 200
    let struct (_, c1b) = renderCreate t 1 (bufReq 256) 201

    // Destroy c0c before disconnect so it must NOT be released again.
    let preReleased = ResizeArray<int>()
    check (renderDestroy t 0 c0c (fun info -> preReleased.Add(info.BackingRef)) = RENDER_OK) "pre-destroy c0c"
    // Give c0a an active acquire fence and c0b an in-flight upload DMA.
    let struct (prc0, _) = renderAcquirePresent t 0 (presentReq c0a 0 size 32 RENDER_FMT_BGRA8_UNORM)
    check (prc0 = RENDER_OK && renderBeginUpload t 0 (uploadReq c0b 0 size size 32 8 8) = RENDER_OK) "client 0 pending work"
    // Give client 1 an active acquire fence too.
    let struct (prc1, f1) = renderAcquirePresent t 1 (presentReq c1a 0 size 32 RENDER_FMT_BGRA8_UNORM)
    check (prc1 = RENDER_OK && t.LiveResources = 4 && t.PendingOps = 3) "both clients active"

    let retiredRefs = ResizeArray<RenderReleaseInfo>()
    let count = renderRetireClient t 0 (fun info -> retiredRefs.Add(info))
    check (count = 2 && retiredRefs.Count = 2) "retired exactly 2 live client 0 slots"
    check (retiredRefs |> Seq.exists (fun r -> r.BackingRef = 100 && r.HadPendingDma && r.HadActiveFence)) "c0a reported active fence + pending DMA"
    check (retiredRefs |> Seq.exists (fun r -> r.BackingRef = 101 && r.HadPendingDma && not r.HadActiveFence)) "c0b reported pending DMA"
    check (not (retiredRefs |> Seq.exists (fun r -> r.BackingRef = 102))) "c0c not double-released"
    check (t.LiveResources = 2 && t.PendingOps = 1) "only client 1 resources remain live/pending"

    // Second retire is an idempotent no-op.
    let again = renderRetireClient t 0 (fun info -> retiredRefs.Add(info))
    check (again = 0 && retiredRefs.Count = 2) "repeat retire releases nothing"

    // Dead client 0 rejects all new work.
    check (renderCreate t 0 (bufReq 64) 103 = struct (RENDER_ERR_RETIRED, -1)) "retired client create denied"
    check (renderDeviceId t 0 c0a = 0) "retired client handle denied"

    // Reopening slot 0 preserves monotonically bumped generations, so old handles stay dead.
    check (renderResetClient t 0 = RENDER_OK) "reset client 0"
    let struct (rcNew, c0New) = renderCreate t 0 (texReq 8 8 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW) 104
    check (rcNew = RENDER_OK && c0New <> c0a && c0New <> c0b && renderDeviceId t 0 c0a = 0) "old handles stay dead after reset"

    // Sibling client 1 continues uninterrupted.
    check (renderFenceState t 1 c1a = RENDER_FENCE_ACQUIRE_ACTIVE) "client 1 fence intact"
    check (renderReleaseFence t 1 c1a f1 = RENDER_OK) "client 1 fence releases"
    check (renderBeginUpload t 1 (uploadReq c1a 0 size size 32 8 8) = RENDER_OK && renderEndUpload t 1 c1a = RENDER_OK) "client 1 texture upload works"
    check (renderBeginUpload t 1 (uploadReq c1b 0 256 256 256 256 1) = RENDER_OK && renderEndUpload t 1 c1b = RENDER_OK) "client 1 vertex upload works"
    let c1Released = ResizeArray<int>()
    check (renderDestroy t 1 c1a (fun r -> c1Released.Add(r.BackingRef)) = RENDER_OK) "client 1 destroy c1a"
    check (renderDestroy t 1 c1b (fun r -> c1Released.Add(r.BackingRef)) = RENDER_OK) "client 1 destroy c1b"
    check (c1Released.Count = 2 && t.PendingOps = 0 && t.LiveResources = 1) "client 1 released cleanly"
    printfn "PASS: 5. peer disconnect retires client 0 without affecting client 1"

    // 6. DEPTH32F format (VIRGL_FORMAT_Z32_FLOAT = 18), buffer binds, and VirGL3D stream validator/rewriter.
    do
        let t = renderTableCreate 2
        check (renderVirglFormat RENDER_FMT_DEPTH32F = 18) "DEPTH32F maps to VIRGL_FORMAT_Z32_FLOAT = 18"
        check (renderFormatBpp RENDER_FMT_DEPTH32F = 4) "DEPTH32F bpp = 4"
        check (RENDER_MAX_SUBMIT_BYTES = 65504) "multi-page SUBMIT_3D cap = 65504 bytes"

        let depthReq =
            { Target = RENDER_TARGET_TEX2D
              Format = RENDER_FMT_DEPTH32F
              Bind = RENDER_BIND_DEPTH_STENCIL
              Width = 320
              Height = 240
              ByteSize = 320 * 240 * 4 }
        let struct (drc, dh) = renderCreate t 0 depthReq 50
        check (drc = RENDER_OK && dh >= 0) "create DEPTH32F texture"
        check (renderAcquirePresent t 0 (presentReq dh 0 (320 * 240 * 4) (320 * 4) RENDER_FMT_DEPTH32F) = struct (RENDER_ERR_BAD_FORMAT, 0L)) "DEPTH32F cannot be presented"
        check (renderCreate t 0 { depthReq with Bind = RENDER_BIND_DEPTH_STENCIL ||| RENDER_BIND_RENDER_TARGET } 51 = struct (RENDER_ERR_BAD_BIND, -1)) "DEPTH32F rejects RENDER_TARGET bind"
        check (renderCreate t 0 { depthReq with Format = RENDER_FMT_BGRA8_UNORM } 52 = struct (RENDER_ERR_BAD_BIND, -1)) "BGRA8 rejects DEPTH_STENCIL bind"

        let ibReq =
            { Target = RENDER_TARGET_BUFFER
              Format = RENDER_FMT_R8_UNORM
              Bind = RENDER_BIND_INDEX_BUFFER
              Width = 1024
              Height = 1
              ByteSize = 1024 }
        let cbReq =
            { Target = RENDER_TARGET_BUFFER
              Format = RENDER_FMT_R8_UNORM
              Bind = RENDER_BIND_CONSTANT_BUFFER
              Width = 256
              Height = 1
              ByteSize = 256 }
        let struct (irc, _) = renderCreate t 0 ibReq 53
        let struct (crc, _) = renderCreate t 0 cbReq 54
        check (irc = RENDER_OK && crc = RENDER_OK) "create INDEX_BUFFER and CONSTANT_BUFFER"

        // Positive VirGL3D stream with VS/FS, Z32F surface, VBO, IBO, constbuf, UBO, scissor, draw.
        let pkt cmd obj len = cmd ||| (obj <<< 8) ||| (len <<< 16)
        let good =
            [| pkt VIRGL_CCMD_CREATE_OBJECT VIRGL_OBJ_SURFACE 5; 1; 1; 1; 0; 0
               pkt VIRGL_CCMD_CREATE_OBJECT VIRGL_OBJ_SURFACE 5; 2; 2; 18; 0; 0
               pkt VIRGL_CCMD_SET_FRAMEBUFFER_STATE 0 3; 1; 2; 1
               pkt VIRGL_CCMD_SET_VERTEX_BUFFERS 0 3; 32; 0; 3
               pkt VIRGL_CCMD_SET_INDEX_BUFFER 0 3; 4; 2; 0
               pkt VIRGL_CCMD_SET_CONSTANT_BUFFER 0 6; 1; 0; 0x3F800000; 0x3F000000; 0x3F800000; 0x3F800000
               pkt VIRGL_CCMD_SET_UNIFORM_BUFFER 0 5; 0; 0; 0; 16; 5
               pkt VIRGL_CCMD_CREATE_OBJECT VIRGL_OBJ_SHADER 6; 7; 0; 4; 10; 0; 0x54524556
               pkt VIRGL_CCMD_BIND_SHADER 0 2; 7; 0
               pkt VIRGL_CCMD_SET_SCISSOR_STATE 0 3; 0; 0; (320 ||| (240 <<< 16))
               pkt VIRGL_CCMD_DRAW_VBO 0 12; 0; 6; 4; 1; 1; 0; 0; 0; 0; 0; 5; 0 |]
        let resources =
            [| tex 1 RENDER_FMT_BGRA8_UNORM RENDER_BIND_RENDER_TARGET 320 240 0 0
               tex 2 RENDER_FMT_DEPTH32F RENDER_BIND_DEPTH_STENCIL 320 240 0 0
               buffer 3 RENDER_BIND_VERTEX_BUFFER 1024 0 0
               buffer 4 RENDER_BIND_INDEX_BUFFER 1024 0 0
               buffer 5 RENDER_BIND_CONSTANT_BUFFER 256 0 0 |]
        let devIds = [| 101; 102; 103; 104; 105 |]
        let outWords = Array.zeroCreate<int> good.Length
        check (renderValidateAndRewriteStream good resources devIds outWords = RENDER_OK) "valid VirGL3D stream accepted"
        check (good.[2] = 1 && outWords.[2] = 101) "color surface resId rewritten without mutating input"
        check (good.[8] = 2 && outWords.[8] = 102) "depth surface resId rewritten"
        check (good.[19] = 3 && outWords.[19] = 103) "VBO resId rewritten"
        check (good.[21] = 4 && outWords.[21] = 104) "IBO resId rewritten"
        check (good.[36] = 5 && outWords.[36] = 105) "UBO resId rewritten"

        // Stream size bounds (zero words are NOPs).
        let maxWords = RENDER_MAX_SUBMIT_BYTES / 4
        let nops count = renderValidateAndRewriteStream (Array.zeroCreate<int> count) resources devIds (Array.zeroCreate<int> count)
        check (nops maxWords = RENDER_OK) "largest stream accepted"
        check (nops (maxWords + 1) = RENDER_ERR_BAD_BOUNDS) "oversized stream denied"
        check (nops 0 = RENDER_ERR_BAD_BOUNDS) "empty stream denied"

        // Negative VirGL3D stream checks.
        let badOut = Array.zeroCreate<int> 64
        check (renderValidateAndRewriteStream [| 0xFF |] resources devIds badOut = RENDER_ERR_BAD_OPCODE) "unknown opcode denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_CLEAR 0 8; 0 |] resources devIds badOut = RENDER_ERR_BAD_STREAM) "truncated packet denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_CREATE_OBJECT VIRGL_OBJ_SURFACE 5; 1; 999; 1; 0; 0 |] resources devIds badOut = RENDER_ERR_BAD_HANDLE) "unmapped resource ID denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_CREATE_OBJECT VIRGL_OBJ_SURFACE 5; 1; 1; 77; 0; 0 |] resources devIds badOut = RENDER_ERR_BAD_FORMAT) "disallowed surface format denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_CREATE_OBJECT VIRGL_OBJ_SHADER 6; 7; 4; 4; 10; 0; 0 |] resources devIds badOut = RENDER_ERR_BAD_ARG) "non-VS/FS shader stage denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_SET_SCISSOR_STATE 0 3; 0; 100; 50 |] resources devIds badOut = RENDER_ERR_BAD_BOUNDS) "inverted scissor denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_BIND_SHADER 0 2; 99; 0 |] resources devIds badOut = RENDER_ERR_BAD_OBJECT) "unbound shader handle denied"
        printfn "PASS: 6. DEPTH32F (Z32F=18), buffer binds, and VirGL3D validator/rewriter"

// 7. Persistent Gpu/1 attachments and the submission plan.
let planFull table client (rs: RenderUser3dResource[]) uploadLen readback output =
    let slices = Array.create (max 1 rs.Length) -7
    let struct (rc, backed) = renderPlanUser3d table client rs uploadLen readback output slices
    rc, backed, slices
let plan table client rs =
    let rc, _, _ = planFull table client rs 0L -1 -1
    rc
let granted clients =
    let t = renderTableCreate clients
    for c = 0 to clients - 1 do
        check (renderGrantCache t c = RENDER_OK) "grant cache"
    t
let commit table client r device =
    check (plan table client [| r |] = RENDER_OK) "plan before commit"
    check (renderCacheCommit table client r device = RENDER_OK) "commit"

do
    // Keys are the exact negative wire encoding, and nothing else.
    check (renderCacheKey (color 1 1 8 8) = 1 && renderCacheKey (color 1 Int32.MaxValue 8 8) = Int32.MaxValue) "key range"
    let ordinary = { color 1 1 8 8 with UploadOffset = 0 }
    check (renderCacheKey ordinary = 0) "offset 0 is an ordinary resource"
    check (renderCacheKey { ordinary with UploadOffset = Int32.MinValue } = 0) "INT_MIN is no key"
    check (renderCacheKey { color 1 1 8 8 with UploadBytes = 4 } = 0) "an upload is no key"

    // No grant, no persistence.
    let plain = renderTableCreate 1
    check (plan plain 0 [| color 1 5 8 8 |] = RENDER_ERR_BAD_ARG) "ungranted key denied"
    check (renderCacheCommit plain 0 (color 1 5 8 8) 900 <> RENDER_OK && renderCacheLive plain 0 = 0) "ungranted commit denied"
    check (renderCacheRelease plain 0 5 (fun _ -> failwith "released") = RENDER_ERR_BAD_HANDLE) "ungranted release denied"
    check (plan plain 0 [| ordinary |] = RENDER_OK) "ordinary resources need no grant"

    // Isolation: the same key on two clients is two textures.
    let t = granted 2
    commit t 0 (color 1 5 64 32) 900
    check (renderCacheDevice t 0 5 = 900 && renderCacheDevice t 1 5 = 0) "key is private to its client"
    commit t 1 (depth 1 5 16 16) 901
    check (renderCacheDevice t 0 5 = 900 && renderCacheDevice t 1 5 = 901) "same key, separate textures"
    let released = ResizeArray<int>()
    check (renderCacheRelease t 1 6 released.Add = RENDER_ERR_BAD_HANDLE) "unknown key"
    check (renderCacheRelease t 1 0 released.Add = RENDER_ERR_BAD_ARG && renderCacheRelease t 1 -5 released.Add = RENDER_ERR_BAD_ARG) "bad keys"
    check (renderCacheRelease t 2 5 released.Add = RENDER_ERR_BAD_CLIENT && released.Count = 0) "bad client"

    // Reuse takes any client resource ID but only the creating descriptor.
    let same = color 77 5 64 32
    check (plan t 0 [| same |] = RENDER_OK) "reuse under another client resource ID"
    check (plan t 0 [| { same with Format = RENDER_FMT_RGBA8_UNORM } |] = RENDER_ERR_BAD_FORMAT) "reuse with another format"
    check (plan t 0 [| { same with Bind = RENDER_BIND_RENDER_TARGET } |] = RENDER_ERR_BAD_BIND) "reuse with another bind"
    check (plan t 0 [| { same with Width = 32; Height = 64 } |] = RENDER_ERR_BAD_DIMS) "reuse with other dimensions"
    check (plan t 0 [| { same with ByteSize = same.ByteSize + 4 } |] = RENDER_ERR_BAD_BOUNDS) "reuse with another size"
    check (renderCacheCommit t 0 same 902 = RENDER_ERR_BAD_HANDLE && renderCacheDevice t 0 5 = 900) "a live key is never replaced"

    // Only attachments, one descriptor per key, never output or backed.
    let sampled = tex 1 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW 8 8 -9 0
    check (plan t 0 [| sampled |] = RENDER_ERR_BAD_BIND) "color without render target bind"
    check (plan t 0 [| buffer 1 RENDER_BIND_VERTEX_BUFFER 64 -9 0 |] = RENDER_ERR_BAD_ARG) "no buffer leases without the context grant"
    check (plan t 0 [| { ordinary with UploadOffset = Int32.MinValue } |] = RENDER_ERR_BAD_ARG) "INT_MIN denied"
    check (plan t 0 [| color 1 8 8 8; color 2 8 8 8 |] = RENDER_ERR_BAD_HANDLE) "key named twice"
    check (plan t 0 [| color 1 8 8 8; depth 1 9 8 8 |] = RENDER_ERR_BAD_HANDLE) "client resource ID named twice"
    let rcOut, _, _ = planFull t 0 [| same |] 0L -1 0
    let rcRead, _, _ = planFull t 0 [| same |] 0L 0 -1
    check (rcOut = RENDER_ERR_BAD_ARG && rcRead = RENDER_ERR_BAD_ARG) "not exported or read back directly"
    let rcCopy, copyBacked, _ = planFull t 0 [| same; { color 2 1 64 32 with UploadOffset = 0 } |] 0L -1 1
    check (rcCopy = RENDER_OK && copyBacked = 0L) "export by copy to an ordinary target"

    // Planning changes nothing; release frees the key once, and it can be reused.
    check (renderCacheLive t 0 = 1 && renderCacheBytes t 0 = 64L * 32L * 4L) "plans leave the cache alone"
    check (renderCacheRelease t 0 5 released.Add = RENDER_OK && Seq.toList released = [900]) "release"
    check (renderCacheRelease t 0 5 released.Add = RENDER_ERR_BAD_HANDLE && released.Count = 1) "double release"
    check (renderCacheDevice t 0 5 = 0 && renderCacheBytes t 0 = 0L && renderCacheDevice t 1 5 = 901) "released only its own"
    commit t 0 (depth 1 5 8 8) 903

    // Expiry: a retired client's keys are dead at once and block a reset until dropped.
    renderRetireClient t 0 ignore |> ignore
    check (renderCacheDevice t 0 5 = 0 && plan t 0 [| depth 1 5 8 8 |] = RENDER_ERR_RETIRED) "retired keys are dead"
    check (renderResetClient t 0 = RENDER_ERR_BAD_ARG) "no reset while textures remain"
    check (renderCacheDrop t 0 released.Add = 1 && renderCacheDrop t 0 released.Add = 0) "drop once"
    check (Seq.toList released = [900; 903]) "each device texture released exactly once"
    check (renderResetClient t 0 = RENDER_OK && renderCacheDevice t 0 5 = 0) "a new connection inherits nothing"
    check (renderCacheDevice t 1 5 = 901) "sibling unaffected by expiry"
    printfn "PASS: 7. persistent attachment isolation, reuse, release and expiry"

// 8. Persistent quotas.
do
    let t = granted 2
    for key = 1 to RENDER_CACHE_SLOTS do
        commit t 0 (color 1 key 4 4) (1000 + key)
    check (plan t 0 [| color 1 65 4 4 |] = RENDER_ERR_TABLE_FULL) "slot limit"
    check (plan t 0 [| color 1 64 4 4 |] = RENDER_OK) "live keys still work when full"
    check (plan t 1 [| color 1 65 4 4 |] = RENDER_OK) "slots are per client"
    check (renderCacheRelease t 0 7 ignore = RENDER_OK && plan t 0 [| color 1 65 4 4 |] = RENDER_OK) "a release makes room"
    check (plan t 0 [| color 1 65 4 4; depth 2 66 4 4 |] = RENDER_ERR_TABLE_FULL) "new keys are counted together"

    for key = 1 to 3 do
        commit t 1 (color 1 key 4096 4096) (2000 + key)
    check (plan t 1 [| color 1 4 4096 4096 |] = RENDER_OK) "exactly 256 MiB"
    check (plan t 1 [| color 1 4 4096 4096; depth 2 5 1 1 |] = RENDER_ERR_TABLE_FULL) "byte limit within one submission"
    commit t 1 (color 1 4 4096 4096) 2004
    check (plan t 1 [| depth 1 5 1 1 |] = RENDER_ERR_TABLE_FULL) "byte limit"
    check (plan t 1 [| color 1 1 4096 4096; color 2 2 4096 4096 |] = RENDER_OK) "reuse costs nothing"
    printfn "PASS: 8. persistent slot and byte quotas"

// 9. Gpu/1 limits, upload spans and backing.
do
    let t = renderTableCreate 1
    let sampler id w h off up = tex id RENDER_FMT_RGBA8_UNORM RENDER_BIND_SAMPLER_VIEW w h off up
    let rcOf rs uploadLen readback =
        let rc, _, _ = planFull t 0 rs uploadLen readback -1
        rc
    let side = RENDER_GPU1_MAX_SIDE
    let cap = int64 RENDER_GPU1_MAX_BACKED_BYTES
    check (rcOf [| sampler 1 side side 0 (side * side * 4) |] cap -1 = RENDER_OK) "4096x4096 upload"
    check (rcOf [| sampler 1 (side + 1) 1 0 0 |] 0L -1 = RENDER_ERR_BAD_DIMS) "too wide"
    check (rcOf [| sampler 1 1 (side + 1) 0 0 |] 0L -1 = RENDER_ERR_BAD_DIMS) "too high"
    for bind in [RENDER_BIND_VERTEX_BUFFER; RENDER_BIND_INDEX_BUFFER; RENDER_BIND_CONSTANT_BUFFER] do
        let limit = RENDER_GPU1_MAX_BUFFER_BYTES
        check (rcOf [| buffer 1 bind limit 0 limit |] (int64 limit) -1 = RENDER_OK) "4 MiB buffer"
        check (rcOf [| buffer 1 bind (limit + 1) 0 0 |] 0L -1 = RENDER_ERR_BAD_DIMS) "oversized buffer"

    // The desktop path did not grow.
    check (renderValidateCreate (texReq 1025 1 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW) = RENDER_ERR_BAD_DIMS) "desktop width"
    check (renderValidateCreate (bufReq 65537) = RENDER_ERR_BAD_DIMS) "desktop vertices"

    // Spans.
    let small = sampler 1 8 8 0 256
    check (rcOf [| small |] 256L -1 = RENDER_OK) "exact span"
    check (rcOf [| small |] 0L -1 = RENDER_ERR_BAD_ARG) "upload without a grant"
    check (rcOf [| small |] 255L -1 = RENDER_ERR_BAD_BOUNDS) "span past the end"
    check (rcOf [| { small with UploadOffset = 1 } |] 256L -1 = RENDER_ERR_BAD_BOUNDS) "shifted past the end"
    check (rcOf [| { small with UploadOffset = Int32.MaxValue } |] cap -1 = RENDER_ERR_BAD_BOUNDS) "offset overflow"
    check (rcOf [| { small with UploadOffset = -1 } |] 256L -1 = RENDER_ERR_BAD_BOUNDS) "a key with an upload"
    check (rcOf [| { small with UploadBytes = -1 } |] 256L -1 = RENDER_ERR_BAD_BOUNDS) "negative length"
    check (rcOf [| { small with UploadBytes = 252 } |] 256L -1 = RENDER_ERR_BAD_BOUNDS) "partial texture"
    check (rcOf [| { small with UploadBytes = 260 } |] 512L -1 = RENDER_ERR_BAD_BOUNDS) "longer than the resource"
    check (rcOf [| small |] (cap + 1L) -1 = RENDER_ERR_BAD_BOUNDS && rcOf [| small |] -1L -1 = RENDER_ERR_BAD_BOUNDS) "grant size"
    check (rcOf [||] 0L -1 = RENDER_ERR_BAD_ARG) "no resources"
    check (rcOf (Array.init 17 (fun i -> sampler (i + 1) 1 1 0 0)) 0L -1 = RENDER_ERR_BAD_ARG) "too many resources"
    check (rcOf [| small |] 256L 1 = RENDER_ERR_BAD_ARG && rcOf [| small |] 256L -2 = RENDER_ERR_BAD_ARG) "readback index"
    check (rcOf [| { sampler 0 1 1 0 0 with ClientResId = 0 } |] 0L -1 = RENDER_ERR_BAD_HANDLE) "client resource ID 0"

    // Slices are page aligned, and a readback counts against the same limit.
    let rc, backed, slices = planFull t 0 [| small; sampler 2 4 4 0 0; sampler 3 4 4 0 64; sampler 4 33 32 0 0 |] 256L 3 -1
    check (rc = RENDER_OK && slices = [| 0; -1; 4096; 8192 |] && backed = 16384L) "slices"
    check (rcOf [| sampler 1 side side 0 (side * side * 4); sampler 2 1 1 0 4 |] cap -1 = RENDER_ERR_BAD_BOUNDS) "aggregate uploads"
    check (rcOf [| sampler 1 side side 0 0; sampler 2 1 1 0 4 |] 4L 0 = RENDER_ERR_BAD_BOUNDS) "aggregate with readback"
    check (rcOf [| tex 1 RENDER_FMT_DEPTH32F RENDER_BIND_DEPTH_STENCIL 8 8 0 0 |] 0L 0 = RENDER_ERR_BAD_FORMAT) "depth readback"
    printfn "PASS: 9. Gpu/1 limits, upload spans and backing slices"

// 10. The driver's initial clear is a complete stream by its own validator.
do
    for format, buffers in [RENDER_FMT_BGRA8_UNORM, 4; RENDER_FMT_RGBA8_UNORM, 4; RENDER_FMT_RGBA16_FLOAT, 4; RENDER_FMT_DEPTH32F, 1; RENDER_FMT_DEPTH24_STENCIL8, 3] do
        let words = renderInitialClear 42 format
        let out = Array.zeroCreate<int> words.Length
        let bind = if renderIsDepthFormat format then RENDER_BIND_DEPTH_STENCIL else RENDER_BIND_RENDER_TARGET
        check (renderValidateAndRewriteStream words [| tex 42 format bind 8 8 0 0 |] [| 42 |] out = RENDER_OK && out = words) "clear stream"
        let at = Array.findIndex (fun w -> w = (VIRGL_CCMD_CLEAR ||| (8 <<< 16))) words
        check (words.[2] = 42 && words.[3] = renderVirglFormat format) "clear target"
        check (words.[at + 1] = buffers && Array.forall ((=) 0) words.[at + 2 .. at + 8]) "clear to zero"
    printfn "PASS: 10. initial clear streams"

// 11. DEPTH24_STENCIL8 has exactly the rules of DEPTH32F.
do
    let format = RENDER_FMT_DEPTH24_STENCIL8
    check (format = 5 && renderVirglFormat format = 20 && renderFormatBpp format = 4) "D24S8 is format 5, VirGL 20, 4 bytes"
    check (renderIsDepthFormat format && renderIsDepthFormat RENDER_FMT_DEPTH32F) "depth formats"
    check (not (List.exists renderIsDepthFormat [0; RENDER_FMT_BGRA8_UNORM; RENDER_FMT_RGBA8_UNORM; RENDER_FMT_R8_UNORM; RENDER_FMT_RGBA16_FLOAT; 7])) "other formats"
    check (renderFormatBpp 7 = 0 && renderVirglFormat 7 = 0) "format 7 is still unknown"

    // Binds and shape, on both the desktop and Gpu/1 paths.
    for validate in [renderValidateCreate; renderValidateGpu1Create] do
        let create bind = validate (texReq 16 16 format bind)
        check (create RENDER_BIND_DEPTH_STENCIL = RENDER_OK) "D24S8 attachment"
        check (create (RENDER_BIND_DEPTH_STENCIL ||| RENDER_BIND_SAMPLER_VIEW) = RENDER_OK) "sampled D24S8 attachment"
        check (create RENDER_BIND_SAMPLER_VIEW = RENDER_ERR_BAD_BIND) "D24S8 needs the depth bind"
        for bind in [RENDER_BIND_RENDER_TARGET; RENDER_BIND_SCANOUT; RENDER_BIND_VERTEX_BUFFER] do
            check (create (RENDER_BIND_DEPTH_STENCIL ||| bind) = RENDER_ERR_BAD_BIND) "D24S8 with a color or buffer bind"
        check (validate { texReq 16 16 format RENDER_BIND_DEPTH_STENCIL with ByteSize = 16 * 16 * 4 - 1 } = RENDER_ERR_BAD_BOUNDS) "undersized D24S8"
        check (validate { bufReq 64 with Format = format } = RENDER_ERR_BAD_FORMAT) "D24S8 buffer"

    // No presentation or readback.
    let t = granted 1
    let struct (rc, h) = renderCreate t 0 (texReq 16 16 format RENDER_BIND_DEPTH_STENCIL) 1
    check (rc = RENDER_OK) "create D24S8"
    for fmt in [format; RENDER_FMT_BGRA8_UNORM; RENDER_FMT_DEPTH32F] do
        check (renderAcquirePresent t 0 (presentReq h 0 1024 64 fmt) = struct (RENDER_ERR_BAD_FORMAT, 0L)) "D24S8 cannot be presented"
    let transient = tex 1 format RENDER_BIND_DEPTH_STENCIL 8 8 0 0
    let rcRead, _, _ = planFull t 0 [| transient |] 0L 0 -1
    check (plan t 0 [| transient |] = RENDER_OK && rcRead = RENDER_ERR_BAD_FORMAT) "D24S8 readback"

    // Persistence, and no confusion between the two depth formats.
    let stencil = tex 1 format RENDER_BIND_DEPTH_STENCIL 8 8 -5 0
    commit t 0 stencil 900
    check (plan t 0 [| stencil |] = RENDER_OK && renderCacheBytes t 0 = 256L) "D24S8 reuse"
    check (plan t 0 [| depth 1 5 8 8 |] = RENDER_ERR_BAD_FORMAT) "D24S8 key reused as DEPTH32F"
    commit t 0 (depth 1 6 8 8) 901
    check (plan t 0 [| { stencil with UploadOffset = -6 } |] = RENDER_ERR_BAD_FORMAT) "DEPTH32F key reused as D24S8"
    let rcOut, _, _ = planFull t 0 [| stencil |] 0L -1 0
    let rcRead, _, _ = planFull t 0 [| stencil |] 0L 0 -1
    check (rcOut = RENDER_ERR_BAD_ARG && rcRead = RENDER_ERR_BAD_ARG) "persistent D24S8 is neither exported nor read back"
    let released = ResizeArray<int>()
    check (renderCacheRelease t 0 5 released.Add = RENDER_OK && Seq.toList released = [900]) "release D24S8"

    // Surfaces are rewritten; neighboring depth formats stay out.
    let surface fmt = [| VIRGL_CCMD_CREATE_OBJECT ||| (VIRGL_OBJ_SURFACE <<< 8) ||| (5 <<< 16); 1; 7; fmt; 0; 0 |]
    let out = Array.zeroCreate<int> 6
    let target = [| tex 7 format RENDER_BIND_DEPTH_STENCIL 8 8 0 0 |]
    check (renderValidateAndRewriteStream (surface 20) target [| 900 |] out = RENDER_OK && out.[2] = 900 && out.[3] = 20) "D24S8 surface"
    for fmt in [16; 17; 19; 21] do
        check (renderValidateAndRewriteStream (surface fmt) target [| 900 |] out = RENDER_ERR_BAD_FORMAT) "other depth surface formats"
    printfn "PASS: 11. DEPTH24_STENCIL8 attachments"

// 12. RGBA16_FLOAT is a Gpu/1 offscreen color target, optionally sampled, and nothing else.
do
    let format = RENDER_FMT_RGBA16_FLOAT
    check (format = 6 && renderVirglFormat format = 94 && renderFormatBpp format = 8) "RGBA16F is format 6, VirGL 94, 8 bytes"
    let both = RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW
    let hdr id bind w h off up = res id RENDER_TARGET_TEX2D format bind w h (w * h * 8) off up
    let req bind w h bytes : RenderCreateReq =
        { Target = RENDER_TARGET_TEX2D; Format = format; Bind = bind; Width = w; Height = h; ByteSize = bytes }

    // Binds and shape.
    let create bind = renderValidateGpu1Create (req bind 16 16 2048)
    check (create RENDER_BIND_RENDER_TARGET = RENDER_OK && create both = RENDER_OK) "RGBA16F target"
    check (create 0 = RENDER_ERR_BAD_BIND && create RENDER_BIND_SAMPLER_VIEW = RENDER_ERR_BAD_BIND) "RGBA16F needs the target bind"
    for bind in [RENDER_BIND_DEPTH_STENCIL; RENDER_BIND_SCANOUT; RENDER_BIND_VERTEX_BUFFER; RENDER_BIND_INDEX_BUFFER; RENDER_BIND_CONSTANT_BUFFER] do
        check (create (both ||| bind) = RENDER_ERR_BAD_BIND) "RGBA16F with an unsupported bind"
    check (renderValidateGpu1Create { bufReq 64 with Format = format } = RENDER_ERR_BAD_FORMAT) "RGBA16F buffer"
    check (renderValidateCreate (req both 16 16 2048) = RENDER_ERR_BAD_FORMAT) "no RGBA16F on the desktop path"

    // Sizes count 8 bytes per texel.
    let side = RENDER_GPU1_MAX_SIDE
    let limit = RENDER_GPU1_MAX_TEXTURE_BYTES
    check (renderValidateGpu1Create (req both 16 16 2047) = RENDER_ERR_BAD_BOUNDS) "one byte short"
    check (renderValidateGpu1Create (req both 16 16 1024) = RENDER_ERR_BAD_BOUNDS) "4 bytes per texel is too small"
    check (renderValidateGpu1Create (req both side (side / 2) limit) = RENDER_OK) "exactly 64 MiB"
    check (renderValidateGpu1Create (req both side (side / 2 + 1) limit) = RENDER_ERR_BAD_DIMS) "one row over 64 MiB"
    check (renderValidateGpu1Create (req both side side limit) = RENDER_ERR_BAD_DIMS) "4096x4096 is 128 MiB"
    check (renderValidateGpu1Create (req both (side + 1) 1 ((side + 1) * 8)) = RENDER_ERR_BAD_DIMS) "too wide"
    check (renderValidateGpu1Create (req both 16 16 (limit + 1)) = RENDER_ERR_BAD_BOUNDS) "oversized backing"

    // No upload, readback, export or presentation.
    let t = granted 1
    let transient = hdr 1 both 8 8 0 0
    let rc, backed, slices = planFull t 0 [| transient |] 0L -1 -1
    check (rc = RENDER_OK && backed = 0L && slices = [| -1 |]) "transient RGBA16F has no guest backing"
    let rcRead, _, _ = planFull t 0 [| transient |] 0L 0 -1
    let rcOut, _, _ = planFull t 0 [| transient |] 0L -1 0
    let rcUp, _, _ = planFull t 0 [| hdr 1 both 8 8 0 512 |] 512L -1 -1
    check (rcRead = RENDER_ERR_BAD_FORMAT) "RGBA16F readback"
    check (rcOut = RENDER_ERR_BAD_FORMAT) "RGBA16F export"
    check (rcUp = RENDER_ERR_BAD_FORMAT) "RGBA16F upload"
    let ldr = { color 2 1 8 8 with UploadOffset = 0 }
    let rcTone, _, _ = planFull t 0 [| transient; ldr |] 0L -1 1
    let rcToneRead, _, _ = planFull t 0 [| transient; ldr |] 0L 1 -1
    check (rcTone = RENDER_OK && rcToneRead = RENDER_OK) "RGBA16F beside an ordinary output"
    let struct (crc, h) = renderCreateGpu1 t 0 (req both 16 16 2048) 1
    check (crc = RENDER_OK) "create RGBA16F"
    for fmt in [format; RENDER_FMT_BGRA8_UNORM; RENDER_FMT_RGBA8_UNORM] do
        check (renderAcquirePresent t 0 (presentReq h 0 2048 128 fmt) = struct (RENDER_ERR_BAD_FORMAT, 0L)) "RGBA16F cannot be presented"

    // Persistence charges the full size to the unchanged quota.
    let kept key w h = hdr 1 both w h -key 0
    commit t 0 (kept 5 8 8) 900
    check (renderCacheBytes t 0 = 512L && plan t 0 [| kept 5 8 8 |] = RENDER_OK) "RGBA16F reuse"
    check (plan t 0 [| { kept 5 8 8 with Format = RENDER_FMT_RGBA8_UNORM } |] = RENDER_ERR_BAD_FORMAT) "RGBA16F key reused as RGBA8"
    check (renderCacheRelease t 0 5 ignore = RENDER_OK) "release RGBA16F"
    for key = 1 to 4 do
        commit t 0 (kept key side (side / 2)) (1000 + key)
    check (renderCacheBytes t 0 = int64 RENDER_CACHE_MAX_BYTES) "four fill 256 MiB"
    check (plan t 0 [| kept 5 1 1 |] = RENDER_ERR_TABLE_FULL) "byte quota"

    // Surfaces and sampler views only; blits and neighboring formats stay out.
    let out = Array.zeroCreate<int> 22
    let hdrBoth, rgba, hdrTarget, hdrSampled, bgra, buf = 7, 8, 9, 10, 11, 12
    let resources =
        [| hdr hdrBoth both 8 8 0 0
           tex rgba RENDER_FMT_RGBA8_UNORM both 8 8 0 0
           hdr hdrTarget RENDER_BIND_RENDER_TARGET 8 8 0 0
           hdr hdrSampled RENDER_BIND_SAMPLER_VIEW 8 8 0 0 // never planned, still refused here
           tex bgra RENDER_FMT_BGRA8_UNORM both 8 8 0 0
           buffer buf RENDER_BIND_BUFFER_MASK 64 0 0 |]
    let run words = renderValidateAndRewriteStream words resources [| 900; 901; 902; 903; 904; 905 |] out
    let surface id fmt = [| VIRGL_CCMD_CREATE_OBJECT ||| (VIRGL_OBJ_SURFACE <<< 8) ||| (5 <<< 16); 1; id; fmt; 0; 0 |]
    let view id fmt = [| VIRGL_CCMD_CREATE_OBJECT ||| (VIRGL_OBJ_SAMPLER_VIEW <<< 8) ||| (6 <<< 16); 1; id; fmt ||| (2 <<< 24); 0; 0; 0 |]
    check (run (surface hdrBoth 94) = RENDER_OK && out.[2] = 900 && out.[3] = 94) "RGBA16F surface"
    check (run (surface hdrTarget 94) = RENDER_OK && out.[2] = 902) "unsampled RGBA16F surface"
    check (run (view hdrBoth 94) = RENDER_OK && out.[2] = 900) "RGBA16F sampler view"
    for fmt in [93; 95] do
        check (run (surface hdrBoth fmt) = RENDER_ERR_BAD_FORMAT && run (view hdrBoth fmt) = RENDER_ERR_BAD_FORMAT) "neighboring formats"

    // No reinterpretation in either direction.
    for fmt in [1; 2; 18; 20; 64; 67; 134] do
        check (run (surface hdrBoth fmt) = RENDER_ERR_BAD_FORMAT && run (view hdrBoth fmt) = RENDER_ERR_BAD_FORMAT) "RGBA16F viewed as another format"
    for fmt in [100; 104] do
        check (run (view hdrBoth fmt) = RENDER_ERR_BAD_FORMAT) "RGBA16F viewed as sRGB"
    for id in [rgba; bgra; buf] do
        check (run (surface id 94) = RENDER_ERR_BAD_FORMAT && run (view id 94) = RENDER_ERR_BAD_FORMAT) "another format viewed as RGBA16F"
    let shortView id = [| VIRGL_CCMD_CREATE_OBJECT ||| (VIRGL_OBJ_SAMPLER_VIEW <<< 8) ||| (2 <<< 16); 1; id |]
    check (run (shortView hdrBoth) = RENDER_ERR_BAD_FORMAT) "RGBA16F view without a format"

    // Views need the matching binds.
    check (run (view hdrTarget 94) = RENDER_ERR_BAD_BIND) "sampler view without the sampler bind"
    check (run (surface hdrSampled 94) = RENDER_ERR_BAD_BIND) "surface without the target bind"
    check (run (view hdrSampled 94) = RENDER_ERR_BAD_BIND) "sampler view of something other than a target"

    // 8-bit aliases still work.
    check (run (view bgra 100) = RENDER_OK && out.[2] = 904 && run (view rgba 104) = RENDER_OK) "sRGB sampler views"
    check (run (surface rgba 1) = RENDER_OK && run (view bgra 2) = RENDER_OK) "8-bit aliases"

    // Blits and copies: neither the packet's formats nor the resources' own may be RGBA16F.
    check (run (renderImageBlit rgba 67 bgra 1 0 0 0 0 8 8) = RENDER_OK && out.[4] = 904 && out.[13] = 901) "RGBA8 blit"
    check (run (renderImageBlit rgba 94 rgba 67 0 0 0 0 8 8) = RENDER_ERR_BAD_FORMAT) "blit from format 94"
    check (run (renderImageBlit rgba 67 rgba 94 0 0 0 0 8 8) = RENDER_ERR_BAD_FORMAT) "blit to format 94"
    check (run (renderImageBlit hdrBoth 67 rgba 67 0 0 0 0 8 8) = RENDER_ERR_BAD_FORMAT) "blit from a disguised RGBA16F"
    check (run (renderImageBlit rgba 67 hdrBoth 67 0 0 0 0 8 8) = RENDER_ERR_BAD_FORMAT) "blit to a disguised RGBA16F"
    check (run (renderImageBlit hdrBoth 94 hdrBoth 94 0 0 0 0 8 8) = RENDER_ERR_BAD_FORMAT) "blit within RGBA16F"
    let copy dst src = [| VIRGL_CCMD_RESOURCE_COPY_REGION ||| (13 <<< 16); dst; 0; 0; 0; 0; src; 0; 0; 0; 0; 8; 8; 1 |]
    check (run (copy rgba bgra) = RENDER_OK && out.[1] = 901 && out.[6] = 904) "8-bit copy"
    for dst, src in [hdrBoth, rgba; rgba, hdrBoth; hdrBoth, hdrTarget] do
        check (run (copy dst src) = RENDER_ERR_BAD_FORMAT) "copy involving RGBA16F"

    // Never a buffer, and never written inline.
    let vertices id = [| VIRGL_CCMD_SET_VERTEX_BUFFERS ||| (3 <<< 16); 32; 0; id |]
    let indices id = [| VIRGL_CCMD_SET_INDEX_BUFFER ||| (3 <<< 16); id; 2; 0 |]
    let uniforms id = [| VIRGL_CCMD_SET_UNIFORM_BUFFER ||| (5 <<< 16); 0; 0; 0; 16; id |]
    for slot in [vertices; indices; uniforms] do
        check (run (slot buf) = RENDER_OK && run (slot 0) = RENDER_OK) "buffer slot"
        check (run (slot hdrBoth) = RENDER_ERR_BAD_BIND) "RGBA16F in a buffer slot"
    let inlineWrite id = [| VIRGL_CCMD_RESOURCE_INLINE_WRITE ||| (12 <<< 16); id; 0; 0; 0; 0; 0; 0; 0; 1; 1; 1; 0 |]
    check (run (inlineWrite rgba) = RENDER_OK && out.[1] = 901) "8-bit inline write"
    check (run (inlineWrite hdrBoth) = RENDER_ERR_BAD_FORMAT) "RGBA16F inline write"

    // Unknown resources are still reported first.
    for words in [surface 99 94; view 99 94; renderImageBlit 99 94 hdrBoth 94 0 0 0 0 8 8; copy hdrBoth 99; vertices 99; indices 99; uniforms 99; inlineWrite 99] do
        check (run words = RENDER_ERR_BAD_HANDLE) "unknown resource ID"
    printfn "PASS: 12. RGBA16_FLOAT offscreen targets"

// 13. Sizes of NativeRender targets, whether presented or read back.
do
    let side = RENDER_GPU1_MAX_SIDE
    check (renderGpu1TargetBytes 1 1 = 4) "smallest target"
    check (renderGpu1TargetBytes side side = RENDER_GPU1_MAX_TEXTURE_BYTES) "exactly 64 MiB"
    check (renderGpu1TargetBytes 1280 800 = 4096000 && renderGpu1TargetBytes 2688 960 = 10321920) "wide targets"
    for w, h in [side + 1, 1; 1, side + 1; side + 1, side + 1; 0, 1; 1, 0; -1, 1; 1, -1; -1280, -800] do
        check (renderGpu1TargetBytes w h = 0) "extent out of range"
    // As 32-bit products these are 0, 4, 0 and small or negative.
    for w, h in [65536, 65536; Int32.MaxValue, Int32.MaxValue; 0x40000000, 4; 46341, 46341; Int32.MinValue, Int32.MinValue; Int32.MaxValue, 1] do
        check (renderGpu1TargetBytes w h = 0) "overflow"

    // The driver accepts every such target, also for an explicit readback, whose
    // limit is not the 4 MiB of vertex buffers.
    let t = renderTableCreate 1
    for w, h in [1, 1; 1021, 767; 1280, 800; 2688, 960; side, 1; 1, side; side, side] do
        let bytes = renderGpu1TargetBytes w h
        let req = texReq w h RENDER_FMT_BGRA8_UNORM RENDER_BIND_RENDER_TARGET
        check (req.ByteSize = bytes && renderValidateGpu1Create req = RENDER_OK) "target accepted by Gpu/1"
        let target = tex 1 RENDER_FMT_BGRA8_UNORM RENDER_BIND_RENDER_TARGET w h 0 0
        let rc, backed, _ = planFull t 0 [| target |] 0L 0 -1
        check (rc = RENDER_OK && backed = ((int64 bytes + 4095L) &&& ~~~4095L)) "target read back by Gpu/1"
    check (renderGpu1TargetBytes 2688 960 > RENDER_GPU1_MAX_BUFFER_BYTES) "a readback over 4 MiB"

    // The raw desktop path did not grow.
    check (RENDER_MAX_WIDTH = 1024 && RENDER_MAX_HEIGHT = 1024 && RENDER_MAX_BYTES = 4 * 1024 * 1024) "desktop limits"
    for w, h in [1280, 800; 2688, 960] do
        check (renderValidateCreate (texReq w h RENDER_FMT_BGRA8_UNORM RENDER_BIND_RENDER_TARGET) = RENDER_ERR_BAD_DIMS) "wide desktop target"
    printfn "PASS: 13. Gpu/1 target and readback sizes"

// 14. Layered frames: the exact 8 MiB wire limit, with packed application rows.
do
    check (renderSceneBytes 1280 800 1280 800 = 2 * 4096000 + RENDER_SCENE_HEADER) "1280x800 window on a 1280x800 desktop"
    check (renderSceneBytes 1024 768 1024 768 = 2 * 3145728 + RENDER_SCENE_HEADER) "no 4 MiB bin for smaller desktops"
    check (renderSceneBytes 1280 800 1280 838 = RENDER_SCENE_MAX_BYTES) "exactly 8 MiB"
    check (renderSceneBytes 1280 800 1280 839 = 0) "one row over"
    check (renderSceneBytes 2688 960 1 1 = 0) "a base over 8 MiB is always flat"
    for w, h, aw, ah in [0, 800, 1, 1; 1280, 800, 0, 1; 1280, 800, 1, -1; 1280, 800, 4097, 1; 65536, 65536, 1, 1; 1280, 800, 65536, 65536; 4096, 4096, 4096, 4096] do
        check (renderSceneBytes w h aw ah = 0) "invalid scene"

    // The source of an odd-width window may be padded. Its last row must fit too.
    let w, h, stride = 1021, 767, 4096
    check (Presentation.fits (stride * h) stride w h && not (Presentation.fits (stride * h - 1) stride w h)) "padded source"
    check (Presentation.fits (w * 4 * h) (w * 4) w h) "packed source"
    check (not (Presentation.fits (stride * h) (w * 4 - 4) w h)) "stride shorter than a row"
    check (not (Presentation.fits (stride * h) (w * 4 + 1) w h)) "unaligned stride"
    check (not (Presentation.fits Int32.MaxValue 0x7FFFFFFC w h)) "stride overflow"
    let scene = renderSceneBytes 1280 800 w h
    check (scene = 4096000 + RENDER_SCENE_HEADER + 1021 * 767 * 4) "padding is not sent"
    check (Presentation.fits (scene - 4096000 - RENDER_SCENE_HEADER) (w * 4) w h) "the packed rows fill the tail exactly"
    printfn "PASS: 14. layered frame sizes"

// 15. Which of its two spare frames a hosted output sends or enlarges.
do
    let flat = renderGpu1TargetBytes 1280 800
    let need = renderSceneBytes 1280 800 1280 800
    let large = (need + 4095) &&& ~~~4095

    // Flat frames prefer the first spare, need no growth, and wait for both.
    check (renderPickSpare flat true flat true flat = 0 && renderPickSpare flat false flat true flat = 1) "flat frames"
    check (renderGrowSpare flat true flat true flat = -1) "no growth for flat frames"
    check (renderPickSpare flat false flat false flat = -1) "flat backpressure"

    // Lazy growth, one spare at a time. If it fails, a flat frame still goes out.
    check (renderPickSpare need true flat true flat = -1 && renderGrowSpare need true flat true flat = 0) "first scene"
    check (renderPickSpare flat true flat true flat = 0) "flat after a failed growth"
    check (renderPickSpare need true large true flat = 0 && renderGrowSpare need true large true flat = -1) "sent once enlarged"
    check (renderGrowSpare need false large true flat = 1) "the other spare grows while the first is in flight"
    check (renderPickSpare need false large true large = 1 && renderGrowSpare need false large true large = -1) "steady state"

    // The parent holds both: wait, whatever their size, then retry.
    for a in [flat; large] do
        for b in [flat; large] do
            check (renderGrowSpare need false a false b = -1 && renderPickSpare need false a false b = -1) "scene backpressure"
    check (renderPickSpare need true large false flat = 0) "recovered with the large spare"
    check (renderGrowSpare need false large true flat = 1) "recovered with the small spare"
    // The preferred spare comes back too small after the other one was enlarged.
    check (renderPickSpare need true flat true large = 1 && renderGrowSpare need true flat true large = -1) "undersized spare skipped"

    // In every state: use only a free spare that fits, and replace only a free one
    // that does not, when no other would do.
    for firstFree in [false; true] do
        for secondFree in [false; true] do
            for a in [0; flat; need - 1; need; large] do
                for b in [0; flat; need - 1; need; large] do
                    let isFree = [| firstFree; secondFree |]
                    let caps = [| a; b |]
                    let usable i = isFree.[i] && caps.[i] >= need
                    let pick = renderPickSpare need firstFree a secondFree b
                    let grow = renderGrowSpare need firstFree a secondFree b
                    check (if pick < 0 then not (usable 0 || usable 1) else usable pick) "picked spare"
                    check (if grow < 0 then pick >= 0 || not (firstFree || secondFree)
                           else pick < 0 && isFree.[grow] && caps.[grow] < need) "enlarged spare"
    printfn "PASS: 15. spare frame selection, growth and backpressure"

// 16. Delegated render sessions: the decisions shared by a guest desktop and its host.
do
    let limit = Presentation.renderEnvelopeLimit
    let admits expected serial w h length =
        Presentation.renderAdmits expected serial (renderGpu1TargetBytes w h) length
    let lease key serial w h : Presentation.RenderLease =
        { LeaseKey = key; LeaseSerial = serial; LeaseW = w; LeaseH = h; LeaseImage = 1000 + key; LeaseShown = false }
    let keys (leases: Presentation.RenderLease[]) = leases |> Array.map (fun l -> l.LeaseKey) |> Array.toList
    let add leases l =
        let struct (kept, dropped) = Presentation.renderLeaseAdd leases l
        kept, keys dropped
    let finds leases key w h = (Presentation.renderLeaseFind leases key w h).IsSome

    // A window's own lanes grant nothing. Both render halves and a factory do.
    check (Presentation.canCreate Presentation.Grant.Window true 0) "an ordinary window"
    check (not (Presentation.renderGranted 0L 0L true)) "window-only client denied"
    check (not (Presentation.renderGranted 1L 0L true) && not (Presentation.renderGranted 0L 1L true)) "half a channel denied"
    check (not (Presentation.renderGranted 1L 2L false)) "no factory"
    check (Presentation.renderGranted 1L 2L true) "granted"

    // Requests: contiguous serials, valid targets and bounded envelopes.
    check (admits 1 1 640 480 28 && admits 7 7 640 480 limit) "next draw"
    check (not (admits 1 2 640 480 28) && not (admits 2 1 640 480 28)) "gap and replay"
    check (not (admits 0 0 640 480 28) && not (admits -1 -1 640 480 28)) "serials are positive"
    check (not (admits Int32.MaxValue Int32.MaxValue 640 480 28)) "serials do not wrap"
    check (not (admits 1 1 640 480 0) && not (admits 1 1 640 480 -4) && not (admits 1 1 640 480 (limit + 4))) "envelope length"
    for w, h in [0, 480; 640, -1; 4097, 1; 65536, 65536; Int32.MinValue, Int32.MinValue] do
        check (not (admits 1 1 w h 28)) "target size"

    // Keys of one issuer never repeat, whatever the serials do.
    check (Presentation.renderNextKey 0 = 1 && Presentation.renderNextKey 41 = 42) "next key"
    check (Presentation.renderNextKey (Int32.MaxValue - 1) = Int32.MaxValue && Presentation.renderNextKey Int32.MaxValue = 0) "keys do not wrap"
    check (Presentation.renderNextKey -1 = 0) "invalid issuer"

    // A session obtains images with no window anywhere, and by exact key and size.
    let guestA, dropped = add [||] (lease 1 1 640 480)
    check (dropped = [] && finds guestA 1 640 480) "draw without a window"
    check (not (finds guestA 1 480 640) && not (finds guestA 1 640 481)) "another size"
    check (not (finds guestA 0 640 480) && not (finds guestA -1 640 480) && not (finds guestA 2 640 480)) "unknown key"

    // Another guest has the same serial and size, but its own key and table.
    let guestB, _ = add [||] (lease 2 1 640 480)
    check (finds guestB 2 640 480 && not (finds guestB 1 640 480) && not (finds guestA 2 640 480)) "cross-guest denied"

    // The fourth image drops the oldest, whose key is then stale.
    let a2, _ = add guestA (lease 3 2 640 480)
    let a3, none = add a2 (lease 4 3 640 480)
    let a4, oldest = add a3 (lease 5 4 640 480)
    check (none = [] && keys a3 = [1; 3; 4]) "three images"
    check (oldest = [1] && keys a4 = [3; 4; 5] && not (finds a4 1 640 480)) "stale key"
    check (keys a3 = [1; 3; 4]) "the old table is unchanged"
    check ((Presentation.renderLeaseFind a4 5 640 480).Value.LeaseImage = 1005) "newest image"

    // Retiring empties the table. A new session restarts its serials, not its keys.
    check (not (finds [||] 5 640 480)) "retired"
    let reopened, _ = add [||] (lease (Presentation.renderNextKey 5) 1 640 480)
    check (admits 1 1 640 480 28 && keys reopened = [6]) "reopened at serial 1"
    for old in [1; 3; 4; 5] do
        check (not (finds reopened old 640 480)) "no alias of an earlier session"

    // Byte pressure: 96 MiB in all, and the new image always stays.
    let side = RENDER_GPU1_MAX_SIDE
    check (int64 (renderGpu1TargetBytes side side) <= Presentation.renderLeaseBytes) "any one image fits"
    let full, _ = add [||] (lease 1 1 side side)
    let exact, droppedNone = add full (lease 2 2 side (side / 2))
    check (droppedNone = [] && keys exact = [1; 2]) "exactly 96 MiB"
    let over, droppedFull = add exact (lease 3 3 1 1)
    check (droppedFull = [1] && keys over = [2; 3]) "one pixel over"
    let last, droppedTwo = add over (lease 4 4 side side)
    check (droppedTwo = [2] && keys last = [3; 4]) "large image after small ones"

    // Every step keeps a suffix within both limits and accounts for each image once.
    let mutable held : Presentation.RenderLease[] = [||]
    let mutable key = 0
    let sizes = [| 1, 1; side, side; 1280, 800; side, side / 2; 2688, 960; 640, 480; side, 1024 |]
    for step = 0 to 200 do
        let w, h = sizes.[(step * 5 + step / 7) % sizes.Length]
        key <- Presentation.renderNextKey key
        let before = keys held
        let kept, gone = add held (lease key (step + 1) w h)
        let bytes = kept |> Array.sumBy (fun l -> int64 (renderGpu1TargetBytes l.LeaseW l.LeaseH))
        check (gone @ keys kept = before @ [key]) "oldest first, none lost"
        check (kept.Length <= Presentation.renderLeaseLimit && bytes <= Presentation.renderLeaseBytes) "lease limits"
        held <- kept
    printfn "PASS: 16. delegated render sessions, leases and isolation"

// 17. Persistent context grants and their expiry.
do
    let plain = renderTableCreate 1
    check (renderGrantContext plain 0 = RENDER_ERR_BAD_ARG && not plain.Clients.[0].ContextGranted) "no context without the cache grant"
    let t = granted 2
    check (renderGrantContext t -1 = RENDER_ERR_BAD_CLIENT && renderGrantContext t 2 = RENDER_ERR_BAD_CLIENT) "bad client"
    let a, b = t.Clients.[0], t.Clients.[1]
    check (not a.ContextGranted && a.ContextSerial = 0L && a.ContextId = 0) "a cache grant is no context grant"
    check (renderGrantContext t 0 = RENDER_OK && a.ContextGranted && not b.ContextGranted) "granted to one client"
    check (renderGrantContext t 1 = RENDER_OK) "sibling grant"

    // Retiring keeps what the driver needs to destroy the context, and nothing else.
    for conn in [a; b] do
        conn.Replay <- { ReplayWords = [| 1; 2 |] }
    a.ContextSerial <- 7L
    a.ContextId <- 3
    renderRetireClient t 0 ignore |> ignore
    check (not a.ContextGranted && a.Replay.ReplayWords.Length = 0) "retired grant and replay"
    check (a.ContextSerial = 7L && a.ContextId = 3) "the context is left for the driver"
    check (renderGrantContext t 0 = RENDER_ERR_RETIRED) "retired client"
    check (b.ContextGranted && b.Replay.ReplayWords.Length = 2) "sibling unaffected"
    check (renderResetClient t 0 = RENDER_ERR_BAD_ARG) "no reset while the context lives"
    a.ContextSerial <- 0L
    check (renderResetClient t 0 = RENDER_ERR_BAD_ARG) "no reset with an ID"
    a.ContextId <- 0
    a.ContextSerial <- 7L
    check (renderResetClient t 0 = RENDER_ERR_BAD_ARG) "no reset with a serial"
    a.ContextSerial <- 0L
    check (renderResetClient t 0 = RENDER_OK && not a.ContextGranted) "a new connection inherits no grant"
    printfn "PASS: 17. persistent context grants, retirement and reset"

// Packets of rbt-gpu's shapes, with client resource IDs.
let pkt ccmd objType (payload: int[]) = Array.append [| ccmd ||| (objType <<< 8) ||| (payload.Length <<< 16) |] payload
let create objType payload = pkt VIRGL_CCMD_CREATE_OBJECT objType payload
let bind objType handle = pkt VIRGL_CCMD_BIND_OBJECT objType [| handle |]
let set ccmd payload = pkt ccmd 0 payload
let zeros count = Array.zeroCreate<int> count
let surfaceOf handle resource = create VIRGL_OBJ_SURFACE [| handle; resource; 1; 0; 0 |]
let viewOf handle resource = create VIRGL_OBJ_SAMPLER_VIEW [| handle; resource; 1 ||| (2 <<< 24); 0; 0; 0 |]
let blendOf handle value = create VIRGL_OBJ_BLEND (Array.append [| handle; 0; 0; value |] (zeros 7))
let shaderOf handle stage text = create VIRGL_OBJ_SHADER [| handle; stage; 4; 10; 0; text |]
let copyOf dst src x y w h = set VIRGL_CCMD_RESOURCE_COPY_REGION [| dst; 0; x; y; 0; src; 0; x; y; 0; w; h; 1 |]

let streamResources =
    [| for id in [1; 2; 6] do yield tex id RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW) 8 8 0 0
       yield buffer 3 RENDER_BIND_VERTEX_BUFFER 256 0 0
       yield buffer 4 RENDER_BIND_INDEX_BUFFER 64 0 0
       yield buffer 5 RENDER_BIND_CONSTANT_BUFFER 64 0 0
       yield tex 7 RENDER_FMT_DEPTH32F RENDER_BIND_DEPTH_STENCIL 8 8 0 0 |]
let validate words =
    let out = Array.zeroCreate<int> (Array.length words)
    let rc = renderValidateAndRewriteStream words streamResources (streamResources |> Array.map (fun r -> 100 + r.ClientResId)) out
    rc, out

// 18. Stricter checks of every client stream, whatever its context.
do
    let rcOf parts = fst (validate (Array.concat parts))
    for objType in [VIRGL_OBJ_QUERY; VIRGL_OBJ_STREAMOUT_TARGET; VIRGL_OBJ_MSAA_SURFACE] do
        check (rcOf [create objType [| 1; 1; 0; 0; 0 |]] = RENDER_ERR_BAD_OBJECT) "object with a raw resource ID"
    let destroy objType handle = pkt VIRGL_CCMD_DESTROY_OBJECT objType [| handle |]
    check (rcOf [blendOf 1 0; destroy VIRGL_OBJ_BLEND 1; blendOf 1 0] = RENDER_OK) "destroy and reuse a handle"
    check (rcOf [blendOf 1 0; destroy VIRGL_OBJ_DSA 1] = RENDER_ERR_BAD_OBJECT) "destroy as another type"
    check (rcOf [destroy 0 0] = RENDER_ERR_BAD_OBJECT && rcOf [destroy VIRGL_OBJ_BLEND 0] = RENDER_ERR_BAD_OBJECT) "destroy handle 0"
    let bindShader handle stage = set VIRGL_CCMD_BIND_SHADER [| handle; stage |]
    check (rcOf [shaderOf 1 1 9; bindShader 1 1; bindShader 0 1] = RENDER_OK) "bind and unbind a shader"
    check (rcOf [shaderOf 1 1 9; bindShader 1 0] = RENDER_ERR_BAD_OBJECT) "fragment shader bound as a vertex shader"

    // Copies between color textures, here of 8x8.
    check (rcOf [copyOf 1 2 0 0 8 8] = RENDER_OK && rcOf [copyOf 1 2 7 7 1 1] = RENDER_OK) "copies up to the edges"
    for x, y, w, h in [1, 0, 8, 8; 0, 1, 8, 8; 8, 0, 1, 1; -1, 0, 1, 1; 0, -1, 1, 1; 0, 0, 0, 1; 0, 0, 1, -1
                       Int32.MaxValue, 0, 1, 1; 0, Int32.MaxValue, 1, Int32.MaxValue; Int32.MinValue, 0, Int32.MinValue, 1] do
        check (rcOf [copyOf 1 2 x y w h] = RENDER_ERR_BAD_BOUNDS) "copy out of bounds"
    let patched at value resources =
        let words = resources ||> fun dst src -> copyOf dst src 0 0 4 4
        words.[at + 1] <- value
        rcOf [words]
    // Each side is checked on its own.
    for at in [2; 3; 7; 8] do
        check (patched at 4 (1, 2) = RENDER_OK && patched at 5 (1, 2) = RENDER_ERR_BAD_BOUNDS) "one side out of bounds"
    for at in [1; 4; 6; 9; 12] do
        check (patched at 2 (1, 2) = RENDER_ERR_BAD_ARG) "copy of another level, layer or depth"
    check (rcOf [copyOf 1 1 0 0 1 1] = RENDER_ERR_BAD_HANDLE && rcOf [copyOf 0 1 0 0 1 1] = RENDER_ERR_BAD_HANDLE) "copy within one texture or from none"
    check (rcOf [copyOf 3 5 0 0 64 1] = RENDER_OK && patched 1 2 (7, 7) = RENDER_OK) "other targets keep their policy"
    printfn "PASS: 18. object types, shader stages and copy rectangles"

// A model of the VirGL context: it checks every handle, and records each command
// that touches pixels with the objects and state it uses.
type Context =
    { Objects: Collections.Generic.Dictionary<int, int[]>
      Bound: Collections.Generic.Dictionary<int * int * int, int>
      State: Collections.Generic.Dictionary<int * int * int, int[]> }
let newContext () =
    { Objects = Collections.Generic.Dictionary()
      Bound = Collections.Generic.Dictionary()
      State = Collections.Generic.Dictionary() }

let execute (context: Context) (words: int[]) =
    let drop (ccmd: int) =
        for key in Seq.toArray context.Bound.Keys do
            let c, _, _ = key
            if c = ccmd then context.Bound.Remove key |> ignore
        for key in Seq.toArray context.State.Keys do
            let c, _, _ = key
            if c = ccmd then context.State.Remove key |> ignore
    let bindTo key handle =
        if handle = 0 then context.Bound.Remove key |> ignore
        else
            check (context.Objects.ContainsKey handle) "bound object exists"
            context.Bound.[key] <- handle
    let setTo key live (payload: int[]) =
        if live then context.State.[key] <- payload else context.State.Remove key |> ignore
    let effects = ResizeArray()
    let record packet commands =
        let uses (c, _, _) = List.contains c commands
        let objects = [ for pair in context.Bound do if uses pair.Key then yield pair.Key, context.Objects.[pair.Value] ]
        let state = [ for pair in context.State do if uses pair.Key then yield pair.Key, pair.Value ]
        effects.Add((packet: int[]), List.sortBy fst objects, List.sortBy fst state)
    let mutable pos = 0
    while pos < words.Length do
        let ccmd, objType, len = words.[pos] &&& 0xFF, (words.[pos] >>> 8) &&& 0xFF, (words.[pos] >>> 16) &&& 0xFFFF
        let packet = words.[pos .. pos + len]
        let payload = packet.[1..]
        if ccmd = VIRGL_CCMD_NOP then ()
        elif ccmd = VIRGL_CCMD_CREATE_OBJECT then
            check (context.Objects.TryAdd(payload.[0], packet)) "created handle is free"
        elif ccmd = VIRGL_CCMD_DESTROY_OBJECT then
            check (context.Objects.ContainsKey payload.[0] && ((context.Objects.[payload.[0]].[0] >>> 8) &&& 0xFF) = objType) "destroyed object exists"
            check (not (Seq.contains payload.[0] context.Bound.Values)) "destroyed object is not bound"
            context.Objects.Remove payload.[0] |> ignore
        elif ccmd = VIRGL_CCMD_BIND_OBJECT then bindTo (ccmd, objType, 0) payload.[0]
        elif ccmd = VIRGL_CCMD_BIND_SHADER then bindTo (ccmd, payload.[1], 0) payload.[0]
        elif ccmd = VIRGL_CCMD_SET_FRAMEBUFFER_STATE then
            drop ccmd
            for i = 1 to len - 1 do bindTo (ccmd, i, 0) payload.[i]
        elif ccmd = VIRGL_CCMD_SET_SAMPLER_VIEWS || ccmd = VIRGL_CCMD_BIND_SAMPLER_STATES then
            for i = 2 to len - 1 do bindTo (ccmd, payload.[0], payload.[1] + i - 2) payload.[i]
        elif ccmd = VIRGL_CCMD_SET_VERTEX_BUFFERS then
            drop ccmd
            for i = 0 to len / 3 - 1 do setTo (ccmd, i, 0) true payload.[i * 3 .. i * 3 + 2]
        elif ccmd = VIRGL_CCMD_SET_INDEX_BUFFER then setTo (ccmd, 0, 0) (payload.[0] <> 0) payload
        elif ccmd = VIRGL_CCMD_SET_UNIFORM_BUFFER then setTo (ccmd, payload.[0], payload.[1]) (payload.[4] <> 0) payload
        elif ccmd = VIRGL_CCMD_SET_BLEND_COLOR || ccmd = VIRGL_CCMD_SET_STENCIL_REF then
            setTo (ccmd, 0, 0) (Array.exists ((<>) 0) payload) payload
        elif ccmd = VIRGL_CCMD_DRAW_VBO then record packet [0 .. 255]
        elif ccmd = VIRGL_CCMD_CLEAR then record packet [VIRGL_CCMD_SET_FRAMEBUFFER_STATE]
        elif ccmd = VIRGL_CCMD_RESOURCE_COPY_REGION || ccmd = VIRGL_CCMD_BLIT then record packet []
        else setTo (ccmd, 0, 0) true payload
        pos <- pos + 1 + len
    List.ofSeq effects

// Between submissions only plain values may remain, all of which a draw must set.
let checkIdle (context: Context) =
    check (context.Bound.Count = 0) "nothing bound"
    for ccmd, _, _ in context.State.Keys do
        check (List.contains ccmd [VIRGL_CCMD_SET_VIEWPORT_STATE; VIRGL_CCMD_SET_SCISSOR_STATE; VIRGL_CCMD_SET_CONSTANT_BUFFER]) "no buffer or dynamic state left"
    for packet in context.Objects.Values do
        let objType = (packet.[0] >>> 8) &&& 0xFF
        check (objType <> VIRGL_OBJ_SURFACE && objType <> VIRGL_OBJ_SAMPLER_VIEW) "no reference to a resource left"

let countOf ccmd (words: int[]) =
    let mutable count = 0
    let mutable pos = 0
    while pos < words.Length do
        if (words.[pos] &&& 0xFF) = ccmd then count <- count + 1
        pos <- pos + 1 + ((words.[pos] >>> 16) &&& 0xFFFF)
    count

let same (a: RenderReplay) (b: RenderReplay) = obj.ReferenceEquals(a, b)

/// The commands the driver sends for a stream: whole packets, in order, none too long.
let slicesOf (words: int[]) =
    let limit = RENDER_MAX_SUBMIT_BYTES / 4
    let slices = ResizeArray<int[]>()
    let mutable at = 0
    while at < words.Length do
        let count = renderNextSlice words at
        check (count > 0 && count <= limit && count <= words.Length - at) "slice makes progress within its limits"
        let slice = Array.sub words at count
        let mutable pos = 0
        while pos < count do
            pos <- pos + 1 + ((slice.[pos] >>> 16) &&& 0xFFFF)
        check (pos = count) "slice holds whole packets"
        slices.Add slice
        at <- at + count
    check (Array.concat slices = words) "slices make up the stream"
    check (words.Length > limit || slices.Count = 1) "a stream that fits is one command"
    List.ofSeq slices

/// Submit to a persistent context, and compare its effect with that of a new one.
let submitTo context replay (words: int[]) =
    let rcValid, rewritten = validate words
    check (rcValid = RENDER_OK) "stream is valid"
    let before = Array.copy rewritten
    let struct (rc, out, next) = renderPrepareReplay replay rewritten
    check (rc = RENDER_OK) "replay accepted"
    check (rewritten = before && out.Length > 0 && out.Length <= RENDER_REPLAY_MAX_WORDS) "input unchanged, output in bounds"
    check (List.collect (execute context) (slicesOf out) = execute (newContext ()) rewritten) "same effect as in a new context"
    checkIdle context
    check (next.ReplayWords.Length <= max words.Length replay.ReplayWords.Length) "retained words are bounded"
    // The replay is exactly what the context holds.
    let mutable held = 0
    let mutable pos = 0
    while pos < next.ReplayWords.Length do
        let length = 1 + ((next.ReplayWords.[pos] >>> 16) &&& 0xFFFF)
        let found, packet = context.Objects.TryGetValue next.ReplayWords.[pos + 1]
        check (found && packet = next.ReplayWords.[pos .. pos + length - 1]) "replayed object is in the context"
        held <- held + 1
        pos <- pos + length
    check (held = context.Objects.Count) "no object outside the replay"
    out, next

// One textured, indexed draw, as named parts. Handles count up from 1.
let frame target blend vsText =
    [ "surface", surfaceOf 1 target
      "framebuffer", set VIRGL_CCMD_SET_FRAMEBUFFER_STATE [| 1; 0; 1 |]
      "clear", set VIRGL_CCMD_CLEAR [| 4; 0; 0; 0; 0; 0; 0; 0 |]
      "create blend", blendOf 2 blend
      "blend", bind VIRGL_OBJ_BLEND 2
      "create rasterizer", create VIRGL_OBJ_RASTERIZER [| 3; 0x60004002; 0; 0; 0; 0; 0; 0; 0 |]
      "rasterizer", bind VIRGL_OBJ_RASTERIZER 3
      "create dsa", create VIRGL_OBJ_DSA [| 4; 0; 0; 0; 0 |]
      "dsa", bind VIRGL_OBJ_DSA 4
      "create vertex shader", shaderOf 5 0 vsText
      "vertex shader", set VIRGL_CCMD_BIND_SHADER [| 5; 0 |]
      "create fragment shader", shaderOf 6 1 77
      "fragment shader", set VIRGL_CCMD_BIND_SHADER [| 6; 1 |]
      "create layout", create VIRGL_OBJ_VERTEX_ELEMENTS [| 7; 0; 0; 0; 31; 16; 0; 0; 29 |]
      "layout", bind VIRGL_OBJ_VERTEX_ELEMENTS 7
      "vertices", set VIRGL_CCMD_SET_VERTEX_BUFFERS [| 24; 0; 3 |]
      "indices", set VIRGL_CCMD_SET_INDEX_BUFFER [| 4; 2; 0 |]
      "uniforms", set VIRGL_CCMD_SET_UNIFORM_BUFFER [| 1; 31; 0; 64; 5 |]
      "create sampler", create VIRGL_OBJ_SAMPLER_STATE (Array.append [| 8 |] (zeros 8))
      "sampler", set VIRGL_CCMD_BIND_SAMPLER_STATES [| 1; 0; 0; 8 |]
      "view", viewOf 9 2
      "views", set VIRGL_CCMD_SET_SAMPLER_VIEWS [| 1; 0; 0; 9 |]
      "viewport", set VIRGL_CCMD_SET_VIEWPORT_STATE [| 0; 1; 2; 3; 4; 5; 6 |]
      "scissor", set VIRGL_CCMD_SET_SCISSOR_STATE [| 0; 0; 8 ||| (8 <<< 16) |]
      "constants", set VIRGL_CCMD_SET_CONSTANT_BUFFER [| 0; 0; 1; 2; 3; 4 |]
      "blend color", set VIRGL_CCMD_SET_BLEND_COLOR [| 1; 2; 3; 4 |]
      "stencil ref", set VIRGL_CCMD_SET_STENCIL_REF [| 5 |]
      "draw", set VIRGL_CCMD_DRAW_VBO [| 0; 6; 4; 1; 1; 0; 0; 0; 0; 0; -1; 0 |] ]
let assemble parts = parts |> List.map snd |> Array.concat
let without name parts =
    check (List.exists (fun (n, _) -> n = name) parts) "part exists"
    List.filter (fun (n, _) -> n <> name) parts
let replacing name packet parts = parts |> List.map (fun (n, p) -> if n = name then n, packet else n, p)

// 19. Reuse, replacement and cleanup across submissions.
do
    let a, b = newContext (), newContext ()
    let first = assemble (frame 1 0 50)
    let creates = countOf VIRGL_CCMD_CREATE_OBJECT
    let destroys = countOf VIRGL_CCMD_DESTROY_OBJECT
    let out1, r1 = submitTo a (renderEmptyReplay ()) first
    check (creates out1 = 9 && destroys out1 = 2 && a.Objects.Count = 7) "first submission creates everything"

    // The same again, with another target: only the surface and view are new.
    let out2, r2 = submitTo a r1 first
    check (creates out2 = 2 && destroys out2 = 2 && same r1 r2 && out2.Length < out1.Length) "all immutable objects reused"
    let out3, r3 = submitTo a r2 (assemble (frame 6 0 50))
    check (creates out3 = 2 && same r1 r3) "resources do not affect reuse"

    // The driver's own clear fits in between, whatever handles the client uses.
    for format in [RENDER_FMT_BGRA8_UNORM; RENDER_FMT_DEPTH24_STENCIL8] do
        let clear = renderInitialClear 900 format
        check (clear.[1] = RENDER_INTERNAL_SURFACE && (execute a clear).Length = 1) "initial clear"
        checkIdle a
        check (a.Objects.Count = 7) "the clear leaves client objects alone"

    // One changed payload word replaces that object only.
    let out4, r4 = submitTo a r3 (assemble (frame 1 0 51))
    check (creates out4 = 3 && destroys out4 = 3 && a.Objects.[5].[6] = 51) "changed shader replaced"
    // The returned arrays are the caller's: clearing them does not reach the replay.
    Array.fill out4 0 out4.Length 0
    check (creates (fst (submitTo a r4 (assemble (frame 1 0 51)))) = 2) "replay has its own copies"

    // Another client has the same handles for other contents, in its own context.
    let _, rb1 = submitTo b (renderEmptyReplay ()) (assemble (frame 1 9 60))
    let outB, rb2 = submitTo b rb1 (assemble (frame 1 9 60))
    let outA, _ = submitTo a r4 (assemble (frame 1 0 51))
    check (creates outB = 2 && creates outA = 2 && same rb1 rb2) "interleaved sessions"
    check (a.Objects.[5].[6] = 51 && b.Objects.[5].[6] = 60 && a.Objects.[2] <> b.Objects.[2]) "sessions are independent"

    // Handles change type, also to and from a surface or view.
    let swapped =
        [ surfaceOf 5 1; blendOf 1 0; viewOf 2 2
          set VIRGL_CCMD_SET_FRAMEBUFFER_STATE [| 1; 0; 5 |]
          set VIRGL_CCMD_CLEAR [| 4; 0; 0; 0; 0; 0; 0; 0 |] ] |> Array.concat
    let outS, rs = submitTo b rb2 swapped
    check (creates outS = 3 && destroys outS = 9 && b.Objects.Count = 1) "conflicting handles destroyed first"
    let outBack, _ = submitTo b rs (assemble (frame 1 9 60))
    check (creates outBack = 9 && destroys outBack = 3 && b.Objects.Count = 7) "and back"

    // Depth-only: the fragment shader is explicitly none.
    let depthOnly = frame 1 0 50 |> without "create fragment shader" |> replacing "fragment shader" (set VIRGL_CCMD_BIND_SHADER [| 0; 1 |])
    submitTo (newContext ()) (renderEmptyReplay ()) (assemble depthOnly) |> ignore

    // Copies and blits touch no state, so nothing is added.
    let export = Array.concat [copyOf 1 2 0 0 8 8; renderImageBlit 2 1 6 1 0 0 0 0 8 8]
    let fresh = newContext ()
    let empty = renderEmptyReplay ()
    let outCopy, rCopy = submitTo fresh empty export
    check (outCopy = snd (validate export) && same rCopy empty) "copy stays as it was"
    // Nor are an earlier frame's objects dropped.
    let outKeep, rKeep = submitTo a r4 export
    check (outKeep = snd (validate export) && a.Objects.Count = 7 && same rKeep r4) "export keeps the pipeline"
    // A stream with a pipeline of its own replaces the whole old one.
    let outDrop, rDrop = submitTo a rKeep (blendOf 50 1)
    check (destroys outDrop = 7 && a.Objects.Count = 1 && rDrop.ReplayWords = blendOf 50 1) "missing objects destroyed"

    // The most objects one stream may create, with handles that share an index.
    let many = Array.concat [ for i in 1 .. RENDER_MAX_OBJECTS_PER_SUBMIT -> blendOf (i * RENDER_REPLAY_INDEX) i ]
    let full = newContext ()
    let _, rMany = submitTo full empty many
    let outMany, rAgain = submitTo full rMany many
    check (full.Objects.Count = RENDER_MAX_OBJECTS_PER_SUBMIT && same rAgain rMany) "128 colliding handles reused"
    check (outMany = [| VIRGL_CCMD_NOP |] && fst (validate outMany) = RENDER_OK) "redundant creates leave one word to fence"
    printfn "PASS: 19. command-state reuse, replacement, isolation and cleanup"

// 20. Streams that must not reach a persistent context.
do
    let whole = frame 1 0 50
    let empty = renderEmptyReplay ()
    let struct (_, _, held) = renderPrepareReplay empty (snd (validate (assemble whole)))
    let rcOf words =
        let struct (rc, out, next) = renderPrepareReplay held words
        check (rc = RENDER_OK || (out.Length = 0 && same next held)) "a refusal returns no words and the old replay"
        rc
    let rejects expected label words = check (rcOf words = expected) label
    check (rcOf (assemble whole) = RENDER_OK) "whole frame"

    // Every piece of state must come from this very stream.
    for name in ["framebuffer"; "blend"; "rasterizer"; "dsa"; "vertex shader"; "fragment shader"; "layout"; "vertices"; "indices"; "viewport"; "scissor"; "constants"] do
        rejects RENDER_ERR_BAD_STREAM ("draw without " + name) (whole |> without "clear" |> without name |> assemble)
    rejects RENDER_ERR_BAD_STREAM "clear without a framebuffer" (whole |> without "framebuffer" |> assemble)
    rejects RENDER_ERR_BAD_STREAM "draw without a vertex shader" (whole |> replacing "vertex shader" (set VIRGL_CCMD_BIND_SHADER [| 0; 0 |]) |> assemble)
    rejects RENDER_ERR_BAD_STREAM "layout with an unset vertex buffer"
        (whole |> replacing "create layout" (create VIRGL_OBJ_VERTEX_ELEMENTS [| 7; 0; 0; 1; 31 |]) |> assemble)
    rejects RENDER_ERR_BAD_STREAM "count from stream output"
        (whole |> replacing "draw" (set VIRGL_CCMD_DRAW_VBO [| 0; 6; 4; 1; 1; 0; 0; 0; 0; 0; -1; 1 |]) |> assemble)

    // A held object is no licence to name it without creating it.
    for name in ["create blend"; "create vertex shader"; "create sampler"; "view"; "surface"] do
        rejects RENDER_ERR_BAD_OBJECT ("stale handle: " + name) (whole |> without name |> assemble)
        check (fst (validate (whole |> without name |> assemble)) = RENDER_ERR_BAD_OBJECT) "nor does the validator allow it"
    rejects RENDER_ERR_BAD_OBJECT "sampler view as a surface" (Array.concat [viewOf 1 2; set VIRGL_CCMD_SET_FRAMEBUFFER_STATE [| 1; 0; 1 |]])
    rejects RENDER_ERR_BAD_OBJECT "shader of the other stage" (Array.concat [shaderOf 1 0 9; set VIRGL_CCMD_BIND_SHADER [| 1; 1 |]])
    rejects RENDER_ERR_BAD_OBJECT "handle created twice" (Array.append (blendOf 1 0) (blendOf 1 0))

    // The driver's handle is refused here, and only here.
    rejects RENDER_ERR_BAD_HANDLE "reserved handle" (blendOf RENDER_INTERNAL_SURFACE 0)
    check (fst (validate (blendOf RENDER_INTERNAL_SURFACE 0)) = RENDER_OK) "the one-shot path has no reserved handle"

    // Shaders come whole and without stream output.
    let shader length output = create VIRGL_OBJ_SHADER [| 1; 0; length; 10; output; 0; 0 |]
    check (rcOf (shader 5 0) = RENDER_OK && rcOf (shader 8 0) = RENDER_OK) "one-packet shader"
    for length in [0; 4; 9; Int32.MaxValue; Int32.MinValue; Int32.MinValue ||| 8] do
        rejects RENDER_ERR_BAD_STREAM "shader length or continuation" (shader length 0)
    rejects RENDER_ERR_BAD_STREAM "stream output" (shader 8 1)

    // Shapes and commands outside the subset.
    for ccmd, len in [VIRGL_CCMD_NOP, 0; VIRGL_CCMD_RESOURCE_INLINE_WRITE, 12; VIRGL_CCMD_SET_CLIP_STATE, 32; VIRGL_CCMD_SET_SAMPLE_MASK, 1
                      VIRGL_CCMD_SET_MIN_SAMPLES, 1; VIRGL_CCMD_END_TRANSFERS, 0; 28, 1; 0xFF, 0] do
        rejects RENDER_ERR_BAD_OPCODE "unsupported command" (set ccmd (zeros len))
    rejects RENDER_ERR_BAD_OPCODE "client destroy" (Array.append (blendOf 1 0) (pkt VIRGL_CCMD_DESTROY_OBJECT VIRGL_OBJ_BLEND [| 1 |]))
    rejects RENDER_ERR_BAD_OBJECT "query" (create VIRGL_OBJ_QUERY [| 1; 0; 0; 0; 0 |])
    rejects RENDER_ERR_BAD_STREAM "short blend" (create VIRGL_OBJ_BLEND [| 1; 0 |])
    rejects RENDER_ERR_BAD_STREAM "partial vertex element" (create VIRGL_OBJ_VERTEX_ELEMENTS [| 1; 0; 0 |])
    rejects RENDER_ERR_BAD_ARG "vertex buffer 32" (create VIRGL_OBJ_VERTEX_ELEMENTS [| 1; 0; 0; 32; 31 |])
    rejects RENDER_ERR_BAD_STREAM "second viewport" (set VIRGL_CCMD_SET_VIEWPORT_STATE [| 1; 0; 0; 0; 0; 0; 0 |])
    rejects RENDER_ERR_BAD_ARG "sampler views of stage 2" (set VIRGL_CCMD_SET_SAMPLER_VIEWS [| 2; 0; 0 |])
    rejects RENDER_ERR_BAD_ARG "sampler views from slot 1" (set VIRGL_CCMD_SET_SAMPLER_VIEWS [| 1; 1; 0 |])
    rejects RENDER_ERR_BAD_ARG "uniform slot 32" (set VIRGL_CCMD_SET_UNIFORM_BUFFER [| 0; 32; 0; 16; 105 |])
    rejects RENDER_ERR_BAD_STREAM "truncated packet" [| VIRGL_CCMD_CLEAR ||| (8 <<< 16); 0 |]
    rejects RENDER_ERR_BAD_STREAM "empty stream" [||]

    // A client stream has the size of one command at most, whatever the driver may add.
    let limit = RENDER_MAX_SUBMIT_BYTES / 4
    let copy = copyOf 1 2 0 0 8 8
    let copies = Array.concat (Array.replicate (limit / copy.Length) copy)
    check (copies.Length <= limit && rcOf copies = RENDER_OK) "a full stream of copies is accepted"
    let over = Array.append copies copy
    check (over.Length > limit && over.Length <= RENDER_REPLAY_MAX_WORDS) "just over the limit"
    check (fst (validate over) = RENDER_ERR_BAD_BOUNDS) "the validator refuses a longer stream"
    rejects RENDER_ERR_BAD_STREAM "a longer stream" over

    // Malformed copies are refused, also after a good one.
    let deep = Array.copy copy
    deep.[13] <- 2
    for lead in [[||]; copy] do
        rejects RENDER_ERR_BAD_ARG "copy depth" (Array.append lead deep)
        rejects RENDER_ERR_BAD_STREAM "truncated copy" (Array.append lead copy.[.. 12])
        rejects RENDER_ERR_BAD_STREAM "short copy" (Array.append lead (set VIRGL_CCMD_RESOURCE_COPY_REGION (zeros 12)))
    printfn "PASS: 20. refused replay streams and input bounds"

// 21. A pipeline survives the copies and clears between its draws, within the quotas.
do
    let creates = countOf VIRGL_CCMD_CREATE_OBJECT
    let destroys = countOf VIRGL_CCMD_DESTROY_OBJECT
    let context = newContext ()
    let draw = assemble (frame 1 0 50)
    let _, r1 = submitTo context (renderEmptyReplay ()) draw

    // A copy goes out as the very array that was validated, and the replay stays.
    let copies = Array.append (copyOf 1 2 0 0 8 8) (copyOf 6 1 0 0 4 4)
    let _, rewritten = validate copies
    let struct (rc, out, next) = renderPrepareReplay r1 rewritten
    check (rc = RENDER_OK && obj.ReferenceEquals(out, rewritten) && same next r1) "copies pass through"
    let _, r2 = submitTo context r1 copies
    let outDraw, r3 = submitTo context r2 draw
    check (creates outDraw = 2 && destroys outDraw = 2 && same r3 r1) "shaders reused after a copy"

    // Clear two targets through surfaces with the given handles.
    let clearPass first second =
        [ surfaceOf first 1; surfaceOf second 6
          set VIRGL_CCMD_SET_FRAMEBUFFER_STATE [| 2; 0; first; second |]
          set VIRGL_CCMD_CLEAR [| 12; 0; 0; 0; 0; 0; 0; 0 |] ] |> Array.concat
    let outClear, r4 = submitTo context r3 (clearPass 100 101)
    check (creates outClear = 2 && destroys outClear = 2 && same r4 r1 && context.Objects.Count = 7) "clear keeps the pipeline"
    let outDraw, r5 = submitTo context r4 draw
    check (creates outDraw = 2 && same r5 r1) "shaders reused after a clear"

    // Handle 2 is the held blend: only that object is destroyed, before its replacement.
    let outClash, r6 = submitTo context r5 (clearPass 1 2)
    check (outClash.[0 .. 1] = pkt VIRGL_CCMD_DESTROY_OBJECT VIRGL_OBJ_BLEND [| 2 |]) "collision destroyed first"
    check (destroys outClash = 3 && context.Objects.Count = 6 && not (context.Objects.ContainsKey 2)) "only the collision is lost"

    // What the context still holds grants a submission nothing.
    for name in ["create vertex shader"; "create fragment shader"; "create layout"] do
        let words = frame 1 0 50 |> without name |> assemble
        check (fst (validate words) = RENDER_ERR_BAD_OBJECT) "held handle refused by the validator"
        let struct (rc, out, next) = renderPrepareReplay r6 words
        check (rc = RENDER_ERR_BAD_OBJECT && out.Length = 0 && same next r6) "held handle refused by the replay"

    let outDraw, _ = submitTo context r6 draw
    check (creates outDraw = 3 && destroys outDraw = 2 && context.Objects.Count = 7) "only the collision is created again"

    // Object quota: held objects and this pass's surfaces together.
    let blends count = Array.concat [ for i in 1 .. count -> blendOf (1000 + i) i ]
    for spare, kept in [2, true; 1, false] do
        let context = newContext ()
        let count = RENDER_MAX_OBJECTS_PER_SUBMIT - spare
        let _, held = submitTo context (renderEmptyReplay ()) (blends count)
        let outPass, after = submitTo context held (clearPass 1 2)
        check (same after held = kept && destroys outPass = (if kept then 2 else count + 2)) "object quota"
        check (context.Objects.Count = (if kept then count else 0)) "all or nothing over the object quota"

    // Word quota, likewise: the pass creates 12 words of surfaces.
    let limit = RENDER_MAX_SUBMIT_BYTES / 4
    for size, kept in [limit - 12, true; limit - 11, false] do
        let context = newContext ()
        let text = size - 6
        let shader = create VIRGL_OBJ_SHADER (Array.append [| 50; 0; text * 4; 10; 0 |] (zeros text))
        check (shader.Length = size) "shader size"
        let _, held = submitTo context (renderEmptyReplay ()) shader
        let _, afterCopy = submitTo context held copies
        check (same afterCopy held) "copies create nothing to count"
        let _, after = submitTo context afterCopy (clearPass 1 2)
        check (same after held = kept && context.Objects.Count = (if kept then 1 else 0)) "word quota"
    printfn "PASS: 21. pipeline reuse across copies and clears, with collisions and quotas"

// 22. Streams that outgrow one command with their cleanup stay in the same context.
do
    let limit = RENDER_MAX_SUBMIT_BYTES / 4
    let creates = countOf VIRGL_CCMD_CREATE_OBJECT
    let destroys = countOf VIRGL_CCMD_DESTROY_OBJECT
    let empty = renderEmptyReplay ()
    let sizes words = slicesOf words |> List.map Array.length

    // Packets are never divided. Only their headers matter here.
    let packets lengths = lengths |> List.map (fun n -> set VIRGL_CCMD_NOP (zeros (n - 1))) |> Array.concat
    for lengths, expected in
        [ [1], [1]
          [limit], [limit]
          [limit - 5; 5], [limit]
          [limit - 5; 6], [limit - 5; 6]
          [limit; 1], [limit; 1]
          [1; limit], [1; limit]
          [10; limit; 10], [10; limit; 10]
          [10; limit - 10; 10], [limit; 10]
          [10; 20; limit - 20; 30], [30; limit - 20; 30] ] do
        check (sizes (packets lengths) = expected) (sprintf "slices of %A" lengths)
    check (sizes (zeros (limit + 1)) = [limit; 1]) "one-word packets fill a command"
    check (renderNextSlice [||] 0 = 0 && renderNextSlice [| 0 |] 1 = 0 && renderNextSlice [| 0 |] -1 = 0 &&
           renderNextSlice [| 0 |] Int32.MaxValue = 0) "nothing at such an offset"
    check (renderNextSlice (packets [limit + 1]) 0 = 0 && renderNextSlice (packets [1; limit + 1]) 1 = 0) "no part of too long a packet"

    // Near-full segments of draws, as rbt-gpu splits a frame. Each is self-contained.
    let segment value =
        let whole = assemble (frame 1 0 value)
        let draw = frame 1 0 value |> List.last |> snd
        Array.append whole (Array.concat (Array.replicate ((limit - whole.Length) / draw.Length) draw))
    let first = segment 50
    check (first.Length <= limit && first.Length > limit - 13) "near-full segment"
    let context = newContext ()
    let out1, r1 = submitTo context empty first
    check (out1.Length > limit && (sizes out1).Length = 2) "cleanup goes into a second command"
    check (creates out1 = 9 && destroys out1 = 2 && context.Objects.Count = 7) "the context holds the first segment's pipeline"
    let struct (rcAgain, _, _) = renderPrepareReplay r1 out1
    check (rcAgain = RENDER_ERR_BAD_STREAM) "such an output is no input"
    let out2, r2 = submitTo context r1 (assemble (frame 1 0 50))
    check (creates out2 = 2 && same r2 r1 && (sizes out2).Length = 1) "the next segment reuses it"
    let out3, r3 = submitTo context r2 first
    check (creates out3 = 2 && same r3 r1) "and so does the next frame"
    let out4, r4 = submitTo context r3 (segment 51)
    check (creates out4 = 3 && destroys out4 = 3 && not (same r4 r3) && context.Objects.Count = 7) "changed shader replaced"

    // Copies need no cleanup, but destroying the seven held objects takes 14 words.
    let copy = copyOf 1 2 0 0 8 8
    let fill (words: int[]) = Array.append words (Array.concat (Array.replicate ((limit - words.Length) / copy.Length) copy))
    let nearly = fill (blendOf 100 0)
    let outNearly, _ = submitTo context r4 nearly
    check (nearly.Length <= limit && outNearly.Length = nearly.Length + 14 && (sizes outNearly).Length = 2) "stale objects count too"
    check (destroys outNearly = 7 && context.Objects.Count = 1) "stale objects destroyed"

    // A shader too long to share a command with all that precedes or follows it.
    let blends = Array.concat [ for i in 1 .. RENDER_MAX_OBJECTS_PER_SUBMIT -> blendOf (1000 + i) i ]
    let uniforms = Array.concat [ for slot in 0 .. 7 -> set VIRGL_CCMD_SET_UNIFORM_BUFFER [| 1; slot; 0; 64; 5 |] ]
    let parts = frame 1 0 50 |> replacing "uniforms" uniforms
    let text = limit - (assemble parts).Length + 1
    let shader = create VIRGL_OBJ_SHADER (Array.append [| 5; 0; text * 4; 10; 0 |] (zeros text))
    let big = parts |> replacing "create vertex shader" shader |> assemble
    check (big.Length = limit) "exactly full"
    let context = newContext ()
    let _, held = submitTo context empty blends
    let outBig, r1 = submitTo context held big
    let slices = slicesOf outBig
    check (slices.Length = 3 && slices.[1].[.. shader.Length - 1] = shader) "the shader starts the second of three commands"
    check (destroys outBig = RENDER_MAX_OBJECTS_PER_SUBMIT + 2 && context.Objects.Count = 7) "all stale objects destroyed"
    let outAgain, r2 = submitTo context r1 big
    check (creates outAgain = 2 && same r2 r1 && (sizes outAgain).Length = 1) "the shader is not sent again"

    // The most cleanup there can be: all objects stale, all new ones temporary, all slots used.
    let slots = RENDER_REPLAY_SLOTS
    let most =
        [ for i in 1 .. RENDER_MAX_OBJECTS_PER_SUBMIT do yield surfaceOf i 1
          for stage in 0 .. 1 do
              for slot in 0 .. slots - 1 do yield set VIRGL_CCMD_SET_UNIFORM_BUFFER [| stage; slot; 0; 64; 5 |]
              yield set VIRGL_CCMD_SET_SAMPLER_VIEWS (Array.append [| stage; 0 |] (zeros slots))
              yield set VIRGL_CCMD_BIND_SAMPLER_STATES (Array.append [| stage; 0 |] (zeros slots)) ]
        |> Array.concat |> fill
    let context = newContext ()
    let _, held = submitTo context empty blends
    let outMost, after = submitTo context held most
    check (outMost.Length = most.Length + 4 * RENDER_MAX_OBJECTS_PER_SUBMIT + 2 * slots * 6 + 4 * (3 + slots)) "every word of cleanup"
    check (outMost.Length > limit && (sizes outMost).Length = 2) "and it is submitted"
    check (context.Objects.Count = 0 && after.ReplayWords.Length = 0) "nothing is left"
    printfn "PASS: 22. streams and cleanup over several commands"

// Geometry leases. A cold descriptor creates one, a warm one uses it.
let leasing clients =
    let t = granted clients
    for c = 0 to clients - 1 do
        check (renderGrantContext t c = RENDER_OK) "grant leases"
    t
let coldAs bindFlag id key bytes = buffer id bindFlag bytes -key bytes
let cold id key bytes = coldAs RENDER_BIND_VERTEX_BUFFER id key bytes
let warm (r: RenderUser3dResource) = { r with UploadBytes = 0 }
let planUpload table client (rs: RenderUser3dResource[]) =
    let rc, _, _ = planFull table client rs (rs |> Array.sumBy (fun r -> int64 r.UploadBytes)) -1 -1
    rc
let commitLease table client r device =
    check (planUpload table client [| r |] = RENDER_OK) "plan a new lease"
    check (renderCacheCommit table client r device = RENDER_OK) "commit a new lease"

// 23. Lease keys, shapes, grants and lifecycle.
do
    check (RENDER_ERR_LEASE_MISS = -17) "miss code"
    check (RENDER_LEASE_CLIENT_SLOTS = 8 && RENDER_LEASE_CLIENT_BYTES = 12 * 1024 * 1024) "client limits"
    check (RENDER_LEASE_SLOTS = 64 && RENDER_LEASE_MAX_BYTES = 16 * 1024 * 1024) "aggregate limits"
    check (List.map renderLeaseCharge [0; 1; 4096; 4097] = [0; 4096; 4096; 8192]) "whole pages"
    check (renderLeaseCharge Int32.MaxValue = Int32.MaxValue && renderLeaseCharge 0x7FFFF000 = 0x7FFFF000) "no overflow"

    let a = cold 1 5 100
    check (renderCacheKey a = 5 && renderCacheKey (warm a) = 5) "cold and warm keys"
    check (renderCacheKey (cold 1 Int32.MaxValue 100) = Int32.MaxValue) "largest key"
    check (renderCacheKey { a with UploadOffset = Int32.MinValue } = 0 && renderCacheKey { a with UploadOffset = 0 } = 0) "no key"

    // Both grants are needed.
    for t in [renderTableCreate 1; granted 1] do
        check (planUpload t 0 [| a |] = RENDER_ERR_BAD_ARG && planUpload t 0 [| warm a |] = RENDER_ERR_BAD_ARG) "ungranted lease"
        check (renderCacheCommit t 0 a 900 = RENDER_ERR_BAD_ARG && renderLeaseLive t 0 = 0) "ungranted commit"

    // A miss never creates, and planning changes nothing.
    let t = leasing 2
    check (planUpload t 0 [| warm a |] = RENDER_ERR_LEASE_MISS) "miss"
    check (renderCacheCommit t 0 (warm a) 900 = RENDER_ERR_LEASE_MISS) "a miss cannot be committed"
    check (planUpload t 0 [| a |] = RENDER_OK && planUpload t 0 [| a |] = RENDER_OK) "plans have no side effects"
    check (renderLeaseLive t 0 = 0 && t.Clients.[0].LeaseHighKey = 0 && renderCacheDevice t 0 5 = 0) "nothing planned is live"

    // Shapes of new leases, also at commit.
    let rejects expected label r =
        check (planUpload t 0 [| r |] = expected) label
        check (renderCacheCommit t 0 r 900 = expected && renderLeaseLive t 0 = 0) (label + " at commit")
    rejects RENDER_ERR_BAD_BOUNDS "partial upload" { a with UploadBytes = 99 }
    rejects RENDER_ERR_BAD_BOUNDS "longer upload" { a with UploadBytes = 101 }
    rejects RENDER_ERR_BAD_BOUNDS "slack after the data" { a with ByteSize = 104; UploadBytes = 104 }
    rejects RENDER_ERR_BAD_FORMAT "format" { a with Format = RENDER_FMT_BGRA8_UNORM }
    rejects RENDER_ERR_BAD_DIMS "height" { a with Height = 2 }
    for bindFlag in [RENDER_BIND_CONSTANT_BUFFER; RENDER_BIND_VERTEX_BUFFER ||| RENDER_BIND_INDEX_BUFFER; 0] do
        rejects RENDER_ERR_BAD_BIND "bind" { a with Bind = bindFlag }
    check (planUpload t 0 [| cold 1 5 (RENDER_GPU1_MAX_BUFFER_BYTES + 1) |] = RENDER_ERR_BAD_DIMS) "over 4 MiB"
    check (planUpload t 0 [| { a with UploadOffset = Int32.MinValue } |] = RENDER_ERR_BAD_BOUNDS) "INT_MIN with an upload"
    check (planUpload t 0 [| { a with UploadOffset = Int32.MinValue; UploadBytes = 0 } |] = RENDER_ERR_BAD_ARG) "INT_MIN alone"
    check (renderCacheCommit t 0 a 0 = RENDER_ERR_BAD_HANDLE && renderLeaseLive t 0 = 0) "no device ID"

    // Live: used by the exact descriptor only, private to its client, never replaced.
    commitLease t 0 a 900
    check (renderLeaseLive t 0 = 1 && renderLeaseBytes t 0 = 4096L) "leases are counted in pages"
    check (renderCacheLive t 0 = 0 && renderCacheBytes t 0 = 0L) "and not as textures"
    check (renderCacheDevice t 0 5 = 900 && renderCacheDevice t 1 5 = 0) "private key"
    let use5 = warm { a with ClientResId = 77 }
    check (planUpload t 0 [| use5 |] = RENDER_OK && planUpload t 1 [| use5 |] = RENDER_ERR_LEASE_MISS) "hit and foreign miss"
    check (planUpload t 0 [| { use5 with Bind = RENDER_BIND_INDEX_BUFFER } |] = RENDER_ERR_BAD_BIND) "other role"
    check (planUpload t 0 [| { use5 with Width = 96; ByteSize = 96 } |] = RENDER_ERR_BAD_DIMS) "other size"
    for r in [a; cold 1 4 100] do
        check (planUpload t 0 [| r |] = RENDER_ERR_BAD_HANDLE && renderCacheCommit t 0 r 901 = RENDER_ERR_BAD_HANDLE) "keys only go up"
    check (renderCacheCommit t 0 (warm a) 901 = RENDER_ERR_BAD_HANDLE && renderCacheDevice t 0 5 = 900) "a live lease stays"

    // Never read back or handed out.
    for r, length in [use5, 0L; cold 1 6 100, 100L] do
        let rcRead, _, _ = planFull t 0 [| r |] length 0 -1
        let rcOut, _, _ = planFull t 0 [| r |] length -1 0
        check (rcRead = RENDER_ERR_BAD_ARG && rcOut = RENDER_ERR_BAD_ARG) "no readback or export"

    // One namespace with textures, live or within one submission.
    commit t 0 (color 1 9 8 8) 902
    check (plan t 0 [| color 1 5 8 8 |] = RENDER_ERR_BAD_BIND && renderCacheCommit t 0 (color 1 5 8 8) 903 = RENDER_ERR_BAD_BIND) "texture under a lease's key"
    for r in [cold 1 9 100; warm (cold 1 9 100)] do
        check (planUpload t 0 [| r |] = RENDER_ERR_BAD_BIND && renderCacheCommit t 0 r 903 = RENDER_ERR_BAD_BIND) "lease under a texture's key"
    for second in [cold 2 10 64; warm (cold 2 10 64); coldAs RENDER_BIND_INDEX_BUFFER 2 10 64; color 2 10 8 8] do
        check (planUpload t 0 [| cold 1 10 64; second |] = RENDER_ERR_BAD_HANDLE) "key named twice"
        check (planUpload t 0 [| second; cold 1 10 64 |] <> RENDER_OK) "in either order"
    check (planUpload t 0 [| use5; warm a |] = RENDER_ERR_BAD_HANDLE) "live key named twice"

    // Release is exact, and its key is spent.
    let released = ResizeArray<int>()
    check (renderCacheRelease t 1 5 released.Add = RENDER_ERR_BAD_HANDLE && released.Count = 0) "foreign release"
    check (renderCacheRelease t 0 5 released.Add = RENDER_OK && renderCacheRelease t 0 5 released.Add = RENDER_ERR_BAD_HANDLE) "release once"
    check (Seq.toList released = [900] && renderCacheDevice t 0 9 = 902 && renderLeaseBytes t 0 = 0L) "released only the lease"
    check (planUpload t 0 [| use5 |] = RENDER_ERR_LEASE_MISS && planUpload t 0 [| a |] = RENDER_ERR_BAD_HANDLE) "stale key"
    check (planUpload t 1 [| cold 1 1 100 |] = RENDER_OK) "each client counts its own keys"
    printfn "PASS: 23. geometry lease keys, shapes, grants and lifecycle"

// 24. Uploads packed around new leases, and the lease quotas.
do
    let t = leasing 2
    let index id key bytes = coldAs RENDER_BIND_INDEX_BUFFER id key bytes
    let plain id bytes off = buffer id RENDER_BIND_CONSTANT_BUFFER bytes off bytes
    let texture off = tex 4 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW 8 8 off 256
    let target = { color 5 1 8 8 with UploadOffset = 0 }
    let mixed = [| plain 1 64 0; cold 2 1 100; target; texture 164; index 3 2 5000; plain 6 32 5420 |]
    let rcOf rs length =
        let rc, _, _ = planFull t 0 rs length -1 -1
        rc
    let rc, backed, slices = planFull t 0 mixed 5452L -1 -1
    check (rc = RENDER_OK && slices = [| 0; 4096; -1; 8192; 12288; 20480 |] && backed = 24576L) "mixed uploads"
    check (renderLeaseSourceOffset mixed 0 = 0 && renderLeaseSourceOffset mixed 1 = 64 && renderLeaseSourceOffset mixed 4 = 420) "source offsets"
    check (rcOf mixed 6000L = RENDER_OK && rcOf mixed 5451L = RENDER_ERR_BAD_BOUNDS) "within the grant"
    check (rcOf [| cold 1 1 100 |] 99L = RENDER_ERR_BAD_BOUNDS && rcOf [| cold 1 1 100 |] 0L = RENDER_ERR_BAD_ARG) "lease data within the grant"

    // Any gap or overlap is refused, before or after the lease.
    let patched i off = mixed |> Array.mapi (fun n r -> if n = i then { r with UploadOffset = off } else r)
    for i, off in [0, 4; 3, 0; 3, 168; 5, 5416; 5, 5424] do
        check (rcOf (patched i off) 6000L = RENDER_ERR_BAD_BOUNDS) "unpacked upload"
    // Without a new lease, uploads may lie anywhere, as before.
    check (rcOf [| plain 1 64 128; plain 2 64 0 |] 192L = RENDER_OK) "ordinary uploads in any order"
    commitLease t 0 mixed.[1] 900
    check (rcOf [| warm mixed.[1]; plain 1 64 128; plain 3 64 128 |] 192L = RENDER_OK) "also beside a live lease"

    // Keys go up within one submission too, and a failed one spends none.
    check (planUpload t 0 [| cold 1 4 64; index 2 3 64 |] = RENDER_ERR_BAD_HANDLE) "descending keys"
    let pair = [| cold 1 3 64; index 2 4 64 |]
    check (planUpload t 0 pair = RENDER_OK && planUpload t 0 pair = RENDER_OK) "retry after a failure"
    for i in [0; 1] do
        check (renderCacheCommit t 0 pair.[i] (901 + i) = RENDER_OK) "commit in order"
    check (renderLeaseLive t 0 = 3 && renderCacheDevice t 0 4 = 902) "both live"
    check (planUpload t 0 [| warm pair.[1]; warm pair.[0]; cold 3 5 64 |] = RENDER_OK) "live keys in any order"

    // Slots.
    for key = 5 to 9 do
        commitLease t 0 (cold 1 key 64) (900 + key)
    check (renderLeaseLive t 0 = RENDER_LEASE_CLIENT_SLOTS) "all slots"
    check (planUpload t 0 [| cold 1 10 64 |] = RENDER_ERR_TABLE_FULL && renderCacheCommit t 0 (cold 1 10 64) 910 = RENDER_ERR_TABLE_FULL) "slot limit"
    check (planUpload t 0 [| warm (cold 1 9 64) |] = RENDER_OK && plan t 0 [| color 1 10 8 8 |] = RENDER_OK) "live leases and textures still work"
    check (renderCacheRelease t 0 7 ignore = RENDER_OK && planUpload t 0 [| cold 1 10 64 |] = RENDER_OK) "a release makes room"
    check (planUpload t 0 [| cold 1 10 64; cold 2 11 64 |] = RENDER_ERR_TABLE_FULL) "new leases are counted together"

    // Bytes, in whole pages.
    let most = RENDER_GPU1_MAX_BUFFER_BYTES
    check (planUpload t 1 [| for i in 1 .. 3 -> cold i i most |] = RENDER_OK) "exactly 12 MiB"
    check (planUpload t 1 [| for i in 1 .. 4 -> cold i i (if i = 4 then 1 else most) |] = RENDER_ERR_TABLE_FULL) "one byte over"
    commitLease t 1 (cold 1 1 most) 920
    commitLease t 1 (cold 1 2 most) 921
    commitLease t 1 (cold 1 3 (most - 4096)) 922
    check (planUpload t 1 [| cold 1 4 4096 |] = RENDER_OK && planUpload t 1 [| cold 1 4 4097 |] = RENDER_ERR_TABLE_FULL) "last page"
    check (renderCacheCommit t 1 (cold 1 4 4097) 923 = RENDER_ERR_TABLE_FULL && t.Clients.[1].LeaseHighKey = 3) "refused commit"
    commitLease t 1 (cold 1 4 1) 923
    check (renderLeaseBytes t 1 = int64 RENDER_LEASE_CLIENT_BYTES) "full"

    // Lease data counts against the backing of its submission.
    let side = RENDER_GPU1_MAX_SIDE
    let rcBacked, _, _ = planFull t 0 [| { color 1 1 side side with UploadOffset = 0 }; cold 2 10 1 |] 1L 0 -1
    check (rcBacked = RENDER_ERR_BAD_BOUNDS) "aggregate with readback"
    printfn "PASS: 24. packed uploads around leases, and lease quotas"

// 25. Expiry of leases with their client.
do
    let t = leasing 2
    let released = ResizeArray<int>()
    commitLease t 0 (cold 1 7 64) 900
    commit t 0 (color 1 1 8 8) 901
    commitLease t 1 (cold 1 7 64) 902

    // Without the grant, no lease can be used, but all are still released.
    t.Clients.[0].ContextGranted <- false
    check (planUpload t 0 [| warm (cold 1 7 64) |] = RENDER_ERR_BAD_ARG && planUpload t 0 [| cold 1 8 64 |] = RENDER_ERR_BAD_ARG) "revoked"
    renderRetireClient t 0 ignore |> ignore
    check (renderCacheDevice t 0 7 = 0 && renderCacheRelease t 0 7 released.Add = RENDER_ERR_RETIRED) "retired keys are dead"
    check (renderCacheCommit t 0 (cold 1 8 64) 903 = RENDER_ERR_RETIRED && renderResetClient t 0 = RENDER_ERR_BAD_ARG) "no commit or reset"
    check (renderCacheDrop t 0 released.Add = 2 && renderCacheDrop t 0 released.Add = 0) "drop both kinds once"
    check (List.sort (List.ofSeq released) = [900; 901]) "each device resource released exactly once"

    // A lease alone blocks a reset too.
    renderRetireClient t 1 ignore |> ignore
    check (renderCacheLive t 1 = 0 && renderResetClient t 1 = RENDER_ERR_BAD_ARG) "no reset while a lease remains"

    // The next connection has no leases and no grant, and earlier keys stay spent.
    check (renderResetClient t 0 = RENDER_OK && renderLeaseLive t 0 = 0) "reset"
    check (planUpload t 0 [| cold 1 8 64 |] = RENDER_ERR_BAD_ARG) "no inherited grant"
    check (renderGrantContext t 0 = RENDER_OK && planUpload t 0 [| warm (cold 1 7 64) |] = RENDER_ERR_LEASE_MISS) "no inherited lease"
    check (planUpload t 0 [| cold 1 7 64 |] = RENDER_ERR_BAD_HANDLE && planUpload t 0 [| cold 1 8 64 |] = RENDER_OK) "keys keep going up"
    check (planUpload (leasing 1) 0 [| cold 1 1 64 |] = RENDER_OK) "a new table starts afresh"
    check (renderLeaseLive t -1 = 0 && renderLeaseBytes t 2 = 0L && renderCacheDrop t 2 ignore = 0) "bad client"
    printfn "PASS: 25. lease revocation, retirement and reset"

// 26. Commands may only read leases, as vertices or indices.
do
    let both = RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW
    let vertex, indexed, ordinary = 1, 2, 3
    let vertices id = set VIRGL_CCMD_SET_VERTEX_BUFFERS [| 16; 0; id |]
    let indices id = set VIRGL_CCMD_SET_INDEX_BUFFER [| id; 2; 0 |]
    let uniforms id = set VIRGL_CCMD_SET_UNIFORM_BUFFER [| 0; 0; 0; 16; id |]
    let inlineWrite id = set VIRGL_CCMD_RESOURCE_INLINE_WRITE [| id; 0; 0; 0; 0; 0; 0; 0; 1; 1; 1; 0 |]
    for state in [id; warm] do
        let resources =
            [| state (cold vertex 1 64)
               state (coldAs RENDER_BIND_INDEX_BUFFER indexed 2 64)
               buffer ordinary RENDER_BIND_VERTEX_BUFFER 64 0 0
               tex 4 RENDER_FMT_BGRA8_UNORM both 8 8 0 0
               buffer 5 RENDER_BIND_CONSTANT_BUFFER 64 0 0 |]
        let run words =
            let out = Array.zeroCreate<int> (Array.length words)
            renderValidateAndRewriteStream words resources [| 901; 902; 903; 904; 905 |] out, out
        let accepts label words expected = check (run words = (RENDER_OK, expected)) label
        accepts "leased vertices" (vertices vertex) (vertices 901)
        accepts "leased indices" (indices indexed) (indices 902)
        accepts "indices packed with vertices" (indices vertex) (indices 901)
        accepts "leased and ordinary vertices" (set VIRGL_CCMD_SET_VERTEX_BUFFERS [| 16; 0; vertex; 16; 0; ordinary |])
            (set VIRGL_CCMD_SET_VERTEX_BUFFERS [| 16; 0; 901; 16; 0; 903 |])
        check (fst (run (vertices indexed)) = RENDER_ERR_BAD_BIND) "leased indices as vertices"
        for lease in [vertex; indexed] do
            for words in [ surfaceOf 1 lease; viewOf 1 lease; uniforms lease; inlineWrite lease
                           copyOf lease ordinary 0 0 8 1; copyOf ordinary lease 0 0 8 1; copyOf lease 4 0 0 8 1
                           renderImageBlit 4 1 lease 1 0 0 0 0 8 8; renderImageBlit lease 1 4 1 0 0 0 0 8 8 ] do
                check (fst (run words) = RENDER_ERR_BAD_BIND) "lease written, or read in another way"

        // Ordinary buffers keep their policy, and no device ID can be named.
        accepts "ordinary uniforms" (uniforms 5) (uniforms 905)
        accepts "ordinary inline write" (inlineWrite ordinary) (inlineWrite 903)
        accepts "ordinary indices" (indices ordinary) (indices 903)
        accepts "ordinary copy" (copyOf ordinary 5 0 0 8 1) (copyOf 903 905 0 0 8 1)
        check (fst (run (vertices 901)) = RENDER_ERR_BAD_HANDLE) "raw device ID"
    printfn "PASS: 26. read-only use of leased geometry"

// 27. Descriptor budgets. Only persistent textures of a scoped client go past 16.
do
    let textures first count = [| for i in first .. first + count - 1 -> color i i 8 8 |] // key = client resource ID
    let buffers first count = [| for i in first .. first + count - 1 -> buffer i RENDER_BIND_VERTEX_BUFFER 64 0 0 |]
    let staged first count = [| for i in 0 .. count - 1 -> tex (first + i) RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW 4 4 (i * 64) 64 |]
    let withLast r (rs: RenderUser3dResource[]) = Array.append (Array.sub rs 0 (rs.Length - 1)) [| r |]

    // Without the context grant: 16 of any kind, and every one takes a handle.
    for t in [renderTableCreate 1; granted 1] do
        check (renderUser3dLimit t 0 = 16 && renderNeedsHandle t 0 (color 1 1 8 8)) "unscoped limit"
        check (plan t 0 (buffers 1 16) = RENDER_OK && plan t 0 (buffers 1 17) = RENDER_ERR_BAD_ARG) "16 unscoped descriptors"
    let cacheOnly = granted 1
    check (plan cacheOnly 0 (textures 1 16) = RENDER_OK && plan cacheOnly 0 (textures 1 17) = RENDER_ERR_BAD_ARG) "16 cache-only textures"
    check (plan cacheOnly 0 (Array.append (textures 1 16) (buffers 101 1)) = RENDER_ERR_BAD_ARG) "cache-only textures get no exemption"

    // The grant belongs to one client.
    let mixed = granted 2
    check (renderGrantContext mixed 0 = RENDER_OK) "scope one client"
    check (renderUser3dLimit mixed 0 = 24 && renderUser3dLimit mixed 1 = 16) "limits are per client"
    check (plan mixed 0 (textures 1 17) = RENDER_OK && plan mixed 1 (textures 1 17) = RENDER_ERR_BAD_ARG) "sibling keeps the old limit"

    // Totals.
    let t = leasing 1
    check (plan t 0 (textures 1 24) = RENDER_OK && plan t 0 (textures 1 25) = RENDER_ERR_BAD_ARG) "24 scoped descriptors"
    let target = { color 101 1 8 8 with UploadOffset = 0 }
    let frame = Array.append (textures 1 16) [| target; buffer 102 RENDER_BIND_VERTEX_BUFFER 64 0 64 |]
    for readback, output, expected in [-1, 16, 4096L; 16, -1, 8192L] do
        let rc, backed, slices = planFull t 0 frame 64L readback output
        check (rc = RENDER_OK && backed = expected) "8 + 8 textures, color and vertices"
        check (Array.forall ((=) -1) slices.[0 .. 15] && slices.[17] >= 0) "persistent textures have no backing"

    // Transient descriptors, in any order and beside any number of textures.
    check (plan t 0 (buffers 101 16) = RENDER_OK && plan t 0 (buffers 101 17) = RENDER_ERR_BAD_ARG) "16 transient buffers"
    for textureCount, transientCount, expected in [8, 16, RENDER_OK; 7, 17, RENDER_ERR_BAD_ARG] do
        for transient in [buffers 101 transientCount; staged 101 transientCount] do
            check (planUpload t 0 (Array.append (textures 1 textureCount) transient) = expected) "transients after textures"
            check (planUpload t 0 (Array.append transient (textures 1 textureCount)) = expected) "transients before textures"
    let leases = [| for i in 201 .. 208 -> cold i i 64 |]
    let besideLeases leases textureCount bufferCount =
        planUpload t 0 (Array.concat [textures 1 textureCount; leases; buffers 101 bufferCount])
    check (besideLeases leases 8 8 = RENDER_OK && besideLeases leases 7 9 = RENDER_ERR_BAD_ARG) "new leases are transient"
    check (renderCacheLive t 0 = 0 && renderLeaseLive t 0 = 0 && t.LiveResources = 0) "plans change nothing"
    for r in leases do commitLease t 0 r (1000 + r.ClientResId)
    let live = Array.map warm leases
    check (besideLeases live 8 8 = RENDER_OK && besideLeases live 7 9 = RENDER_ERR_BAD_ARG) "live leases are transient"

    // A descriptor that only looks persistent fails as it does in a small submission.
    let all = textures 1 24
    let last = all.[23]
    let rejects expected label r =
        check (planUpload t 0 (withLast r all) = expected) label
    rejects RENDER_ERR_BAD_HANDLE "key alias" { last with UploadOffset = -1 }
    rejects RENDER_ERR_BAD_HANDLE "client resource ID alias" { last with ClientResId = 1 }
    rejects RENDER_ERR_BAD_ARG "INT_MIN" { last with UploadOffset = Int32.MinValue }
    rejects RENDER_ERR_BAD_BOUNDS "key with an upload" { last with UploadBytes = last.ByteSize }
    rejects RENDER_ERR_BAD_BIND "not an attachment" { last with Bind = RENDER_BIND_SAMPLER_VIEW }
    rejects RENDER_ERR_BAD_BIND "key of a lease" { last with UploadOffset = -201 }
    rejects RENDER_ERR_LEASE_MISS "buffer under an unused key" (warm (cold 24 24 64))
    for readback, output in [23, -1; -1, 23] do
        let rc, _, _ = planFull t 0 all 0L readback output
        check (rc = RENDER_ERR_BAD_ARG) "a persistent texture is neither read back nor exported"

    // Live keys must repeat their descriptors, and are never replaced.
    for r in all do commit t 0 r (900 + r.ClientResId)
    check (plan t 0 all = RENDER_OK) "24 live textures"
    rejects RENDER_ERR_BAD_FORMAT "other format" { last with Format = RENDER_FMT_RGBA8_UNORM }
    rejects RENDER_ERR_BAD_BIND "other bind" { last with Bind = RENDER_BIND_RENDER_TARGET }
    rejects RENDER_ERR_BAD_DIMS "other dimensions" { last with Width = 16; Height = 4 }
    rejects RENDER_ERR_BAD_BOUNDS "other size" { last with ByteSize = last.ByteSize + 4 }
    check (renderCacheCommit t 0 last 999 = RENDER_ERR_BAD_HANDLE && renderCacheDevice t 0 24 = 924) "live key stays"

    // A full submission fits the unchanged table of 16 handles, wherever its textures stand.
    let full = Array.concat [textures 1 4; buffers 101 8; textures 5 4; buffers 109 8]
    check (plan t 0 full = RENDER_OK) "interleaved"
    let needing = Array.filter (renderNeedsHandle t 0) full
    check (needing.Length = 16 && Array.forall (fun (r: RenderUser3dResource) -> r.Target = RENDER_TARGET_BUFFER) needing) "handles for transients only"
    let handles = [| for _ in needing do
                        let struct (rc, h) = renderCreateGpu1 t 0 (bufReq 64) 0
                        check (rc = RENDER_OK) "transient handle"
                        yield h |]
    check (renderCreateGpu1 t 0 (bufReq 64) 0 = struct (RENDER_ERR_TABLE_FULL, -1)) "no 17th handle"
    let released = ResizeArray<int>()
    let onRelease (info: RenderReleaseInfo) = released.Add info.DeviceId
    for h in handles do
        check (renderDestroy t 0 h onRelease = RENDER_OK && renderDestroy t 0 h onRelease = RENDER_ERR_BAD_HANDLE) "release a handle once"
    check (released.Count = 16 && t.LiveResources = 0 && renderCacheLive t 0 = 24) "handles released, textures kept"
    check (Array.forall (renderNeedsHandle t 0) live) "live leases need handles"

    // Streams can name the last descriptor.
    let out = Array.zeroCreate<int> 6
    let devices = [| for r in all -> renderCacheDevice t 0 (renderCacheKey r) |]
    check (renderValidateAndRewriteStream (surfaceOf 1 24) all devices out = RENDER_OK && out = surfaceOf 1 924) "24th resource rewritten"
    printfn "PASS: 27. scoped descriptor budget"

// 28. The larger budget ends with its scope, and no quota grew with it.
do
    let textures first count = [| for i in first .. first + count - 1 -> color i i 4 4 |]
    let t = leasing 1
    for client in [-1; 1] do
        check (renderUser3dLimit t client = 16 && not (renderIsScoped t client)) "limit of a bad client"
        check (plan t client (textures 1 17) = RENDER_ERR_BAD_CLIENT) "bad client"
    for r in textures 1 17 do commit t 0 r (900 + r.ClientResId)
    t.Clients.[0].ContextGranted <- false
    check (renderUser3dLimit t 0 = 16 && renderNeedsHandle t 0 (color 1 1 4 4)) "limit after revocation"
    check (plan t 0 (textures 1 16) = RENDER_OK && plan t 0 (textures 1 17) = RENDER_ERR_BAD_ARG) "live keys do not keep the budget"
    check (renderGrantContext t 0 = RENDER_OK && plan t 0 (textures 1 17) = RENDER_OK) "granted again"
    renderRetireClient t 0 ignore |> ignore
    check (renderUser3dLimit t 0 = 16 && plan t 0 (textures 1 17) = RENDER_ERR_RETIRED) "retired scope"
    check (renderCacheDrop t 0 ignore = 17 && renderResetClient t 0 = RENDER_OK) "reset"
    check (renderUser3dLimit t 0 = 16 && plan t 0 (textures 1 17) = RENDER_ERR_BAD_ARG) "no inherited budget"

    // 64 slots.
    let slots = leasing 1
    for r in textures 1 47 do commit slots 0 r (1000 + r.ClientResId)
    check (plan slots 0 (textures 48 17) = RENDER_OK && plan slots 0 (textures 48 18) = RENDER_ERR_TABLE_FULL) "slot limit"
    check (plan slots 0 (textures 41 24) = RENDER_OK) "live keys need no new slot"
    check (renderCacheRelease slots 0 1 ignore = RENDER_OK && plan slots 0 (textures 48 18) = RENDER_OK) "a release makes room"

    // 256 MiB, and 64 MiB of backing in one submission.
    let side = RENDER_GPU1_MAX_SIDE
    let bytes = leasing 1
    let large = [| for i in 101 .. 104 -> color i i side side |]
    check (plan bytes 0 large = RENDER_OK) "exactly 256 MiB"
    check (plan bytes 0 (Array.append large (textures 1 20)) = RENDER_ERR_TABLE_FULL) "byte limit"
    check (plan bytes 0 (Array.append large.[0 .. 2] (textures 1 20)) = RENDER_OK) "below the byte limit"
    let upload id w h = tex id RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW w h 0 (w * h * 4)
    let backing uploads =
        let rc, _, _ = planFull bytes 0 (Array.append (textures 1 20) uploads) (int64 RENDER_GPU1_MAX_BACKED_BYTES) -1 -1
        rc
    check (backing [| upload 201 side side |] = RENDER_OK) "exactly 64 MiB of backing"
    check (backing [| upload 201 side side; upload 202 1 1 |] = RENDER_ERR_BAD_BOUNDS) "backing limit"
    printfn "PASS: 28. scoped budget lifetime and unchanged quotas"

// Cubes: six packed faces, sampled only.
let cube id fmt side off up = res id RENDER_TARGET_CUBE fmt RENDER_BIND_SAMPLER_VIEW side side (6 * side * side * 4) off up
let keptCube id key side = cube id RENDER_FMT_RGBA8_UNORM side -key 0
let sentCube id side off = cube id RENDER_FMT_BGRA8_UNORM side off (6 * side * side * 4)

// 29. Shapes, uploads and persistence of cubes.
do
    check (RENDER_TARGET_CUBE = 4) "PIPE_TEXTURE_CUBE"
    let reqOf (r: RenderUser3dResource) : RenderCreateReq =
        { Target = r.Target; Format = r.Format; Bind = r.Bind; Width = r.Width; Height = r.Height; ByteSize = r.ByteSize }
    let create r = renderValidateGpu1Create (reqOf r)
    let a = sentCube 1 40 0
    let bytes = 38400
    check (a.ByteSize = bytes && create a = RENDER_OK && create (keptCube 1 5 1) = RENDER_OK) "both formats"
    check (renderValidateCreate (reqOf a) = RENDER_ERR_BAD_ARG) "no cubes on the desktop path"
    for fmt in [0; RENDER_FMT_R8_UNORM; RENDER_FMT_DEPTH32F; RENDER_FMT_DEPTH24_STENCIL8; RENDER_FMT_RGBA16_FLOAT; 7] do
        check (create { a with Format = fmt } = RENDER_ERR_BAD_FORMAT) "cube format"
    for bindFlag in [0; RENDER_BIND_RENDER_TARGET; RENDER_BIND_OFFSCREEN_MASK; RENDER_BIND_SAMPLER_VIEW ||| RENDER_BIND_SCANOUT; RENDER_BIND_VERTEX_BUFFER] do
        check (create { a with Bind = bindFlag } = RENDER_ERR_BAD_BIND) "cube bind"
    for w, h in [40, 39; 39, 40; 0, 0; -40, -40; 4097, 4097; 65536, 65536; Int32.MaxValue, Int32.MaxValue] do
        check (create { a with Width = w; Height = h } = RENDER_ERR_BAD_DIMS) "cube dimensions"
    for size in [bytes - 1; bytes + 1; bytes / 6; 0; Int32.MaxValue] do
        check (create { a with ByteSize = size } = RENDER_ERR_BAD_BOUNDS) "cube size is exact"
    // 6 * 1672 * 1672 * 4 is just below 64 MiB.
    check (create (keptCube 1 5 1672) = RENDER_OK && create (keptCube 1 5 1673) = RENDER_ERR_BAD_DIMS) "largest cube"
    check (create (keptCube 1 5 4096) = RENDER_ERR_BAD_DIMS) "allowed side, but too many bytes"

    // A transient cube is uploaded in full, into one slice of whole pages.
    let t = granted 1
    let rcOf rs length readback output =
        let rc, _, _ = planFull t 0 rs length readback output
        rc
    let rc, backed, slices = planFull t 0 [| tex 2 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW 4 4 0 64; sentCube 1 40 64 |] 38464L -1 -1
    check (rc = RENDER_OK && backed = 45056L && slices = [| 0; 4096 |]) "one page-rounded slice"
    let length = int64 bytes
    check (rcOf [| a |] length -1 -1 = RENDER_OK && rcOf [| a |] (length - 1L) -1 -1 = RENDER_ERR_BAD_BOUNDS) "within the grant"
    check (rcOf [| a |] 0L -1 -1 = RENDER_ERR_BAD_ARG) "upload without a grant"
    for r in [ { a with UploadBytes = bytes - 4 }; { a with UploadBytes = bytes / 6 }; { a with UploadBytes = bytes + 4 }; { a with UploadBytes = -1 }
               { a with UploadOffset = -5 }; { a with UploadOffset = 1 }; { a with UploadOffset = Int32.MaxValue } ] do
        check (rcOf [| r |] length -1 -1 = RENDER_ERR_BAD_BOUNDS) "partial or misplaced upload"
    check (rcOf [| { a with UploadBytes = 0 } |] length -1 -1 = RENDER_ERR_BAD_ARG) "unnamed empty cube"
    check (rcOf [| a |] length 0 -1 = RENDER_ERR_BAD_FORMAT && rcOf [| a |] length -1 0 = RENDER_ERR_BAD_ARG) "no readback or export"
    // The largest cube takes 16381 of 16384 pages.
    let large = sentCube 1 1672 0
    let besides h = rcOf [| large; tex 2 RENDER_FMT_BGRA8_UNORM RENDER_BIND_SAMPLER_VIEW 64 h 0 (64 * h * 4) |] (int64 RENDER_GPU1_MAX_BACKED_BYTES) -1 -1
    check (besides 48 = RENDER_OK && besides 49 = RENDER_ERR_BAD_BOUNDS) "aggregate backing"

    // The upload names one face's dimensions and all six faces' bytes.
    let struct (crc, h) = renderCreateGpu1 t 0 (reqOf a) 0
    check (crc = RENDER_OK && t.LiveResources = 1) "one slot"
    let good = uploadReq h 0 bytes bytes 160 40 40
    check (renderBeginUpload t 0 good = RENDER_OK && renderEndUpload t 0 h = RENDER_OK) "full upload"
    for w, height in [39, 40; 40, 39; 40, 240] do
        check (renderBeginUpload t 0 { good with Width = w; Height = height } = RENDER_ERR_BAD_DIMS) "upload dimensions"
    for bad in [ { good with RowStride = 164 }; { good with RowStride = 156 }; { good with Length = bytes - 4 }; { good with Length = bytes / 6 }
                 { good with Offset = 4 }; { good with Offset = 4; Length = bytes - 4 }; { good with SrcBytes = bytes - 1 } ] do
        check (renderBeginUpload t 0 bad = RENDER_ERR_BAD_BOUNDS) "upload layout"
    check (renderAcquirePresent t 0 (presentReq h 0 bytes 160 RENDER_FMT_BGRA8_UNORM) = struct (RENDER_ERR_BAD_BIND, 0L)) "never presented"
    check (renderDestroy t 0 h ignore = RENDER_OK && t.PendingOps = 0 && t.LiveResources = 0) "released"

    // Persistence: one cache slot, the exact shape, and one namespace with all other keys.
    let kept = keptCube 1 5 8
    check (renderIsPersistentTexture kept && not (renderIsPersistentTexture a)) "persistent form"
    check (plan (renderTableCreate 1) 0 [| kept |] = RENDER_ERR_BAD_ARG) "ungranted"
    let t = leasing 2
    check (renderNeedsHandle (granted 1) 0 kept && not (renderNeedsHandle t 0 kept) && renderNeedsHandle t 0 a) "handles"
    let rc, backed, slices = planFull t 0 [| kept |] 0L -1 -1
    check (rc = RENDER_OK && backed = 0L && slices = [| -1 |]) "no backing"
    check (renderCacheCommit t 0 { kept with Bind = RENDER_BIND_OFFSCREEN_MASK } 900 = RENDER_ERR_BAD_BIND) "the driver's bind stays out of the table"
    commit t 0 kept 900
    check (renderCacheLive t 0 = 1 && renderCacheBytes t 0 = 1536L && renderCacheDevice t 0 5 = 900 && renderCacheDevice t 1 5 = 0) "all six faces are charged"
    check (plan t 0 [| { kept with ClientResId = 77 } |] = RENDER_OK) "reuse"
    check (plan t 0 [| { kept with Format = RENDER_FMT_BGRA8_UNORM } |] = RENDER_ERR_BAD_FORMAT) "other format"
    check (plan t 0 [| keptCube 1 5 4 |] = RENDER_ERR_BAD_DIMS) "other side"
    check (plan t 0 [| color 1 5 8 8 |] = RENDER_ERR_BAD_BIND) "cube key as a 2D texture"
    commit t 0 (color 1 6 8 8) 901
    commitLease t 0 (cold 1 7 64) 902
    for key in [6; 7] do
        check (plan t 0 [| keptCube 1 key 8 |] = RENDER_ERR_BAD_BIND) "key of something else"
    check (plan t 0 [| kept; color 2 5 8 8 |] = RENDER_ERR_BAD_HANDLE) "key named twice"
    check (renderCacheCommit t 0 kept 903 = RENDER_ERR_BAD_HANDLE && renderCacheDevice t 0 5 = 900) "never replaced"
    // The target is compared even where every other field agrees.
    let slot = t.Clients.[0].Cache |> Array.find (fun s -> s.CacheKey = 5)
    slot.CacheTarget <- RENDER_TARGET_TEX2D
    check (plan t 0 [| kept |] = RENDER_ERR_BAD_BIND) "other target"
    slot.CacheTarget <- RENDER_TARGET_CUBE
    for readback, output in [0, -1; -1, 0] do
        let rc, _, _ = planFull t 0 [| kept |] 0L readback output
        check (rc = RENDER_ERR_BAD_ARG) "neither read back nor exported"
    let released = ResizeArray<int>()
    check (renderCacheRelease t 0 5 released.Add = RENDER_OK && Seq.toList released = [900] && slot.CacheTarget = 0) "release"

    // Quotas count whole cubes.
    for key = 1 to 4 do commit t 1 (keptCube 1 key 1672) (910 + key)
    check (plan t 1 [| keptCube 1 5 48 |] = RENDER_OK && plan t 1 [| keptCube 1 5 64 |] = RENDER_ERR_TABLE_FULL) "byte quota"
    check (plan (leasing 1) 0 [| for i in 1 .. 24 -> keptCube i i 4 |] = RENDER_OK) "scoped descriptor budget"
    renderRetireClient t 1 ignore |> ignore
    check (renderCacheDevice t 1 1 = 0 && renderCacheDrop t 1 ignore = 4) "expiry"
    printfn "PASS: 29. cube shapes, uploads, persistence and quotas"

// 30. Commands on cubes: clears by the driver, one sampler view, and copies to faces.
do
    // The driver clears each face through its own surface.
    let kept = keptCube 1 5 8
    let clear = renderInitialResourceClear 42 kept
    let one = renderInitialClear 42 kept.Format
    check (clear.Length = 6 * one.Length) "six clears"
    for face = 0 to 5 do
        let expected = Array.copy one
        expected.[5] <- face ||| (face <<< 16)
        check (Array.sub clear (face * one.Length) one.Length = expected) "clear of one face"
    let context = newContext ()
    check ((execute context clear).Length = 6 && context.Objects.Count = 0) "every surface is destroyed"
    checkIdle context
    for r in [color 1 5 8 8; depth 1 5 8 8] do
        check (renderInitialResourceClear 42 r = renderInitialClear 42 r.Format) "other clears are unchanged"

    let sampled id w h = tex id RENDER_FMT_RGBA8_UNORM RENDER_BIND_SAMPLER_VIEW w h 0 (w * h * 4)
    let resources =
        [| kept
           sentCube 2 8 0
           sampled 3 4 2
           tex 4 RENDER_FMT_RGBA8_UNORM RENDER_BIND_OFFSCREEN_MASK 8 8 0 0
           buffer 5 RENDER_BIND_VERTEX_BUFFER 64 0 0
           tex 6 RENDER_FMT_DEPTH32F RENDER_BIND_DEPTH_STENCIL 8 8 0 0
           tex 7 RENDER_FMT_DEPTH32F RENDER_BIND_DEPTH_STENCIL 8 8 0 0 |]
    let runWith (rs: RenderUser3dResource[]) words =
        let out = Array.zeroCreate<int> (Array.length words)
        renderValidateAndRewriteStream words rs (rs |> Array.map (fun r -> 900 + r.ClientResId)) out, out
    let run words = runWith resources words
    let rcOf words = fst (run words)

    // Exactly one form of view.
    let cubeView handle id fmt = create VIRGL_OBJ_SAMPLER_VIEW [| handle; id; (4 <<< 24) ||| fmt; 5 <<< 16; 0; 0x688 |]
    check (run (cubeView 1 1 67) = (RENDER_OK, cubeView 1 901 67)) "view of a persistent cube"
    check (run (cubeView 1 2 1) = (RENDER_OK, cubeView 1 902 1)) "view of a transient cube"
    let patched at value =
        let words = cubeView 1 1 67
        words.[at] <- value
        rcOf words
    for fmt in [1; 2; 104; 94; 0] do
        check (patched 3 ((4 <<< 24) ||| fmt) = RENDER_ERR_BAD_FORMAT) "view in another format"
    for target in [0; 2; 5; 8; 0x84] do
        check (patched 3 ((target <<< 24) ||| 67) = RENDER_ERR_BAD_ARG) "cube viewed as another target"
    for at, value in [4, 0; 4, 5; 4, (4 <<< 16); 4, (6 <<< 16); 4, (5 <<< 16) ||| 1; 5, 1; 5, 256; 6, 0; 6, 0x689] do
        check (patched at value = RENDER_ERR_BAD_ARG) "layers, levels and swizzle"
    let payload = (cubeView 1 1 67).[1 ..]
    for words in [payload.[.. 4]; Array.append payload [| 0 |]] do
        check (rcOf (create VIRGL_OBJ_SAMPLER_VIEW words) = RENDER_ERR_BAD_STREAM) "view length"
    check (rcOf (create VIRGL_OBJ_SAMPLER_VIEW payload.[.. 1]) = RENDER_ERR_BAD_ARG) "view without a target"
    for id in [3; 4; 5] do
        check (rcOf (cubeView 1 id 67) = RENDER_ERR_BAD_ARG) "another resource viewed as a cube"
    check (rcOf (viewOf 1 4) = RENDER_OK && rcOf (create VIRGL_OBJ_SAMPLER_VIEW [| 1; 4; 67; 0; 0; 0 |]) = RENDER_OK) "2D views are unchanged"

    // Only the fragment stage samples cubes.
    let views stage handles = set VIRGL_CCMD_SET_SAMPLER_VIEWS (Array.append [| stage; 0 |] handles)
    let both = Array.append (cubeView 1 1 67) (viewOf 2 4)
    check (rcOf (Array.append both (views 1 [| 2; 0; 1 |])) = RENDER_OK) "fragment views"
    check (rcOf (Array.append both (views 0 [| 2; 0 |])) = RENDER_OK) "2D vertex view"
    for stage in [0; 2] do
        for handles in [[| 1 |]; [| 2; 0; 1 |]] do
            check (rcOf (Array.append both (views stage handles)) = RENDER_ERR_BAD_BIND) "cube in another stage"
    let destroyView = pkt VIRGL_CCMD_DESTROY_OBJECT VIRGL_OBJ_SAMPLER_VIEW [| 1 |]
    check (rcOf (Array.concat [cubeView 1 1 67; destroyView; viewOf 1 4; views 0 [| 1 |]]) = RENDER_OK) "handle reused for a 2D view"

    // Copies to single faces.
    let faceCopy dst src x y face w h = set VIRGL_CCMD_RESOURCE_COPY_REGION [| dst; 0; x; y; face; src; 0; 0; 0; 0; w; h; 1 |]
    for face = 0 to 5 do
        check (run (faceCopy 1 3 4 6 face 4 2) = (RENDER_OK, faceCopy 901 903 4 6 face 4 2)) "copy to a face"
    for face in [-1; 6; Int32.MaxValue; Int32.MinValue] do
        check (rcOf (faceCopy 1 3 0 0 face 4 2) = RENDER_ERR_BAD_ARG) "invalid face"
    for x, y, w, h in [5, 0, 4, 2; 0, 7, 4, 2; -1, 0, 4, 2; 0, -1, 4, 2; Int32.MaxValue, 0, 4, 2; 0, 0, 3, 2; 0, 0, 4, 1; 0, 0, 8, 2; 0, 0, 0, 0] do
        check (rcOf (faceCopy 1 3 x y 0 w h) = RENDER_ERR_BAD_BOUNDS) "copy out of bounds, or of part of the source"
    for at, value in [2, 1; 7, 1; 8, 1; 9, 1; 10, 1; 13, 0; 13, 2] do
        let words = faceCopy 1 3 0 0 0 4 2
        words.[at] <- value
        check (rcOf words = RENDER_ERR_BAD_ARG) "level, source origin or depth"
    let from staging = fst (runWith [| kept; staging |] (faceCopy 1 3 0 0 0 4 2))
    let staging = sampled 3 4 2
    check (from staging = RENDER_OK) "staging texture"
    check (from { staging with Format = RENDER_FMT_BGRA8_UNORM } = RENDER_ERR_BAD_FORMAT) "staging format"
    for r in [ { staging with Bind = RENDER_BIND_OFFSCREEN_MASK }; { staging with UploadOffset = -9 }; { staging with UploadOffset = -9; UploadBytes = 0 }
               buffer 3 RENDER_BIND_VERTEX_BUFFER 32 0 32 ] do
        check (from r = RENDER_ERR_BAD_BIND) "not a staging texture"
    for r in [{ staging with UploadBytes = 0 }; { staging with ByteSize = 36 }; { staging with ByteSize = 36; UploadBytes = 36 }] do
        check (from r = RENDER_ERR_BAD_BOUNDS) "staging not tightly uploaded"
    check (fst (runWith [| kept; sampled 3 9 1 |] (faceCopy 1 3 0 0 0 9 1)) = RENDER_ERR_BAD_BOUNDS) "staging wider than a face"
    for dst, src in [2, 3; 4, 1; 3, 2; 1, 1; 1, 2; 5, 1] do
        check (rcOf (faceCopy dst src 0 0 0 4 2) = RENDER_ERR_BAD_BIND) "transient destination, or a cube as the source"

    // Nothing else may use a cube.
    for id in [1; 2] do
        for words in [ surfaceOf 1 id
                       set VIRGL_CCMD_SET_VERTEX_BUFFERS [| 16; 0; id |]
                       set VIRGL_CCMD_SET_INDEX_BUFFER [| id; 2; 0 |]
                       set VIRGL_CCMD_SET_UNIFORM_BUFFER [| 1; 0; 0; 16; id |]
                       set VIRGL_CCMD_RESOURCE_INLINE_WRITE [| id; 0; 0; 0; 0; 0; 0; 0; 1; 1; 1; 0 |]
                       renderImageBlit 4 67 id 67 0 0 0 0 8 8
                       renderImageBlit id 67 4 67 0 0 0 0 8 8 ] do
            check (rcOf words = RENDER_ERR_BAD_BIND) "illegal use of a cube"

    // The replay sees no resources, so a layer of anything else must stop here.
    for dst, src in [4, 3; 6, 7; 5, 5; 5, 4; 6, 4] do
        for layer in [1; 5; 6; -1] do
            check (rcOf (faceCopy dst src 0 0 layer 4 2) = RENDER_ERR_BAD_ARG) "layer of another target"
    check (rcOf (faceCopy 6 7 0 0 0 4 2) = RENDER_OK && rcOf (faceCopy 5 5 0 0 0 4 1) = RENDER_OK) "layer 0 keeps its policy"

    let empty = renderEmptyReplay ()
    let faces = Array.concat [ for face in 0 .. 5 -> faceCopy 1 3 0 0 face 4 2 ]
    let _, rewritten = run faces
    let struct (rc, out, next) = renderPrepareReplay empty rewritten
    check (rc = RENDER_OK && obj.ReferenceEquals(out, rewritten) && same next empty) "face copies pass through"
    let words = Array.concat [faces; cubeView 1 1 67; views 1 [| 1 |]]
    let rcMixed, rewritten = run words
    let struct (rc, out, next) = renderPrepareReplay empty rewritten
    check (rcMixed = RENDER_OK && rc = RENDER_OK && out.[.. rewritten.Length - 1] = rewritten && next.ReplayWords.Length = 0) "copies before a view"
    let context = newContext ()
    execute context out |> ignore
    checkIdle context
    for face in [-1; 6] do
        for tail in [[||]; blendOf 1 0] do
            let struct (rc, out, _) = renderPrepareReplay empty (Array.append (faceCopy 901 903 0 0 face 4 2) tail)
            check (rc = RENDER_ERR_BAD_ARG && out.Length = 0) "invalid face in a replay"
    printfn "PASS: 30. cube clears, views, face copies and refused uses"

printfn "ALL GPU RENDER SEAM CHECKS PASS"
