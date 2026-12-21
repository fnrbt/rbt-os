[<AutoOpen>]
module GpuVirtio

open Rbt.Renderer.Virgl

// ============================================================================
// Virtio-GPU backend — extracted from gpu.fs
// ============================================================================

// Capability BARs may be above 4 GiB. Keep MMIO, CPU and DMA addresses distinct.
let mutable private vgpuCommon : MmioBase = mmioOf 0L
let mutable private vgpuDevice : MmioBase = mmioOf 0L
let mutable private vgpuNotify : MmioBase = mmioOf 0L
let mutable private vgpuNotifyMul = 0
let private vgpuQI = 4
let mutable private vgpuCmdBuf : KPtr = kptrNull
let mutable private vgpuControlLive = false
let mutable private vgpuVirgl = false
let mutable private vgpuFenceId = 0L
let mutable private vgpuPitch = 0<bytes>
let mutable private vgpuResource = 1
let mutable private vgpuSpare = 2

let private vgpuOk = 0x1100                 // RESP_OK_NODATA
let private vgpuDisplayInfo = 0x1101        // RESP_OK_DISPLAY_INFO
let private vgpuOutOfMemory = 0x1201        // RESP_ERR_OUT_OF_MEMORY
let private vgpuEventDisplay = 1           // VIRTIO_GPU_EVENT_DISPLAY
let private vgpuDefaultW = 1024
let private vgpuDefaultH = 768

let private vgpuWriteHdr (buf: KPtr) (cmdType: int) =
    kWr32 buf 0<bytes> cmdType
    kWr32 buf 4<bytes> 0
    kWr64 buf 8<bytes> 0L
    kWr32 buf 16<bytes> 0
    kWr32 buf 20<bytes> 0

let private vgpuCmd (reqLen: int<bytes>) (respLen: int<bytes>) =
    let qi = vgpuQI
    let reqAddr = vgpuCmdBuf
    // Long SUBMIT_3D streams and the response must never overlap.
    let respAddr = kAdd vgpuCmdBuf (if reqLen > 512<bytes> then 3584<bytes> else 512<bytes>)
    let d0 = vqAllocDescQ qi
    if d0 < 0 then 0
    else
    let d1 = vqAllocDescQ qi
    if d1 < 0 then
        vqFreeDescQ qi d0
        0
    else
    vqSetDescChainD qi d0 (dmaOfKva reqAddr) reqLen 0 d1
    vqSetDescD qi d1 (dmaOfKva respAddr) respLen 2
    vqPushAvail qi d0
    vqNotifyModernM vgpuCommon vgpuNotify vgpuNotifyMul 0
    let mutable used = vqPollUsed qi
    // The display thread may still be setting up the GL scanout or waiting
    // on a render fence. Bound ownership by time, not host CPU spin speed.
    // Also used by the no-allocation panic path, where nowUs is unavailable.
    let start = cycles ()
    let budget = 2000L<tsc> * gpuSliceTsc ()
    while used < 0 && cycles () - start < budget do
        cpuPause ()
        used <- vqPollUsed qi
    if used <> d0 then
        // Until reset the device may still own both descriptors and buffers.
        putS "[GPU-V] control timeout or unexpected descriptor, command="
        putx32 (kRd32 reqAddr 0<bytes>)
        nl ()
        vgpuControlLive <- false
        0
    else
        vqFreeDescQ qi d1
        vqFreeDescQ qi d0
        let len = vqUsedLenQ qi * 1<bytes>
        if len <> respLen then
            putS "[GPU-V] response length="
            putd (int len)
            putS " status="
            putx32 (kRd32 respAddr 0<bytes>)
            nl ()
        if len >= 24<bytes> && len <= respLen then
            let status = kRd32 respAddr 0<bytes>
            // Successful replies must include the requested payload; errors
            // only return a header.
            if (status >= 0x1200 && status <= 0x1205 && len = 24<bytes>) ||
               (status >= vgpuOk && status < 0x1200 && len = respLen) then status
            else
                vgpuControlLive <- false
                0
        else
            vgpuControlLive <- false
            0

let private vgpuTransfer (x: int) (y: int) (w: int) (h: int) =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0105
    kWr32 cmd 24<bytes> x
    kWr32 cmd 28<bytes> y
    kWr32 cmd 32<bytes> w
    kWr32 cmd 36<bytes> h
    // offset: where the rect starts in the backing (QEMU copies row r from
    // offset + r * stride, so 0 would send the top-left rows for any y/x)
    let offset = int64 y * bytesI64 vgpuPitch + int64 x * 4L<bytes>
    kWr64 cmd 40<bytes> (int64 offset)
    kWr32 cmd 48<bytes> vgpuResource
    kWr32 cmd 52<bytes> 0
    vgpuCmd 56<bytes> 24<bytes>

// Probe capset 0 only when VIRGL was negotiated.
let private vgpuProbeCapset () =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0108            // GET_CAPSET_INFO (0x0107 detaches backing)
    kWr32 cmd 24<bytes> 0
    kWr32 cmd 28<bytes> 0
    let respType = vgpuCmd 32<bytes> 40<bytes>
    let resp = kAdd cmd 512<bytes>
    if respType = 0x1102 then
        putS "[GPU-V] Capset id="
        putd (kRd32 resp 24<bytes>)
        putS " maxVer="
        putd (kRd32 resp 28<bytes>)
        putS " maxSize="
        putd (kRd32 resp 32<bytes>)
    else
        putS "[GPU-V] CapsetInfo[0] resp="
        putx32 respType
    nl ()

let private vgpuFlushRect (x: int) (y: int) (w: int) (h: int) =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0104
    kWr32 cmd 24<bytes> x
    kWr32 cmd 28<bytes> y
    kWr32 cmd 32<bytes> w
    kWr32 cmd 36<bytes> h
    kWr32 cmd 40<bytes> vgpuResource
    kWr32 cmd 44<bytes> 0
    vgpuCmd 48<bytes> 24<bytes>

let private vgpuReportFailure (command: string) (response: int) =
    putS "[GPU-V] "
    putS command
    putS " failed, resp="
    putx32 response
    nl ()

let private vgpuValidMode w h = w >= 32 && w <= 8192 && h >= 32 && h <= 8192

let private vgpuGetDisplay () =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0100      // GET_DISPLAY_INFO
    let status = vgpuCmd 24<bytes> 408<bytes>
    if status <> vgpuDisplayInfo then struct (status, 0, 0)
    else
        let resp = kAdd cmd 512<bytes>
        let w = kRd32 resp 32<bytes>
        let h = kRd32 resp 36<bytes>
        let enabled = kRd32 resp 40<bytes>
        if enabled <> 0 && vgpuValidMode w h then struct (status, w, h)
        else struct (status, 0, 0)

let private vgpuCreate resource w h =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0101
    kWr32 cmd 24<bytes> resource
    kWr32 cmd 28<bytes> 1       // format B8G8R8A8_UNORM
    kWr32 cmd 32<bytes> w
    kWr32 cmd 36<bytes> h
    vgpuCmd 40<bytes> 24<bytes>

let private vgpuAttach resource (fb: KPtr) (fbBytes: int<bytes>) =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0106      // RESOURCE_ATTACH_BACKING
    kWr32 cmd 24<bytes> resource
    kWr32 cmd 28<bytes> 1
    kWr64 cmd 32<bytes> (dmaRaw (dmaOfKva fb))
    kWr32 cmd 40<bytes> (int fbBytes)
    kWr32 cmd 44<bytes> 0
    let status = vgpuCmd 48<bytes> 24<bytes>
    if status <> vgpuOk then vgpuReportFailure "RESOURCE_ATTACH_BACKING" status
    status = vgpuOk

let private vgpuSetScanout resource w h =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0103      // SET_SCANOUT
    kWr32 cmd 24<bytes> 0
    kWr32 cmd 28<bytes> 0
    kWr32 cmd 32<bytes> w
    kWr32 cmd 36<bytes> h
    kWr32 cmd 40<bytes> 0
    kWr32 cmd 44<bytes> resource
    let status = vgpuCmd 48<bytes> 24<bytes>
    if status <> vgpuOk then vgpuReportFailure "SET_SCANOUT" status
    status = vgpuOk

let private vgpuReleaseResource resource (fb: KPtr) (pages: int<pages>) =
    if not vgpuControlLive then false
    else
        vgpuWriteHdr vgpuCmdBuf 0x0102   // RESOURCE_UNREF also releases backing
        kWr32 vgpuCmdBuf 24<bytes> resource
        kWr32 vgpuCmdBuf 28<bytes> 0
        let status = vgpuCmd 32<bytes> 24<bytes>
        if status <> vgpuOk then
            vgpuReportFailure "RESOURCE_UNREF (retaining backing)" status
            false
        else
            if fb <> kptrNull then pageFreeContiguousK fb pages
            true

// Only the device owner builds commands. A client can request one fixed
// pipeline, never submit GPU addresses, context IDs or untrusted shaders.
let private vgpu3dStart op context =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd op
    kWr32 cmd 16<bytes> context
    cmd

let private vgpu3dFinish size =
    let status = vgpuCmd size 24<bytes>
    if status <> vgpuOk then vgpuReportFailure "3D command" status
    status = vgpuOk

let private vgpu3dFence size =
    // VirGL context-zero completions carry a 32-bit fence cookie, even
    // though VirtIO's field is 64 bits. Only one descriptor is outstanding.
    vgpuFenceId <- if vgpuFenceId = 0xffffffffL then 1L else vgpuFenceId + 1L
    let stamp = vgpuFenceId
    kWr32 vgpuCmdBuf 4<bytes> 1
    kWr64 vgpuCmdBuf 8<bytes> stamp
    let reply = kAdd vgpuCmdBuf (if size > 512<bytes> then 3584<bytes> else 512<bytes>)
    vgpu3dFinish size && kRd32 reply 4<bytes> &&& 1 = 1 && kRd64 reply 8<bytes> = stamp

let private vgpu3dResource id target format bind width height =
    let cmd = vgpu3dStart 0x204 0
    kWr32 cmd 24<bytes> id
    kWr32 cmd 28<bytes> target
    kWr32 cmd 32<bytes> format
    kWr32 cmd 36<bytes> bind
    kWr32 cmd 40<bytes> width
    kWr32 cmd 44<bytes> height
    kWr32 cmd 48<bytes> 1
    kWr32 cmd 52<bytes> 1
    kZero (kAdd cmd 56<bytes>) 16<bytes>
    vgpu3dFinish 72<bytes>

let private vgpu3dBind id =
    let cmd = vgpu3dStart 0x202 1
    kWr32 cmd 24<bytes> id
    kWr32 cmd 28<bytes> 0
    vgpu3dFinish 32<bytes>

let private vgpu3dSubmit (words: int[]) =
    if words.Length = 0 || words.Length > (3584 - 32) / 4 then false
    else
        let cmd = vgpu3dStart 0x207 1
        kWr32 cmd 24<bytes> (words.Length * 4)
        kWr32 cmd 28<bytes> 0
        for i = 0 to words.Length - 1 do
            kWr32 cmd (32<bytes> + i * 4<bytes>) words.[i]
        vgpu3dFence (32<bytes> + words.Length * 4<bytes>)

let private vgpu3dTransfer op id w h =
    let cmd = vgpu3dStart op 1
    kZero (kAdd cmd 24<bytes>) 48<bytes>
    kWr32 cmd 36<bytes> w
    kWr32 cmd 40<bytes> h
    kWr32 cmd 44<bytes> 1
    kWr32 cmd 56<bytes> id
    kWr32 cmd 64<bytes> (w * 4)
    kWr32 cmd 68<bytes> (w * h * 4)
    vgpu3dFence 72<bytes>

// The grant starts with tightly packed images in draw order. Validate the
// entire request before creating any context or reading a single client byte.
let private vgpuTextureBytes (commands: Solid[]) =
    let mutable pixels = 0
    let mutable glyphs = 0
    let mutable valid = commands.Length > 0 && commands.Length <= 4
    for command in commands do
        match command with
        | Image (x0,y0,x1,y1,w,h) ->
            if x0 >= x1 || y0 >= y1 || w < 1 || w > 160 || h < 1 || h > 120 then valid <- false
            else pixels <- pixels + w * h
        | Glyph (x0,y0,x1,y1,ch,_) ->
            if x0 >= x1 || y0 >= y1 || ch < 0 || ch >= fontGlyphs.Length / fontH then valid <- false
            glyphs <- glyphs + 1
        | _ -> ()
    if valid && pixels <= 160 * 120 then (pixels + glyphs * fontW * fontH) * 4<bytes>
    else -1<bytes>

let private vgpuCopyGrant upload buf start staging (bytes: int<bytes>) =
    let mutable pos = 0
    while pos < int bytes do
        let count = min (int bytes - pos) (bufSpan buf (start + pos))
        let client = bufAtPtr buf (start + pos) count
        let device = kAdd staging (pos * 1<bytes>)
        if upload then kCopy device client (count * 1<bytes>)
        else kCopy client device (count * 1<bytes>)
        pos <- pos + count

let private vgpuGlyph target ch rgb =
    for y = 0 to fontH - 1 do
        let row = fontGlyphs.[ch * fontH + y]
        for x = 0 to fontW - 1 do
            let ink = if row &&& (128 >>> x) <> 0 then 0xff000000 ||| rgb else 0
            kWr32 target ((y * fontW + x) * 4<bytes>) ink

let private vgpuRetireRelease (info: RenderReleaseInfo) =
    if info.DeviceId <> 0 && info.HadPendingDma then
        putS "[VIRGL] retired resource with pending DMA id="
        putd info.DeviceId
        nl ()

let vgpuRetireRenderClient (seam: RenderTable) (client: int) =
    let count = renderRetireClient seam client vgpuRetireRelease
    if count > 0 then
        putS "[VIRGL] retired client "
        putd client
        putS " resources="
        putd count
        nl ()
    count

let vgpuRenderSolidsFor (seam: RenderTable) (client: int) buf clear (commands: Solid[]) =
    let bytes = 160 * 120 * 4<bytes>
    let sources = vgpuTextureBytes commands
    if not vgpuControlLive || not vgpuVirgl || sources < 0<bytes> ||
       bufLen buf < int bytes || bufRefs buf <> 2 then false
    else
        let streamWords = solidWords clear commands
        let streamBytes = streamWords.Length * 4
        let vertBytes = commands.Length * 6 * 32
        let targetReq =
            { Target = RENDER_TARGET_TEX2D
              Format = RENDER_FMT_BGRA8_UNORM
              Bind = RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SCANOUT
              Width = 160
              Height = 120
              ByteSize = int bytes }
        let vertReq =
            { Target = RENDER_TARGET_BUFFER
              Format = RENDER_FMT_R8_UNORM
              Bind = RENDER_BIND_VERTEX_BUFFER
              Width = vertBytes
              Height = 1
              ByteSize = vertBytes }
        let struct (trc, targetHandle) = renderCreate seam client targetReq 0
        if trc <> RENDER_OK then false
        else
            let struct (vrc, vertexHandle) = renderCreate seam client vertReq 0
            if vrc <> RENDER_OK then
                renderDestroy seam client targetHandle (fun _ -> ()) |> ignore
                false
            else
                let pages = bytesToPagesCeil (bytesI64 (bytes + sources))
                let fb = vqAllocPages pages
                if kIsNull fb then
                    renderDestroy seam client vertexHandle (fun _ -> ()) |> ignore
                    renderDestroy seam client targetHandle (fun _ -> ()) |> ignore
                    false
                else
                    // Never expose a client page to DMA. Readback and all sampler
                    // resources own disjoint slices of a single zeroed allocation.
                    let texHandles = Array.create commands.Length -1
                    let mutable texCount = 0
                    let cmd = vgpu3dStart 0x200 1
                    kZero (kAdd cmd 24<bytes>) 72<bytes>
                    kWr32 cmd 24<bytes> 3
                    kWr32 cmd 32<bytes> 0x544252
                    let context = vgpu3dFinish 96<bytes>
                    let target = context && vgpu3dResource 3 2 (renderVirglFormat RENDER_FMT_BGRA8_UNORM) 0x40002 160 120
                    let vertices = target && vgpu3dResource 4 0 (renderVirglFormat RENDER_FMT_R8_UNORM) 16 vertBytes 1
                    let mutable ready = vertices && vgpuAttach 3 fb bytes && vgpu3dBind 3 && vgpu3dBind 4
                    let mutable last = if vertices then 4 elif target then 3 else 2
                    let mutable source = kAdd fb bytes
                    let mutable offset = 0
                    let upload w h srcBytes isImage =
                        let len = w * h * 4<bytes>
                        let texReq =
                            { Target = RENDER_TARGET_TEX2D
                              Format = RENDER_FMT_BGRA8_UNORM
                              Bind = RENDER_BIND_SAMPLER_VIEW
                              Width = w
                              Height = h
                              ByteSize = int len }
                        let struct (rc, texHandle) = renderCreate seam client texReq 0
                        if rc <> RENDER_OK then
                            ready <- false
                        else
                            texHandles.[texCount] <- texHandle
                            texCount <- texCount + 1
                            let upReq =
                                { Handle = texHandle
                                  Offset = 0
                                  Length = int len
                                  SrcBytes = srcBytes
                                  RowStride = w * 4
                                  Width = w
                                  Height = h }
                            if renderBeginUpload seam client upReq <> RENDER_OK then
                                ready <- false
                            else
                                if isImage then
                                    vgpuCopyGrant true buf offset source len
                                    offset <- offset + int len
                                let id = last + 1
                                ready <- vgpu3dResource id 2 (renderVirglFormat RENDER_FMT_BGRA8_UNORM) 8 w h
                                if ready then
                                    last <- id
                                    ready <- vgpuAttach id source len && vgpu3dBind id && vgpu3dTransfer 0x205 id w h
                                    source <- kAdd source len
                                renderEndUpload seam client texHandle |> ignore
                    for command in commands do
                        if ready then
                            match command with
                            | Image (_,_,_,_,w,h) ->
                                upload w h (bufLen buf - offset) true
                            | Glyph (_,_,_,_,ch,rgb) ->
                                let len = fontW * fontH * 4<bytes>
                                vgpuGlyph source ch rgb
                                upload fontW fontH (int len) false
                            | _ -> ()
                    let mutable drawOk = false
                    if ready then
                        let drawReq =
                            { TargetHandle = targetHandle
                              VertexHandle = vertexHandle
                              ClearRgb = clear
                              CommandCount = commands.Length
                              StreamBytes = streamBytes }
                        if renderBeginDraw seam client drawReq = RENDER_OK then
                            drawOk <- vgpu3dSubmit streamWords
                            renderEndDraw seam client targetHandle |> ignore
                    let mutable ok = false
                    let mutable activeFence = 0L
                    if drawOk then
                        let presentReq =
                            { Handle = targetHandle
                              Offset = 0
                              Length = int bytes
                              Stride = 160 * 4
                              Format = RENDER_FMT_BGRA8_UNORM }
                        let struct (prc, fence) = renderAcquirePresent seam client presentReq
                        if prc = RENDER_OK then
                            activeFence <- fence
                            let transferred = vgpu3dTransfer 0x206 3 160 120
                            if transferred then
                                vgpuCopyGrant false buf 0 fb bytes
                                ok <- renderReleaseFence seam client targetHandle fence = RENDER_OK
                                if ok then activeFence <- 0L
                    let mutable closed = not context
                    if context && vgpuControlLive then
                        vgpu3dStart 0x201 1 |> ignore
                        closed <- vgpu3dFinish 24<bytes>
                    // Teardown even after a partial upload. Do not recycle the shared
                    // allocation while any backing may still be attached, nor reuse
                    // context/resource IDs after a teardown failure.
                    let mutable detached = true
                    for id = 3 to last do
                        if not (vgpuReleaseResource id kptrNull 0<pages>) then
                            if id <> 4 then detached <- false
                            closed <- false
                    if detached then
                        pageFreeContiguousK fb pages
                        if activeFence <> 0L then
                            renderReleaseFence seam client targetHandle activeFence |> ignore
                        for i = texCount - 1 downto 0 do
                            if texHandles.[i] >= 0 then
                                renderDestroy seam client texHandles.[i] (fun _ -> ()) |> ignore
                        renderDestroy seam client vertexHandle (fun _ -> ()) |> ignore
                        renderDestroy seam client targetHandle (fun _ -> ()) |> ignore
                    else
                        vgpuRetireRenderClient seam client |> ignore
                    if not closed then vgpuVirgl <- false
                    if ok && closed then putS "[VIRGL] draw fenced readback PASS\n"
                    ok && closed

let vgpuRenderSolids buf clear (commands: Solid[]) =
    let seam = renderTableCreate 1
    vgpuRenderSolidsFor seam 0 buf clear commands

// Exercise the render-grant seam in-guest (works in both software and VirGL runs).
let vgpuCheckRenderSeam () =
    let seam = renderTableCreate 2
    let texReq w h fmt =
        { Target = RENDER_TARGET_TEX2D
          Format = fmt
          Bind = RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW
          Width = w
          Height = h
          ByteSize = w * h * 4 }
    let struct (rc0, h0) = renderCreate seam 0 (texReq 16 16 RENDER_FMT_BGRA8_UNORM) 10
    let struct (rc0Extra, h0Extra) = renderCreate seam 0 (texReq 16 16 RENDER_FMT_BGRA8_UNORM) 11
    let struct (rc1, h1) = renderCreate seam 1 (texReq 16 16 RENDER_FMT_BGRA8_UNORM) 20
    let crossDenied =
        rc0 = RENDER_OK && rc0Extra = RENDER_OK && rc1 = RENDER_OK &&
        renderDeviceId seam 0 h0 <> renderDeviceId seam 1 h1 &&
        renderDeviceId seam 1 h0Extra = 0 &&
        renderDestroy seam 1 h0Extra (fun _ -> ()) = RENDER_ERR_BAD_HANDLE
    let mutable releases = 0
    let countRelease (_: RenderReleaseInfo) = releases <- releases + 1
    let destroyed =
        renderDestroy seam 0 h0Extra countRelease = RENDER_OK &&
        renderDestroy seam 0 h0 countRelease = RENDER_OK && releases = 2
    let struct (rc0b, h0b) = renderCreate seam 0 (texReq 16 16 RENDER_FMT_BGRA8_UNORM) 12
    let staleDenied =
        destroyed && rc0b = RENDER_OK && h0b <> h0 &&
        renderDeviceId seam 0 h0 = 0 &&
        renderDeviceId seam 1 h0b = 0 &&
        renderDestroy seam 0 h0 countRelease = RENDER_ERR_BAD_HANDLE
    let badFormat =
        renderCreate seam 0 (texReq 16 16 99) 13 = struct (RENDER_ERR_BAD_FORMAT, -1)
    let badDims =
        renderCreate seam 0 { texReq 16 16 RENDER_FMT_BGRA8_UNORM with Width = RENDER_MAX_WIDTH + 1 } 14 =
            struct (RENDER_ERR_BAD_DIMS, -1)
    let oobUpload =
        renderBeginUpload seam 0
            { Handle = h0b; Offset = 1000; Length = 64; SrcBytes = 64
              RowStride = 64; Width = 16; Height = 1 } = RENDER_ERR_BAD_BOUNDS &&
        seam.PendingDmaCount = 0
    let presentReq =
        { Handle = h0b; Offset = 0; Length = 16 * 16 * 4; Stride = 16 * 4; Format = RENDER_FMT_BGRA8_UNORM }
    let struct (prc, fence) = renderAcquirePresent seam 0 presentReq
    let fenceOk =
        prc = RENDER_OK && fence > 0L &&
        not (renderCanReuse seam 0 h0b) &&
        renderBeginUpload seam 0
            { Handle = h0b; Offset = 0; Length = 16 * 16 * 4; SrcBytes = 16 * 16 * 4
              RowStride = 16 * 4; Width = 16; Height = 16 } = RENDER_ERR_FENCE_BUSY &&
        renderReleaseFence seam 0 h0b (fence + 1L) = RENDER_ERR_BAD_FENCE &&
        renderReleaseFence seam 0 h0b fence = RENDER_OK &&
        renderCanReuse seam 0 h0b
    let mutable retired0 = 0
    let retiredOk =
        renderRetireClient seam 0 (fun _ -> retired0 <- retired0 + 1) = 1 &&
        retired0 = 1 &&
        renderRetireClient seam 0 (fun _ -> retired0 <- retired0 + 1) = 0 &&
        retired0 = 1 &&
        renderCanReuse seam 1 h1 &&
        renderDestroy seam 1 h1 countRelease = RENDER_OK &&
        releases = 3 &&
        seam.LiveResources = 0 &&
        seam.PendingDmaCount = 0
    crossDenied && staleDenied && badFormat && badDims && oobUpload && fenceOk && retiredOk

// Compare the entire readback with the CPU pixel rules, including clipped
// texture coordinates and transparent glyph holes. The second frame reuses
// the same context and resource IDs with new dimensions, pixels and ink.
let vgpuCheckTextures draw buf =
    let check w h scale ch ink =
        let clear = 0x14283c
        let backdrop = 0x804020
        let width = w * scale
        let height = h * scale
        let source x y =
            if (x + y) % 5 = 0 then 0u
            elif (x + 2*y) % 3 = 0 then 0x80302060u
            else 0xff000000u ||| uint32 ((x * 13 <<< 16) ||| (y * 17 <<< 8) ||| (x + y))
        let commands =
            [| SetClip (12, 18, 136, 98)
               FillRect (0, 0, 80, 120, backdrop)
               Image (4, 8, 4 + width, 8 + height, w, h)
               Glyph (48, 20, 96, 116, ch, ink) |]
        let pixels = bufAddrPtr buf
        let mutable ok = bufRefs buf = 1 && not (kIsNull pixels)
        if ok then
            for y = 0 to h - 1 do
                for x = 0 to w - 1 do
                    kWr32 pixels ((y * w + x) * 4<bytes>) (int (source x y))
            ok <- draw clear commands && bufRefs buf = 1
        if ok then
            for y = 0 to 119 do
                for x = 0 to 159 do
                    let mutable color = clear
                    if x >= 12 && x < 136 && y >= 18 && y < 98 then
                        if x < 80 then color <- backdrop
                        if x < 4 + width && y < 8 + height then
                            let src = source ((x - 4) / scale) ((y - 8) / scale)
                            color <- int (Rbt.Renderer.PixelRaster.blend src (uint32 color)) &&& 0xffffff
                        if x >= 48 && x < 96 && y >= 20 then
                            let bits = fontGlyphs.[ch * fontH + (y - 20) / 6]
                            if bits &&& (128 >>> ((x - 48) / 6)) <> 0 then color <- ink
                    let actual = kRd32 pixels ((y * 160 + x) * 4<bytes>) &&& 0xffffff
                    if ok && actual <> color then
                        putS "[VIRGL] pixel "
                        putd x; putc 44; putd y
                        putS " expected="; putx32 color
                        putS " actual="; putx32 actual; nl ()
                        ok <- false
        ok
    // Each image is legal in isolation, but their concatenation overruns
    // the grant. Rejection must return ownership without touching the frame.
    let reject () =
        let pixels = bufAddrPtr buf
        let before = kRd32 pixels 0<bytes>
        not (draw 0 [| Image (0,0,160,120,160,120); Image (0,0,1,1,1,1) |]) &&
        bufRefs buf = 1 && kRd32 pixels 0<bytes> = before
    let passed = check 18 13 8 82 0xfab512 && reject () && check 11 8 11 66 0x23efad
    if passed then putS "[VIRGL] texture glyph pixels and reuse PASS\n"
    else putS "[VIRGL] texture glyph pixels and reuse FAIL\n"
    passed

let private vgpuPublishMode fb w h =
    gpuFbWidth <- w
    gpuFbHeight <- h
    vgpuPitch <- w * 4<bytes>
    gpuFbStride <- int vgpuPitch
    gpuFbBpp <- 32
    gpuSetFb fb

let private vgpuReleaseFailedSetup (qSize: int) (fb: KPtr) (fbPages: int<pages>) =
    vgpuControlLive <- false
    let mutable cfg = regStruct<VirtioCommonCfg> vgpuCommon
    cfg.deviceStatus <- 0uy
    let mutable timeout = 1000000
    while cfg.deviceStatus <> 0uy && timeout > 0 do
        timeout <- timeout - 1
        cpuPause ()
    // Do not recycle DMA memory until the device acknowledges reset.
    if cfg.deviceStatus = 0uy then
        if fbPages > 0<pages> then pageFreeContiguousK fb fbPages
        if qSize > 0 then
            let ring = vqGetK vgpuQI vqfDescBase
            kZero (vqCtxK vgpuQI) vqCtxStride
            pageFreeContiguousK ring (vqPages qSize (vqUsedOff qSize))
        if vgpuCmdBuf <> kptrNull then
            pageFreeK vgpuCmdBuf
            vgpuCmdBuf <- kptrNull
    else
        putS "[GPU-V] Reset did not complete; retaining DMA memory\n"

let private vgpuSetupDisplay (qSize: int) (virgl: bool) =
    let struct (display, dispW, dispH) = vgpuGetDisplay ()
    if display <> vgpuDisplayInfo then
        vgpuReportFailure "GET_DISPLAY_INFO" display
        vgpuReleaseFailedSetup qSize kptrNull 0<pages>
        0
    else
    let mutable w = if dispW = 0 then vgpuDefaultW else dispW
    let mutable h = if dispH = 0 then vgpuDefaultH else dispH
    let mutable created = vgpuCreate vgpuResource w h
    if created = vgpuOutOfMemory && w * h > vgpuDefaultW * vgpuDefaultH then
        // A preferred size is not a promise that the host can allocate it.
        // OUT_OF_MEMORY leaves resource 1 absent, so reuse that ID.
        vgpuReportFailure "Preferred RESOURCE_CREATE_2D" created
        w <- vgpuDefaultW
        h <- vgpuDefaultH
        created <- vgpuCreate vgpuResource w h
    if created <> vgpuOk then
        vgpuReportFailure "RESOURCE_CREATE_2D" created
        vgpuReleaseFailedSetup qSize kptrNull 0<pages>
        0
    else
    let fbBytes = w * h * 4<bytes>
    let fbPages = bytesToPagesCeil (bytesI64 fbBytes)
    let fb = vqAllocPages fbPages
    if fb = kptrNull then
        putS "[GPU-V] No framebuffer memory\n"
        vgpuReleaseFailedSetup qSize kptrNull 0<pages>
        0
    else
    let ready = vgpuAttach vgpuResource fb fbBytes && vgpuSetScanout vgpuResource w h
    if ready && virgl then vgpuProbeCapset ()
    vgpuVirgl <- ready && virgl && vgpuControlLive
    if not ready || not vgpuControlLive then
        vgpuReleaseFailedSetup qSize fb fbPages
        0
    else
    vgpuPublishMode fb w h
    gpuReady <- 1
    putS "[GPU-V] Disp "
    putd w
    putc 120
    putd h
    nl ()
    1

let private vgpuBackendInit () : int =
    let bus = gpuPciBus
    let dev = gpuPciDev
    let func = gpuPciFunc
    pciEnableBusMaster bus dev func
    vgpuCommon <- virtioPciFindCfgM bus dev func 1
    vgpuNotify <- virtioPciFindCfgM bus dev func 2
    vgpuDevice <- virtioPciFindCfgM bus dev func 4
    vgpuNotifyMul <- virtioNotifyMul bus dev func
    if vgpuCommon = mmioOf 0L || vgpuNotify = mmioOf 0L || vgpuDevice = mmioOf 0L then
        putS "[GPU-V] No caps\n"
        0
    else
    vgpuCmdBuf <- pageAllocK ()
    if vgpuCmdBuf = kptrNull then 0
    else
    // VIRTIO_F_VERSION_1 (high word bit 0), optional VIRGL (low word bit 0).
    let virgl = virtioModernInitWithFeaturesM vgpuCommon 0x1 0x1 &&& 0x1 <> 0
    if virgl then putS "[GPU-V] VIRGL accepted\n"
    else putS "[GPU-V] VIRGL not offered (2D-only)\n"
    let qSize = vqInitQueueModernM vgpuQI vgpuCommon 0
    putS "[GPU-V] Q="
    putd qSize
    nl ()
    if qSize < 2 then
        vgpuReleaseFailedSetup qSize kptrNull 0<pages>
        0
    else
        vgpuControlLive <- true
        vgpuSetupDisplay qSize virgl

// Virtio-GPU flush: transfer + flush for a region.
let vgpuDoFlush (x: int) (y: int) (w: int) (h: int) : int =
    if not vgpuControlLive || vgpuTransfer x y w h <> vgpuOk then 0
    elif vgpuFlushRect x y w h = vgpuOk then 1
    else 0

// The display event is a hint, not a mode change. Acknowledge it before
// querying so a new hint arriving during the request stays pending.
let vgpuDisplayResize () =
    if not vgpuControlLive || regRd32 vgpuDevice 0<regoff> &&& vgpuEventDisplay = 0 then struct (0, 0)
    else
        regWr32 vgpuDevice 4<regoff> vgpuEventDisplay
        let struct (status, w, h) = vgpuGetDisplay ()
        if status <> vgpuDisplayInfo then vgpuReportFailure "GET_DISPLAY_INFO" status
        if w = gpuFbWidth && h = gpuFbHeight then struct (0, 0) else struct (w, h)

// Keep the current resource (and CPU drawing target) until QEMU accepts the
// new scanout. Never release DMA backing or reuse its ID without UNREF's ack.
let vgpuDoSetMode (w: int) (h: int) (bpp: int) : int =
    if not vgpuControlLive || bpp <> 32 || not (vgpuValidMode w h) then 0
    elif w = gpuFbWidth && h = gpuFbHeight then 1
    elif vgpuSpare = 0 then 0
    else
        let resource = vgpuSpare
        let created = vgpuCreate resource w h
        if created <> vgpuOk then
            vgpuReportFailure "Resize RESOURCE_CREATE_2D" created
            0
        else
            let fbBytes = w * h * 4<bytes>
            let pages = bytesToPagesCeil (bytesI64 fbBytes)
            let fb = pageAllocContiguousK (int pages)
            if fb = kptrNull then putS "[GPU-V] No resize framebuffer memory\n"
            else
                // Never place stale kernel pixels in the device's backing.
                let mutable off = 0<bytes>
                while off < fbBytes do
                    let n = min (256 * 1024<bytes>) (fbBytes - off)
                    kZero (kAdd fb off) n
                    off <- off + n
                    gpuYieldPoint ()
            if fb = kptrNull || not (vgpuAttach resource fb fbBytes && vgpuSetScanout resource w h) then
                if not (vgpuReleaseResource resource fb pages) then vgpuSpare <- 0
                0
            else
                let previous = vgpuResource
                let oldFb = gpuFbK ()
                let oldPages = bytesToPagesCeil (int64 gpuFbWidth * int64 gpuFbHeight * 4L<bytes>)
                // Panic rendering may inspect the target after stopping this CPU.
                // A null target is safer than mixed old/new address and dimensions.
                gpuSetFb kptrNull
                vgpuResource <- resource
                vgpuPublishMode fb w h
                gpuDirtyClear ()
                vgpuSpare <- if vgpuReleaseResource previous oldFb oldPages then previous else 0
                1

// Bind virtio-GPU backend (gpu_disp.fs dispatches on vgpuBound)
let mutable vgpuBound = 0
let virtioGpuBind () =
    let rc = vgpuBackendInit ()
    if rc = 1 then
        vgpuBound <- 1           // gpu_disp.fs dispatches to vgpuDo* (no closures)
        putS "[GPU-V] Bound\n"
    else
        putS "[GPU-V] Init failed\n"

// Plain framebuffer backend (std VGA / bochs-display, i.e. the BGA PCI id).
// Keep the mode firmware set up (UEFI GOP, read by gopReadInfo) when there is
// one: bochs-display has no legacy dispi ports, so a mode set through them
// would not take and the drawing would not match the scanout.  Without GOP
// info, program 1024x768 through the dispi ports (std VGA).
let swGpuBind () =
    if not (kIsNull (gpuFbK ())) && gpuFbWidth > 0 && gpuFbHeight > 0 && gpuFbStride >= gpuFbWidth * 4 then
        putS "[GPU-BGA] keeping the GOP mode\n"
    else
        bgaSetModeM bgaFb 1024 768
        gpuSetFb (kptrOf (int64 bgaFb))
        gpuFbWidth  <- bgaFbWidth
        gpuFbHeight <- bgaFbHeight
        gpuFbStride <- bgaFbWidth * 4
    gpuReady    <- 1
    putS "[GPU-BGA] Bound "
    putd gpuFbWidth
    putc 120
    putd gpuFbHeight
    putS " stride="
    putd gpuFbStride
    nl ()

