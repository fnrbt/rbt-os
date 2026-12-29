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
    check (plan t 0 [| buffer 1 RENDER_BIND_VERTEX_BUFFER 64 -9 0 |] = RENDER_ERR_BAD_ARG) "buffers are not persistent"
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

printfn "ALL GPU RENDER SEAM CHECKS PASS"
