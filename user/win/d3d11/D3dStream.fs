/// Encodes Rbt.Gpu.Render.Codec commands and submits Render/1 frames.
///
/// Commands are encoded in the order the application issues them. A buffer or
/// texture upload first closes and submits the open pass, so earlier draws
/// keep the contents they were issued with.
module D3dStream

open D3dMemory

// Render/1 header (16) and RGCS header (12).
[<Literal>]
let private HeaderBytes = 28L

/// Record why the device is lost. Only the first reason is kept, and nothing is
/// encoded after it, so a truncated stream is never submitted.
let fail (s: int64) (reason: int) : unit =
    if read32 (s + SRemoved) = 0 then write32 (s + SRemoved) reason

let private reserve (s: int64) (count: int64) : int64 =
    let used = readU32 (s + SStreamBytes)
    if read32 (s + SRemoved) <> 0 then 0L
    elif used + count > FrameBytes - HeaderBytes then
        fail s DriverError
        0L
    else
        write32 (s + SStreamBytes) (int (used + count))
        s + SStream + used

let put8 (s: int64) (value: int) : unit =
    let p = reserve s 1L
    if p <> 0L then write8 p value

let put32 (s: int64) (value: int) : unit =
    let p = reserve s 4L
    if p <> 0L then write32 p value

let put64 (s: int64) (value: int64) : unit =
    let p = reserve s 8L
    if p <> 0L then write64 p value

let private putBytes (s: int64) (source: int64) (count: int64) : unit =
    let p = reserve s count
    if p <> 0L then copy p source count

let command (s: int64) (opcode: int) : unit =
    let p = reserve s 2L
    if p <> 0L then
        write16 p opcode
        write32 (s + SCommands) (read32 (s + SCommands) + 1)

/// Every shader the provider decodes from DXBC has the entry point "main".
let putMain (s: int64) : unit =
    put32 s 4
    put32 s 0x6e69616d

/// Handles share one increasing space that outlives devices, like the
/// provider connection itself.
let newHandle (s: int64) : int64 =
    let id = read64 (s + SHandle) + 1L
    write64 (s + SHandle) id
    id

/// A command whose only field is a handle.
let handleCommand (s: int64) (opcode: int) (id: int64) : unit =
    command s opcode
    put64 s id

let closePass (s: int64) : unit =
    if read64 (s + SPass) <> 0L then
        write64 (s + SPass) 0L
        command s 0x0105 // EndRenderPass
        let id = newHandle s
        handleCommand s 0x0102 id // Finish
        command s 0x0301 // Submit
        put32 s 1
        put64 s id

let wireFormatOf (dxgiFormat: int) : int =
    match dxgiFormat with
    | 27 | 28 | 30 | 31 | 32 -> 0  // RGBA8Unorm
    | 29 -> 1                      // RGBA8UnormSrgb
    | 87 | 88 | 90 | 92 -> 2       // BGRA8Unorm
    | 91 -> 3                      // BGRA8UnormSrgb
    | 60 | 61 -> 4                 // R8Unorm
    | 48 | 49 -> 5                 // RG8Unorm
    | 9 | 10 -> 6                  // RGBA16Float
    | 1 | 2 -> 7                   // RGBA32Float
    | 55 -> 8                      // Depth16Unorm
    | 39 | 40 -> 10                // Depth32Float
    | 44 | 45 | 46 | 47 -> 11      // Depth24PlusStencil8
    | _ -> 2

let wireTextureFormat (texture: int64) : int =
    if read32 (texture + OTexFlags) &&& 1 <> 0 then 2 // Swap chain: BGRA8Unorm
    else wireFormatOf (read32 (texture + OTexFormat))

let createTexture (s: int64) (texture: int64) : unit =
    let id = newHandle s
    let view = newHandle s
    // The frame header names the presented texture with 32 bits.
    if view > 0xffffffffL then fail s DriverError
    write64 (texture + OGpu) id
    write64 (texture + OLink) view
    let w = read32 (texture + OTexWidth)
    let h = read32 (texture + OTexHeight)
    let isBack = read32 (texture + OTexFlags) &&& 1 <> 0
    let bind = read32 (texture + OTexBind)
    // TextureUsage: CopySrc=1, CopyDst=2, TextureBinding=4, RenderAttachment=16.
    let usage =
        if isBack then 19 ||| (if bind &&& 8 <> 0 then 4 else 0)
        else 3 ||| (if bind &&& 8 <> 0 then 4 else 0) ||| (if bind &&& 0x60 <> 0 then 16 else 0)
    handleCommand s 0x0005 id // CreateTexture
    put32 s (if w > 0 then w else Width)
    put32 s (if h > 0 then h else Height)
    put32 s 1
    put32 s 1
    put8 s 1 // D2
    put8 s (wireTextureFormat texture)
    put32 s usage
    put32 s 0
    handleCommand s 0x0008 view // CreateTextureView
    put64 s id
    put8 s 0
    put32 s 0
    put32 s 1
    put32 s 0
    put32 s 1

/// Upload CPU-backed texture contents to the GPU texture if modified.
let prepareTexture (s: int64) (texture: int64) : unit =
    if read32 (texture + OTexUsage) <> 3 then
        if read64 (texture + OGpu) = 0L then createTexture s texture
        if read32 (texture + ODirty) &&& 2 <> 0 && read64 (texture + OData) <> 0L then
            let w = read32 (texture + OTexWidth)
            let h = read32 (texture + OTexHeight)
            let pitch = read32 (texture + OTexPitch)
            let fmt = read32 (texture + OTexFormat)
            let size = readU32 (texture + OSize)
            let wh = (int64 w &&& 0xffffffffL) ||| ((int64 h &&& 0xffffffffL) <<< 32)
            let pitchFmt = (int64 pitch &&& 0xffffffffL) ||| ((int64 (fmt &&& 0x7fffffff)) <<< 32)
            if dmaUploadTex (read64 (texture + OGpu)) (read64 (texture + OData)) 0L wh pitchFmt = 1L then
                write32 (texture + ODirty) (read32 (texture + ODirty) &&& ~~~2)
            elif size <= FrameBytes - 1024L then
                closePass s
                let grant = read32 (s + SGrants)
                let used = readU32 (s + SPayloadBytes)
                if grant < MaxGrants && used + size <= FrameBytes - 1024L then
                    copy (s + SPayload + used) (read64 (texture + OData)) size
                    write32 (s + SGrantBytes + 4L * int64 grant) (int size)
                    write32 (s + SGrants) (grant + 1)
                    write32 (s + SPayloadBytes) (int (used + size))
                    handleCommand s 0x0017 (read64 (texture + OGpu)) // WriteTextureLayer
                    put32 s 0 // layer
                    put32 s grant
                    put64 s 0L // offset
                    put32 s pitch
                    put32 s 0 // x
                    put32 s 0 // y
                    put32 s w
                    put32 s h
                    write32 (texture + ODirty) (read32 (texture + ODirty) &&& ~~~2)

/// Create wire sampler object on first use (0x000A CreateSampler).
let prepareSampler (s: int64) (sampler: int64) : unit =
    if sampler <> 0L && read64 (sampler + OGpu) = 0L then
        let id = newHandle s
        write64 (sampler + OGpu) id
        let filter = read32 (sampler + ODesc)
        let addrU = read32 (sampler + ODesc + 4L)
        let addrV = read32 (sampler + ODesc + 8L)
        let addrW = read32 (sampler + ODesc + 12L)
        let mapAddr a =
            match a with
            | 1 -> 1 // WRAP -> Repeat
            | 2 -> 2 // MIRROR -> MirrorRepeat
            | _ -> 0 // CLAMP -> ClampToEdge
        let linearMag = if (filter &&& 0x04) <> 0 then 1 else 0
        let linearMin = if (filter &&& 0x10) <> 0 then 1 else 0
        let linearMip = if (filter &&& 0x01) <> 0 then 1 else 0
        handleCommand s 0x000A id // CreateSampler
        put8 s (mapAddr addrU)
        put8 s (mapAddr addrV)
        put8 s (mapAddr addrW)
        put8 s linearMag
        put8 s linearMin
        put8 s linearMip
        put32 s 0x3f800000 // MaxAnisotropy = 1.0f
        put8 s 0 // Compare = None

/// Make `texture` (and optional `depthTex`) the target of the open pass, performing pending clears.
let openPassWithDepth (s: int64) (texture: int64) (depthTex: int64) : unit =
    let clearPending = read32 (texture + ODirty) &&& 1
    let depthClear = if depthTex <> 0L then read32 (depthTex + ODirty) &&& 1 else 0
    if read64 (s + SPass) <> texture || clearPending <> 0 || depthClear <> 0 then
        closePass s
        if read64 (texture + OGpu) = 0L then createTexture s texture
        if depthTex <> 0L && read64 (depthTex + OGpu) = 0L then createTexture s depthTex
        command s 0x0101 // BeginEncoder
        command s 0x0103 // BeginRenderPass
        put32 s 1
        put64 s (read64 (texture + OLink))
        put8 s clearPending // Load = 0, Clear = 1
        put8 s 0 // Store
        for i in 0 .. 3 do put32 s (read32 (texture + OTexClearColor + 4L * int64 i))
        if depthTex <> 0L then
            put8 s 1 // Some depth attachment
            put64 s (read64 (depthTex + OLink))
            put8 s depthClear // DepthLoadOp
            put8 s 0 // DepthStoreOp = Store
            put32 s (read32 (depthTex + OTexClearColor)) // DepthClearValue
            put8 s depthClear // StencilLoadOp
            put8 s 0 // StencilStoreOp = Store
            put32 s (read32 (depthTex + OTexClearColor + 4L)) // StencilClearValue
            write32 (depthTex + ODirty) (read32 (depthTex + ODirty) &&& ~~~1)
        else
            put8 s 0 // No depth attachment
        put32 s 0 // Label = ""
        write32 (texture + ODirty) (read32 (texture + ODirty) &&& ~~~1)
        write64 (s + SPass) texture

let openPass (s: int64) (texture: int64) : unit =
    openPassWithDepth s texture 0L

/// Create a buffer on first use and upload its current contents if they changed.
let prepareBuffer (s: int64) (buffer: int64) : unit =
    if read32 (buffer + ODesc + 4L) <> 3 then
        let size = readU32 (buffer + OSize)
        if read64 (buffer + OGpu) = 0L then
            let id = newHandle s
            write64 (buffer + OGpu) id
            handleCommand s 0x0001 id // CreateBuffer
            put64 s size
            // D3D11_BIND: VERTEX=1, INDEX=2, CONSTANT=4, SHADER_RESOURCE=8.
            // BufferUsage: CopySrc=1, CopyDst=2, Index=4, Vertex=8, Uniform=16, Storage=32.
            let bind = read32 (buffer + ODesc + 8L)
            let usage =
                3
                ||| (if bind &&& 1 <> 0 then 8 else 0)
                ||| (if bind &&& 2 <> 0 then 4 else 0)
                ||| (if bind &&& 4 <> 0 then 16 else 0)
                ||| (if bind &&& 8 <> 0 then 32 else 0)
            put32 s usage
            put32 s 0
        if read32 (buffer + ODirty) <> 0 then
            // Zero-copy GPU DMA upload path when buffer is backed by DirectGpuContext DMA staging memory.
            if dmaUploadBuf (read64 (buffer + OGpu)) (read64 (buffer + OData)) size = 1L then
                write32 (buffer + ODirty) 0
            else
                closePass s
                let uploadBytes = if size <= FrameBytes - 1024L then size else FrameBytes - 1024L
                let grant = read32 (s + SGrants)
                let used = readU32 (s + SPayloadBytes)
                if grant >= MaxGrants || used + uploadBytes > FrameBytes then fail s DriverError
                else
                    copy (s + SPayload + used) (read64 (buffer + OData)) uploadBytes
                    write32 (s + SGrantBytes + 4L * int64 grant) (int uploadBytes)
                    write32 (s + SGrants) (grant + 1)
                    write32 (s + SPayloadBytes) (int (used + uploadBytes))
                    handleCommand s 0x0003 (read64 (buffer + OGpu)) // WriteBuffer
                    put64 s 0L
                    put32 s grant
                    write32 (buffer + ODirty) 0

/// The application's DXBC container goes to the provider byte for byte, in the
/// length-prefixed field that otherwise holds RGIR.
let prepareShader (s: int64) (shader: int64) : unit =
    if read64 (shader + OGpu) = 0L then
        let id = newHandle s
        write64 (shader + OGpu) id
        handleCommand s 0x000C id // CreateShaderModule
        put32 s (read32 (shader + OSize))
        putBytes s (read64 (shader + OData)) (readU32 (shader + OSize))
        put32 s 0

let resetStream (s: int64) : unit =
    write32 (s + SCommands) 0
    write32 (s + SStreamBytes) 0
    write32 (s + SPayloadBytes) 0
    write32 (s + SGrants) 0

let private encodeFrame (s: int64) (texture: int64) : int64 =
    if read64 (texture + OGpu) = 0L || read32 (texture + ODirty) &&& 1 <> 0 then openPass s texture
    if read32 (texture + ODirty) &&& 2 <> 0 then prepareTexture s texture
    closePass s
    let grants = read32 (s + SGrants)
    let stream = readU32 (s + SStreamBytes)
    let payload = readU32 (s + SPayloadBytes)
    let commands = 16L + 4L * int64 grants
    let total = commands + 12L + stream + payload
    if total > FrameBytes then
        fail s DriverError
        0L
    elif read32 (s + SRemoved) <> 0 then 0L
    else
        let frame = s + SFrame
        write32 frame 0x31444e52
        write32 (frame + 4L) (int (12L + stream))
        write32 (frame + 8L) grants
        write32 (frame + 12L) (int (read64 (texture + OGpu)))
        copy (frame + 16L) (s + SGrantBytes) (4L * int64 grants)
        write32 (frame + commands) 0x53434752 // "RGCS"
        write32 (frame + commands + 4L) 1 // Version 1, no flags.
        write32 (frame + commands + 8L) (read32 (s + SCommands))
        copy (frame + commands + 12L) (s + SStream) stream
        copy (frame + commands + 12L + stream) (s + SPayload) payload
        let padded = (total + 3L) &&& -4L
        zero (frame + total) (padded - total)
        padded

/// Submit everything encoded so far and present `texture`.
let submit (s: int64) (window: int64) (texture: int64) : unit =
    let padded = encodeFrame s texture
    if padded > 0L then
        if submitFrame window (s + SFrame) padded = 1L then
            write64 (s + SPresentCount) (read64 (s + SPresentCount) + 1L)
            resetStream s
        else fail s DeviceHung

/// Dirty-rect-aware zero-copy Present1 submission into direct rbt-gpu or Render/1.
let submitPresent1 (s: int64) (window: int64) (texture: int64) (presentFlags: int) : unit =
    let padded = encodeFrame s texture
    if padded > 0L then
        let surface = read64 (texture + OGpu)
        let w = readU32 (texture + OTexWidth)
        let h = readU32 (texture + OTexHeight)
        let extentWH = w ||| (h <<< 32)
        let dirtyCount = readU32 (s + SChainDirtyCount)
        let dirtyFlags = (int64 presentFlags &&& 0xffffffffL) ||| (dirtyCount <<< 32)
        if submitFramePresent1 window (s + SFrame) padded surface extentWH dirtyFlags = 1L then
            write64 (s + SPresentCount) (read64 (s + SPresentCount) + 1L)
            resetStream s
        else fail s DeviceHung
