/// Encodes Rbt.Gpu.Render.Codec commands and submits Render/1 frames.
///
/// Commands are encoded in the order the application issues them. A buffer
/// upload first closes and submits the open pass, so earlier draws keep the
/// contents they were issued with.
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

let private createTexture (s: int64) (texture: int64) : unit =
    let id = newHandle s
    let view = newHandle s
    // The frame header names the presented texture with 32 bits.
    if view > 0xffffffffL then fail s DriverError
    write64 (texture + OGpu) id
    write64 (texture + OLink) view
    handleCommand s 0x0005 id // CreateTexture
    put32 s Width
    put32 s Height
    put32 s 1
    put32 s 1
    put8 s 1 // D2
    put8 s 2 // BGRA8Unorm
    put32 s 17 // CopySrc ||| RenderAttachment
    put32 s 0
    handleCommand s 0x0008 view // CreateTextureView
    put64 s id
    put8 s 0
    put32 s 0
    put32 s 1
    put32 s 0
    put32 s 1

/// Make `texture` the target of the open pass, performing its pending clear.
let openPass (s: int64) (texture: int64) : unit =
    if read64 (s + SPass) <> texture || read32 (texture + ODirty) <> 0 then
        closePass s
        if read64 (texture + OGpu) = 0L then createTexture s texture
        command s 0x0101 // BeginEncoder
        command s 0x0103 // BeginRenderPass
        put32 s 1
        put64 s (read64 (texture + OLink))
        put8 s (read32 (texture + ODirty)) // Load = 0, Clear = 1
        put8 s 0 // Store
        for i in 0 .. 3 do put32 s (read32 (texture + ODesc + 4L * int64 i))
        put8 s 0
        put32 s 0
        write32 (texture + ODirty) 0
        write64 (s + SPass) texture

/// Create a buffer on first use and upload its current contents if they changed.
let prepareBuffer (s: int64) (buffer: int64) : unit =
    let size = readU32 (buffer + OSize)
    if read64 (buffer + OGpu) = 0L then
        let id = newHandle s
        write64 (buffer + OGpu) id
        handleCommand s 0x0001 id // CreateBuffer
        put64 s size
        // D3D11_BIND_VERTEX_BUFFER = 1, D3D11_BIND_INDEX_BUFFER = 2.
        let bind = read32 (buffer + ODesc + 8L)
        put32 s (2 ||| (if bind &&& 1 <> 0 then 8 else 0) ||| (if bind &&& 2 <> 0 then 4 else 0))
        put32 s 0
    if read32 (buffer + ODirty) <> 0 then
        // Zero-copy GPU DMA upload path when buffer is backed by DirectGpuContext DMA staging memory.
        if dmaUploadBuf (read64 (buffer + OGpu)) (read64 (buffer + OData)) size = 1L then
            write32 (buffer + ODirty) 0
        else
            closePass s
            let grant = read32 (s + SGrants)
            let used = readU32 (s + SPayloadBytes)
            if grant >= MaxGrants || used + size > FrameBytes then fail s DriverError
            else
                copy (s + SPayload + used) (read64 (buffer + OData)) size
                write32 (s + SGrantBytes + 4L * int64 grant) (int size)
                write32 (s + SGrants) (grant + 1)
                write32 (s + SPayloadBytes) (int (used + size))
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

/// Submit everything encoded so far and present `texture`.
let submit (s: int64) (window: int64) (texture: int64) : unit =
    if read64 (texture + OGpu) = 0L || read32 (texture + ODirty) <> 0 then openPass s texture
    closePass s
    let grants = read32 (s + SGrants)
    let stream = readU32 (s + SStreamBytes)
    let payload = readU32 (s + SPayloadBytes)
    let commands = 16L + 4L * int64 grants
    let total = commands + 12L + stream + payload
    if total > FrameBytes then fail s DriverError
    if read32 (s + SRemoved) = 0 then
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
        if submitFrame window frame padded = 1L then resetStream s
        else fail s DeviceHung
