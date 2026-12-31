/// Immediate context: pipeline state, constant buffers, dynamic/staging maps,
/// subresource updates/copies, queries, clears and draws.
///
/// Void methods cannot report an error. Calls that D3D11 defines to do nothing
/// do nothing; calls this library cannot carry out lose the device, so the next
/// Present fails instead of showing an incomplete frame.
module D3dContext

open D3dMemory
open D3dStream
open D3dObjects
open D3dShader

let unsupported (s: int64) : unit = fail s InvalidCall

/// Bind a shader or input layout at a state field.
let setObject (s: int64) (field: int64) (kind: int) (o: int64) : unit =
    if o <> 0L && not (isKind s o kind) then unsupported s
    else replace s (s + field) o

let setVertexBuffers (s: int64) (start: int64) (count: int64) (buffers: int64) (strides: int64) (offsets: int64) : unit =
    if start + count <= 32L && buffers <> 0L && strides <> 0L && offsets <> 0L then
        for i in 0 .. int count - 1 do
            let at = 4L * int64 i
            let buffer = read64 (buffers + 2L * at)
            let slot = s + SVertex + 16L * (start + int64 i)
            if (buffer <> 0L && not (isKind s buffer KBuffer)) || readU32 (strides + at) > 2048L then unsupported s
            else
                replace s slot buffer
                write32 (slot + 8L) (read32 (strides + at))
                write32 (slot + 12L) (read32 (offsets + at))

let getVertexBuffers (s: int64) (start: int64) (count: int64) (buffers: int64) (strides: int64) (offsets: int64) : unit =
    if start + count <= 32L then
        for i in 0 .. int count - 1 do
            let at = 4L * int64 i
            let slot = s + SVertex + 16L * (start + int64 i)
            if buffers <> 0L then giveObject s (read64 slot) (buffers + 2L * at)
            if strides <> 0L then write32 (strides + at) (read32 (slot + 8L))
            if offsets <> 0L then write32 (offsets + at) (read32 (slot + 12L))

let setIndexBuffer (s: int64) (buffer: int64) (format: int) (offset: int) : unit =
    if buffer <> 0L && not (isKind s buffer KBuffer) then unsupported s
    else
        replace s (s + SIndexBuffer) buffer
        write32 (s + SIndexFormat) format
        write32 (s + SIndexOffset) offset

let getIndexBuffer (s: int64) (buffer: int64) (format: int64) (offset: int64) : unit =
    giveObject s (read64 (s + SIndexBuffer)) buffer
    if format <> 0L then write32 format (read32 (s + SIndexFormat))
    if offset <> 0L then write32 offset (read32 (s + SIndexOffset))

// --- constant buffers (D3D11 + D3D11.1 offset slicing) ----------------------

let setConstantBuffers (s: int64) (stage: int) (start: int64) (count: int64)
                       (buffers: int64) (firstConstants: int64) (numConstants: int64) : unit =
    if stage >= 0 && stage <= 2 && start >= 0L && count >= 0L && start + count <= int64 MaxCBufSlots then
        for i in 0 .. int count - 1 do
            let buf = if buffers = 0L then 0L else read64 (buffers + 8L * int64 i)
            let slot = s + SCBuf + int64 stage * CBufStageBytes + (start + int64 i) * CBufSlotBytes
            if buf <> 0L && (not (isKind s buf KBuffer) || (read32 (buf + ODesc + 8L) &&& 4) = 0) then
                unsupported s
            else
                replace s slot buf
                if buf = 0L then
                    write32 (slot + 8L) 0
                    write32 (slot + 12L) 0
                else
                    let first = if firstConstants = 0L then 0 else read32 (firstConstants + 4L * int64 i)
                    let num = if numConstants = 0L then 4096 else read32 (numConstants + 4L * int64 i)
                    write32 (slot + 8L) first
                    write32 (slot + 12L) num

let getConstantBuffers (s: int64) (stage: int) (start: int64) (count: int64)
                       (buffers: int64) (firstConstants: int64) (numConstants: int64) : unit =
    if stage >= 0 && stage <= 2 && start >= 0L && count >= 0L && start + count <= int64 MaxCBufSlots then
        for i in 0 .. int count - 1 do
            let slot = s + SCBuf + int64 stage * CBufStageBytes + (start + int64 i) * CBufSlotBytes
            if buffers <> 0L then giveObject s (read64 slot) (buffers + 8L * int64 i)
            if firstConstants <> 0L then write32 (firstConstants + 4L * int64 i) (read32 (slot + 8L))
            if numConstants <> 0L then write32 (numConstants + 4L * int64 i) (read32 (slot + 12L))

// --- render targets, blend, depth, viewports, scissors ----------------------

let setTargets (s: int64) (count: int64) (views: int64) (depth: int64) : unit =
    // D3D11_KEEP_RENDER_TARGETS_AND_DEPTH_STENCIL
    if count <> 0xffffffffL then
        let first = if count > 0L && views <> 0L then read64 views else 0L
        let mutable supported = depth = 0L && count <= 8L && (first = 0L || isKind s first KView)
        if supported && views <> 0L then
            for i in 1 .. int count - 1 do
                if read64 (views + 8L * int64 i) <> 0L then supported <- false
        if supported then replace s (s + STarget) first
        else unsupported s

let getTargets (s: int64) (count: int64) (views: int64) (depth: int64) : unit =
    if views <> 0L && count <= 8L then
        zero views (8L * count)
        if count > 0L then giveObject s (read64 (s + STarget)) views
    zero depth 8L

/// Only the default blend state exists, and it ignores the blend factor. The
/// factor and mask are kept for OMGetBlendState; draws honour mask bit zero.
let setBlend (s: int64) (state: int64) (factor: int64) (mask: int) : unit =
    if state <> 0L then unsupported s
    else
        for i in 0 .. 3 do
            let at = 4L * int64 i
            write32 (s + SBlend + at) (if factor = 0L then 0x3f800000 else read32 (factor + at))
        write32 (s + SSampleMask) mask

let getBlend (s: int64) (state: int64) (factor: int64) (mask: int64) : unit =
    zero state 8L
    if factor <> 0L then copy factor (s + SBlend) 16L
    if mask <> 0L then write32 mask (read32 (s + SSampleMask))

/// The default depth state has no effect without a depth buffer.
let setDepthState (s: int64) (state: int64) (reference: int) : unit =
    if state <> 0L then unsupported s
    else write32 (s + SStencilRef) reference

let getDepthState (s: int64) (state: int64) (reference: int64) : unit =
    zero state 8L
    if reference <> 0L then write32 reference (read32 (s + SStencilRef))

// --- viewports and scissor rectangles ---------------------------------------
// Floats are handled as raw bits throughout.

let private isFinite (bits: int) : bool = bits &&& 0x7f800000 <> 0x7f800000
let private isNegative (bits: int) : bool = bits < 0 && bits <> 0x80000000

let private validViewport (v: int64) : bool =
    let mutable valid = true
    for i in 0 .. 5 do
        let bits = read32 (v + 4L * int64 i)
        if not (isFinite bits) then valid <- false
        if i >= 2 && isNegative bits then valid <- false
        // Positive floats order like integers: the depth range is within [0, 1].
        if i >= 4 && bits > 0x3f800000 then valid <- false
    valid

let setViewports (s: int64) (count: int64) (source: int64) : unit =
    let mutable valid = count <= 16L && (count = 0L || source <> 0L)
    if valid then
        for i in 0 .. int count - 1 do
            if not (validViewport (source + 24L * int64 i)) then valid <- false
    // The runtime ignores an invalid array as a whole.
    if valid then
        copy (s + SViewport) source (24L * count)
        write32 (s + SViewports) (int count)

let setScissors (s: int64) (count: int64) (source: int64) : unit =
    if count <= 16L && (count = 0L || source <> 0L) then
        copy (s + SScissor) source (16L * count)
        write32 (s + SScissors) (int count)

let private getArray (stored: int) (source: int64) (size: int64) (count: int64) (target: int64) : unit =
    if count <> 0L then
        if target <> 0L then
            let room = readU32 count
            let given = if room < int64 stored then room else int64 stored
            copy target source (size * given)
            if room <= 16L then zero (target + size * given) (size * (room - given))
        write32 count stored

let getViewports (s: int64) (count: int64) (target: int64) : unit =
    getArray (read32 (s + SViewports)) (s + SViewport) 24L count target

let getScissors (s: int64) (count: int64) (target: int64) : unit =
    getArray (read32 (s + SScissors)) (s + SScissor) 16L count target

// --- Map / Unmap on dynamic buffers and staging/dynamic 2D textures ---------

let private mapAllowed (usage: int) (access: int) (kind: int) : bool =
    match kind with
    | 1 -> usage = 3 && (access &&& 0x20000) <> 0             // D3D11_MAP_READ
    | 2 -> usage = 3 && (access &&& 0x10000) <> 0             // D3D11_MAP_WRITE
    | 3 -> usage = 3 && (access &&& 0x30000) = 0x30000        // D3D11_MAP_READ_WRITE
    | 4 -> usage = 2 && (access &&& 0x10000) <> 0             // D3D11_MAP_WRITE_DISCARD
    | 5 -> usage = 2 && (access &&& 0x10000) <> 0             // D3D11_MAP_WRITE_NO_OVERWRITE
    | _ -> false

let map (s: int64) (resource: int64) (subresource: int) (kind: int) (flags: int) (out: int64) : int =
    zero out 16L
    let isBuf = isKind s resource KBuffer
    let isTex = isKind s resource KTexture
    if out = 0L || (not isBuf && not isTex) || subresource <> 0 || (flags &&& ~~~0x100000) <> 0
       || read32 (resource + OFlags) <> 0 then InvalidArgument
    elif read32 (s + SRemoved) <> 0 then DeviceRemoved
    elif isBuf then
        let usage = read32 (resource + ODesc + 4L)
        let access = read32 (resource + ODesc + 12L)
        if not (mapAllowed usage access kind) || read64 (resource + OData) = 0L then InvalidArgument
        else
            write32 (resource + OFlags) kind
            write64 out (read64 (resource + OData))
            write32 (out + 8L) (read32 (resource + ODesc))
            write32 (out + 12L) (read32 (resource + ODesc))
            Ok
    else
        let usage = read32 (resource + OTexUsage)
        let access = read32 (resource + OTexCpuAccess)
        if not (mapAllowed usage access kind) || read64 (resource + OData) = 0L then InvalidArgument
        else
            let pitch = read32 (resource + OTexPitch)
            let h = read32 (resource + OTexHeight)
            write32 (resource + OFlags) kind
            write64 out (read64 (resource + OData))
            write32 (out + 8L) pitch
            write32 (out + 12L) (pitch * h)
            Ok

let unmap (s: int64) (resource: int64) (subresource: int) : unit =
    if subresource = 0 then
        if isKind s resource KBuffer && read32 (resource + OFlags) <> 0 then
            let kind = read32 (resource + OFlags)
            write32 (resource + OFlags) 0
            if kind <> 1 && read32 (resource + ODesc + 4L) <> 3 then
                let gpu = read64 (resource + OGpu)
                if gpu <> 0L && dmaUploadBuf gpu (read64 (resource + OData)) (readU32 (resource + OSize)) = 1L then
                    write32 (resource + ODirty) 0
                else
                    write32 (resource + ODirty) 1
        elif isKind s resource KTexture && read32 (resource + OFlags) <> 0 then
            let kind = read32 (resource + OFlags)
            write32 (resource + OFlags) 0
            if kind <> 1 && read32 (resource + OTexUsage) <> 3 then
                let gpu = read64 (resource + OGpu)
                let w = readU32 (resource + OTexWidth)
                let h = readU32 (resource + OTexHeight)
                let pitch = readU32 (resource + OTexPitch)
                let fmt = readU32 (resource + OTexFormat)
                let wh = w ||| (h <<< 32)
                let pitchFmt = pitch ||| ((fmt &&& 0x7fffffffL) <<< 32)
                if gpu <> 0L && dmaUploadTex gpu (read64 (resource + OData)) 0L wh pitchFmt = 1L then
                    write32 (resource + ODirty) (read32 (resource + ODirty) &&& ~~~2)
                else
                    write32 (resource + ODirty) (read32 (resource + ODirty) ||| 2)

// --- UpdateSubresource & CopySubresourceRegion / CopyResource ---------------

/// UpdateSubresource on a default-usage buffer or 2D texture (honoring D3D11_BOX sub-rects).
let update (s: int64) (resource: int64) (subresource: int) (box: int64) (source: int64) (srcRowPitch: int64) (_srcDepthPitch: int64) : unit =
    if isKind s resource KBuffer then
        if subresource = 0 && source <> 0L && read32 (resource + ODesc + 4L) = 0 then
            let size = readU32 (resource + ODesc)
            let first = if box = 0L then 0L else readU32 box
            let last = if box = 0L then size else readU32 (box + 12L)
            let flat =
                box = 0L || (read32 (box + 4L) = 0 && read32 (box + 8L) = 0
                             && read32 (box + 16L) = 1 && read32 (box + 20L) = 1)
            if flat && first < last && last <= size && read64 (resource + OData) <> 0L then
                copy (read64 (resource + OData) + first) source (last - first)
                write32 (resource + ODirty) 1
    elif isKind s resource KTexture then
        if subresource = 0 && source <> 0L && read32 (resource + OTexUsage) = 0 then
            let texW = readU32 (resource + OTexWidth)
            let texH = readU32 (resource + OTexHeight)
            let dstPitch = readU32 (resource + OTexPitch)
            let bpp = readU32 (resource + OTexBpp)
            let data = read64 (resource + OData)
            let left = if box = 0L then 0L else readU32 box
            let top = if box = 0L then 0L else readU32 (box + 4L)
            let front = if box = 0L then 0L else readU32 (box + 8L)
            let right = if box = 0L then texW else readU32 (box + 12L)
            let bottom = if box = 0L then texH else readU32 (box + 16L)
            let back = if box = 0L then 1L else readU32 (box + 20L)
            if bpp > 0L && data <> 0L && front = 0L && back = 1L
               && left < right && top < bottom && right <= texW && bottom <= texH then
                let copyW = right - left
                let copyH = bottom - top
                let rowBytes = copyW * bpp
                let stride = if srcRowPitch > 0L then srcRowPitch else rowBytes
                for row in 0 .. int copyH - 1 do
                    let dstRow = data + (top + int64 row) * dstPitch + left * bpp
                    let srcRow = source + int64 row * stride
                    copy dstRow srcRow rowBytes
                let gpu = read64 (resource + OGpu)
                let xy = left ||| (top <<< 32)
                let wh = copyW ||| (copyH <<< 32)
                let fmt = readU32 (resource + OTexFormat)
                let pitchFmt = dstPitch ||| ((fmt &&& 0x7fffffffL) <<< 32)
                if gpu <> 0L && dmaUploadTex gpu (data + top * dstPitch + left * bpp) xy wh pitchFmt = 1L then
                    ()
                else
                    write32 (resource + ODirty) (read32 (resource + ODirty) ||| 2)
    else unsupported s

let copySubresourceRegion (s: int64) (dst: int64) (dstSub: int) (dstX: int64) (dstY: int64) (dstZ: int64)
                          (src: int64) (srcSub: int) (srcBox: int64) : unit =
    if dstSub <> 0 || srcSub <> 0 || dstZ <> 0L then ()
    elif isKind s dst KBuffer && isKind s src KBuffer then
        if dstY = 0L && read32 (dst + ODesc + 4L) <> 1
           && read32 (dst + OFlags) = 0 && read32 (src + OFlags) = 0 then
            let srcSize = readU32 (src + ODesc)
            let dstSize = readU32 (dst + ODesc)
            let left = if srcBox = 0L then 0L else readU32 srcBox
            let right = if srcBox = 0L then srcSize else readU32 (srcBox + 12L)
            let flat =
                srcBox = 0L || (read32 (srcBox + 4L) = 0 && read32 (srcBox + 8L) = 0
                                && read32 (srcBox + 16L) = 1 && read32 (srcBox + 20L) = 1)
            let count = right - left
            if flat && count > 0L && right <= srcSize && dstX + count <= dstSize
               && read64 (dst + OData) <> 0L && read64 (src + OData) <> 0L then
                copyMove (read64 (dst + OData) + dstX) (read64 (src + OData) + left) count
                if read32 (dst + ODesc + 4L) <> 3 then write32 (dst + ODirty) 1
    elif isKind s dst KTexture && isKind s src KTexture then
        if read32 (dst + OTexUsage) <> 1 && read32 (dst + OFlags) = 0 && read32 (src + OFlags) = 0 then
            let srcW = readU32 (src + OTexWidth)
            let srcH = readU32 (src + OTexHeight)
            let dstW = readU32 (dst + OTexWidth)
            let dstH = readU32 (dst + OTexHeight)
            let srcBpp = readU32 (src + OTexBpp)
            let dstBpp = readU32 (dst + OTexBpp)
            let left = if srcBox = 0L then 0L else readU32 srcBox
            let top = if srcBox = 0L then 0L else readU32 (srcBox + 4L)
            let front = if srcBox = 0L then 0L else readU32 (srcBox + 8L)
            let right = if srcBox = 0L then srcW else readU32 (srcBox + 12L)
            let bottom = if srcBox = 0L then srcH else readU32 (srcBox + 16L)
            let back = if srcBox = 0L then 1L else readU32 (srcBox + 20L)
            let copyW = right - left
            let copyH = bottom - top
            if srcBpp > 0L && srcBpp = dstBpp && front = 0L && back = 1L
               && copyW > 0L && copyH > 0L && right <= srcW && bottom <= srcH
               && dstX + copyW <= dstW && dstY + copyH <= dstH then
                let srcData = read64 (src + OData)
                let dstData = read64 (dst + OData)
                let srcPitch = readU32 (src + OTexPitch)
                let dstPitch = readU32 (dst + OTexPitch)
                if srcData <> 0L && dstData <> 0L then
                    let rowBytes = copyW * dstBpp
                    if dst = src && dstY > top then
                        let mutable row = int copyH - 1
                        while row >= 0 do
                            copyMove (dstData + (dstY + int64 row) * dstPitch + dstX * dstBpp)
                                     (srcData + (top + int64 row) * srcPitch + left * srcBpp) rowBytes
                            row <- row - 1
                    else
                        for row in 0 .. int copyH - 1 do
                            copyMove (dstData + (dstY + int64 row) * dstPitch + dstX * dstBpp)
                                     (srcData + (top + int64 row) * srcPitch + left * srcBpp) rowBytes
                if read32 (dst + OTexUsage) <> 3 then
                    let gpu = read64 (dst + OGpu)
                    let xy = dstX ||| (dstY <<< 32)
                    let wh = copyW ||| (copyH <<< 32)
                    let fmt = readU32 (dst + OTexFormat)
                    let pitchFmt = dstPitch ||| ((fmt &&& 0x7fffffffL) <<< 32)
                    if gpu <> 0L && dstData <> 0L
                       && dmaUploadTex gpu (dstData + dstY * dstPitch + dstX * dstBpp) xy wh pitchFmt = 1L then
                        ()
                    else
                        write32 (dst + ODirty) (read32 (dst + ODirty) ||| 2)

let copyResource (s: int64) (dst: int64) (src: int64) : unit =
    if dst <> 0L && src <> 0L && dst <> src then
        copySubresourceRegion s dst 0 0L 0L 0L src 0 0L

// --- D3D11.1 DiscardView / DiscardView1 / DiscardResource / ClearView / SwapState ---

let discardView (s: int64) (view: int64) (rects: int64) (numRects: int64) : unit =
    if view <> 0L && isKind s view KView then
        if numRects = 0L || rects = 0L then
            let texture = read64 (view + OLink)
            if read64 (s + SPass) = texture then closePass s

let discardResource (s: int64) (resource: int64) : unit =
    if resource <> 0L && isKind s resource KTexture then
        if read64 (s + SPass) = resource then closePass s

let swapDeviceContextState (s: int64) (nextState: int64) (prevStateOut: int64) : unit =
    if prevStateOut <> 0L then giveObject s (read64 (s + SContextState)) prevStateOut
    if nextState = 0L || isKind s nextState KContextState then
        replace s (s + SContextState) nextState
    else unsupported s

// --- Queries (ID3D11Query: EVENT, TIMESTAMP, TIMESTAMP_DISJOINT, OCCLUSION) -

let queryDataSize (qType: int) : int =
    match qType with
    | 0 -> 4   // D3D11_QUERY_EVENT (BOOL)
    | 1 -> 8   // D3D11_QUERY_OCCLUSION (UINT64)
    | 2 -> 8   // D3D11_QUERY_TIMESTAMP (UINT64)
    | 3 -> 16  // D3D11_QUERY_TIMESTAMP_DISJOINT ({ UINT64 Frequency; BOOL Disjoint; })
    | 5 -> 4   // D3D11_QUERY_OCCLUSION_PREDICATE (BOOL)
    | _ -> 0

let beginQuery (s: int64) (asyncObj: int64) : unit =
    if isKind s asyncObj KQuery then
        let qType = read32 (asyncObj + ODesc)
        // EVENT (0) and TIMESTAMP (2) do not use Begin; D3D11 ignores Begin on them.
        if qType <> 0 && qType <> 2 then
            write32 (asyncObj + OFlags) 1

let endQuery (s: int64) (asyncObj: int64) : unit =
    if isKind s asyncObj KQuery then
        let ts = read64 (s + SQueryClock) + 1000L
        write64 (s + SQueryClock) ts
        write64 (asyncObj + OGpu) ts
        write32 (asyncObj + OFlags) 2

let getData (s: int64) (asyncObj: int64) (data: int64) (dataSize: int) (flags: int) : int =
    if not (isKind s asyncObj KQuery) || (flags &&& ~~~1) <> 0 then InvalidArgument
    else
        let qType = read32 (asyncObj + ODesc)
        let expected = queryDataSize qType
        if dataSize <> 0 && (data = 0L || dataSize < expected) then InvalidArgument
        elif read32 (asyncObj + OFlags) <> 2 then False // S_FALSE: End() not yet called.
        else
            if data <> 0L && dataSize >= expected then
                match qType with
                | 0 | 5 -> write32 data 1
                | 1 -> write64 data 1L
                | 2 -> write64 data (read64 (asyncObj + OGpu))
                | 3 ->
                    write64 data 1000000000L // 1 GHz GPU timestamp frequency
                    write32 (data + 8L) 0    // Disjoint = FALSE
                    write32 (data + 12L) 0
                | _ -> ()
            Ok

// --- clears and draws -------------------------------------------------------

let clearTarget (s: int64) (view: int64) (color: int64) : unit =
    if color = 0L || not (isKind s view KView) then unsupported s
    else
        // The clear itself is the load operation of the target's next pass.
        let texture = read64 (view + OLink)
        if read64 (s + SPass) = texture then closePass s
        for i in 0 .. 3 do
            let bits = read32 (color + 4L * int64 i)
            // The wire requires finite values: positive infinity saturates to
            // one in a UNORM target, negative infinity and NaN to zero.
            let value = if isFinite bits then bits elif bits = 0x7f800000 then 0x3f800000 else 0
            write32 (texture + OTexClearColor + 4L * int64 i) value
        write32 (texture + ODirty) (read32 (texture + ODirty) ||| 1)

let clearView (s: int64) (view: int64) (color: int64) (_rects: int64) (_numRects: int64) : unit =
    if color <> 0L && isKind s view KView then
        clearTarget s view color

/// All elements of a slot have the same step mode.
let private isInstanced (layout: int64) (slot: int) : bool =
    let mutable result = false
    for i in 0 .. read32 (layout + OSize) - 1 do
        let e = read64 (layout + OData) + int64 i * ElementBytes
        if read32 (e + 4L) = slot && read32 (e + 16L) = 1 then result <- true
    result

/// The provider closes the connection when a draw leaves a buffer, so check
/// first. `lastVertex` is below 2^32 and strides are at most 2048: no overflow.
let private vertexBuffersFit (s: int64) (layout: int64) (lastVertex: int64) (instanceEnd: int64) : bool =
    let mutable fits = true
    for slot in 0 .. 31 do
        let extent = slotExtent layout slot
        if extent >= 0L then
            let binding = s + SVertex + 16L * int64 slot
            let buffer = read64 binding
            if buffer = 0L || read32 (buffer + OFlags) <> 0 || read32 (buffer + ODesc + 8L) &&& 1 = 0 then
                fits <- false
            else
                let last = if isInstanced layout slot then instanceEnd - 1L else lastVertex
                if readU32 (binding + 12L) + last * readU32 (binding + 8L) + extent > readU32 (buffer + OSize) then
                    fits <- false
    fits

let private indexBytes (s: int64) : int64 =
    match read32 (s + SIndexFormat) with
    | 57 -> 2L // DXGI_FORMAT_R16_UINT
    | 42 -> 4L // DXGI_FORMAT_R32_UINT
    | _ -> 0L

let private indexBufferFits (s: int64) (indexEnd: int64) : bool =
    let buffer = read64 (s + SIndexBuffer)
    let size = indexBytes s
    let offset = readU32 (s + SIndexOffset)
    buffer <> 0L && size <> 0L && read32 (buffer + OFlags) = 0
    && read32 (buffer + ODesc + 8L) &&& 2 <> 0 && offset &&& (size - 1L) = 0L
    && offset + indexEnd * size <= readU32 (buffer + OSize)

/// The index at a position, zero-extended.
let private readIndex (s: int64) (position: int64) : int64 =
    let start = read64 (read64 (s + SIndexBuffer) + OData) + readU32 (s + SIndexOffset)
    if indexBytes s = 4L then readU32 (start + 4L * position)
    else
        let at = start + 2L * position
        let word = readU32 (at &&& -4L)
        if at &&& 2L = 0L then word &&& 0xffffL else word >>> 16

/// In strips the largest index value ends the strip; in lists it is a vertex.
let private isCut (s: int64) (topology: int) (index: int64) : bool =
    (topology = 3 || topology = 5) && index = (if indexBytes s = 4L then 0xffffffffL else 0xffffL)

/// The first cut in [position, finish), or finish.
let private runEnd (s: int64) (topology: int) (position: int64) (finish: int64) : int64 =
    let mutable at = position
    while at < finish && not (isCut s topology (readIndex s at)) do at <- at + 1L
    at

/// The highest vertex the indices reach, or -1 if all are cuts. A vertex below
/// zero yields 2^32, which no draw may reach.
let private lastIndexedVertex (s: int64) (topology: int) (first: int64) (finish: int64) (baseVertex: int) : int64 =
    let mutable last = -1L
    let mutable at = first
    while at < finish do
        let index = readIndex s at
        if not (isCut s topology index) then
            let vertex = index + int64 baseVertex
            if vertex < 0L then last <- 0x100000000L
            elif vertex > last then last <- vertex
        at <- at + 1L
    last

/// Whether cuts divide the indices into more than one nonempty strip.
let private hasSeveralRuns (s: int64) (topology: int) (first: int64) (finish: int64) : bool =
    let mutable runs = 0
    let mutable at = first
    while at < finish do
        let stop = runEnd s topology at finish
        if stop > at then runs <- runs + 1
        at <- stop + 1L
    runs > 1

let private putAttributes (s: int64) (layout: int64) (slot: int) : unit =
    let elements = read64 (layout + OData)
    let mutable count = 0
    for i in 0 .. read32 (layout + OSize) - 1 do
        let e = elements + int64 i * ElementBytes
        if read32 e >= 0 && read32 (e + 4L) = slot then count <- count + 1
    put32 s count
    for i in 0 .. read32 (layout + OSize) - 1 do
        let e = elements + int64 i * ElementBytes
        if read32 e >= 0 && read32 (e + 4L) = slot then
            put8 s (read32 (e + 12L))
            put64 s (readU32 (e + 8L))
            put32 s (read32 e)

let private createPipeline (s: int64) (entry: int64) (vertex: int64) (pixel: int64) (layout: int64) (topology: int) : unit =
    let id = newHandle s
    zero entry PipelineBytes
    write64 entry id
    write64 (entry + 8L) vertex
    write64 (entry + 16L) pixel
    write64 (entry + 24L) layout
    write32 (entry + 32L) topology
    handleCommand s 0x0012 id // CreateRenderPipeline
    put32 s 0
    put64 s (read64 (vertex + OGpu))
    putMain s
    // The wire numbers vertex buffers densely, in slot order.
    put32 s (slotCount layout)
    let mutable index = 0
    for slot in 0 .. 31 do
        if slotExtent layout slot >= 0L then
            let stride = read32 (s + SVertex + 16L * int64 slot + 8L)
            write32 (entry + 40L + 4L * int64 index) stride
            index <- index + 1
            put64 s (int64 stride)
            put8 s (if isInstanced layout slot then 1 else 0)
            putAttributes s layout slot
    put8 s 1
    put64 s (read64 (pixel + OGpu))
    putMain s
    put32 s 1
    put8 s 2 // BGRA8Unorm
    put8 s 0 // No blending
    put32 s 15
    // D3D11's default rasterizer state: clockwise is front, back faces culled.
    put8 s (topology - 1)
    put8 s 1 // CW
    put8 s 2 // Back
    put8 s 0 // No depth
    put32 s 0

let private matches (s: int64) (entry: int64) (vertex: int64) (pixel: int64) (layout: int64) (topology: int) : bool =
    if read64 entry = 0L || read64 (entry + 8L) <> vertex || read64 (entry + 16L) <> pixel
       || read64 (entry + 24L) <> layout || read32 (entry + 32L) <> topology then false
    else
        let mutable same = true
        let mutable index = 0
        for slot in 0 .. 31 do
            if slotExtent layout slot >= 0L then
                if read32 (entry + 40L + 4L * int64 index) <> read32 (s + SVertex + 16L * int64 slot + 8L) then
                    same <- false
                index <- index + 1
        same

/// The wire handle of the pipeline for the current state (O(1) via DirectGpuContext cache when active).
let private preparePipeline (s: int64) (vertex: int64) (pixel: int64) (layout: int64) (topology: int) : int64 =
    let mutable found = 0L
    let keyA = vertex ^^^ (pixel * 0x100000001b3L)
    let keyB = layout
    let keyC = int64 topology
    let cachedSlot = directCacheLookup keyA keyB keyC
    if cachedSlot > 0L && cachedSlot <= int64 MaxPipelines then
        let cand = s + SPipelines + (cachedSlot - 1L) * PipelineBytes
        if matches s cand vertex pixel layout topology then found <- cand
    let mutable i = 0
    while found = 0L && i < MaxPipelines do
        let entry = s + SPipelines + int64 i * PipelineBytes
        if matches s entry vertex pixel layout topology then found <- entry
        i <- i + 1
    if found = 0L then
        let next = read32 (s + SNextPipeline)
        write32 (s + SNextPipeline) ((next + 1) % MaxPipelines)
        found <- s + SPipelines + int64 next * PipelineBytes
        destroyPipeline s found
        createPipeline s found vertex pixel layout topology
        directCacheInsert keyA keyB keyC (int64 (next + 1))
    read64 found

let private putDraw (s: int64) (indexed: bool) (count: int64) (instances: int64) (first: int64) (baseVertex: int) (firstInstance: int64) : unit =
    command s (if indexed then 0x020B else 0x020A) // DrawIndexed, Draw
    put32 s (int count)
    put32 s (int instances)
    put32 s (int first)
    if indexed then put32 s baseVertex
    put32 s (int firstInstance)

let private recordDraw (s: int64) (indexed: bool) (count: int64) (instances: int64) (first: int64) (baseVertex: int) (firstInstance: int64) : unit =
    let vertex = read64 (s + SVertexShader)
    let pixel = read64 (s + SPixelShader)
    let layout = read64 (s + SLayout)
    let topology = read32 (s + STopology)
    // Uploads close the pass, so do all of them before opening one.
    for slot in 0 .. 31 do
        if slotExtent layout slot >= 0L then prepareBuffer s (read64 (s + SVertex + 16L * int64 slot))
    if indexed then prepareBuffer s (read64 (s + SIndexBuffer))
    for stage in 0 .. 1 do
        for slot in 0 .. MaxCBufSlots - 1 do
            let cb = read64 (s + SCBuf + int64 stage * CBufStageBytes + int64 slot * CBufSlotBytes)
            if cb <> 0L && read32 (cb + OFlags) = 0 then prepareBuffer s cb
    prepareShader s vertex
    prepareShader s pixel
    let pipeline = preparePipeline s vertex pixel layout topology
    openPass s (read64 (read64 (s + STarget) + OLink))
    handleCommand s 0x0201 pipeline // SetRenderPipeline
    let mutable index = 0
    for slot in 0 .. 31 do
        if slotExtent layout slot >= 0L then
            let binding = s + SVertex + 16L * int64 slot
            command s 0x0204 // SetVertexBuffer
            put32 s index
            put64 s (read64 (read64 binding + OGpu))
            put64 s (readU32 (binding + 12L))
            index <- index + 1
    if indexed then
        handleCommand s 0x0205 (read64 (read64 (s + SIndexBuffer) + OGpu)) // SetIndexBuffer
        put8 s (if indexBytes s = 4L then 1 else 0)
        put64 s (readU32 (s + SIndexOffset))
    command s 0x0206 // SetViewport
    for i in 0 .. 5 do put32 s (read32 (s + SViewport + 4L * int64 i))
    if indexed then
        // The wire has no primitive restart, so each strip is its own draw.
        let finish = first + count
        let mutable at = first
        while at < finish do
            let stop = runEnd s topology at finish
            if stop > at then putDraw s true (stop - at) instances at baseVertex firstInstance
            at <- stop + 1L
    else putDraw s false count instances first baseVertex firstInstance

let draw (s: int64) (indexed: bool) (count: int64) (instances: int64) (first: int64) (baseVertex: int) (firstInstance: int64) : unit =
    let vertex = read64 (s + SVertexShader)
    let layout = read64 (s + SLayout)
    let topology = read32 (s + STopology)
    // Without a target, both shaders, a topology, a covered sample and an area,
    // D3D11 also draws nothing. The sign bit of a zero extent is irrelevant.
    let visible =
        count <> 0L && instances <> 0L && vertex <> 0L && read64 (s + SPixelShader) <> 0L
        && read64 (s + STarget) <> 0L && topology <> 0 && read32 (s + SSampleMask) &&& 1 <> 0
        && read32 (s + SViewports) <> 0
        && read32 (s + SViewport + 8L) &&& 0x7fffffff <> 0 && read32 (s + SViewport + 12L) &&& 0x7fffffff <> 0
        && (layout <> 0L || read32 (vertex + OFlags) = 0)
    if visible && read32 (s + SRemoved) = 0 then
        let finish = first + count
        let instanceEnd = firstInstance + instances
        // Adjacency and patch lists need stages that cannot be created.
        if topology < 1 || topology > 5 || finish > 0x100000000L || instanceEnd > 0x100000000L
           || (indexed && not (indexBufferFits s finish)) then unsupported s
        else
            let last = if indexed then lastIndexedVertex s topology first finish baseVertex else finish - 1L
            // Nothing is drawn if every index is a cut.
            if last >= 0L then
                // Separate draws per strip would reorder the strips of several instances.
                if last > 0xffffffffL || not (vertexBuffersFit s layout last instanceEnd)
                   || (indexed && instances > 1L && hasSeveralRuns s topology first finish) then unsupported s
                else recordDraw s indexed count instances first baseVertex firstInstance
