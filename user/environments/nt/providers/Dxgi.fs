/// 100% Pure-F# Win64 COM `dxgi.dll` implementation (`IDXGIFactory`/`1`/`2`,
/// `IDXGIAdapter`/`1`, `IDXGIOutput`, `IDXGISwapChain`/`1`, `IDXGIDevice`/`1`),
/// backed by off-heap `EnvironmentBuffers` (`EnvBuf.BufRef`) swapchain backbuffers
/// ready for zero-copy RBT-OS compositor presentation.
///
/// Compiles cleanly under BOTH pinned `rbtc --shared --target x86_64-windows`
/// AND hosted .NET / FSI. Zero C production code.
module Rbt.Nt.Dxgi

open System
open System.Runtime.InteropServices
open EnvironmentBuffers
open Rbt.Nt.D3dNativeMem

// ---- Cross-module hooks (registered lazily by D3d11.ensureD3dVtables) -------

let mutable createBackBufferTexHook : (int64 -> int -> int -> int -> BufRef -> int64) option = None
let mutable addRefExternalComHook : (int64 -> unit) option = None
let mutable releaseExternalComHook : (int64 -> unit) option = None
let mutable qiExternalComHook : (int64 -> int64 -> int64 -> int) option = None
let mutable recordPresentHook : (int -> int -> int -> int -> unit) option = None

// ---- DXGI COM Object Kinds --------------------------------------------------

let [<Literal>] private KindFactory = 101
let [<Literal>] private KindAdapter = 102
let [<Literal>] private KindOutput = 103
let [<Literal>] private KindSwapChain = 104
let [<Literal>] private KindDevice = 105

// ---- DXGI State Objects -----------------------------------------------------

type SwapChainState = {
    Id: int
    mutable DevicePtr: int64
    mutable Width: int
    mutable Height: int
    mutable Format: int
    mutable BufferCount: int
    mutable BufferUsage: int
    mutable OutputWindow: int64
    mutable Windowed: int
    mutable SwapEffect: int
    mutable Flags: int
    mutable PresentCount: int
    mutable BackBufferTexPtr: int64
    mutable FallbackBuf: BufRef option
    mutable BgR: float
    mutable BgG: float
    mutable BgB: float
    mutable BgA: float
    mutable Rotation: int
}

type DxgiDeviceState = {
    D3dDevicePtr: int64
    mutable GpuPriority: int
    mutable MaxFrameLatency: int
}

type FactoryState = {
    mutable AssocHwnd: int64
    mutable AssocFlags: int
}

type private DxgiObj =
    | ObjFactory of FactoryState
    | ObjAdapter
    | ObjOutput
    | ObjSwapChain of SwapChainState
    | ObjDevice of DxgiDeviceState

type private DxgiComSlot = {
    mutable Active: bool
    mutable RefCount: int
    mutable HeaderPtr: int64
    mutable Kind: int
    mutable Obj: DxgiObj
}

// ---- Managed COM Slot Table -------------------------------------------------

let private dxgiSlots = ResizeArray<DxgiComSlot>()
let private dxgiFreeSlots = ResizeArray<int>()
let mutable private dxgiLiveCount = 0L
let mutable private nextSwapChainId = 1

let dxgiLiveComCount () : int64 = dxgiLiveCount

let private allocDxgiObj (vtbl: int64) (kind: int) (objVal: DxgiObj) : int64 =
    let slotIdx =
        if dxgiFreeSlots.Count > 0 then
            let last = dxgiFreeSlots.Count - 1
            let idx = dxgiFreeSlots.[last]
            dxgiFreeSlots.RemoveAt(last)
            idx
        else
            let idx = dxgiSlots.Count
            dxgiSlots.Add { Active = false; RefCount = 0; HeaderPtr = 0L; Kind = 0; Obj = ObjAdapter }
            idx
    let slotId = slotIdx + 1
    let hdr = allocComHeader vtbl slotId kind
    if hdr = 0L then
        dxgiFreeSlots.Add slotIdx
        0L
    else
        let s = dxgiSlots.[slotIdx]
        s.Active <- true
        s.RefCount <- 1
        s.HeaderPtr <- hdr
        s.Kind <- kind
        s.Obj <- objVal
        dxgiLiveCount <- dxgiLiveCount + 1L
        hdr

let private tryGetSlot (self: int64) : DxgiComSlot option =
    let slotId = comHeaderSlot self
    if slotId <= 0 || slotId > dxgiSlots.Count then None
    else
        let s = dxgiSlots.[slotId - 1]
        if s.Active && s.HeaderPtr = self then Some s else None

let private releaseBackBuffer (sc: SwapChainState) : unit =
    if sc.BackBufferTexPtr <> 0L then
        let ptr = sc.BackBufferTexPtr
        sc.BackBufferTexPtr <- 0L
        match releaseExternalComHook with
        | Some fn -> fn ptr
        | None -> ()
    match sc.FallbackBuf with
    | Some buf ->
        sc.FallbackBuf <- None
        EnvironmentBuffers.release buf
    | None -> ()

let private allocateBackBuffer (sc: SwapChainState) (w: int) (h: int) (fmt: int) : int =
    let safeW = if w > 0 then w else 640
    let safeH = if h > 0 then h else 480
    let safeFmt = if fmt <> 0 then fmt else DXGI_FORMAT_R8G8B8A8_UNORM
    let bpp = dxgiFormatBytes safeFmt
    let totalBytes = int64 safeW * int64 safeH * int64 bpp
    match EnvironmentBuffers.allocRaw totalBytes with
    | None -> E_OUTOFMEMORY
    | Some buf ->
        sc.Width <- safeW
        sc.Height <- safeH
        sc.Format <- safeFmt
        match createBackBufferTexHook with
        | Some mkTex ->
            let texPtr = mkTex sc.DevicePtr safeW safeH safeFmt buf
            if texPtr = 0L then
                EnvironmentBuffers.release buf
                E_OUTOFMEMORY
            else
                sc.BackBufferTexPtr <- texPtr
                S_OK
        | None ->
            sc.FallbackBuf <- Some buf
            S_OK

let releaseDxgiComPtr (self: int64) : uint32 =
    match tryGetSlot self with
    | None -> 0u
    | Some s ->
        s.RefCount <- s.RefCount - 1
        if s.RefCount > 0 then uint32 s.RefCount
        else
            let objVal = s.Obj
            let slotIdx = comHeaderSlot self - 1
            s.Active <- false
            s.RefCount <- 0
            s.HeaderPtr <- 0L
            s.Kind <- 0
            s.Obj <- ObjAdapter
            freeComHeader self
            dxgiFreeSlots.Add slotIdx
            dxgiLiveCount <- dxgiLiveCount - 1L
            match objVal with
            | ObjSwapChain sc -> releaseBackBuffer sc
            | _ -> ()
            0u

let addRefDxgiComPtr (self: int64) : uint32 =
    match tryGetSlot self with
    | None -> 0u
    | Some s ->
        s.RefCount <- s.RefCount + 1
        uint32 s.RefCount

// ---- Vtable Storage (initialized lazily on first call) ----------------------

let mutable private vtblFactory = 0L
let mutable private vtblAdapter = 0L
let mutable private vtblOutput = 0L
let mutable private vtblSwapChain = 0L
let mutable private vtblDevice = 0L

// ---- IUnknown & IDXGIObject Methods -----------------------------------------

[<NativeCallable>]
let private dxgiQueryInterface (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        write64 ppv 0L
        match tryGetSlot self with
        | None -> E_NOINTERFACE
        | Some s ->
            let ok =
                guidEquals riid IID_IUnknown
                || guidEquals riid IID_IDXGIObject
                || match s.Kind with
                   | KindFactory ->
                       guidEquals riid IID_IDXGIFactory
                       || guidEquals riid IID_IDXGIFactory1
                       || guidEquals riid IID_IDXGIFactory2
                   | KindAdapter ->
                       guidEquals riid IID_IDXGIAdapter
                       || guidEquals riid IID_IDXGIAdapter1
                   | KindOutput ->
                       guidEquals riid IID_IDXGIOutput
                   | KindSwapChain ->
                       guidEquals riid IID_IDXGIDeviceSubObject
                       || guidEquals riid IID_IDXGISwapChain
                       || guidEquals riid IID_IDXGISwapChain1
                   | KindDevice ->
                       guidEquals riid IID_IDXGIDevice
                       || guidEquals riid IID_IDXGIDevice1
                   | _ -> false
            if ok then
                s.RefCount <- s.RefCount + 1
                write64 ppv self
                S_OK
            else
                // Allow IDXGIDevice::QueryInterface(IID_ID3D11Device)
                match s.Obj with
                | ObjDevice d when d.D3dDevicePtr <> 0L ->
                    match qiExternalComHook with
                    | Some qi -> qi d.D3dDevicePtr riid ppv
                    | None -> E_NOINTERFACE
                | _ -> E_NOINTERFACE

[<NativeCallable>]
let private dxgiAddRef (self: int64) : uint32 = addRefDxgiComPtr self

[<NativeCallable>]
let private dxgiRelease (self: int64) : uint32 = releaseDxgiComPtr self

[<NativeCallable>]
let private dxgiSetPrivateData (_self: int64) (_guid: int64) (_sz: uint32) (_data: int64) : int = S_OK

[<NativeCallable>]
let private dxgiSetPrivateDataInterface (_self: int64) (_guid: int64) (_unk: int64) : int = S_OK

[<NativeCallable>]
let private dxgiGetPrivateData (_self: int64) (_guid: int64) (pSz: int64) (_data: int64) : int =
    if pSz <> 0L then write32 pSz 0
    DXGI_ERROR_NOT_FOUND

[<NativeCallable>]
let private dxgiGetParent (self: int64) (riid: int64) (ppParent: int64) : int =
    if ppParent = 0L then E_POINTER
    else
        write64 ppParent 0L
        match tryGetSlot self with
        | None -> E_INVALIDARG
        | Some s ->
            match s.Kind with
            | KindAdapter ->
                if guidEquals riid IID_IDXGIFactory || guidEquals riid IID_IDXGIFactory1
                   || guidEquals riid IID_IDXGIFactory2 || guidEquals riid IID_IUnknown then
                    let p = allocDxgiObj vtblFactory KindFactory (ObjFactory { AssocHwnd = 0L; AssocFlags = 0 })
                    if p = 0L then E_OUTOFMEMORY else write64 ppParent p; S_OK
                else E_NOINTERFACE
            | KindOutput | KindDevice ->
                if guidEquals riid IID_IDXGIAdapter || guidEquals riid IID_IDXGIAdapter1 || guidEquals riid IID_IUnknown then
                    let p = allocDxgiObj vtblAdapter KindAdapter ObjAdapter
                    if p = 0L then E_OUTOFMEMORY else write64 ppParent p; S_OK
                else E_NOINTERFACE
            | KindSwapChain ->
                if guidEquals riid IID_IDXGIFactory || guidEquals riid IID_IDXGIFactory1
                   || guidEquals riid IID_IDXGIFactory2 || guidEquals riid IID_IUnknown then
                    let p = allocDxgiObj vtblFactory KindFactory (ObjFactory { AssocHwnd = 0L; AssocFlags = 0 })
                    if p = 0L then E_OUTOFMEMORY else write64 ppParent p; S_OK
                else E_NOINTERFACE
            | _ -> E_NOINTERFACE

[<NativeCallable>]
let private dxgiStubNotImpl (_self: int64) : int = E_NOTIMPL

[<NativeCallable>]
let private dxgiStubZero (_self: int64) : int = 0

[<NativeCallable>]
let private dxgiStubOk (_self: int64) : int = S_OK

// ---- IDXGIOutput Methods ----------------------------------------------------

[<NativeCallable>]
let private outputGetDesc (_self: int64) (pDesc: int64) : int =
    if pDesc = 0L then E_POINTER
    else
        zeroMem pDesc 96L
        writeWideString pDesc 32 "\\\\.\\DISPLAY1" |> ignore
        write32 (pDesc + 64L) 0    // left
        write32 (pDesc + 68L) 0    // top
        write32 (pDesc + 72L) 1920 // right
        write32 (pDesc + 76L) 1080 // bottom
        write32 (pDesc + 80L) 1    // AttachedToDesktop = TRUE
        write32 (pDesc + 84L) 1    // DXGI_MODE_ROTATION_IDENTITY
        write64 (pDesc + 88L) 0x10001L // HMONITOR
        S_OK

[<NativeCallable>]
let private outputGetDisplayModeList (_self: int64) (fmt: int) (_flags: uint32) (pNumModes: int64) (pDesc: int64) : int =
    if pNumModes = 0L then E_POINTER
    else
        if pDesc = 0L then
            write32 pNumModes 1
            S_OK
        else
            let cap = read32 pNumModes
            write32 pNumModes 1
            if cap < 1 then DXGI_ERROR_MORE_DATA
            else
                write32 (pDesc + 0L) 1920
                write32 (pDesc + 4L) 1080
                write32 (pDesc + 8L) 60
                write32 (pDesc + 12L) 1
                write32 (pDesc + 16L) (if fmt <> 0 then fmt else DXGI_FORMAT_R8G8B8A8_UNORM)
                write32 (pDesc + 20L) 1 // PROGRESSIVE
                write32 (pDesc + 24L) 0 // UNSPECIFIED
                S_OK

[<NativeCallable>]
let private outputFindClosestMatchingMode (_self: int64) (pModeToMatch: int64) (pClosest: int64) (_pDev: int64) : int =
    if pModeToMatch = 0L || pClosest = 0L then E_POINTER
    else
        copyMem pClosest pModeToMatch 28L
        if read32 pClosest = 0 then write32 pClosest 1920
        if read32 (pClosest + 4L) = 0 then write32 (pClosest + 4L) 1080
        if read32 (pClosest + 8L) = 0 then write32 (pClosest + 8L) 60; write32 (pClosest + 12L) 1
        if read32 (pClosest + 16L) = 0 then write32 (pClosest + 16L) DXGI_FORMAT_R8G8B8A8_UNORM
        S_OK

// ---- IDXGIAdapter / IDXGIAdapter1 Methods -----------------------------------

[<NativeCallable>]
let private adapterEnumOutputs (_self: int64) (outputIdx: uint32) (ppOutput: int64) : int =
    if ppOutput = 0L then E_POINTER
    else
        write64 ppOutput 0L
        if outputIdx <> 0u then DXGI_ERROR_NOT_FOUND
        else
            let p = allocDxgiObj vtblOutput KindOutput ObjOutput
            if p = 0L then E_OUTOFMEMORY else write64 ppOutput p; S_OK

let private fillAdapterDescCommon (pDesc: int64) : unit =
    writeWideString pDesc 128 "RBT-OS VirGL / Software GPU" |> ignore
    write32 (pDesc + 256L) 0x1AF4 // VendorId (Red Hat / virtio-gpu)
    write32 (pDesc + 260L) 0x1050 // DeviceId (virtio-gpu)
    write32 (pDesc + 264L) 0x0001 // SubSysId
    write32 (pDesc + 268L) 0x0001 // Revision
    write64 (pDesc + 272L) (1024L * 1024L * 1024L) // 1 GiB DedicatedVideoMemory
    write64 (pDesc + 280L) 0L                      // DedicatedSystemMemory
    write64 (pDesc + 288L) (2048L * 1024L * 1024L) // 2 GiB SharedSystemMemory
    write32 (pDesc + 296L) 0x52425401              // AdapterLuid.LowPart
    write32 (pDesc + 300L) 0                       // AdapterLuid.HighPart

[<NativeCallable>]
let private adapterGetDesc (_self: int64) (pDesc: int64) : int =
    if pDesc = 0L then E_POINTER
    else
        zeroMem pDesc 304L
        fillAdapterDescCommon pDesc
        S_OK

[<NativeCallable>]
let private adapterCheckInterfaceSupport (_self: int64) (_guid: int64) (pUmdVer: int64) : int =
    if pUmdVer <> 0L then write64 pUmdVer 0x000B000000000001L
    S_OK

[<NativeCallable>]
let private adapterGetDesc1 (_self: int64) (pDesc: int64) : int =
    if pDesc = 0L then E_POINTER
    else
        zeroMem pDesc 312L
        fillAdapterDescCommon pDesc
        write32 (pDesc + 304L) 0 // Flags = DXGI_ADAPTER_FLAG_NONE
        S_OK

// ---- IDXGISwapChain / IDXGISwapChain1 Methods -------------------------------

[<NativeCallable>]
let private swapChainGetDevice (self: int64) (riid: int64) (ppDevice: int64) : int =
    if ppDevice = 0L then E_POINTER
    else
        write64 ppDevice 0L
        match tryGetSlot self with
        | Some { Obj = ObjSwapChain sc } when sc.DevicePtr <> 0L ->
            match qiExternalComHook with
            | Some qi -> qi sc.DevicePtr riid ppDevice
            | None -> E_NOINTERFACE
        | _ -> E_NOINTERFACE

[<NativeCallable>]
let private swapChainPresent (self: int64) (_syncInterval: uint32) (_flags: uint32) : int =
    match tryGetSlot self with
    | Some { Obj = ObjSwapChain sc } ->
        sc.PresentCount <- sc.PresentCount + 1
        match recordPresentHook with
        | Some fn -> fn sc.Id sc.Width sc.Height sc.PresentCount
        | None -> ()
        S_OK
    | _ -> DXGI_ERROR_INVALID_CALL

[<NativeCallable>]
let private swapChainPresent1 (self: int64) (syncInterval: uint32) (flags: uint32) (_pParams: int64) : int =
    swapChainPresent self syncInterval flags

[<NativeCallable>]
let private swapChainGetBuffer (self: int64) (bufferIdx: uint32) (riid: int64) (ppSurface: int64) : int =
    if ppSurface = 0L then E_POINTER
    else
        write64 ppSurface 0L
        match tryGetSlot self with
        | Some { Obj = ObjSwapChain sc } ->
            if bufferIdx <> 0u then DXGI_ERROR_INVALID_CALL
            elif sc.BackBufferTexPtr <> 0L then
                if guidEquals riid IID_ID3D11Texture2D || guidEquals riid IID_ID3D11Resource || guidEquals riid IID_IUnknown then
                    match addRefExternalComHook with
                    | Some fn -> fn sc.BackBufferTexPtr
                    | None -> ()
                    write64 ppSurface sc.BackBufferTexPtr
                    S_OK
                else E_NOINTERFACE
            else E_FAIL
        | _ -> DXGI_ERROR_INVALID_CALL

[<NativeCallable>]
let private swapChainSetFullscreenState (_self: int64) (_fullscreen: int) (_target: int64) : int = S_OK

[<NativeCallable>]
let private swapChainGetFullscreenState (_self: int64) (pFullscreen: int64) (ppTarget: int64) : int =
    if pFullscreen <> 0L then write32 pFullscreen 0
    if ppTarget <> 0L then write64 ppTarget 0L
    S_OK

[<NativeCallable>]
let private swapChainGetDesc (self: int64) (pDesc: int64) : int =
    if pDesc = 0L then E_POINTER
    else
        match tryGetSlot self with
        | Some { Obj = ObjSwapChain sc } ->
            zeroMem pDesc 72L
            write32 (pDesc + 0L) sc.Width
            write32 (pDesc + 4L) sc.Height
            write32 (pDesc + 8L) 60
            write32 (pDesc + 12L) 1
            write32 (pDesc + 16L) sc.Format
            write32 (pDesc + 20L) 0 // ScanlineOrdering
            write32 (pDesc + 24L) 0 // Scaling
            write32 (pDesc + 28L) 1 // SampleDesc.Count
            write32 (pDesc + 32L) 0 // SampleDesc.Quality
            write32 (pDesc + 36L) sc.BufferUsage
            write32 (pDesc + 40L) sc.BufferCount
            write64 (pDesc + 48L) sc.OutputWindow
            write32 (pDesc + 56L) sc.Windowed
            write32 (pDesc + 60L) sc.SwapEffect
            write32 (pDesc + 64L) sc.Flags
            S_OK
        | _ -> DXGI_ERROR_INVALID_CALL

[<NativeCallable>]
let private swapChainResizeBuffers (self: int64) (bufCount: uint32) (width: uint32) (height: uint32) (newFormat: int) (flags: uint32) : int =
    match tryGetSlot self with
    | Some { Obj = ObjSwapChain sc } ->
        let newW = if width > 0u then int width else sc.Width
        let newH = if height > 0u then int height else sc.Height
        let newFmt = if newFormat <> 0 then newFormat else sc.Format
        if bufCount > 0u then sc.BufferCount <- int bufCount
        sc.Flags <- int flags
        releaseBackBuffer sc
        allocateBackBuffer sc newW newH newFmt
    | _ -> DXGI_ERROR_INVALID_CALL

[<NativeCallable>]
let private swapChainGetContainingOutput (_self: int64) (ppOutput: int64) : int =
    if ppOutput = 0L then E_POINTER
    else
        let p = allocDxgiObj vtblOutput KindOutput ObjOutput
        if p = 0L then E_OUTOFMEMORY else write64 ppOutput p; S_OK

[<NativeCallable>]
let private swapChainGetLastPresentCount (self: int64) (pCount: int64) : int =
    if pCount = 0L then E_POINTER
    else
        match tryGetSlot self with
        | Some { Obj = ObjSwapChain sc } ->
            write32 pCount sc.PresentCount
            S_OK
        | _ -> DXGI_ERROR_INVALID_CALL

[<NativeCallable>]
let private swapChainGetDesc1 (self: int64) (pDesc: int64) : int =
    if pDesc = 0L then E_POINTER
    else
        match tryGetSlot self with
        | Some { Obj = ObjSwapChain sc } ->
            zeroMem pDesc 48L
            write32 (pDesc + 0L) sc.Width
            write32 (pDesc + 4L) sc.Height
            write32 (pDesc + 8L) sc.Format
            write32 (pDesc + 12L) 0 // Stereo
            write32 (pDesc + 16L) 1 // SampleDesc.Count
            write32 (pDesc + 20L) 0 // SampleDesc.Quality
            write32 (pDesc + 24L) sc.BufferUsage
            write32 (pDesc + 28L) sc.BufferCount
            write32 (pDesc + 32L) 0 // Scaling
            write32 (pDesc + 36L) sc.SwapEffect
            write32 (pDesc + 40L) 0 // AlphaMode
            write32 (pDesc + 44L) sc.Flags
            S_OK
        | _ -> DXGI_ERROR_INVALID_CALL

[<NativeCallable>]
let private swapChainGetHwnd (self: int64) (pHwnd: int64) : int =
    if pHwnd = 0L then E_POINTER
    else
        match tryGetSlot self with
        | Some { Obj = ObjSwapChain sc } -> write64 pHwnd sc.OutputWindow; S_OK
        | _ -> DXGI_ERROR_INVALID_CALL

[<NativeCallable>]
let private swapChainSetBgColor (self: int64) (pColor: int64) : int =
    if pColor = 0L then E_POINTER
    else
        match tryGetSlot self with
        | Some { Obj = ObjSwapChain sc } ->
            sc.BgR <- readF32 pColor
            sc.BgG <- readF32 (pColor + 4L)
            sc.BgB <- readF32 (pColor + 8L)
            sc.BgA <- readF32 (pColor + 12L)
            S_OK
        | _ -> DXGI_ERROR_INVALID_CALL

[<NativeCallable>]
let private swapChainGetBgColor (self: int64) (pColor: int64) : int =
    if pColor = 0L then E_POINTER
    else
        match tryGetSlot self with
        | Some { Obj = ObjSwapChain sc } ->
            writeF32 pColor sc.BgR
            writeF32 (pColor + 4L) sc.BgG
            writeF32 (pColor + 8L) sc.BgB
            writeF32 (pColor + 12L) sc.BgA
            S_OK
        | _ -> DXGI_ERROR_INVALID_CALL

[<NativeCallable>]
let private swapChainSetRotation (self: int64) (rot: int) : int =
    match tryGetSlot self with
    | Some { Obj = ObjSwapChain sc } -> sc.Rotation <- rot; S_OK
    | _ -> DXGI_ERROR_INVALID_CALL

[<NativeCallable>]
let private swapChainGetRotation (self: int64) (pRot: int64) : int =
    if pRot = 0L then E_POINTER
    else
        match tryGetSlot self with
        | Some { Obj = ObjSwapChain sc } -> write32 pRot sc.Rotation; S_OK
        | _ -> DXGI_ERROR_INVALID_CALL

// ---- IDXGIDevice / IDXGIDevice1 Methods -------------------------------------

[<NativeCallable>]
let private dxgiDevGetAdapter (_self: int64) (ppAdapter: int64) : int =
    if ppAdapter = 0L then E_POINTER
    else
        let p = allocDxgiObj vtblAdapter KindAdapter ObjAdapter
        if p = 0L then E_OUTOFMEMORY else write64 ppAdapter p; S_OK

[<NativeCallable>]
let private dxgiDevSetGpuPriority (self: int64) (prio: int) : int =
    match tryGetSlot self with
    | Some { Obj = ObjDevice d } -> d.GpuPriority <- prio; S_OK
    | _ -> E_INVALIDARG

[<NativeCallable>]
let private dxgiDevGetGpuPriority (self: int64) (pPrio: int64) : int =
    if pPrio = 0L then E_POINTER
    else
        match tryGetSlot self with
        | Some { Obj = ObjDevice d } -> write32 pPrio d.GpuPriority; S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private dxgiDevSetMaxFrameLatency (self: int64) (maxLat: uint32) : int =
    match tryGetSlot self with
    | Some { Obj = ObjDevice d } -> d.MaxFrameLatency <- int maxLat; S_OK
    | _ -> E_INVALIDARG

[<NativeCallable>]
let private dxgiDevGetMaxFrameLatency (self: int64) (pMaxLat: int64) : int =
    if pMaxLat = 0L then E_POINTER
    else
        match tryGetSlot self with
        | Some { Obj = ObjDevice d } -> write32 pMaxLat d.MaxFrameLatency; S_OK
        | _ -> E_INVALIDARG

// ---- IDXGIFactory / 1 / 2 Methods -------------------------------------------

let private createSwapChainCore (devicePtr: int64) (w: int) (h: int) (fmt: int) (bufCount: int)
                                (usage: int) (hwnd: int64) (windowed: int) (swapEffect: int) (flags: int)
                                (ppSwapChain: int64) : int =
    if ppSwapChain = 0L then E_POINTER
    else
        write64 ppSwapChain 0L
        let id = nextSwapChainId
        nextSwapChainId <- nextSwapChainId + 1
        let sc = {
            Id = id
            DevicePtr = devicePtr
            Width = if w > 0 then w else 640
            Height = if h > 0 then h else 480
            Format = if fmt <> 0 then fmt else DXGI_FORMAT_R8G8B8A8_UNORM
            BufferCount = if bufCount > 0 then bufCount else 2
            BufferUsage = if usage <> 0 then usage else 0x20 // DXGI_USAGE_RENDER_TARGET_OUTPUT
            OutputWindow = hwnd
            Windowed = windowed
            SwapEffect = swapEffect
            Flags = flags
            PresentCount = 0
            BackBufferTexPtr = 0L
            FallbackBuf = None
            BgR = 0.0; BgG = 0.0; BgB = 0.0; BgA = 1.0
            Rotation = 1
        }
        let hr = allocateBackBuffer sc sc.Width sc.Height sc.Format
        if hr <> S_OK then hr
        else
            let ptr = allocDxgiObj vtblSwapChain KindSwapChain (ObjSwapChain sc)
            if ptr = 0L then
                releaseBackBuffer sc
                E_OUTOFMEMORY
            else
                write64 ppSwapChain ptr
                S_OK

[<NativeCallable>]
let private facEnumAdapters (_self: int64) (idx: uint32) (ppAdapter: int64) : int =
    if ppAdapter = 0L then E_POINTER
    else
        write64 ppAdapter 0L
        if idx <> 0u then DXGI_ERROR_NOT_FOUND
        else
            let p = allocDxgiObj vtblAdapter KindAdapter ObjAdapter
            if p = 0L then E_OUTOFMEMORY else write64 ppAdapter p; S_OK

[<NativeCallable>]
let private facMakeWindowAssociation (self: int64) (hwnd: int64) (flags: uint32) : int =
    match tryGetSlot self with
    | Some { Obj = ObjFactory f } ->
        f.AssocHwnd <- hwnd
        f.AssocFlags <- int flags
        S_OK
    | _ -> E_INVALIDARG

[<NativeCallable>]
let private facGetWindowAssociation (self: int64) (pHwnd: int64) : int =
    if pHwnd = 0L then E_POINTER
    else
        match tryGetSlot self with
        | Some { Obj = ObjFactory f } -> write64 pHwnd f.AssocHwnd; S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private facCreateSwapChain (_self: int64) (devicePtr: int64) (pDesc: int64) (ppSwapChain: int64) : int =
    if pDesc = 0L || ppSwapChain = 0L then E_POINTER
    else
        let w = read32 (pDesc + 0L)
        let h = read32 (pDesc + 4L)
        let fmt = read32 (pDesc + 16L)
        let usage = read32 (pDesc + 36L)
        let bufCount = read32 (pDesc + 40L)
        let hwnd = read64 (pDesc + 48L)
        let windowed = read32 (pDesc + 56L)
        let swapEffect = read32 (pDesc + 60L)
        let flags = read32 (pDesc + 64L)
        createSwapChainCore devicePtr w h fmt bufCount usage hwnd windowed swapEffect flags ppSwapChain

[<NativeCallable>]
let private facIsCurrent (_self: int64) : int = 1

[<NativeCallable>]
let private facCreateSwapChainForHwnd (_self: int64) (devicePtr: int64) (hwnd: int64) (pDesc1: int64)
                                      (_pFullDesc: int64) (_pRestrict: int64) (ppSwapChain: int64) : int =
    if pDesc1 = 0L || ppSwapChain = 0L then E_POINTER
    else
        let w = read32 (pDesc1 + 0L)
        let h = read32 (pDesc1 + 4L)
        let fmt = read32 (pDesc1 + 8L)
        let usage = read32 (pDesc1 + 24L)
        let bufCount = read32 (pDesc1 + 28L)
        let swapEffect = read32 (pDesc1 + 36L)
        let flags = read32 (pDesc1 + 44L)
        createSwapChainCore devicePtr w h fmt bufCount usage hwnd 1 swapEffect flags ppSwapChain

[<NativeCallable>]
let private facCreateSwapChainForComposition (_self: int64) (devicePtr: int64) (pDesc1: int64)
                                             (_pRestrict: int64) (ppSwapChain: int64) : int =
    facCreateSwapChainForHwnd _self devicePtr 0L pDesc1 0L _pRestrict ppSwapChain

// ---- Lazy Vtable Initialization ---------------------------------------------

let ensureDxgiVtables () : unit =
    if vtblFactory = 0L then
        let totalSlots = 25 + 11 + 19 + 29 + 14
        let mem = allocNativePages (int64 totalSlots * 8L)
        if mem <> 0L then
            let qi = nativeFnPtr dxgiQueryInterface
            let addRef = nativeFnPtr dxgiAddRef
            let rel = nativeFnPtr dxgiRelease
            let setPD = nativeFnPtr dxgiSetPrivateData
            let setPDI = nativeFnPtr dxgiSetPrivateDataInterface
            let getPD = nativeFnPtr dxgiGetPrivateData
            let getPar = nativeFnPtr dxgiGetParent
            let notImpl = nativeFnPtr dxgiStubNotImpl
            let stubOk = nativeFnPtr dxgiStubOk
            let stubZero = nativeFnPtr dxgiStubZero

            let mutable cur = mem
            let allocVtbl (n: int) =
                let v = cur
                cur <- cur + int64 n * 8L
                for i in 0 .. n - 1 do setVtblSlot v i notImpl
                setVtblSlot v 0 qi
                setVtblSlot v 1 addRef
                setVtblSlot v 2 rel
                setVtblSlot v 3 setPD
                setVtblSlot v 4 setPDI
                setVtblSlot v 5 getPD
                setVtblSlot v 6 getPar
                v

            // 1. IDXGIFactory / IDXGIFactory1 / IDXGIFactory2 (25 slots)
            let vf = allocVtbl 25
            setVtblSlot vf 7 (nativeFnPtr facEnumAdapters)
            setVtblSlot vf 8 (nativeFnPtr facMakeWindowAssociation)
            setVtblSlot vf 9 (nativeFnPtr facGetWindowAssociation)
            setVtblSlot vf 10 (nativeFnPtr facCreateSwapChain)
            setVtblSlot vf 11 notImpl // CreateSoftwareAdapter
            setVtblSlot vf 12 (nativeFnPtr facEnumAdapters) // EnumAdapters1
            setVtblSlot vf 13 (nativeFnPtr facIsCurrent)
            setVtblSlot vf 14 stubZero // IsWindowedStereoEnabled
            setVtblSlot vf 15 (nativeFnPtr facCreateSwapChainForHwnd)
            setVtblSlot vf 24 (nativeFnPtr facCreateSwapChainForComposition)
            vtblFactory <- vf

            // 2. IDXGIAdapter / IDXGIAdapter1 (11 slots)
            let va = allocVtbl 11
            setVtblSlot va 7 (nativeFnPtr adapterEnumOutputs)
            setVtblSlot va 8 (nativeFnPtr adapterGetDesc)
            setVtblSlot va 9 (nativeFnPtr adapterCheckInterfaceSupport)
            setVtblSlot va 10 (nativeFnPtr adapterGetDesc1)
            vtblAdapter <- va

            // 3. IDXGIOutput (19 slots)
            let vo = allocVtbl 19
            setVtblSlot vo 7 (nativeFnPtr outputGetDesc)
            setVtblSlot vo 8 (nativeFnPtr outputGetDisplayModeList)
            setVtblSlot vo 9 (nativeFnPtr outputFindClosestMatchingMode)
            setVtblSlot vo 10 stubOk // WaitForVBlank
            vtblOutput <- vo

            // 4. IDXGISwapChain / IDXGISwapChain1 (29 slots)
            let vs = allocVtbl 29
            setVtblSlot vs 7 (nativeFnPtr swapChainGetDevice)
            setVtblSlot vs 8 (nativeFnPtr swapChainPresent)
            setVtblSlot vs 9 (nativeFnPtr swapChainGetBuffer)
            setVtblSlot vs 10 (nativeFnPtr swapChainSetFullscreenState)
            setVtblSlot vs 11 (nativeFnPtr swapChainGetFullscreenState)
            setVtblSlot vs 12 (nativeFnPtr swapChainGetDesc)
            setVtblSlot vs 13 (nativeFnPtr swapChainResizeBuffers)
            setVtblSlot vs 14 stubOk // ResizeTarget
            setVtblSlot vs 15 (nativeFnPtr swapChainGetContainingOutput)
            setVtblSlot vs 16 stubOk // GetFrameStatistics
            setVtblSlot vs 17 (nativeFnPtr swapChainGetLastPresentCount)
            setVtblSlot vs 18 (nativeFnPtr swapChainGetDesc1)
            setVtblSlot vs 19 stubOk // GetFullscreenDesc
            setVtblSlot vs 20 (nativeFnPtr swapChainGetHwnd)
            setVtblSlot vs 22 (nativeFnPtr swapChainPresent1)
            setVtblSlot vs 23 stubZero // IsTemporaryMonoSupported
            setVtblSlot vs 25 (nativeFnPtr swapChainSetBgColor)
            setVtblSlot vs 26 (nativeFnPtr swapChainGetBgColor)
            setVtblSlot vs 27 (nativeFnPtr swapChainSetRotation)
            setVtblSlot vs 28 (nativeFnPtr swapChainGetRotation)
            vtblSwapChain <- vs

            // 5. IDXGIDevice / IDXGIDevice1 (14 slots)
            let vd = allocVtbl 14
            setVtblSlot vd 7 (nativeFnPtr dxgiDevGetAdapter)
            setVtblSlot vd 9 stubOk // QueryResourceResidency
            setVtblSlot vd 10 (nativeFnPtr dxgiDevSetGpuPriority)
            setVtblSlot vd 11 (nativeFnPtr dxgiDevGetGpuPriority)
            setVtblSlot vd 12 (nativeFnPtr dxgiDevSetMaxFrameLatency)
            setVtblSlot vd 13 (nativeFnPtr dxgiDevGetMaxFrameLatency)
            vtblDevice <- vd

// ---- Internal Helpers Called by D3d11.fs & FSI Tests ------------------------

let createSwapChainForDevice (devicePtr: int64) (pDesc: int64) (ppSwapChain: int64) : int =
    ensureDxgiVtables ()
    facCreateSwapChain 0L devicePtr pDesc ppSwapChain

let createDxgiDeviceForD3d (d3dDevicePtr: int64) : int64 =
    ensureDxgiVtables ()
    allocDxgiObj vtblDevice KindDevice (ObjDevice { D3dDevicePtr = d3dDevicePtr; GpuPriority = 0; MaxFrameLatency = 3 })

let tryGetSwapChainState (scPtr: int64) : SwapChainState option =
    match tryGetSlot scPtr with
    | Some { Obj = ObjSwapChain sc } -> Some sc
    | _ -> None

let swapChainPresentDirect (scPtr: int64) : int =
    swapChainPresent scPtr 0u 0u

let swapChainResizeDirect (scPtr: int64) (w: int) (h: int) (fmt: int) : int =
    swapChainResizeBuffers scPtr 0u (uint32 w) (uint32 h) fmt 0u

// ---- Public DLL Exports (dxgi.dll -> rbt_nt.dll) ----------------------------

let createDxgiFactoryImpl (riid: int64) (ppFactory: int64) : int =
    if ppFactory = 0L then E_POINTER
    else
        write64 ppFactory 0L
        if riid <> 0L && not (guidEquals riid IID_IDXGIFactory || guidEquals riid IID_IDXGIFactory1
                              || guidEquals riid IID_IDXGIFactory2 || guidEquals riid IID_IUnknown) then
            E_NOINTERFACE
        else
            ensureDxgiVtables ()
            let p = allocDxgiObj vtblFactory KindFactory (ObjFactory { AssocHwnd = 0L; AssocFlags = 0 })
            if p = 0L then E_OUTOFMEMORY else write64 ppFactory p; S_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDXGIFactory")>]
#endif
let CreateDXGIFactory (riid: int64) (ppFactory: int64) : int =
    createDxgiFactoryImpl riid ppFactory

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDXGIFactory1")>]
#endif
let CreateDXGIFactory1 (riid: int64) (ppFactory: int64) : int =
    createDxgiFactoryImpl riid ppFactory

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDXGIFactory2")>]
#endif
let CreateDXGIFactory2 (_flags: uint32) (riid: int64) (ppFactory: int64) : int =
    createDxgiFactoryImpl riid ppFactory
