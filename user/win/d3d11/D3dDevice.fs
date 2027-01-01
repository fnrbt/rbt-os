/// Device creation, D3D11.1 capability queries, buffers, 2D textures, views (RTV/SRV/DSV),
/// pipeline state objects (Blend/DepthStencil/Rasterizer/Sampler), queries, multithread lock,
/// IDXGIDevice2 and IDXGISwapChain1.
module D3dDevice

open D3dMemory
open D3dStream
open D3dObjects
open D3dContext

// --- format helpers ---------------------------------------------------------

let private isSwapChainFormat (format: int) : bool =
    format = 28 || format = 29 || format = 87 || format = 91 || format = 10 || format = 88

let private isTargetFormat (format: int) : bool =
    format = 27 || format = 28 || format = 29 || format = 87 || format = 88 || format = 90 || format = 91
    || format = 60 || format = 61 || format = 48 || format = 49 || format = 39 || format = 41
    || format = 9 || format = 10 || format = 1 || format = 2

let private bytesPerPixel (format: int) : int =
    match format with
    | 60 | 61 | 62 | 63 | 64 | 65 -> 1                 // R8_* / A8_UNORM
    | 48 | 49 | 50 | 51 | 52 | 53 | 54 | 55 | 56 | 57 | 58 | 59 | 85 -> 2 // R8G8 / R16 / D16 / B5G6R5
    | 24 | 25 | 26 | 27 | 28 | 29 | 30 | 31 | 32
    | 33 | 34 | 35 | 36 | 37 | 38 | 39 | 40 | 41 | 42 | 43 | 44 | 45 | 46 | 47
    | 87 | 88 | 90 | 91 | 92 | 93 -> 4                 // RGBA8/BGRA8/R10G10B10A2/R16G16/R32/D24S8
    | 9 | 10 | 11 | 12 | 13 | 14 | 15 | 16 | 17 | 18 | 19 | 20 | 21 | 22 -> 8 // RGBA16 / RG32 / D32S8
    | 1 | 2 | 3 | 4 -> 16                              // RGBA32
    | _ -> 0

let private isBlockCompressed (format: int) : bool =
    format = 70 || format = 71 || format = 72 || format = 73 || format = 74 || format = 75
    || format = 76 || format = 77 || format = 78 || format = 79 || format = 80 || format = 81
    || format = 82 || format = 83 || format = 84 || format = 94 || format = 95 || format = 96
    || format = 97 || format = 98 || format = 99

let private blockBytes (format: int) : int =
    if format = 70 || format = 71 || format = 72 || format = 79 || format = 80 || format = 81 then 8 else 16

let private fitsWindow (width: int) (height: int) : bool =
    (width >= 0 && width <= 4096) && (height >= 0 && height <= 4096)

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
    write32 (texture + OTexBind) 0x28 // D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE
    write32 (texture + OTexPitch) (w * 4)
    write32 (texture + OTexBpp) 4
    write32 (texture + OTexFlags) 1   // Swap chain back buffer
    write32 (texture + ODirty) 1

// --- swap chain (IDXGISwapChain + IDXGISwapChain1) --------------------------

let private checkChain (s: int64) (desc: int64) : int =
    let effect = read32 (desc + 60L)
    let buffers = read32 (desc + 40L)
    let usage = read32 (desc + 36L)
    let flip = effect = 3 || effect = 4
    if (effect <> 0 && effect <> 1 && not flip)
       || buffers < (if flip then 2 else 1) || buffers > 16
       || read32 (desc + 28L) <> 1 || read32 (desc + 32L) <> 0
       || usage &&& 0x20 = 0 || usage &&& ~~~0x70 <> 0
       || read32 (desc + 64L) &&& ~~~0x842 <> 0
       || not (isSwapChainFormat (read32 (desc + 16L)))
       || not (fitsWindow (read32 desc) (read32 (desc + 4L)))
       || isWindow (read64 (desc + 48L)) &&& 0xffffffffL = 0L then InvalidCall
    elif read32 (desc + 56L) = 0 then NotAvailable
    elif read64 (s + SChain) <> 0L then AccessDenied
    else Ok

let private initChainExtras (s: int64) (scaling: int) (alpha: int) (stereo: int) : unit =
    write32 (s + SChainScaling) scaling
    write32 (s + SChainAlpha) alpha
    write32 (s + SChainStereo) stereo
    write32 (s + SChainRotation) 1
    write32 (s + SChainBgColor) 0
    write32 (s + SChainBgColor + 4L) 0
    write32 (s + SChainBgColor + 8L) 0
    write32 (s + SChainBgColor + 12L) 0x3f800000
    write32 (s + SChainDirtyCount) 0
    write32 (s + SChainPresentFlags) 0
    zero (s + SChainDirtyRect) 16L

let private resolveExtent (hwnd: int64) (w: int) (h: int) : int64 =
    let packed = if w > 0 && h > 0 then 0L else windowSize hwnd
    let ww = int (packed &&& 0xffffffffL)
    let wh = int ((packed >>> 32) &&& 0xffffffffL)
    let rw = if w > 0 then w elif ww > 0 then ww else Width
    let rh = if h > 0 then h elif wh > 0 then wh else Height
    (int64 rw &&& 0xffffffffL) ||| ((int64 rh &&& 0xffffffffL) <<< 32)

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
                let hwnd = read64 (desc + 48L)
                let ext = resolveExtent hwnd (read32 desc) (read32 (desc + 4L))
                let actualW = int (ext &&& 0xffffffffL)
                let actualH = int ((ext >>> 32) &&& 0xffffffffL)
                initBackbufferTexture texture actualW actualH (read32 (desc + 16L))
                copy (chain + ODesc) desc 72L
                write32 (chain + ODesc) actualW
                write32 (chain + ODesc + 4L) actualH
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
            let ext = resolveExtent hwnd w h
            let actualW = int (ext &&& 0xffffffffL)
            let actualH = int ((ext >>> 32) &&& 0xffffffffL)
            let texture = create s KTexture
            let chain = create s KChain
            if texture = 0L || chain = 0L then
                if texture <> 0L then write32 (texture + OKind) 0
                if chain <> 0L then write32 (chain + OKind) 0
                OutOfMemory
            else
                initBackbufferTexture texture actualW actualH format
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
                write32 (chain + ODesc + 56L) 1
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
        write32 out (read32 (chain + ODesc))
        write32 (out + 4L) (read32 (chain + ODesc + 4L))
        write32 (out + 8L) (read32 (chain + ODesc + 16L))
        write32 (out + 12L) (read32 (s + SChainStereo))
        write32 (out + 16L) (read32 (chain + ODesc + 28L))
        write32 (out + 20L) (read32 (chain + ODesc + 32L))
        write32 (out + 24L) (read32 (chain + ODesc + 36L))
        write32 (out + 28L) (read32 (chain + ODesc + 40L))
        write32 (out + 32L) (read32 (s + SChainScaling))
        write32 (out + 36L) (read32 (chain + ODesc + 60L))
        write32 (out + 40L) (read32 (s + SChainAlpha))
        write32 (out + 44L) (read32 (chain + ODesc + 64L))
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
        let target = read64 (s + STarget)
        if read32 (chain + ODesc + 60L) >= 3 && target <> 0L
           && read64 (target + OLink) = read64 (chain + OLink) then replace s (s + STarget) 0L

let present (s: int64) (chain: int64) (interval: int64) (flags: int) : int =
    let window = read64 (chain + ODesc + 48L)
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
    let hwnd = read64 (desc + 48L)
    let ext =
        if width = 0 && height = 0 then resolveExtent hwnd 0 0
        else
            let rw = if width = 0 then read32 desc else width
            let rh = if height = 0 then read32 (desc + 4L) else height
            (int64 rw &&& 0xffffffffL) ||| ((int64 rh &&& 0xffffffffL) <<< 32)
    let newW = int (ext &&& 0xffffffffL)
    let newH = int ((ext >>> 32) &&& 0xffffffffL)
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
    if sdk <> 7 || software <> 0L || (adapter <> 0L) <> (driver = 0) || driver < 0 || driver > 5 then InvalidArgument
    elif adapter <> 0L && adapter <> read64 (s + SAdapter) then InvalidArgument
    elif driver > 1 then Unsupported
    elif flags &&& 2 <> 0 then SdkMissing // D3D11_CREATE_DEVICE_DEBUG
    // SINGLETHREADED(1), PREVENT_INTERNAL_THREADING(8), BGRA_SUPPORT(0x20), VIDEO_SUPPORT(0x800).
    elif flags &&& ~~~0x829 <> 0 then InvalidArgument
    elif read64 (s + SDevice) <> 0L then NotAvailable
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
    let buf = 0x1
    let vb = 0x2
    let ib = 0x4
    let tex1d = 0x10
    let tex2d = 0x20
    let tex3d = 0x40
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
    let msResolve = 0x40000
    let display = 0x80000
    let cast = 0x100000
    let msRt = 0x400000
    let msLoad = 0x800000
    let backCast = 0x1000000
    let gather = 0x8000000
    let fullColor =
        tex1d ||| tex2d ||| tex3d ||| cube ||| load ||| sample ||| mip ||| mipAuto
        ||| rt ||| blend ||| cpuLock ||| msResolve ||| msRt ||| msLoad ||| cast ||| gather
    let intColor =
        tex1d ||| tex2d ||| tex3d ||| cube ||| load ||| mip ||| rt ||| msRt ||| msLoad ||| cast
    let typelessTex = tex1d ||| tex2d ||| tex3d ||| cube ||| mip ||| cast
    let vertex = if D3dShader.vertexFormat format >= 0 then (buf ||| vb) else 0
    let extra =
        match format with
        | 87 | 28 | 88 | 24 -> // BGRA8_UNORM, RGBA8_UNORM, BGRX8_UNORM, R10G10B10A2_UNORM
            fullColor ||| display ||| backCast
        | 29 | 91 -> // RGBA8_UNORM_SRGB, BGRA8_UNORM_SRGB
            fullColor ||| display ||| backCast
        | 27 | 90 | 92 | 23 | 60 | 48 | 39 | 9 | 1 | 15 | 33 | 53 -> // Typeless
            typelessTex
        | 61 | 49 | 65 | 31 | 51 | 63 | 26 | 11 | 13 | 35 | 37 | 56 | 58 -> // UNORM/SNORM/R11G11B10F
            buf ||| vb ||| fullColor
        | 10 | 34 | 54 | 2 | 16 | 41 -> // Float formats (RGBA16F, RG16F, R16F, RGBA32F, RG32F, R32F)
            buf ||| vb ||| fullColor ||| cmp ||| display
        | 30 | 32 | 25 | 12 | 14 | 3 | 4 | 17 | 18 | 36 | 38 | 50 | 52 | 57 | 59 | 62 | 64 | 42 | 43 -> // UINT/SINT
            buf ||| (if format = 57 || format = 42 then ib else 0) ||| intColor
        | 45 | 40 | 55 | 20 -> // D24_UNORM_S8_UINT, D32_FLOAT, D16_UNORM, D32_FLOAT_S8X24_UINT
            tex2d ||| cube ||| mip ||| ds ||| msRt ||| cast
        | 44 | 19 -> // R24G8_TYPELESS, R32G8X24_TYPELESS
            tex2d ||| cube ||| mip ||| cast
        | 46 | 47 | 21 | 22 -> // Depth/stencil SRV views
            tex2d ||| cube ||| load ||| sample ||| cmp ||| mip ||| cast ||| gather
        | 71 | 72 | 74 | 75 | 77 | 78 -> // BC1 / BC2 / BC3
            tex2d ||| cube ||| load ||| sample ||| mip ||| cast ||| gather
        | 85 | 86 -> // B5G6R5 / B5G5R5A1
            fullColor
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
        let okCount = count = 1 || count = 2 || count = 4
        write32 out (if okCount && formatSupportBits format <> 0 then 1 else 0)
        if count < 1 || count > 32 then Failure else Ok

let featureSupport (feature: int) (data: int64) (size: int64) : int =
    if data = 0L then InvalidArgument
    else
        match feature with
        | 0 when size = 8L -> // D3D11_FEATURE_THREADING
            write32 data 1
            write32 (data + 4L) 0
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
            write32 data 1
            Ok
        | 5 when size = 56L -> // D3D11_FEATURE_D3D11_OPTIONS
            zero data 56L
            write32 (data + 8L) 1
            write32 (data + 12L) 1
            write32 (data + 16L) 1
            write32 (data + 20L) 1
            write32 (data + 24L) 1
            write32 (data + 28L) 1
            write32 (data + 32L) 1
            write32 (data + 36L) 1
            Ok
        | 6 when size = 4L ->
            write32 data 0
            Ok
        | 7 when size = 4L ->
            write32 data 1
            Ok
        | 8 when size = 8L ->
            zero data 8L
            Ok
        | 9 when size = 4L ->
            write32 data 1
            Ok
        | 10 when size = 16L ->
            zero data 16L
            Ok
        | 11 when size = 4L ->
            write32 data 1
            Ok
        | 13 when size = 16L ->
            write32 data 1
            write32 (data + 4L) 1
            write32 (data + 8L) 1
            write32 (data + 12L) 1
            Ok
        | 14 when size = 32L ->
            zero data 32L
            Ok
        | 15 when size = 4L ->
            write32 data 0
            Ok
        | 19 when size = 4L ->
            write32 data 0
            Ok
        | _ -> InvalidArgument

// --- resources (Buffer, Texture2D, RTV, SRV, DSV, State Objects, Query) -----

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
            | 2 -> access = 0x10000
            | 3 -> access <> 0 && (access &&& ~~~0x30000) = 0
            | _ -> false
        let validCbuf = (binds &&& 4) = 0 || (binds = 4 && (bytes &&& 15L) = 0L)
        let validBinds =
            if usage = 3 then binds = 0
            else binds <> 0 && (binds &&& ~~~0xbf) = 0 && validCbuf
        if bytes = 0L || not validAccess || (usage = 1 && source = 0L) || (initial <> 0L && source = 0L)
           || (binds &&& 4 <> 0 && not validCbuf) then InvalidArgument
        elif not validBinds || (misc &&& ~~~0x70) <> 0 then NotImplemented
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
        if w <= 0 || h <= 0 || w > 8192 || h > 8192 || arraySize < 1 || arraySize > 64 || mips < 0 || mips > 16
           || sampleCount < 1 || sampleCount > 8 || (sampleCount = 1 && sampleQuality <> 0)
           || (bpp = 0 && not bc)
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

let private formatsCompatible (texFmt: int) (viewFmt: int) : bool =
    if viewFmt = 0 || viewFmt = texFmt then true
    else
        match texFmt, viewFmt with
        | 27, (28 | 29 | 30 | 31 | 32) -> true
        | 90, (87 | 91) -> true
        | 92, (88 | 93) -> true
        | 19, (20 | 21 | 22) -> true
        | 23, (24 | 25) -> true
        | 15, (16 | 17 | 18) -> true
        | 44, (45 | 46 | 47) -> true
        | 39, (40 | 41 | 42 | 43) -> true
        | 53, (54 | 55 | 56 | 57 | 58 | 59) -> true
        | 60, (61 | 62 | 63 | 64) -> true
        | 48, (49 | 50 | 51 | 52) -> true
        | 9, (10 | 11 | 12 | 13 | 14) -> true
        | 1, (2 | 3 | 4) -> true
        | _ -> false

/// D3D11_RENDER_TARGET_VIEW_DESC: format, dimension, mip slice.
let createView (s: int64) (resource: int64) (desc: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if not (isKind s resource KTexture) || (read32 (resource + OTexBind) &&& 0x20) = 0 then InvalidArgument
    elif desc <> 0L
         && (not (formatsCompatible (read32 (resource + OTexFormat)) (read32 desc))
             || (read32 (desc + 4L) < 4 || read32 (desc + 4L) > 7)) then InvalidArgument
    elif out = 0L then False
    else
        let o = create s KView
        if o = 0L then OutOfMemory
        else
            write64 (o + OLink) resource
            if desc <> 0L then copy (o + ODesc) desc 20L
            else
                write32 (o + ODesc) (read32 (resource + OTexFormat))
                write32 (o + ODesc + 4L) 4
            bind resource
            giveObject s o out
            Ok

/// ID3D11Device::CreateShaderResourceView (Texture2D / Texture2DArray / TextureCube / Buffer).
let createSrv (s: int64) (resource: int64) (desc: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    let isTex = isKind s resource KTexture
    let isBuf = isKind s resource KBuffer
    if not isTex && not isBuf then InvalidArgument
    elif isTex && (read32 (resource + OTexBind) &&& 8) = 0 then InvalidArgument
    elif desc <> 0L && isTex && not (formatsCompatible (read32 (resource + OTexFormat)) (read32 desc)) then InvalidArgument
    elif out = 0L then False
    else
        let o = create s KSrv
        if o = 0L then OutOfMemory
        else
            write64 (o + OLink) resource
            if desc <> 0L then copy (o + ODesc) desc 24L
            else
                write32 (o + ODesc) (if isTex then read32 (resource + OTexFormat) else 0)
                write32 (o + ODesc + 4L) (if isTex then 4 else 1) // TEXTURE2D or BUFFER
                write32 (o + ODesc + 8L) 0
                write32 (o + ODesc + 12L) (-1)
            bind resource
            giveObject s o out
            Ok

/// ID3D11Device::CreateDepthStencilView.
let createDsv (s: int64) (resource: int64) (desc: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if not (isKind s resource KTexture) || (read32 (resource + OTexBind) &&& 0x40) = 0 then InvalidArgument
    elif desc <> 0L && not (formatsCompatible (read32 (resource + OTexFormat)) (read32 desc)) then InvalidArgument
    elif out = 0L then False
    else
        let o = create s KDsv
        if o = 0L then OutOfMemory
        else
            write64 (o + OLink) resource
            if desc <> 0L then copy (o + ODesc) desc 24L
            else
                write32 (o + ODesc) (read32 (resource + OTexFormat))
                write32 (o + ODesc + 4L) 3 // D3D11_DSV_DIMENSION_TEXTURE2D
            bind resource
            giveObject s o out
            Ok

/// ID3D11Device::CreateBlendState / ID3D11Device1::CreateBlendState1.
/// Normalizes RT[0] into ODesc+8 (32 bytes = D3D11_RENDER_TARGET_BLEND_DESC).
let createBlendState (s: int64) (desc: int64) (isV1: bool) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if desc = 0L then InvalidArgument
    elif out = 0L then False
    else
        let o = create s KBlendState
        if o = 0L then OutOfMemory
        else
            write32 (o + ODesc) (read32 desc)         // AlphaToCoverageEnable
            write32 (o + ODesc + 4L) (read32 (desc + 4L)) // IndependentBlendEnable
            if isV1 then
                // D3D11_RENDER_TARGET_BLEND_DESC1 (40 bytes): BlendEnable(+0), LogicOpEnable(+4),
                // SrcBlend(+8), DestBlend(+12), BlendOp(+16), SrcBlendAlpha(+20), DestBlendAlpha(+24),
                // BlendOpAlpha(+28), LogicOp(+32), RenderTargetWriteMask(+36)
                let src = desc + 8L
                let dst = o + ODesc + 8L
                write32 dst (read32 src)
                write32 (dst + 4L) (read32 (src + 8L))
                write32 (dst + 8L) (read32 (src + 12L))
                write32 (dst + 12L) (read32 (src + 16L))
                write32 (dst + 16L) (read32 (src + 20L))
                write32 (dst + 20L) (read32 (src + 24L))
                write32 (dst + 24L) (read32 (src + 28L))
                write32 (dst + 28L) (read32 (src + 36L))
            else
                copy (o + ODesc + 8L) (desc + 8L) 32L
            giveObject s o out
            Ok

/// ID3D11Device::CreateDepthStencilState.
let createDepthState (s: int64) (desc: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if desc = 0L then InvalidArgument
    elif out = 0L then False
    else
        let o = create s KDepthState
        if o = 0L then OutOfMemory
        else
            copy (o + ODesc) desc 52L
            giveObject s o out
            Ok

/// ID3D11Device::CreateRasterizerState / ID3D11Device1::CreateRasterizerState1.
let createRasterState (s: int64) (desc: int64) (isV1: bool) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if desc = 0L then InvalidArgument
    elif out = 0L then False
    else
        let o = create s KRasterState
        if o = 0L then OutOfMemory
        else
            copy (o + ODesc) desc (if isV1 then 44L else 40L)
            giveObject s o out
            Ok

/// ID3D11Device::CreateSamplerState.
let createSamplerState (s: int64) (desc: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    if desc = 0L then InvalidArgument
    elif out = 0L then False
    else
        let o = create s KSamplerState
        if o = 0L then OutOfMemory
        else
            copy (o + ODesc) desc 52L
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

/// GetDesc for a buffer, texture, RTV, SRV, DSV, blend/depth/raster/sampler state, swap chain or query.
let describe (o: int64) (out: int64) : unit =
    if out <> 0L then
        let kind = read32 (o + OKind)
        if kind = KBuffer then copy out (o + ODesc) 24L
        elif kind = KChain then copy out (o + ODesc) 72L
        elif kind = KQuery then copy out (o + ODesc) 8L
        elif kind = KTexture then copy out (o + ODesc) 44L
        elif kind = KView then copy out (o + ODesc) 20L
        elif kind = KSrv then copy out (o + ODesc) 24L
        elif kind = KDsv then copy out (o + ODesc) 24L
        elif kind = KDepthState then copy out (o + ODesc) 52L
        elif kind = KRasterState then copy out (o + ODesc) 40L
        elif kind = KSamplerState then copy out (o + ODesc) 52L
        elif kind = KBlendState then
            zero out 264L
            write32 out (read32 (o + ODesc))
            write32 (out + 4L) (read32 (o + ODesc + 4L))
            copy (out + 8L) (o + ODesc + 8L) 32L
