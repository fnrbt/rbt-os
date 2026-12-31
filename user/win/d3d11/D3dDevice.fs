/// Device creation, capability queries, buffers, views and the swap chain.
module D3dDevice

open D3dMemory
open D3dStream
open D3dObjects

// --- swap chain -------------------------------------------------------------

/// R8G8B8A8_UNORM or B8G8R8A8_UNORM. Both are backed by the BGRA8 texture the
/// window presents. Channels are addressed by name in shaders and clears, and
/// no operation here exposes the memory order.
let private isTargetFormat (format: int) : bool = format = 28 || format = 87

let private fitsWindow (width: int) (height: int) : bool =
    (width = 0 || width = Width) && (height = 0 || height = Height)

/// Opaque-black-with-zero-alpha contents, performed by the next pass.
let private clearTexture (texture: int64) (format: int) : unit =
    zero (texture + ODesc) 16L
    write32 (texture + ODesc + 16L) format
    write32 (texture + ODirty) 1

/// DXGI_SWAP_CHAIN_DESC: mode { width, height, rate, rate, format, scanline,
/// scaling }, samples 28, quality 32, usage 36, buffers 40, window 48,
/// windowed 56, effect 60, flags 64.
let private checkChain (s: int64) (desc: int64) : int =
    let effect = read32 (desc + 60L)
    let buffers = read32 (desc + 40L)
    let usage = read32 (desc + 36L)
    let flip = effect = 3 || effect = 4
    if (effect <> 0 && effect <> 1 && not flip)
       || buffers < (if flip then 2 else 1) || buffers > 16
       || read32 (desc + 28L) <> 1 || read32 (desc + 32L) <> 0
       // DXGI_USAGE_RENDER_TARGET_OUTPUT, optionally with BACK_BUFFER.
       || usage &&& 0x20 = 0 || usage &&& ~~~0x60 <> 0
       || read32 (desc + 64L) &&& ~~~2 <> 0 // ALLOW_MODE_SWITCH
       || not (isTargetFormat (read32 (desc + 16L)))
       || not (fitsWindow (read32 desc) (read32 (desc + 4L)))
       || isWindow (read64 (desc + 48L)) &&& 0xffffffffL = 0L then InvalidCall
    elif read32 (desc + 56L) = 0 then NotAvailable // There is no fullscreen mode.
    elif read64 (s + SChain) <> 0L then AccessDenied // The window has a chain.
    else Ok

let createChain (s: int64) (device: int64) (desc: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    let own = read64 (s + SDevice)
    if out = 0L || desc = 0L || own = 0L || (device <> own && device <> own + ODxgi) then InvalidCall
    else
        let result = checkChain s desc
        if result <> Ok then result
        else
            let texture = create s KTexture
            let chain = create s KChain
            if texture = 0L || chain = 0L then
                if texture <> 0L then write32 (texture + OKind) 0
                if chain <> 0L then write32 (chain + OKind) 0
                OutOfMemory
            else
                clearTexture texture (read32 (desc + 16L))
                copy (chain + ODesc) desc 72L
                write32 (chain + ODesc) Width
                write32 (chain + ODesc + 4L) Height
                write64 (chain + OLink) texture
                bind texture
                write64 (s + SChain) chain
                giveObject s chain out
                Ok

let present (s: int64) (chain: int64) (interval: int64) (flags: int) : int =
    let window = read64 (chain + ODesc + 48L)
    // DXGI_PRESENT_TEST = 1, DXGI_PRESENT_DO_NOT_WAIT = 8.
    if interval > 4L || flags &&& ~~~9 <> 0 || isWindow window &&& 0xffffffffL = 0L then InvalidCall
    else
        if flags &&& 1 = 0 then
            submit s window (read64 (chain + OLink))
            if read32 (s + SRemoved) = 0 then
                write32 (chain + OExtra) (read32 (chain + OExtra) + 1)
                // Flip-model presents unbind the back buffer.
                let target = read64 (s + STarget)
                if read32 (chain + ODesc + 60L) >= 3 && target <> 0L
                   && read64 (target + OLink) = read64 (chain + OLink) then replace s (s + STarget) 0L
        if read32 (s + SRemoved) <> 0 then DeviceRemoved else Ok

let getBuffer (s: int64) (chain: int64) (index: int) (iid: int64) (out: int64) : int =
    if index <> 0 then
        if out <> 0L then write64 out 0L
        InvalidCall
    else query s (read64 (chain + OLink)) iid out

/// The window has one size, so this only resets contents and may change the
/// format. As in DXGI it fails while anything else refers to the back buffer.
let resize (s: int64) (chain: int64) (count: int) (width: int) (height: int) (format: int) (flags: int) : int =
    let texture = read64 (chain + OLink)
    let desc = chain + ODesc
    let next = if format = 0 then read32 (desc + 16L) else format
    let flip = read32 (desc + 60L) >= 3
    if read32 (texture + ORefs) <> 0 || read32 (texture + OBinds) <> 1 || not (isTargetFormat next)
       || not (fitsWindow width height) || count < 0 || count > 16 || (flip && count = 1)
       || flags &&& ~~~2 <> 0 then InvalidCall
    else
        if read64 (s + SPass) = texture then closePass s
        clearTexture texture next
        if count <> 0 then write32 (desc + 40L) count
        write32 (desc + 16L) next
        write32 (desc + 64L) flags
        Ok

// --- device -----------------------------------------------------------------

/// The first level in the application's order that is supported, or zero.
let private selectLevel (levels: int64) (count: int64) : int =
    if levels = 0L then 0xb000
    else
        let mutable result = 0
        let mutable i = 0L
        while result = 0 && i < count do
            let level = read32 (levels + 4L * i)
            if level = 0xb000 || level = 0xa100 || level = 0xa000 then result <- level
            i <- i + 1L
        result

let private checkDevice (s: int64) (adapter: int64) (driver: int) (software: int64) (flags: int) (sdk: int) : int =
    // D3D_DRIVER_TYPE: an adapter goes with UNKNOWN (0), no adapter with a type.
    if sdk <> 7 || software <> 0L || (adapter <> 0L) <> (driver = 0) || driver < 0 || driver > 5 then InvalidArgument
    elif adapter <> 0L && adapter <> read64 (s + SAdapter) then InvalidArgument
    elif driver > 1 then Unsupported // No reference, null, software or WARP device.
    elif flags &&& 2 <> 0 then SdkMissing // D3D11_CREATE_DEVICE_DEBUG
    // SINGLETHREADED, PREVENT_INTERNAL_THREADING_OPTIMIZATIONS, BGRA_SUPPORT.
    elif flags &&& ~~~0x29 <> 0 then InvalidArgument
    elif read64 (s + SDevice) <> 0L then NotAvailable // State for one device.
    else Ok

let createDevice (s: int64) (vtables: int64) (interfaces: int64)
                 (adapter: int64) (driver: int) (software: int64) (flags: int)
                 (levels: int64) (levelCount: int64) (sdk: int)
                 (chainDesc: int64) (chainOut: int64) (deviceOut: int64) (levelOut: int64) (contextOut: int64) : int =
    zero chainOut 8L
    zero deviceOut 8L
    zero contextOut 8L
    zero levelOut 4L
    let level = selectLevel levels levelCount
    let result = checkDevice s adapter driver software flags sdk
    if result <> Ok then result
    elif level = 0 then (if levelCount = 0L then InvalidArgument else Unsupported)
    elif chainDesc <> 0L && chainOut = 0L then InvalidArgument
    else
        write64 (s + SVtables) vtables
        write64 (s + SInterfaces) interfaces
        // The table is empty while there is no device.
        let device = create s KDevice
        let context = create s KContext
        write64 (device + ODxgi) (read64 vtables)
        write64 (s + SDevice) device
        write64 (s + SContext) context
        write32 (s + SFlags) flags
        write32 (s + SLevel) level
        clearState s
        // This reference keeps the device alive until the results are out.
        addRef s device |> ignore
        let made = if chainDesc = 0L then Ok else createChain s device chainDesc chainOut
        if made = Ok then
            giveObject s device deviceOut
            giveObject s context contextOut
            if levelOut <> 0L then write32 levelOut level
        releaseRef s device |> ignore
        if made <> Ok then made
        elif deviceOut = 0L && contextOut = 0L && chainDesc = 0L then False
        else Ok

/// D3D11_FORMAT_SUPPORT bits for what this library implements.
let formatSupport (format: int) (out: int64) : int =
    let vertex = if D3dShader.vertexFormat format >= 0 then 0x3 else 0 // BUFFER, IA_VERTEX_BUFFER
    let index = if format = 57 || format = 42 then 0x5 else 0 // BUFFER, IA_INDEX_BUFFER
    let target = if isTargetFormat format then 0x84020 else 0 // TEXTURE2D, RENDER_TARGET, DISPLAY
    let support = vertex ||| index ||| target
    if out = 0L then InvalidArgument
    else
        write32 out support
        if support = 0 then Failure else Ok

let multisampleLevels (format: int) (count: int) (out: int64) : int =
    if out = 0L then InvalidArgument
    else
        write32 out (if count = 1 && isTargetFormat format then 1 else 0)
        if count < 1 || count > 32 then Failure else Ok

let featureSupport (feature: int) (data: int64) (size: int64) : int =
    if data = 0L then InvalidArgument
    // THREADING { concurrent creates, command lists } and DOUBLES { ops }: none.
    elif (feature = 0 && size = 8L) || (feature = 1 && size = 4L) then
        zero data size
        Ok
    elif feature = 2 && size = 8L then formatSupport (read32 data) (data + 4L)
    else InvalidArgument

// --- resources --------------------------------------------------------------

/// D3D11_BUFFER_DESC: bytes, usage, bind, CPU access, misc, structure stride.
let createBuffer (s: int64) (desc: int64) (initial: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if desc = 0L then InvalidArgument
    else
        let bytes = readU32 desc
        let usage = read32 (desc + 4L)
        let binds = read32 (desc + 8L)
        let access = read32 (desc + 12L)
        let source = if initial = 0L then 0L else read64 initial
        if bytes = 0L || usage < 0 || usage > 3
           || (usage < 3 && access <> (if usage = 2 then 0x10000 else 0))
           || (usage = 1 && source = 0L) || (initial <> 0L && source = 0L) then InvalidArgument
        // Only vertex and index buffers can be bound to anything here.
        elif usage = 3 || binds = 0 || binds &&& ~~~3 <> 0 || read32 (desc + 16L) <> 0 then NotImplemented
        elif bytes > MaxDataBytes then OutOfMemory
        elif out = 0L then False
        else
            let size = (bytes + 3L) &&& -4L
            let o = create s KBuffer
            // Prefer GPU-mapped DMA staging memory when DirectGpuContext is active (zero-copy Map/Unmap).
            let dmaPtr = if o = 0L then 0L else dmaAlloc size
            let data = if dmaPtr <> 0L then dmaPtr elif o = 0L then 0L else allocate s size
            if data = 0L then
                if o <> 0L then write32 (o + OKind) 0
                OutOfMemory
            else
                zero data size
                if source <> 0L then copy data source bytes
                copy (o + ODesc) desc 24L
                write64 (o + OData) data
                write32 (o + OSize) (int size)
                write32 (o + ODirty) 1
                giveObject s o out
                Ok

/// D3D11_RENDER_TARGET_VIEW_DESC: format, dimension, mip slice.
let createView (s: int64) (resource: int64) (desc: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if not (isKind s resource KTexture) then InvalidArgument
    elif desc <> 0L
         && ((read32 desc <> 0 && read32 desc <> read32 (resource + ODesc + 16L))
             || read32 (desc + 4L) <> 4 || read32 (desc + 8L) <> 0) then InvalidArgument
    elif out = 0L then False
    else
        let o = create s KView
        if o = 0L then OutOfMemory
        else
            write64 (o + OLink) resource
            bind resource
            giveObject s o out
            Ok

/// GetDesc for a buffer, texture, render target view or swap chain.
let describe (o: int64) (out: int64) : unit =
    if out <> 0L then
        let kind = read32 (o + OKind)
        if kind = KBuffer then copy out (o + ODesc) 24L
        elif kind = KChain then copy out (o + ODesc) 72L
        elif kind = KView then
            zero out 20L
            write32 out (read32 (read64 (o + OLink) + ODesc + 16L))
            write32 (out + 4L) 4 // D3D11_RTV_DIMENSION_TEXTURE2D
        elif kind = KTexture then
            zero out 44L
            write32 out Width
            write32 (out + 4L) Height
            write32 (out + 8L) 1
            write32 (out + 12L) 1
            write32 (out + 16L) (read32 (o + ODesc + 16L))
            write32 (out + 20L) 1
            write32 (out + 32L) 0x20 // D3D11_BIND_RENDER_TARGET
