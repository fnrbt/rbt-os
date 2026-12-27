// Host unit tests for the VirGL / 3D render-grant seam (os/gpu_render_seam.fs).
// Run: dotnet fsi --exec scripts/test_gpu_render_seam.fsx
#load "../os/gpu_render_seam.fs"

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

    // Client 1 cannot resolve, upload, draw, present, fence-release, or destroy client 0's unique handle (h0Only).
    let mutable released = 0
    let onRel _ = released <- released + 1
    // v1 occupies slot 1 on client 1 with gen 1, so destroy+recreate on client 0 gives h0Only a generation client 1 never held.
    let struct (rc0c, h0Foreign) =
        if renderDestroy t 0 h0Only onRel = RENDER_OK then
            renderCreate t 0 (texReq 32 16 RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW)) 103
        else struct (RENDER_ERR_BAD_ARG, -1)
    check (rc0c = RENDER_OK && released = 1 && h0Foreign <> v1) "prepare foreign handle on client 0"
    check (renderDeviceId t 1 h0Foreign = 0) "cross-client deviceId denied"
    check (not (renderCanReuse t 1 h0Foreign)) "cross-client canReuse denied"
    check (renderFenceState t 1 h0Foreign = RENDER_ERR_BAD_HANDLE) "cross-client fenceState denied"
    check (renderBeginUpload t 1 (uploadReq h0Foreign 0 2048 2048 128 32 16) = RENDER_ERR_BAD_HANDLE) "cross-client upload denied"
    check (renderBeginDraw t 1 { TargetHandle = h0Foreign; VertexHandle = v1; ClearRgb = 0; CommandCount = 1; StreamBytes = 64 } = RENDER_ERR_BAD_HANDLE) "cross-client draw target denied"
    check (renderBeginDraw t 1 { TargetHandle = h1; VertexHandle = h0Foreign; ClearRgb = 0; CommandCount = 1; StreamBytes = 64 } = RENDER_ERR_BAD_HANDLE) "cross-client draw vertex denied"
    check (renderAcquirePresent t 1 (presentReq h0Foreign 0 2048 128 RENDER_FMT_BGRA8_UNORM) = struct (RENDER_ERR_BAD_HANDLE, 0L)) "cross-client present denied"
    check (renderDestroy t 1 h0Foreign onRel = RENDER_ERR_BAD_HANDLE) "cross-client destroy denied"
    check (released = 1 && t.LiveResources = 4 && t.PendingOps = 0) "cross-client denials had no side effects"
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

    // Invalid draw and present parameters.
    check (renderBeginDraw t 0 { TargetHandle = vbuf; VertexHandle = vbuf; ClearRgb = 0; CommandCount = 1; StreamBytes = 64 } = RENDER_ERR_BAD_BIND) "draw to buffer denied"
    check (renderBeginDraw t 0 { TargetHandle = tex; VertexHandle = tex; ClearRgb = 0; CommandCount = 1; StreamBytes = 64 } = RENDER_ERR_BAD_BIND) "draw with tex vertex denied"
    check (renderBeginDraw t 0 { TargetHandle = tex; VertexHandle = vbuf; ClearRgb = 0x01000000; CommandCount = 1; StreamBytes = 64 } = RENDER_ERR_BAD_ARG) "invalid clear alpha denied"
    check (renderBeginDraw t 0 { TargetHandle = tex; VertexHandle = vbuf; ClearRgb = 0; CommandCount = 0; StreamBytes = 64 } = RENDER_ERR_BAD_ARG) "zero commands denied"
    check (renderBeginDraw t 0 { TargetHandle = tex; VertexHandle = vbuf; ClearRgb = 0; CommandCount = 5; StreamBytes = 64 } = RENDER_ERR_BAD_ARG) "too many commands denied"
    check (renderBeginDraw t 0 { TargetHandle = tex; VertexHandle = vbuf; ClearRgb = 0; CommandCount = 1; StreamBytes = RENDER_MAX_SUBMIT_BYTES + 4 } = RENDER_ERR_BAD_BOUNDS) "oversized stream denied"
    check (renderBeginDraw t 0 { TargetHandle = tex; VertexHandle = vbuf; ClearRgb = 0; CommandCount = 1; StreamBytes = 63 } = RENDER_ERR_BAD_BOUNDS) "unaligned stream denied"
    check (renderBeginDraw t 0 { TargetHandle = tex; VertexHandle = vbuf; ClearRgb = 0; CommandCount = 2; StreamBytes = 64 } = RENDER_ERR_BAD_BOUNDS) "undersized vertex buffer for draw denied"
    check (renderAcquirePresent t 0 (presentReq tex 0 texBytes 64 RENDER_FMT_RGBA8_UNORM) = struct (RENDER_ERR_BAD_FORMAT, 0L)) "present format mismatch denied"
    check (renderAcquirePresent t 0 (presentReq tex 4 texBytes 64 RENDER_FMT_BGRA8_UNORM) = struct (RENDER_ERR_BAD_BOUNDS, 0L)) "present range overflow denied"
    check (renderAcquirePresent t 0 (presentReq tex 0 texBytes 60 RENDER_FMT_BGRA8_UNORM) = struct (RENDER_ERR_BAD_BOUNDS, 0L)) "present short stride denied"
    check (renderAcquirePresent t 0 (presentReq vbuf 0 256 256 RENDER_FMT_R8_UNORM) = struct (RENDER_ERR_BAD_BIND, 0L)) "present vertex buffer denied"

    // Zero side effects verified.
    check (t.LiveResources = live0 && t.NextDeviceId = dev0 && t.NextFence = fence0 && t.PendingOps = dma0) "no side effects from rejected ops"
    check (renderFenceState t 0 tex = RENDER_FENCE_IDLE && renderCanReuse t 0 tex) "target slot untouched"
    printfn "PASS: 3. invalid format / oversized dims / OOB upload / bad draw & present denied with no side effects"

// 4. Acquire/release fence lifecycle: reuse denied while active, allowed once released.
do
    let t = renderTableCreate 1
    let size = 16 * 12 * 4
    let struct (_, tex) = renderCreate t 0 (texReq 16 12 RENDER_FMT_BGRA8_UNORM (RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SCANOUT)) 30
    let struct (_, vbuf) = renderCreate t 0 (bufReq 256) 31
    let struct (prc, fence1) = renderAcquirePresent t 0 (presentReq tex 0 size 64 RENDER_FMT_BGRA8_UNORM)
    check (prc = RENDER_OK && fence1 > 0L) "acquire present fence"
    check (renderFenceState t 0 tex = RENDER_FENCE_ACQUIRE_ACTIVE && not (renderCanReuse t 0 tex) && t.PendingOps = 1) "acquire fence active"

    // Every mutating/reuse operation denied while acquire fence is active.
    let mutable released = 0
    check (renderBeginUpload t 0 (uploadReq tex 0 size size 64 16 12) = RENDER_ERR_FENCE_BUSY) "upload denied while fence active"
    check (renderBeginDraw t 0 { TargetHandle = tex; VertexHandle = vbuf; ClearRgb = 0; CommandCount = 1; StreamBytes = 64 } = RENDER_ERR_FENCE_BUSY) "draw denied while fence active"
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

    // Reuse via upload -> draw -> second acquire fence (strictly newer cookie) -> release -> destroy.
    check (renderBeginUpload t 0 (uploadReq tex 0 size size 64 16 12) = RENDER_OK && t.PendingOps = 1) "upload after release"
    check (renderEndUpload t 0 tex = RENDER_OK && t.PendingOps = 0) "end upload"
    check (renderBeginDraw t 0 { TargetHandle = tex; VertexHandle = vbuf; ClearRgb = 0x112233; CommandCount = 1; StreamBytes = 64 } = RENDER_OK && t.PendingOps = 1) "draw after release"
    check (renderEndDraw t 0 tex = RENDER_OK && t.PendingOps = 0) "end draw"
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
    check (renderBeginDraw t 1 { TargetHandle = c1a; VertexHandle = c1b; ClearRgb = 0; CommandCount = 1; StreamBytes = 64 } = RENDER_OK) "client 1 draw works"
    check (renderEndDraw t 1 c1a = RENDER_OK) "client 1 end draw works"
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
        let clientIds = [| 1; 2; 3; 4; 5 |]
        let devIds = [| 101; 102; 103; 104; 105 |]
        let outWords = Array.zeroCreate<int> good.Length
        check (renderValidateAndRewriteStream good clientIds devIds outWords = RENDER_OK) "valid VirGL3D stream accepted"
        check (good.[2] = 1 && outWords.[2] = 101) "color surface resId rewritten without mutating input"
        check (good.[8] = 2 && outWords.[8] = 102) "depth surface resId rewritten"
        check (good.[19] = 3 && outWords.[19] = 103) "VBO resId rewritten"
        check (good.[21] = 4 && outWords.[21] = 104) "IBO resId rewritten"
        check (good.[36] = 5 && outWords.[36] = 105) "UBO resId rewritten"

        // Negative VirGL3D stream checks.
        let badOut = Array.zeroCreate<int> 64
        check (renderValidateAndRewriteStream [| 0xFF |] clientIds devIds badOut = RENDER_ERR_BAD_OPCODE) "unknown opcode denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_CLEAR 0 8; 0 |] clientIds devIds badOut = RENDER_ERR_BAD_STREAM) "truncated packet denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_CREATE_OBJECT VIRGL_OBJ_SURFACE 5; 1; 999; 1; 0; 0 |] clientIds devIds badOut = RENDER_ERR_BAD_HANDLE) "unmapped resource ID denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_CREATE_OBJECT VIRGL_OBJ_SURFACE 5; 1; 1; 77; 0; 0 |] clientIds devIds badOut = RENDER_ERR_BAD_FORMAT) "disallowed surface format denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_CREATE_OBJECT VIRGL_OBJ_SHADER 6; 7; 4; 4; 10; 0; 0 |] clientIds devIds badOut = RENDER_ERR_BAD_ARG) "non-VS/FS shader stage denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_SET_SCISSOR_STATE 0 3; 0; 100; 50 |] clientIds devIds badOut = RENDER_ERR_BAD_BOUNDS) "inverted scissor denied"
        check (renderValidateAndRewriteStream [| pkt VIRGL_CCMD_BIND_SHADER 0 2; 99; 0 |] clientIds devIds badOut = RENDER_ERR_BAD_OBJECT) "unbound shader handle denied"
        printfn "PASS: 6. DEPTH32F (Z32F=18), buffer binds, and VirGL3D validator/rewriter"

printfn "ALL GPU RENDER SEAM CHECKS PASS"
