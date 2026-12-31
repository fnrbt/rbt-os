/// Immediate context: pipeline state, buffer updates, clears and draws.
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

/// The default rasterizer state has scissoring disabled, so these are only
/// kept for RSGetScissorRects.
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

// --- buffer contents --------------------------------------------------------

/// D3D11_MAP_WRITE_DISCARD and WRITE_NO_OVERWRITE on a dynamic buffer. Uploads
/// take the whole buffer, so both keep the bytes the application leaves alone.
let map (s: int64) (resource: int64) (subresource: int) (kind: int) (flags: int) (out: int64) : int =
    zero out 16L
    if out = 0L || not (isKind s resource KBuffer) || subresource <> 0 || flags <> 0
       || (kind <> 4 && kind <> 5) || read32 (resource + ODesc + 4L) <> 2
       || read32 (resource + OFlags) <> 0 then InvalidArgument
    elif read32 (s + SRemoved) <> 0 then DeviceRemoved
    else
        write32 (resource + OFlags) 1
        write64 out (read64 (resource + OData))
        write32 (out + 8L) (read32 (resource + ODesc))
        write32 (out + 12L) (read32 (resource + ODesc))
        Ok

let unmap (s: int64) (resource: int64) (subresource: int) : unit =
    if isKind s resource KBuffer && subresource = 0 && read32 (resource + OFlags) <> 0 then
        write32 (resource + OFlags) 0
        let gpu = read64 (resource + OGpu)
        if gpu <> 0L && dmaUploadBuf gpu (read64 (resource + OData)) (readU32 (resource + OSize)) = 1L then
            write32 (resource + ODirty) 0
        else
            write32 (resource + ODirty) 1

/// UpdateSubresource on a default-usage buffer. As in D3D11, an update that is
/// out of range or not allowed by the usage is dropped.
let update (s: int64) (resource: int64) (subresource: int) (box: int64) (source: int64) : unit =
    if not (isKind s resource KBuffer) then unsupported s
    elif subresource = 0 && source <> 0L && read32 (resource + ODesc + 4L) = 0 then
        let size = readU32 (resource + ODesc)
        let first = if box = 0L then 0L else readU32 box
        let last = if box = 0L then size else readU32 (box + 12L)
        let flat =
            box = 0L || (read32 (box + 4L) = 0 && read32 (box + 8L) = 0
                         && read32 (box + 16L) = 1 && read32 (box + 20L) = 1)
        if flat && first < last && last <= size then
            copy (read64 (resource + OData) + first) source (last - first)
            write32 (resource + ODirty) 1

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
            write32 (texture + ODesc + 4L * int64 i) value
        write32 (texture + ODirty) 1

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

// The functions below read the CPU copy, which is what the draw uploads. They
// need indexBufferFits to hold for the positions they are given.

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
