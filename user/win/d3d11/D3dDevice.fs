/// Device creation, D3D11.1 capability queries, buffers, 2D textures, views,
/// queries, multithread lock, IDXGIDevice2 and IDXGISwapChain1.
module D3dDevice

open D3dMemory
open D3dStream
open D3dObjects
open D3dContext

// --- format helpers ---------------------------------------------------------

let private isSwapChainFormat (format: int) : bool =
    format = 28 || format = 29 || format = 87 || format = 91 || format = 10

let private isTargetFormat (format: int) : bool =
    format = 28 || format = 29 || format = 87 || format = 91 || format = 61 || format = 49 || format = 41 || format = 10

let private bytesPerPixel (format: int) : int =
    match format with
    | 61 -> 1          // R8_UNORM
    | 49 | 55 | 57 -> 2 // R8G8_UNORM, D16_UNORM, R16_UINT
    | 28 | 29 | 40 | 41 | 42 | 43 | 44 | 45 | 46 | 87 | 91 -> 4 // RGBA8/BGRA8/R32/D24S8
    | 10 | 16 | 17 | 18 -> 8 // R16G16B16A16_FLOAT, R32G32_*
    | 2 | 3 | 4 -> 16  // R32G32B32A32_*
    | _ -> 0

let private isBlockCompressed (format: int) : bool =
    format = 71 || format = 72 || format = 74 || format = 75 || format = 77 || format = 78

let private blockBytes (format: int) : int =
    if format = 71 || format = 72 then 8 else 16

let private fitsWindow (width: int) (height: int) : bool =
    (width = 0 || width = Width) && (height = 0 || height = Height)

let private isOwnDevice (s: int64) (device: int64) : bool =
    let own = read64 (s + SDevice)
    own <> 0L && (device = own || device = own + ODxgi || device = own + OMultithread)

/// Initialize a swap chain back buffer texture with opaque-black pending clear.
let private initBackbufferTexture (texture: int64) (w: int) (h: int) (format: int) : unit =
    zero (texture + ODesc) 72L
    write32 (texture + OTexWidth) w
    write32 (texture + OTexHeight) h
    write32 (texture + OTexMips) 1
    write32 (texture + OTexArray) 1
    write32 (texture + OTexFormat) format
    write32 (texture + OTexSampleCount) 1
    write32 (texture + OTexSampleQuality) 0
    write32 (texture + OTexUsage) 0
    write32 (texture + OTexBind) 0x20 // D3D11_BIND_RENDER_TARGET
    write32 (texture + OTexPitch) (w * 4)
    write32 (texture + OTexBpp) 4
    write32 (texture + OTexFlags) 1   // Swap chain back buffer
    write32 (texture + ODirty) 1

// --- swap chain (IDXGISwapChain + IDXGISwapChain1) --------------------------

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
       // DXGI_USAGE_RENDER_TARGET_OUTPUT, optionally with SHADER_INPUT | BACK_BUFFER.
       || usage &&& 0x20 = 0 || usage &&& ~~~0x70 <> 0
       || read32 (desc + 64L) &&& ~~~0x842 <> 0 // ALLOW_MODE_SWITCH | WAITABLE | ALLOW_TEARING
       || not (isSwapChainFormat (read32 (desc + 16L)))
       || not (fitsWindow (read32 desc) (read32 (desc + 4L)))
       || isWindow (read64 (desc + 48L)) &&& 0xffffffffL = 0L then InvalidCall
    elif read32 (desc + 56L) = 0 then NotAvailable // There is no fullscreen mode.
    elif read64 (s + SChain) <> 0L then AccessDenied // The window has a chain.
    else Ok

let private initChainExtras (s: int64) (scaling: int) (alpha: int) (stereo: int) : unit =
    write32 (s + SChainScaling) scaling
    write32 (s + SChainAlpha) alpha
    write32 (s + SChainStereo) stereo
    write32 (s + SChainRotation) 1 // DXGI_MODE_ROTATION_IDENTITY
    write32 (s + SChainBgColor) 0
    write32 (s + SChainBgColor + 4L) 0
    write32 (s + SChainBgColor + 8L) 0
    write32 (s + SChainBgColor + 12L) 0x3f800000 // alpha = 1.0f
    write32 (s + SChainDirtyCount) 0
    write32 (s + SChainPresentFlags) 0
    zero (s + SChainDirtyRect) 16L

let createChain (s: int64) (device: int64) (desc: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if out = 0L || desc = 0L || not (isOwnDevice s device) then InvalidCall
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
                initBackbufferTexture texture Width Height (read32 (desc + 16L))
                copy (chain + ODesc) desc 72L
                write32 (chain + ODesc) Width
                write32 (chain + ODesc + 4L) Height
                write64 (chain + OLink) texture
                bind texture
                initChainExtras s 0 0 0
                write64 (s + SChain) chain
                giveObject s chain out
                Ok

/// DXGI 1.2 CreateSwapChainForHwnd supporting DXGI_SWAP_CHAIN_DESC1 & flip-model.
let createChainForHwnd (s: int64) (device: int64) (hwnd: int64) (desc1: int64)
                       (fsDesc: int64) (restrictOut: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if out = 0L || desc1 = 0L || hwnd = 0L || not (isOwnDevice s device) then InvalidCall
    elif restrictOut <> 0L then Unsupported
    elif isWindow hwnd &&& 0xffffffffL = 0L then InvalidCall
    elif fsDesc <> 0L && read32 (fsDesc + 16L) = 0 then NotAvailable
    elif read64 (s + SChain) <> 0L then AccessDenied
    else
        let w = read32 desc1
        let h = read32 (desc1 + 4L)
        let format = read32 (desc1 + 8L)
        let stereo = read32 (desc1 + 12L)
        let sampleCount = read32 (desc1 + 16L)
        let sampleQuality = read32 (desc1 + 20L)
        let usage = read32 (desc1 + 24L)
        let buffers = read32 (desc1 + 28L)
        let scaling = read32 (desc1 + 32L)
        let effect = read32 (desc1 + 36L)
        let alpha = read32 (desc1 + 40L)
        let flags = read32 (desc1 + 44L)
        let flip = effect = 3 || effect = 4
        if stereo <> 0 then Unsupported
        elif (w < 0 || w > 4096 || h < 0 || h > 4096)
             || not (isSwapChainFormat format)
             || sampleCount <> 1 || sampleQuality <> 0
             || usage &&& 0x20 = 0 || usage &&& ~~~0x70 <> 0
             || (effect <> 0 && effect <> 1 && not flip)
             || buffers < (if flip then 2 else 1) || buffers > 16
             || scaling < 0 || scaling > 2
             || alpha < 0 || alpha > 3
             || flags &&& ~~~0x842 <> 0 then InvalidCall
        else
            let actualW = if w = 0 then Width else w
            let actualH = if h = 0 then Height else h
            let texture = create s KTexture
            let chain = create s KChain
            if texture = 0L || chain = 0L then
                if texture <> 0L then write32 (texture + OKind) 0
                if chain <> 0L then write32 (chain + OKind) 0
                OutOfMemory
            else
                initBackbufferTexture texture actualW actualH format
                // Mirror into 72-byte DXGI_SWAP_CHAIN_DESC so GetDesc() works seamlessly.
                zero (chain + ODesc) 72L
                write32 (chain + ODesc) actualW
                write32 (chain + ODesc + 4L) actualH
                write32 (chain + ODesc + 8L) 60
                write32 (chain + ODesc + 12L) 1
                write32 (chain + ODesc + 16L) format
                write32 (chain + ODesc + 28L) sampleCount
                write32 (chain + ODesc + 32L) sampleQuality
                write32 (chain + ODesc + 36L) usage
                write32 (chain + ODesc + 40L) buffers
                write64 (chain + ODesc + 48L) hwnd
                write32 (chain + ODesc + 56L) 1 // Windowed = TRUE
                write32 (chain + ODesc + 60L) effect
                write32 (chain + ODesc + 64L) flags
                write64 (chain + OLink) texture
                bind texture
                initChainExtras s scaling alpha stereo
                write64 (s + SChain) chain
                giveObject s chain out
                Ok

let getChainDesc1 (s: int64) (chain: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        zero out 48L
        write32 out (read32 (chain + ODesc))               // Width
        write32 (out + 4L) (read32 (chain + ODesc + 4L))   // Height
        write32 (out + 8L) (read32 (chain + ODesc + 16L))  // Format
        write32 (out + 12L) (read32 (s + SChainStereo))    // Stereo
        write32 (out + 16L) (read32 (chain + ODesc + 28L)) // SampleDesc.Count
        write32 (out + 20L) (read32 (chain + ODesc + 32L)) // SampleDesc.Quality
        write32 (out + 24L) (read32 (chain + ODesc + 36L)) // BufferUsage
        write32 (out + 28L) (read32 (chain + ODesc + 40L)) // BufferCount
        write32 (out + 32L) (read32 (s + SChainScaling))   // Scaling
        write32 (out + 36L) (read32 (chain + ODesc + 60L)) // SwapEffect
        write32 (out + 40L) (read32 (s + SChainAlpha))     // AlphaMode
        write32 (out + 44L) (read32 (chain + ODesc + 64L)) // Flags
        Ok

let getChainHwnd (chain: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        write64 out (read64 (chain + ODesc + 48L))
        Ok

let setBackgroundColor (s: int64) (color: int64) : int =
    if color = 0L then InvalidCall
    else
        copy (s + SChainBgColor) color 16L
        Ok

let getBackgroundColor (s: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        copy out (s + SChainBgColor) 16L
        Ok

let setRotation (s: int64) (rotation: int) : int =
    if rotation < 1 || rotation > 4 then InvalidCall
    else
        write32 (s + SChainRotation) rotation
        Ok

let getRotation (s: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        write32 out (read32 (s + SChainRotation))
        Ok

let private finishPresent (s: int64) (chain: int64) : unit =
    if read32 (s + SRemoved) = 0 then
        write32 (chain + OExtra) (read32 (chain + OExtra) + 1)
        // Flip-model presents unbind the back buffer.
        let target = read64 (s + STarget)
        if read32 (chain + ODesc + 60L) >= 3 && target <> 0L
           && read64 (target + OLink) = read64 (chain + OLink) then replace s (s + STarget) 0L

let present (s: int64) (chain: int64) (interval: int64) (flags: int) : int =
    let window = read64 (chain + ODesc + 48L)
    // DXGI_PRESENT_TEST = 1, DO_NOT_SEQUENCE = 2, RESTART = 4, DO_NOT_WAIT = 8, ALLOW_TEARING = 0x200.
    if interval > 4L || flags &&& ~~~0x20f <> 0 || isWindow window &&& 0xffffffffL = 0L then InvalidCall
    else
        if flags &&& 1 = 0 then
            write32 (s + SChainDirtyCount) 0
            write32 (s + SChainPresentFlags) flags
            submit s window (read64 (chain + OLink))
            finishPresent s chain
        if read32 (s + SRemoved) <> 0 then DeviceRemoved else Ok

let private clampInt (v: int) (lo: int) (hi: int) : int =
    if v < lo then lo elif v > hi then hi else v

/// IDXGISwapChain1::Present1 with dirty rects & scroll rect union into direct rbt-gpu path.
let present1 (s: int64) (chain: int64) (interval: int64) (flags: int) (parameters: int64) : int =
    let window = read64 (chain + ODesc + 48L)
    if parameters = 0L || interval > 4L || flags &&& ~~~0x20f <> 0 || isWindow window &&& 0xffffffffL = 0L then InvalidCall
    else
        let dirtyCount = readU32 parameters
        let dirtyRects = read64 (parameters + 8L)
        let scrollRect = read64 (parameters + 16L)
        let scrollOffset = read64 (parameters + 24L)
        if (dirtyCount > 0L && dirtyRects = 0L) || ((scrollRect <> 0L) <> (scrollOffset <> 0L)) then InvalidCall
        else
            let tex = read64 (chain + OLink)
            let w = read32 (tex + OTexWidth)
            let h = read32 (tex + OTexHeight)
            let mutable minL = w
            let mutable minT = h
            let mutable maxR = 0
            let mutable maxB = 0
            let mutable validRects = true
            let mutable totalRects = 0
            if dirtyCount > 0L then
                for i in 0 .. int dirtyCount - 1 do
                    let r = dirtyRects + 16L * int64 i
                    let l = read32 r
                    let t = read32 (r + 4L)
                    let ri = read32 (r + 8L)
                    let b = read32 (r + 12L)
                    if l > ri || t > b then validRects <- false
                    elif l < ri && t < b then
                        let cl = clampInt l 0 w
                        let ct = clampInt t 0 h
                        let cr = clampInt ri 0 w
                        let cb = clampInt b 0 h
                        if cl < minL then minL <- cl
                        if ct < minT then minT <- ct
                        if cr > maxR then maxR <- cr
                        if cb > maxB then maxB <- cb
                        totalRects <- totalRects + 1
            if scrollRect <> 0L then
                let sl = read32 scrollRect
                let st = read32 (scrollRect + 4L)
                let sr = read32 (scrollRect + 8L)
                let sb = read32 (scrollRect + 12L)
                if sl > sr || st > sb then validRects <- false
                elif sl < sr && st < sb then
                    let cl = clampInt sl 0 w
                    let ct = clampInt st 0 h
                    let cr = clampInt sr 0 w
                    let cb = clampInt sb 0 h
                    if cl < minL then minL <- cl
                    if ct < minT then minT <- ct
                    if cr > maxR then maxR <- cr
                    if cb > maxB then maxB <- cb
                    totalRects <- totalRects + 1
            if not validRects then InvalidCall
            else
                if totalRects > 0 && minL < maxR && minT < maxB then
                    write32 (s + SChainDirtyCount) totalRects
                    write32 (s + SChainDirtyRect) minL
                    write32 (s + SChainDirtyRect + 4L) minT
                    write32 (s + SChainDirtyRect + 8L) maxR
                    write32 (s + SChainDirtyRect + 12L) maxB
                else
                    write32 (s + SChainDirtyCount) 0
                    write32 (s + SChainDirtyRect) 0
                    write32 (s + SChainDirtyRect + 4L) 0
                    write32 (s + SChainDirtyRect + 8L) w
                    write32 (s + SChainDirtyRect + 12L) h
                write32 (s + SChainPresentFlags) flags
                if flags &&& 1 = 0 then
                    submitPresent1 s window tex flags
                    finishPresent s chain
                if read32 (s + SRemoved) <> 0 then DeviceRemoved else Ok

let getBuffer (s: int64) (chain: int64) (index: int) (iid: int64) (out: int64) : int =
    if index <> 0 then
        if out <> 0L then write64 out 0L
        InvalidCall
    else query s (read64 (chain + OLink)) iid out

let resize (s: int64) (chain: int64) (count: int) (width: int) (height: int) (format: int) (flags: int) : int =
    let texture = read64 (chain + OLink)
    let desc = chain + ODesc
    let next = if format = 0 then read32 (desc + 16L) else format
    let flip = read32 (desc + 60L) >= 3
    let newW = if width = 0 then read32 desc else width
    let newH = if height = 0 then read32 (desc + 4L) else height
    if read32 (texture + ORefs) <> 0 || read32 (texture + OBinds) <> 1 || not (isSwapChainFormat next)
       || newW <= 0 || newW > 4096 || newH <= 0 || newH > 4096
       || count < 0 || count > 16 || (flip && count = 1)
       || flags &&& ~~~0x842 <> 0 then InvalidCall
    else
        if read64 (s + SPass) = texture then closePass s
        initBackbufferTexture texture newW newH next
        if count <> 0 then write32 (desc + 40L) count
        write32 desc newW
        write32 (desc + 4L) newH
        write32 (desc + 16L) next
        write32 (desc + 64L) flags
        Ok

// --- IDXGIDevice1 / IDXGIDevice2 & ID3D10Multithread ------------------------

let setMaxFrameLatency (s: int64) (maxLatency: int) : int =
    if maxLatency < 0 || maxLatency > 16 then InvalidArgument
    else
        write32 (s + SMaxFrameLatency) (if maxLatency = 0 then 3 else maxLatency)
        Ok

let getMaxFrameLatency (s: int64) (out: int64) : int =
    if out = 0L then InvalidArgument
    else
        write32 out (read32 (s + SMaxFrameLatency))
        Ok

let setGpuPriority (s: int64) (priority: int) : int =
    if priority < -7 || priority > 7 then InvalidArgument
    else
        write32 (s + SGpuThreadPriority) priority
        Ok

let getGpuPriority (s: int64) (out: int64) : int =
    if out = 0L then InvalidArgument
    else
        write32 out (read32 (s + SGpuThreadPriority))
        Ok

let mtEnter (s: int64) : unit =
    write32 (s + SMtDepth) (read32 (s + SMtDepth) + 1)

let mtLeave (s: int64) : unit =
    let depth = read32 (s + SMtDepth)
    if depth > 0 then write32 (s + SMtDepth) (depth - 1)

let mtSetProtected (s: int64) (enable: int) : int =
    let prev = read32 (s + SMtProtected)
    write32 (s + SMtProtected) (if enable <> 0 then 1 else 0)
    prev

let mtGetProtected (s: int64) : int = read32 (s + SMtProtected)

// --- device creation --------------------------------------------------------

/// The first level in the application's order that is supported, or zero.
let private selectLevel (levels: int64) (count: int64) : int =
    if levels = 0L then 0xb000
    else
        let mutable result = 0
        let mutable i = 0L
        while result = 0 && i < count do
            let level = read32 (levels + 4L * i)
            if level = 0xb100 || level = 0xb000 || level = 0xa100 || level = 0xa000 then result <- level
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
        let device = create s KDevice
        let context = create s KContext
        write64 (device + ODxgi) (read64 vtables)
        let mtVtable = read64 (vtables + 8L * int64 VtableMultithread)
        write64 (device + OMultithread) mtVtable
        write64 (context + OMultithread) mtVtable
        write64 (s + SDevice) device
        write64 (s + SContext) context
        write32 (s + SFlags) flags
        write32 (s + SLevel) level
        write32 (s + SMaxFrameLatency) 3
        write32 (s + SGpuThreadPriority) 0
        write32 (s + SMtProtected) (if flags &&& 1 <> 0 then 0 else 1)
        write32 (s + SMtDepth) 0
        write64 (s + SQueryClock) 1000000L
        write64 (s + SContextState) 0L
        initChainExtras s 0 0 0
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

// --- CheckFormatSupport & CheckFeatureSupport (ANGLE + Skia matrix) ---------

let private formatSupportBits (format: int) : int =
    // D3D11_FORMAT_SUPPORT constants
    let buf = 0x1
    let vb = 0x2
    let ib = 0x4
    let tex2d = 0x20
    let cube = 0x80
    let load = 0x100
    let sample = 0x200
    let cmp = 0x400
    let mip = 0x1000
    let mipAuto = 0x2000
    let rt = 0x4000
    let blend = 0x8000
    let ds = 0x10000
    let cpuLock = 0x20000
    let display = 0x80000
    let cast = 0x100000
    let backCast = 0x1000000
    let vertex = if D3dShader.vertexFormat format >= 0 then (buf ||| vb) else 0
    let extra =
        match format with
        | 87 | 28 -> // BGRA8_UNORM, RGBA8_UNORM
            tex2d ||| cube ||| load ||| sample ||| mip ||| mipAuto ||| rt ||| blend ||| cpuLock ||| display ||| cast ||| backCast
        | 29 | 91 -> // RGBA8_UNORM_SRGB, BGRA8_UNORM_SRGB
            tex2d ||| cube ||| load ||| sample ||| mip ||| mipAuto ||| rt ||| blend ||| display ||| cast ||| backCast
        | 61 | 49 -> // R8_UNORM, R8G8_UNORM
            buf ||| vb ||| tex2d ||| cube ||| load ||| sample ||| mip ||| mipAuto ||| rt ||| blend ||| cpuLock ||| cast
        | 45 -> // D24_UNORM_S8_UINT
            tex2d ||| cube ||| mip ||| ds ||| cast
        | 44 -> // R24G8_TYPELESS
            tex2d ||| cube ||| mip ||| cast
        | 46 -> // R24_UNORM_X8_TYPELESS
            tex2d ||| cube ||| load ||| sample ||| cmp ||| mip ||| cast
        | 40 | 55 -> // D32_FLOAT, D16_UNORM
            tex2d ||| cube ||| mip ||| ds ||| cast
        | 41 -> // R32_FLOAT
            tex2d ||| cube ||| load ||| sample ||| cmp ||| mip ||| mipAuto ||| rt ||| blend ||| cpuLock ||| cast
        | 10 -> // R16G16B16A16_FLOAT
            buf ||| vb ||| tex2d ||| cube ||| load ||| sample ||| mip ||| mipAuto ||| rt ||| blend ||| cpuLock ||| display ||| cast
        | 57 -> // R16_UINT
            buf ||| ib ||| tex2d ||| load ||| mip ||| rt ||| cast
        | 42 -> // R32_UINT
            buf ||| ib ||| tex2d ||| load ||| mip ||| rt ||| cast
        | 71 | 72 | 74 | 75 | 77 | 78 -> // BC1 / BC2 / BC3 (UNORM & SRGB)
            tex2d ||| cube ||| load ||| sample ||| mip ||| cast
        | _ -> 0
    vertex ||| extra

let formatSupport (format: int) (out: int64) : int =
    if out = 0L then InvalidArgument
    else
        let support = formatSupportBits format
        write32 out support
        if support = 0 then Failure else Ok

let multisampleLevels (format: int) (count: int) (out: int64) : int =
    if out = 0L then InvalidArgument
    else
        write32 out (if count = 1 && (isTargetFormat format || format = 45 || format = 40) then 1 else 0)
        if count < 1 || count > 32 then Failure else Ok

let featureSupport (feature: int) (data: int64) (size: int64) : int =
    if data = 0L then InvalidArgument
    else
        match feature with
        | 0 when size = 8L -> // D3D11_FEATURE_THREADING
            write32 data 1        // DriverConcurrentCreates = TRUE
            write32 (data + 4L) 0 // DriverCommandLists = FALSE
            Ok
        | 1 when size = 4L -> // D3D11_FEATURE_DOUBLES
            write32 data 0
            Ok
        | 2 when size = 8L -> // D3D11_FEATURE_FORMAT_SUPPORT
            formatSupport (read32 data) (data + 4L)
        | 3 when size = 8L -> // D3D11_FEATURE_FORMAT_SUPPORT2
            write32 (data + 4L) 0
            if formatSupportBits (read32 data) = 0 then Failure else Ok
        | 4 when size = 4L -> // D3D11_FEATURE_D3D10_X_HARDWARE_OPTIONS
            write32 data 1 // ComputeShaders_Plus_RawAndStructuredBuffers_Via_Shader_4_x
            Ok
        | 5 when size = 56L -> // D3D11_FEATURE_D3D11_OPTIONS
            zero data 56L
            write32 (data + 8L) 1  // DiscardAPIsSeenByDriver
            write32 (data + 12L) 1 // FlagsForUpdateAndCopySeenByDriver
            write32 (data + 16L) 1 // ClearView
            write32 (data + 20L) 1 // CopyWithOverlap
            write32 (data + 24L) 1 // ConstantBufferPartialUpdate
            write32 (data + 28L) 1 // ConstantBufferOffsetting
            write32 (data + 32L) 1 // MapNoOverwriteOnDynamicConstantBuffer
            write32 (data + 36L) 1 // MapNoOverwriteOnDynamicBufferSRV
            Ok
        | 6 when size = 4L -> // D3D11_FEATURE_ARCHITECTURE_INFO
            write32 data 0
            Ok
        | 7 when size = 4L -> // D3D11_FEATURE_D3D9_OPTIONS
            write32 data 1 // FullNonPow2TextureSupport
            Ok
        | 8 when size = 8L -> // D3D11_FEATURE_SHADER_MIN_PRECISION_SUPPORT
            zero data 8L
            Ok
        | 9 when size = 4L -> // D3D11_FEATURE_D3D9_SHADOW_SUPPORT
            write32 data 1
            Ok
        | 10 when size = 16L -> // D3D11_FEATURE_D3D11_OPTIONS1
            zero data 16L
            Ok
        | 11 when size = 4L -> // D3D11_FEATURE_D3D9_SIMPLE_INSTANCING_SUPPORT
            write32 data 1
            Ok
        | 13 when size = 16L -> // D3D11_FEATURE_D3D9_OPTIONS1
            write32 data 1
            write32 (data + 4L) 1
            write32 (data + 8L) 1
            write32 (data + 12L) 1
            Ok
        | 14 when size = 32L -> // D3D11_FEATURE_D3D11_OPTIONS2
            zero data 32L
            Ok
        | 15 when size = 4L -> // D3D11_FEATURE_D3D11_OPTIONS3
            write32 data 0
            Ok
        | 19 when size = 4L -> // D3D11_FEATURE_D3D11_OPTIONS5
            write32 data 0
            Ok
        | _ -> InvalidArgument

// --- resources (Buffer, Texture2D, RenderTargetView, Query, ContextState) ---

/// D3D11_BUFFER_DESC: bytes, usage, bind, CPU access, misc, structure stride.
let createBuffer (s: int64) (desc: int64) (initial: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if desc = 0L then InvalidArgument
    else
        let bytes = readU32 desc
        let usage = read32 (desc + 4L)
        let binds = read32 (desc + 8L)
        let access = read32 (desc + 12L)
        let misc = read32 (desc + 16L)
        let source = if initial = 0L then 0L else read64 initial
        let validAccess =
            match usage with
            | 0 | 1 -> access = 0
            | 2 -> access = 0x10000 // D3D11_CPU_ACCESS_WRITE
            | 3 -> access <> 0 && (access &&& ~~~0x30000) = 0 // READ and/or WRITE
            | _ -> false
        let validCbuf = (binds &&& 4) = 0 || (binds = 4 && (bytes &&& 15L) = 0L)
        let validBinds =
            if usage = 3 then binds = 0
            else binds <> 0 && (binds &&& ~~~0xf) = 0 && validCbuf
        if bytes = 0L || not validAccess || (usage = 1 && source = 0L) || (initial <> 0L && source = 0L)
           || (binds &&& 4 <> 0 && not validCbuf) then InvalidArgument
        elif not validBinds || misc <> 0 then NotImplemented
        elif bytes > MaxDataBytes then OutOfMemory
        elif out = 0L then False
        else
            let size = (bytes + 3L) &&& -4L
            let o = create s KBuffer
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
                write32 (o + ODirty) (if usage = 3 then 0 else 1)
                giveObject s o out
                Ok

/// D3D11_TEXTURE2D_DESC: Width, Height, MipLevels, ArraySize, Format, SampleDesc(2),
/// Usage, BindFlags, CPUAccessFlags, MiscFlags.
let createTexture2D (s: int64) (desc: int64) (initial: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if desc = 0L then InvalidArgument
    else
        let w = read32 desc
        let h = read32 (desc + 4L)
        let mips = read32 (desc + 8L)
        let arraySize = read32 (desc + 12L)
        let format = read32 (desc + 16L)
        let sampleCount = read32 (desc + 20L)
        let sampleQuality = read32 (desc + 24L)
        let usage = read32 (desc + 28L)
        let binds = read32 (desc + 32L)
        let access = read32 (desc + 36L)
        let source = if initial = 0L then 0L else read64 initial
        let bpp = bytesPerPixel format
        let bc = isBlockCompressed format
        let validAccess =
            match usage with
            | 0 | 1 -> access = 0
            | 2 -> access = 0x10000
            | 3 -> access <> 0 && (access &&& ~~~0x30000) = 0
            | _ -> false
        if w <= 0 || h <= 0 || w > 4096 || h > 4096 || arraySize <> 1 || mips > 1
           || sampleCount <> 1 || sampleQuality <> 0 || (bpp = 0 && not bc)
           || not validAccess || (usage = 3 && binds <> 0)
           || (usage = 1 && source = 0L) || (initial <> 0L && source = 0L) then InvalidArgument
        else
            let rowPitch =
                if bc then int64 (((w + 3) / 4) * blockBytes format)
                else int64 w * int64 bpp
            let rowCount = if bc then int64 ((h + 3) / 4) else int64 h
            let totalBytes = rowPitch * rowCount
            if totalBytes <= 0L || totalBytes > MaxTexBytes then OutOfMemory
            elif out = 0L then False
            else
                let o = create s KTexture
                let dmaPtr = if o = 0L then 0L else dmaAlloc totalBytes
                let data = if dmaPtr <> 0L then dmaPtr elif o = 0L then 0L else allocate s totalBytes
                if data = 0L then
                    if o <> 0L then write32 (o + OKind) 0
                    OutOfMemory
                else
                    zero data totalBytes
                    if source <> 0L then
                        let srcPitch = readU32 (initial + 8L)
                        let stride = if srcPitch > 0L then srcPitch else rowPitch
                        for row in 0 .. int rowCount - 1 do
                            copy (data + int64 row * rowPitch) (source + int64 row * stride) rowPitch
                    zero (o + ODesc) 72L
                    copy (o + ODesc) desc 44L
                    if mips = 0 then write32 (o + OTexMips) 1
                    write32 (o + OTexPitch) (int rowPitch)
                    write32 (o + OTexBpp) bpp
                    write64 (o + OData) data
                    write32 (o + OSize) (int totalBytes)
                    write32 (o + ODirty) (if usage <> 3 && source <> 0L then 2 else 0)
                    giveObject s o out
                    Ok

/// D3D11_RENDER_TARGET_VIEW_DESC: format, dimension, mip slice.
let createView (s: int64) (resource: int64) (desc: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if not (isKind s resource KTexture) || (read32 (resource + OTexBind) &&& 0x20) = 0 then InvalidArgument
    elif desc <> 0L
         && ((read32 desc <> 0 && read32 desc <> read32 (resource + OTexFormat))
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

/// CreateQuery: D3D11_QUERY_EVENT, OCCLUSION, TIMESTAMP, TIMESTAMP_DISJOINT, OCCLUSION_PREDICATE.
let createQuery (s: int64) (desc: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if desc = 0L then InvalidArgument
    else
        let qType = read32 desc
        let misc = read32 (desc + 4L)
        if queryDataSize qType = 0 || (misc &&& ~~~1) <> 0 then InvalidArgument
        elif out = 0L then False
        else
            let o = create s KQuery
            if o = 0L then OutOfMemory
            else
                write32 (o + ODesc) qType
                write32 (o + ODesc + 4L) misc
                write32 (o + OFlags) 0
                giveObject s o out
                Ok

/// ID3D11Device1::CreateDeviceContextState.
let createContextState (s: int64) (flags: int) (levels: int64) (levelCount: int64)
                       (sdk: int) (emulatedIid: int64) (chosenOut: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if chosenOut <> 0L then write32 chosenOut 0
    if sdk <> 7 || emulatedIid = 0L || (flags &&& ~~~1) <> 0 then InvalidArgument
    else
        let level = selectLevel levels levelCount
        if level = 0 then InvalidArgument
        elif out = 0L then False
        else
            let o = create s KContextState
            if o = 0L then OutOfMemory
            else
                write32 (o + OExtra) level
                write32 (o + OExtra2) flags
                if chosenOut <> 0L then write32 chosenOut level
                giveObject s o out
                Ok

/// GetDesc for a buffer, texture, render target view, swap chain or query.
let describe (o: int64) (out: int64) : unit =
    if out <> 0L then
        let kind = read32 (o + OKind)
        if kind = KBuffer then copy out (o + ODesc) 24L
        elif kind = KChain then copy out (o + ODesc) 72L
        elif kind = KQuery then copy out (o + ODesc) 8L
        elif kind = KTexture then copy out (o + ODesc) 44L
        elif kind = KView then
            zero out 20L
            write32 out (read32 (read64 (o + OLink) + OTexFormat))
            write32 (out + 4L) 4 // D3D11_RTV_DIMENSION_TEXTURE2D
