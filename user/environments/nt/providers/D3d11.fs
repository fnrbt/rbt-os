/// 100% Pure-F# Win64 COM `d3d11.dll` implementation (`ID3D11Device`,
/// `ID3D11DeviceContext`, `ID3D11Buffer`, `ID3D11Texture2D`, `RTV`/`DSV`/`SRV`,
/// `InputLayout`, `VertexShader`/`PixelShader` via `Gpu.DxbcReader` -> `rbt-gpu`
/// Common IR, `BlendState`/`DepthStencilState`/`RasterizerState`/`SamplerState`).
///
/// Architectural guarantees:
/// 1. 100% pure F# compiled directly by pinned `rbtc --shared --target x86_64-windows`
///    into `rbt_nt.dll` + code-free read-only `dxgi.dll` & `d3d11.dll` facades.
/// 2. ALL vertex, index, constant, texture, depth, and render-target buffers live
///    OFF-HEAP in `EnvironmentBuffers` (`EnvBuf.BufRef`) with GC cleaners (0 leaks!).
/// 3. Shaders are decoded by `Gpu.DxbcReader` into `rbt-gpu`'s real Common IR
///    (`Gpu.Ir.Kernel`), executed bit-for-bit by `GpuSwRaster`, AND logged as
///    clean `Render/1` commands ready for VirGL hardware submission.
module Rbt.Nt.D3d11

open System
open System.Runtime.InteropServices
open EnvironmentBuffers
open Gpu.Ir
open Gpu.DxbcReader
open Rbt.Nt.D3dNativeMem
open Rbt.Nt.GpuSwRaster
open Rbt.Nt.Dxgi

// ---- D3D11 COM Object Kinds -------------------------------------------------

let [<Literal>] private KindDevice = 201
let [<Literal>] private KindContext = 202
let [<Literal>] private KindBuffer = 203
let [<Literal>] private KindTexture2D = 204
let [<Literal>] private KindSRV = 205
let [<Literal>] private KindRTV = 206
let [<Literal>] private KindDSV = 207
let [<Literal>] private KindInputLayout = 208
let [<Literal>] private KindVertexShader = 209
let [<Literal>] private KindPixelShader = 210
let [<Literal>] private KindBlendState = 211
let [<Literal>] private KindDepthStencilState = 212
let [<Literal>] private KindRasterizerState = 213
let [<Literal>] private KindSamplerState = 214

// ---- Managed D3D11 State Objects --------------------------------------------

type BufferState = {
    ResId: int
    DevicePtr: int64
    ByteWidth: int
    Usage: int
    BindFlags: int
    CpuAccessFlags: int
    MiscFlags: int
    StructureByteStride: int
    Buf: BufRef
    mutable Mapped: bool
}

type Texture2DState = {
    ResId: int
    DevicePtr: int64
    Width: int
    Height: int
    MipLevels: int
    ArraySize: int
    Format: int
    SampleCount: int
    SampleQuality: int
    Usage: int
    BindFlags: int
    CpuAccessFlags: int
    MiscFlags: int
    RowPitch: int
    Buf: BufRef
    mutable Mapped: bool
}

type ViewState = {
    DevicePtr: int64
    ResourcePtr: int64
    Format: int
    ViewDimension: int
    MipSlice: int
    MipLevels: int
}

type InputLayoutState = {
    DevicePtr: int64
    Elements: InputElem[]
}

type ShaderState = {
    ShaderId: int
    DevicePtr: int64
    Decoded: DecodedShader
    Compiled: CompiledShader
}

type BlendStateObj = {
    DevicePtr: int64
    AlphaToCoverage: int
    IndependentBlend: int
    RT0: BlendRtCfg
}

type DepthStencilStateObj = {
    DevicePtr: int64
    Cfg: DepthStencilCfg
    StencilEnable: int
    StencilReadMask: int
    StencilWriteMask: int
}

type RasterizerStateObj = {
    DevicePtr: int64
    FillMode: int
    Cfg: RasterizerCfg
    DepthClipEnable: int
    MultisampleEnable: int
    AntialiasedLineEnable: int
}

type SamplerStateObj = {
    DevicePtr: int64
    Filter: int
    AddressU: int
    AddressV: int
    AddressW: int
    MipLodBias: float
    MaxAnisotropy: int
    ComparisonFunc: int
    BorderR: float
    BorderG: float
    BorderB: float
    BorderA: float
    MinLod: float
    MaxLod: float
    Cfg: SamplerCfg
}

type ContextState = {
    DevicePtr: int64
    mutable VS: int64
    mutable PS: int64
    mutable InputLayout: int64
    VertexBufs: int64[]
    VertexStrides: int[]
    VertexOffsets: int[]
    mutable IndexBuf: int64
    mutable IndexFormat: int
    mutable IndexOffset: int
    mutable Topology: int
    VSCBs: int64[]
    PSCBs: int64[]
    VSSRVs: int64[]
    PSSRVs: int64[]
    VSSamplers: int64[]
    PSSamplers: int64[]
    RTVs: int64[]
    mutable DSV: int64
    mutable BlendState: int64
    mutable BlendR: float
    mutable BlendG: float
    mutable BlendB: float
    mutable BlendA: float
    mutable SampleMask: uint32
    mutable DepthStencilState: int64
    mutable StencilRef: uint32
    mutable RasterizerState: int64
    mutable Viewport: ViewportCfg
    mutable HasViewport: bool
    mutable Scissor: ScissorCfg
}

type DeviceState = {
    CreationFlags: uint32
    FeatureLevel: int
    mutable ExceptionMode: uint32
    mutable ImmediateContextPtr: int64
}

type private D3dObj =
    | ObjDevice of DeviceState
    | ObjContext of ContextState
    | ObjBuffer of BufferState
    | ObjTexture2D of Texture2DState
    | ObjSRV of ViewState
    | ObjRTV of ViewState
    | ObjDSV of ViewState
    | ObjInputLayout of InputLayoutState
    | ObjVertexShader of ShaderState
    | ObjPixelShader of ShaderState
    | ObjBlendState of BlendStateObj
    | ObjDepthStencilState of DepthStencilStateObj
    | ObjRasterizerState of RasterizerStateObj
    | ObjSamplerState of SamplerStateObj

type private D3dComSlot = {
    mutable Active: bool
    mutable RefCount: int
    mutable HeaderPtr: int64
    mutable Kind: int
    mutable Obj: D3dObj
}

// ---- Managed COM Slot Table & Render/1 Command Log --------------------------

let private d3dSlots = ResizeArray<D3dComSlot>()
let private d3dFreeSlots = ResizeArray<int>()
let mutable private d3dLiveCount = 0L
let mutable private nextResId = 1
let mutable private nextShaderId = 1
let private renderLog = ResizeArray<RenderCmd>()

let d3dLiveComCount () : int64 = d3dLiveCount + dxgiLiveComCount ()
let renderCmdCount () : int64 = int64 renderLog.Count
let getRenderLog () : RenderCmd[] = renderLog.ToArray()
let clearRenderLog () : unit = renderLog.Clear()

let private recordCmd (cmd: RenderCmd) : unit =
    if renderLog.Count < 65536 then
        renderLog.Add cmd

let private allocD3dObj (vtbl: int64) (kind: int) (objVal: D3dObj) : int64 =
    let slotIdx =
        if d3dFreeSlots.Count > 0 then
            let last = d3dFreeSlots.Count - 1
            let idx = d3dFreeSlots.[last]
            d3dFreeSlots.RemoveAt(last)
            idx
        else
            let idx = d3dSlots.Count
            d3dSlots.Add { Active = false; RefCount = 0; HeaderPtr = 0L; Kind = 0; Obj = ObjInputLayout { DevicePtr = 0L; Elements = [||] } }
            idx
    let slotId = slotIdx + 1
    let hdr = allocComHeader vtbl slotId kind
    if hdr = 0L then
        d3dFreeSlots.Add slotIdx
        0L
    else
        let s = d3dSlots.[slotIdx]
        s.Active <- true
        s.RefCount <- 1
        s.HeaderPtr <- hdr
        s.Kind <- kind
        s.Obj <- objVal
        d3dLiveCount <- d3dLiveCount + 1L
        hdr

let private tryGetSlot (self: int64) : D3dComSlot option =
    let slotId = comHeaderSlot self
    if slotId <= 0 || slotId > d3dSlots.Count then None
    else
        let s = d3dSlots.[slotId - 1]
        if s.Active && s.HeaderPtr = self then Some s else None

let addRefD3dComPtr (self: int64) : uint32 =
    match tryGetSlot self with
    | None -> 0u
    | Some s ->
        s.RefCount <- s.RefCount + 1
        uint32 s.RefCount

let rec releaseD3dComPtr (self: int64) : uint32 =
    if self = 0L then 0u
    else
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
                s.Obj <- ObjInputLayout { DevicePtr = 0L; Elements = [||] }
                freeComHeader self
                d3dFreeSlots.Add slotIdx
                d3dLiveCount <- d3dLiveCount - 1L
                match objVal with
                | ObjBuffer b -> EnvironmentBuffers.release b.Buf
                | ObjTexture2D t -> EnvironmentBuffers.release t.Buf
                | ObjSRV v | ObjRTV v | ObjDSV v ->
                    if v.ResourcePtr <> 0L then releaseD3dComPtr v.ResourcePtr |> ignore
                | ObjContext ctx ->
                    clearContextBindings ctx
                    match tryGetSlot ctx.DevicePtr with
                    | Some { Obj = ObjDevice d } when d.ImmediateContextPtr = self ->
                        d.ImmediateContextPtr <- 0L
                    | _ -> ()
                | ObjDevice d ->
                    // If an unhanded-out immediate context still exists with refcount 0, free it
                    if d.ImmediateContextPtr <> 0L then
                        match tryGetSlot d.ImmediateContextPtr with
                        | Some cs when cs.RefCount <= 0 ->
                            cs.RefCount <- 1
                            releaseD3dComPtr d.ImmediateContextPtr |> ignore
                        | _ -> ()
                | _ -> ()
                0u

and private replaceRef (curPtr: int64) (newPtr: int64) : int64 =
    if curPtr = newPtr then curPtr
    else
        if newPtr <> 0L then addRefD3dComPtr newPtr |> ignore
        if curPtr <> 0L then releaseD3dComPtr curPtr |> ignore
        newPtr

and private clearRefArray (arr: int64[]) : unit =
    for i in 0 .. arr.Length - 1 do
        if arr.[i] <> 0L then
            releaseD3dComPtr arr.[i] |> ignore
            arr.[i] <- 0L

and private clearContextBindings (ctx: ContextState) : unit =
    ctx.VS <- replaceRef ctx.VS 0L
    ctx.PS <- replaceRef ctx.PS 0L
    ctx.InputLayout <- replaceRef ctx.InputLayout 0L
    clearRefArray ctx.VertexBufs
    for i in 0 .. ctx.VertexStrides.Length - 1 do
        ctx.VertexStrides.[i] <- 0
        ctx.VertexOffsets.[i] <- 0
    ctx.IndexBuf <- replaceRef ctx.IndexBuf 0L
    ctx.IndexFormat <- DXGI_FORMAT_UNKNOWN
    ctx.IndexOffset <- 0
    ctx.Topology <- 0
    clearRefArray ctx.VSCBs
    clearRefArray ctx.PSCBs
    clearRefArray ctx.VSSRVs
    clearRefArray ctx.PSSRVs
    clearRefArray ctx.VSSamplers
    clearRefArray ctx.PSSamplers
    clearRefArray ctx.RTVs
    ctx.DSV <- replaceRef ctx.DSV 0L
    ctx.BlendState <- replaceRef ctx.BlendState 0L
    ctx.BlendR <- 1.0; ctx.BlendG <- 1.0; ctx.BlendB <- 1.0; ctx.BlendA <- 1.0
    ctx.SampleMask <- 0xFFFFFFFFu
    ctx.DepthStencilState <- replaceRef ctx.DepthStencilState 0L
    ctx.StencilRef <- 0u
    ctx.RasterizerState <- replaceRef ctx.RasterizerState 0L
    ctx.HasViewport <- false
    ctx.Scissor <- { Left = 0; Top = 0; Right = 0; Bottom = 0 }

// ---- Vtable Pointers (initialized lazily) -----------------------------------

let mutable private vtblDevice = 0L
let mutable private vtblContext = 0L
let mutable private vtblBuffer = 0L
let mutable private vtblTexture2D = 0L
let mutable private vtblSRV = 0L
let mutable private vtblRTV = 0L
let mutable private vtblDSV = 0L
let mutable private vtblInputLayout = 0L
let mutable private vtblVertexShader = 0L
let mutable private vtblPixelShader = 0L
let mutable private vtblBlendState = 0L
let mutable private vtblDepthStencilState = 0L
let mutable private vtblRasterizerState = 0L
let mutable private vtblSamplerState = 0L

// ---- IUnknown & ID3D11DeviceChild Methods -----------------------------------

[<NativeCallable>]
let private d3dQueryInterface (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        write64 ppv 0L
        match tryGetSlot self with
        | None -> E_NOINTERFACE
        | Some s ->
            if s.Kind = KindDevice && (guidEquals riid IID_IDXGIDevice || guidEquals riid IID_IDXGIDevice1) then
                let dxgiDev = createDxgiDeviceForD3d self
                if dxgiDev = 0L then E_OUTOFMEMORY else write64 ppv dxgiDev; S_OK
            else
                let ok =
                    guidEquals riid IID_IUnknown
                    || (s.Kind <> KindDevice && guidEquals riid IID_ID3D11DeviceChild)
                    || match s.Kind with
                       | KindDevice -> guidEquals riid IID_ID3D11Device
                       | KindContext -> guidEquals riid IID_ID3D11DeviceContext
                       | KindBuffer -> guidEquals riid IID_ID3D11Buffer || guidEquals riid IID_ID3D11Resource
                       | KindTexture2D -> guidEquals riid IID_ID3D11Texture2D || guidEquals riid IID_ID3D11Resource || guidEquals riid IID_IDXGISurface
                       | KindSRV -> guidEquals riid IID_ID3D11ShaderResourceView || guidEquals riid IID_ID3D11View
                       | KindRTV -> guidEquals riid IID_ID3D11RenderTargetView || guidEquals riid IID_ID3D11View
                       | KindDSV -> guidEquals riid IID_ID3D11DepthStencilView || guidEquals riid IID_ID3D11View
                       | KindInputLayout -> guidEquals riid IID_ID3D11InputLayout
                       | KindVertexShader -> guidEquals riid IID_ID3D11VertexShader
                       | KindPixelShader -> guidEquals riid IID_ID3D11PixelShader
                       | KindBlendState -> guidEquals riid IID_ID3D11BlendState
                       | KindDepthStencilState -> guidEquals riid IID_ID3D11DepthStencilState
                       | KindRasterizerState -> guidEquals riid IID_ID3D11RasterizerState
                       | KindSamplerState -> guidEquals riid IID_ID3D11SamplerState
                       | _ -> false
                if ok then
                    s.RefCount <- s.RefCount + 1
                    write64 ppv self
                    S_OK
                else E_NOINTERFACE

[<NativeCallable>]
let private d3dAddRef (self: int64) : uint32 = addRefD3dComPtr self

[<NativeCallable>]
let private d3dRelease (self: int64) : uint32 = releaseD3dComPtr self

[<NativeCallable>]
let private d3dStubNotImpl (_self: int64) : int = E_NOTIMPL

[<NativeCallable>]
let private d3dStubVoid (_self: int64) : unit = ()

[<NativeCallable>]
let private d3dStubZero (_self: int64) : int = 0

[<NativeCallable>]
let private d3dStubOk (_self: int64) : int = S_OK

[<NativeCallable>]
let private childGetDevice (self: int64) (ppDevice: int64) : unit =
    if ppDevice <> 0L then
        let devPtr =
            match tryGetSlot self with
            | Some { Obj = ObjContext c } -> c.DevicePtr
            | Some { Obj = ObjBuffer b } -> b.DevicePtr
            | Some { Obj = ObjTexture2D t } -> t.DevicePtr
            | Some { Obj = ObjSRV v } | Some { Obj = ObjRTV v } | Some { Obj = ObjDSV v } -> v.DevicePtr
            | Some { Obj = ObjInputLayout x } -> x.DevicePtr
            | Some { Obj = ObjVertexShader x } | Some { Obj = ObjPixelShader x } -> x.DevicePtr
            | Some { Obj = ObjBlendState x } -> x.DevicePtr
            | Some { Obj = ObjDepthStencilState x } -> x.DevicePtr
            | Some { Obj = ObjRasterizerState x } -> x.DevicePtr
            | Some { Obj = ObjSamplerState x } -> x.DevicePtr
            | _ -> 0L
        if devPtr <> 0L then addRefD3dComPtr devPtr |> ignore
        write64 ppDevice devPtr

[<NativeCallable>]
let private childGetPrivateData (_self: int64) (_guid: int64) (pSz: int64) (_data: int64) : int =
    if pSz <> 0L then write32 pSz 0
    DXGI_ERROR_NOT_FOUND

[<NativeCallable>]
let private childSetPrivateData (_self: int64) (_guid: int64) (_sz: uint32) (_data: int64) : int = S_OK

[<NativeCallable>]
let private childSetPrivateDataInterface (_self: int64) (_guid: int64) (_unk: int64) : int = S_OK

// ---- Resource, View & State Object Methods ----------------------------------

[<NativeCallable>]
let private resGetType (self: int64) (pDim: int64) : unit =
    if pDim <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjBuffer _ } -> write32 pDim D3D11_RESOURCE_DIMENSION_BUFFER
        | Some { Obj = ObjTexture2D _ } -> write32 pDim D3D11_RESOURCE_DIMENSION_TEXTURE2D
        | _ -> write32 pDim 0

[<NativeCallable>]
let private bufGetDesc (self: int64) (pDesc: int64) : unit =
    if pDesc <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjBuffer b } ->
            write32 (pDesc + 0L) b.ByteWidth
            write32 (pDesc + 4L) b.Usage
            write32 (pDesc + 8L) b.BindFlags
            write32 (pDesc + 12L) b.CpuAccessFlags
            write32 (pDesc + 16L) b.MiscFlags
            write32 (pDesc + 20L) b.StructureByteStride
        | _ -> ()

[<NativeCallable>]
let private tex2dGetDesc (self: int64) (pDesc: int64) : unit =
    if pDesc <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjTexture2D t } ->
            write32 (pDesc + 0L) t.Width
            write32 (pDesc + 4L) t.Height
            write32 (pDesc + 8L) t.MipLevels
            write32 (pDesc + 12L) t.ArraySize
            write32 (pDesc + 16L) t.Format
            write32 (pDesc + 20L) t.SampleCount
            write32 (pDesc + 24L) t.SampleQuality
            write32 (pDesc + 28L) t.Usage
            write32 (pDesc + 32L) t.BindFlags
            write32 (pDesc + 36L) t.CpuAccessFlags
            write32 (pDesc + 40L) t.MiscFlags
        | _ -> ()

[<NativeCallable>]
let private viewGetResource (self: int64) (ppRes: int64) : unit =
    if ppRes <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjSRV v } | Some { Obj = ObjRTV v } | Some { Obj = ObjDSV v } ->
            if v.ResourcePtr <> 0L then addRefD3dComPtr v.ResourcePtr |> ignore
            write64 ppRes v.ResourcePtr
        | _ -> write64 ppRes 0L

[<NativeCallable>]
let private srvGetDesc (self: int64) (pDesc: int64) : unit =
    if pDesc <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjSRV v } ->
            zeroMem pDesc 24L
            write32 (pDesc + 0L) v.Format
            write32 (pDesc + 4L) v.ViewDimension
            write32 (pDesc + 8L) v.MipSlice
            write32 (pDesc + 12L) v.MipLevels
        | _ -> ()

[<NativeCallable>]
let private rtvGetDesc (self: int64) (pDesc: int64) : unit =
    if pDesc <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjRTV v } ->
            zeroMem pDesc 20L
            write32 (pDesc + 0L) v.Format
            write32 (pDesc + 4L) v.ViewDimension
            write32 (pDesc + 8L) v.MipSlice
        | _ -> ()

[<NativeCallable>]
let private dsvGetDesc (self: int64) (pDesc: int64) : unit =
    if pDesc <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjDSV v } ->
            zeroMem pDesc 24L
            write32 (pDesc + 0L) v.Format
            write32 (pDesc + 4L) v.ViewDimension
            write32 (pDesc + 8L) 0
            write32 (pDesc + 12L) v.MipSlice
        | _ -> ()

[<NativeCallable>]
let private blendGetDesc (self: int64) (pDesc: int64) : unit =
    if pDesc <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjBlendState b } ->
            zeroMem pDesc 264L
            write32 (pDesc + 0L) b.AlphaToCoverage
            write32 (pDesc + 4L) b.IndependentBlend
            let rt = pDesc + 8L
            write32 (rt + 0L) (if b.RT0.BlendEnable then 1 else 0)
            write32 (rt + 4L) b.RT0.SrcBlend
            write32 (rt + 8L) b.RT0.DestBlend
            write32 (rt + 12L) b.RT0.BlendOp
            write32 (rt + 16L) b.RT0.SrcBlendAlpha
            write32 (rt + 20L) b.RT0.DestBlendAlpha
            write32 (rt + 24L) b.RT0.BlendOpAlpha
            write8 (rt + 28L) b.RT0.WriteMask
        | _ -> ()

[<NativeCallable>]
let private dssGetDesc (self: int64) (pDesc: int64) : unit =
    if pDesc <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjDepthStencilState d } ->
            zeroMem pDesc 52L
            write32 (pDesc + 0L) (if d.Cfg.DepthEnable then 1 else 0)
            write32 (pDesc + 4L) (if d.Cfg.DepthWriteEnable then 1 else 0)
            write32 (pDesc + 8L) d.Cfg.DepthFunc
            write32 (pDesc + 12L) d.StencilEnable
            write8 (pDesc + 16L) d.StencilReadMask
            write8 (pDesc + 17L) d.StencilWriteMask
        | _ -> ()

[<NativeCallable>]
let private rsGetDesc (self: int64) (pDesc: int64) : unit =
    if pDesc <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjRasterizerState r } ->
            zeroMem pDesc 40L
            write32 (pDesc + 0L) r.FillMode
            write32 (pDesc + 4L) r.Cfg.CullMode
            write32 (pDesc + 8L) (if r.Cfg.FrontCCW then 1 else 0)
            write32 (pDesc + 24L) r.DepthClipEnable
            write32 (pDesc + 28L) (if r.Cfg.ScissorEnable then 1 else 0)
            write32 (pDesc + 32L) r.MultisampleEnable
            write32 (pDesc + 36L) r.AntialiasedLineEnable
        | _ -> ()

[<NativeCallable>]
let private samplerGetDesc (self: int64) (pDesc: int64) : unit =
    if pDesc <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjSamplerState s } ->
            zeroMem pDesc 52L
            write32 (pDesc + 0L) s.Filter
            write32 (pDesc + 4L) s.AddressU
            write32 (pDesc + 8L) s.AddressV
            write32 (pDesc + 12L) s.AddressW
            writeF32 (pDesc + 16L) s.MipLodBias
            write32 (pDesc + 20L) s.MaxAnisotropy
            write32 (pDesc + 24L) s.ComparisonFunc
            writeF32 (pDesc + 28L) s.BorderR
            writeF32 (pDesc + 32L) s.BorderG
            writeF32 (pDesc + 36L) s.BorderB
            writeF32 (pDesc + 40L) s.BorderA
            writeF32 (pDesc + 44L) s.MinLod
            writeF32 (pDesc + 48L) s.MaxLod
        | _ -> ()

// ---- SwapChain Backbuffer Texture2D Hook (called by Dxgi.fs) ----------------

let private createBackBufferTex2D (devPtr: int64) (w: int) (h: int) (fmt: int) (buf: BufRef) : int64 =
    let resId = nextResId
    nextResId <- nextResId + 1
    let rowPitch = w * dxgiFormatBytes fmt
    let texState : Texture2DState = {
        ResId = resId
        DevicePtr = devPtr
        Width = w
        Height = h
        MipLevels = 1
        ArraySize = 1
        Format = fmt
        SampleCount = 1
        SampleQuality = 0
        Usage = D3D11_USAGE_DEFAULT
        BindFlags = 0x20 // D3D11_BIND_RENDER_TARGET
        CpuAccessFlags = 0
        MiscFlags = 0
        RowPitch = rowPitch
        Buf = buf
        Mapped = false
    }
    recordCmd (RCmdCreateTexture (resId, w, h, fmt))
    allocD3dObj vtblTexture2D KindTexture2D (ObjTexture2D texState)

// ---- ID3D11Device Methods ---------------------------------------------------

[<NativeCallable>]
let private devCreateBuffer (self: int64) (pDesc: int64) (pInitData: int64) (ppBuf: int64) : int =
    if pDesc = 0L then E_INVALIDARG
    else
        if ppBuf <> 0L then write64 ppBuf 0L
        let byteW = read32 (pDesc + 0L)
        let usage = read32 (pDesc + 4L)
        let bindFlags = read32 (pDesc + 8L)
        let cpuAccess = read32 (pDesc + 12L)
        let miscFlags = read32 (pDesc + 16L)
        let stride = read32 (pDesc + 20L)
        if byteW <= 0 || byteW > 268435456 then E_INVALIDARG
        elif ppBuf = 0L then S_FALSE
        else
            match EnvironmentBuffers.allocRaw (int64 byteW) with
            | None -> E_OUTOFMEMORY
            | Some buf ->
                let dstAddr = EnvironmentBuffers.addr buf
                if pInitData <> 0L then
                    let srcPtr = read64 (pInitData + 0L)
                    if srcPtr <> 0L then copyMem dstAddr srcPtr (int64 byteW)
                let resId = nextResId
                nextResId <- nextResId + 1
                let st : BufferState = {
                    ResId = resId; DevicePtr = self; ByteWidth = byteW; Usage = usage
                    BindFlags = bindFlags; CpuAccessFlags = cpuAccess; MiscFlags = miscFlags
                    StructureByteStride = stride; Buf = buf; Mapped = false
                }
                let ptr = allocD3dObj vtblBuffer KindBuffer (ObjBuffer st)
                if ptr = 0L then
                    EnvironmentBuffers.release buf
                    E_OUTOFMEMORY
                else
                    recordCmd (RCmdCreateBuffer (resId, byteW, bindFlags))
                    write64 ppBuf ptr
                    S_OK

[<NativeCallable>]
let private devCreateTexture2D (self: int64) (pDesc: int64) (pInitData: int64) (ppTex: int64) : int =
    if pDesc = 0L then E_INVALIDARG
    else
        if ppTex <> 0L then write64 ppTex 0L
        let w = read32 (pDesc + 0L)
        let h = read32 (pDesc + 4L)
        let mips = let m = read32 (pDesc + 8L) in if m > 0 then m else 1
        let arrSz = let a = read32 (pDesc + 12L) in if a > 0 then a else 1
        let fmt = read32 (pDesc + 16L)
        let sampleCnt = let sc = read32 (pDesc + 20L) in if sc > 0 then sc else 1
        let sampleQual = read32 (pDesc + 24L)
        let usage = read32 (pDesc + 28L)
        let bindFlags = read32 (pDesc + 32L)
        let cpuAccess = read32 (pDesc + 36L)
        let miscFlags = read32 (pDesc + 40L)
        if w <= 0 || h <= 0 || w > 16384 || h > 16384 then E_INVALIDARG
        elif ppTex = 0L then S_FALSE
        else
            let bpp = dxgiFormatBytes fmt
            let rowPitch = w * bpp
            let totalBytes = int64 rowPitch * int64 h
            match EnvironmentBuffers.allocRaw totalBytes with
            | None -> E_OUTOFMEMORY
            | Some buf ->
                let dstAddr = EnvironmentBuffers.addr buf
                if pInitData <> 0L then
                    let srcPtr = read64 (pInitData + 0L)
                    let srcPitch = let sp = read32 (pInitData + 8L) in if sp > 0 then sp else rowPitch
                    if srcPtr <> 0L then
                        let copyRow = if srcPitch < rowPitch then srcPitch else rowPitch
                        for y in 0 .. h - 1 do
                            copyMem (dstAddr + int64 y * int64 rowPitch) (srcPtr + int64 y * int64 srcPitch) (int64 copyRow)
                let resId = nextResId
                nextResId <- nextResId + 1
                let st : Texture2DState = {
                    ResId = resId; DevicePtr = self; Width = w; Height = h
                    MipLevels = mips; ArraySize = arrSz; Format = fmt
                    SampleCount = sampleCnt; SampleQuality = sampleQual
                    Usage = usage; BindFlags = bindFlags; CpuAccessFlags = cpuAccess
                    MiscFlags = miscFlags; RowPitch = rowPitch; Buf = buf; Mapped = false
                }
                let ptr = allocD3dObj vtblTexture2D KindTexture2D (ObjTexture2D st)
                if ptr = 0L then
                    EnvironmentBuffers.release buf
                    E_OUTOFMEMORY
                else
                    recordCmd (RCmdCreateTexture (resId, w, h, fmt))
                    write64 ppTex ptr
                    S_OK

[<NativeCallable>]
let private devCreateSRV (self: int64) (pRes: int64) (pDesc: int64) (ppSRV: int64) : int =
    if pRes = 0L then E_INVALIDARG
    else
        if ppSRV <> 0L then write64 ppSRV 0L
        match tryGetSlot pRes with
        | Some { Obj = ObjTexture2D t } ->
            if ppSRV = 0L then S_FALSE
            else
                let fmt = if pDesc <> 0L && read32 pDesc <> 0 then read32 pDesc else t.Format
                let dim = if pDesc <> 0L && read32 (pDesc + 4L) <> 0 then read32 (pDesc + 4L) else 4 // TEXTURE2D
                let mip0 = if pDesc <> 0L then read32 (pDesc + 8L) else 0
                let mips = if pDesc <> 0L && read32 (pDesc + 12L) <> 0 then read32 (pDesc + 12L) else t.MipLevels
                addRefD3dComPtr pRes |> ignore
                let ptr = allocD3dObj vtblSRV KindSRV (ObjSRV { DevicePtr = self; ResourcePtr = pRes; Format = fmt; ViewDimension = dim; MipSlice = mip0; MipLevels = mips })
                if ptr = 0L then releaseD3dComPtr pRes |> ignore; E_OUTOFMEMORY
                else write64 ppSRV ptr; S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private devCreateRTV (self: int64) (pRes: int64) (pDesc: int64) (ppRTV: int64) : int =
    if pRes = 0L then E_INVALIDARG
    else
        if ppRTV <> 0L then write64 ppRTV 0L
        match tryGetSlot pRes with
        | Some { Obj = ObjTexture2D t } ->
            if ppRTV = 0L then S_FALSE
            else
                let fmt = if pDesc <> 0L && read32 pDesc <> 0 then read32 pDesc else t.Format
                let dim = if pDesc <> 0L && read32 (pDesc + 4L) <> 0 then read32 (pDesc + 4L) else 4 // TEXTURE2D
                let mip0 = if pDesc <> 0L then read32 (pDesc + 8L) else 0
                addRefD3dComPtr pRes |> ignore
                let ptr = allocD3dObj vtblRTV KindRTV (ObjRTV { DevicePtr = self; ResourcePtr = pRes; Format = fmt; ViewDimension = dim; MipSlice = mip0; MipLevels = 1 })
                if ptr = 0L then releaseD3dComPtr pRes |> ignore; E_OUTOFMEMORY
                else write64 ppRTV ptr; S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private devCreateDSV (self: int64) (pRes: int64) (pDesc: int64) (ppDSV: int64) : int =
    if pRes = 0L then E_INVALIDARG
    else
        if ppDSV <> 0L then write64 ppDSV 0L
        match tryGetSlot pRes with
        | Some { Obj = ObjTexture2D t } ->
            if ppDSV = 0L then S_FALSE
            else
                let fmt = if pDesc <> 0L && read32 pDesc <> 0 then read32 pDesc else t.Format
                let dim = if pDesc <> 0L && read32 (pDesc + 4L) <> 0 then read32 (pDesc + 4L) else 3 // TEXTURE2D
                let mip0 = if pDesc <> 0L then read32 (pDesc + 12L) else 0
                addRefD3dComPtr pRes |> ignore
                let ptr = allocD3dObj vtblDSV KindDSV (ObjDSV { DevicePtr = self; ResourcePtr = pRes; Format = fmt; ViewDimension = dim; MipSlice = mip0; MipLevels = 1 })
                if ptr = 0L then releaseD3dComPtr pRes |> ignore; E_OUTOFMEMORY
                else write64 ppDSV ptr; S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private devCreateInputLayout (self: int64) (pElems: int64) (numElems: uint32)
                                 (pBytecode: int64) (bytecodeLen: int64) (ppLayout: int64) : int =
    if pElems = 0L || numElems = 0u || pBytecode = 0L || bytecodeLen <= 0L then E_INVALIDARG
    else
        if ppLayout <> 0L then write64 ppLayout 0L
        let bytes = readNativeBytes pBytecode (int bytecodeLen)
        match parseSignatures bytes with
        | Error _ -> E_INVALIDARG
        | Ok (inSigs, _) ->
            if ppLayout = 0L then S_FALSE
            else
                let slotOffsets = Array.zeroCreate<int> 16
                let out = ResizeArray<InputElem>()
                let count = int numElems
                for i in 0 .. count - 1 do
                    let p = pElems + int64 i * 32L
                    let semName = readAsciiString (read64 (p + 0L)) 128
                    let semIdx = read32 (p + 8L)
                    let fmt = read32 (p + 12L)
                    let inSlot = read32 (p + 16L)
                    let rawOff = read32 (p + 20L)
                    let slotClass = read32 (p + 24L)
                    let stepRate = read32 (p + 28L)
                    let byteOff =
                        if rawOff = D3D11_APPEND_ALIGNED_ELEMENT then
                            if inSlot >= 0 && inSlot < 16 then slotOffsets.[inSlot] else 0
                        else rawOff
                    if inSlot >= 0 && inSlot < 16 then
                        slotOffsets.[inSlot] <- byteOff + dxgiFormatBytes fmt
                    // Match against VS input signature
                    let mutable reg = -1
                    for s in inSigs do
                        if reg < 0 && s.Index = semIdx && asciiEqIgnoreCase s.Name semName then
                            reg <- s.Register
                    if reg >= 0 then
                        out.Add {
                            ShaderLocation = reg
                            InputSlot = inSlot
                            Format = fmt
                            ByteOffset = byteOff
                            PerInstance = (slotClass = 1)
                            StepRate = stepRate
                        }
                let ptr = allocD3dObj vtblInputLayout KindInputLayout (ObjInputLayout { DevicePtr = self; Elements = out.ToArray() })
                if ptr = 0L then E_OUTOFMEMORY else write64 ppLayout ptr; S_OK

[<NativeCallable>]
let private devCreateVertexShader (self: int64) (pBytecode: int64) (bytecodeLen: int64) (_pLinkage: int64) (ppVS: int64) : int =
    if pBytecode = 0L || bytecodeLen <= 0L then E_INVALIDARG
    else
        if ppVS <> 0L then write64 ppVS 0L
        let bytes = readNativeBytes pBytecode (int bytecodeLen)
        match decode bytes with
        | Error _ -> E_INVALIDARG
        | Ok decoded ->
            if decoded.Kernel.Stage <> Stage.Vertex then E_INVALIDARG
            else
                match compileKernel decoded.Kernel with
                | Error _ -> E_INVALIDARG
                | Ok compiled ->
                    if ppVS = 0L then S_FALSE
                    else
                        let sid = nextShaderId
                        nextShaderId <- nextShaderId + 1
                        let ptr = allocD3dObj vtblVertexShader KindVertexShader (ObjVertexShader { ShaderId = sid; DevicePtr = self; Decoded = decoded; Compiled = compiled })
                        if ptr = 0L then E_OUTOFMEMORY
                        else
                            recordCmd (RCmdCreateShader (sid, decoded.Kernel))
                            write64 ppVS ptr
                            S_OK

[<NativeCallable>]
let private devCreatePixelShader (self: int64) (pBytecode: int64) (bytecodeLen: int64) (_pLinkage: int64) (ppPS: int64) : int =
    if pBytecode = 0L || bytecodeLen <= 0L then E_INVALIDARG
    else
        if ppPS <> 0L then write64 ppPS 0L
        let bytes = readNativeBytes pBytecode (int bytecodeLen)
        match decode bytes with
        | Error _ -> E_INVALIDARG
        | Ok decoded ->
            if decoded.Kernel.Stage <> Stage.Fragment then E_INVALIDARG
            else
                match compileKernel decoded.Kernel with
                | Error _ -> E_INVALIDARG
                | Ok compiled ->
                    if ppPS = 0L then S_FALSE
                    else
                        let sid = nextShaderId
                        nextShaderId <- nextShaderId + 1
                        let ptr = allocD3dObj vtblPixelShader KindPixelShader (ObjPixelShader { ShaderId = sid; DevicePtr = self; Decoded = decoded; Compiled = compiled })
                        if ptr = 0L then E_OUTOFMEMORY
                        else
                            recordCmd (RCmdCreateShader (sid, decoded.Kernel))
                            write64 ppPS ptr
                            S_OK

[<NativeCallable>]
let private devCreateBlendState (self: int64) (pDesc: int64) (ppState: int64) : int =
    if pDesc = 0L then E_INVALIDARG
    else
        if ppState <> 0L then write64 ppState 0L
        if ppState = 0L then S_FALSE
        else
            let a2c = read32 (pDesc + 0L)
            let indep = read32 (pDesc + 4L)
            let rt = pDesc + 8L
            let cfg : BlendRtCfg = {
                BlendEnable = read32 (rt + 0L) <> 0
                SrcBlend = let v = read32 (rt + 4L) in if v <> 0 then v else 2
                DestBlend = let v = read32 (rt + 8L) in if v <> 0 then v else 1
                BlendOp = let v = read32 (rt + 12L) in if v <> 0 then v else 1
                SrcBlendAlpha = let v = read32 (rt + 16L) in if v <> 0 then v else 2
                DestBlendAlpha = let v = read32 (rt + 20L) in if v <> 0 then v else 1
                BlendOpAlpha = let v = read32 (rt + 24L) in if v <> 0 then v else 1
                WriteMask = readU8 (rt + 28L)
            }
            let ptr = allocD3dObj vtblBlendState KindBlendState (ObjBlendState { DevicePtr = self; AlphaToCoverage = a2c; IndependentBlend = indep; RT0 = cfg })
            if ptr = 0L then E_OUTOFMEMORY else write64 ppState ptr; S_OK

[<NativeCallable>]
let private devCreateDepthStencilState (self: int64) (pDesc: int64) (ppState: int64) : int =
    if pDesc = 0L then E_INVALIDARG
    else
        if ppState <> 0L then write64 ppState 0L
        if ppState = 0L then S_FALSE
        else
            let cfg : DepthStencilCfg = {
                DepthEnable = read32 (pDesc + 0L) <> 0
                DepthWriteEnable = read32 (pDesc + 4L) <> 0
                DepthFunc = let f = read32 (pDesc + 8L) in if f >= 1 && f <= 8 then f else 2
            }
            let stEn = read32 (pDesc + 12L)
            let stRd = readU8 (pDesc + 16L)
            let stWr = readU8 (pDesc + 17L)
            let ptr = allocD3dObj vtblDepthStencilState KindDepthStencilState (ObjDepthStencilState { DevicePtr = self; Cfg = cfg; StencilEnable = stEn; StencilReadMask = stRd; StencilWriteMask = stWr })
            if ptr = 0L then E_OUTOFMEMORY else write64 ppState ptr; S_OK

[<NativeCallable>]
let private devCreateRasterizerState (self: int64) (pDesc: int64) (ppState: int64) : int =
    if pDesc = 0L then E_INVALIDARG
    else
        if ppState <> 0L then write64 ppState 0L
        if ppState = 0L then S_FALSE
        else
            let fillMode = let f = read32 (pDesc + 0L) in if f <> 0 then f else 3
            let cull = let c = read32 (pDesc + 4L) in if c >= 1 && c <= 3 then c else 3
            let frontCCW = read32 (pDesc + 8L) <> 0
            let depthClip = read32 (pDesc + 24L)
            let scissorEn = read32 (pDesc + 28L) <> 0
            let msaa = read32 (pDesc + 32L)
            let aaLine = read32 (pDesc + 36L)
            let cfg : RasterizerCfg = { CullMode = cull; FrontCCW = frontCCW; ScissorEnable = scissorEn }
            let ptr = allocD3dObj vtblRasterizerState KindRasterizerState (ObjRasterizerState { DevicePtr = self; FillMode = fillMode; Cfg = cfg; DepthClipEnable = depthClip; MultisampleEnable = msaa; AntialiasedLineEnable = aaLine })
            if ptr = 0L then E_OUTOFMEMORY else write64 ppState ptr; S_OK

[<NativeCallable>]
let private devCreateSamplerState (self: int64) (pDesc: int64) (ppState: int64) : int =
    if pDesc = 0L then E_INVALIDARG
    else
        if ppState <> 0L then write64 ppState 0L
        if ppState = 0L then S_FALSE
        else
            let filter = read32 (pDesc + 0L)
            let addrU = let a = read32 (pDesc + 4L) in if a >= 1 && a <= 5 then a else 3
            let addrV = let a = read32 (pDesc + 8L) in if a >= 1 && a <= 5 then a else 3
            let addrW = let a = read32 (pDesc + 12L) in if a >= 1 && a <= 5 then a else 3
            let bias = readF32 (pDesc + 16L)
            let maxAniso = read32 (pDesc + 20L)
            let comp = read32 (pDesc + 24L)
            let br = readF32 (pDesc + 28L)
            let bg = readF32 (pDesc + 32L)
            let bb = readF32 (pDesc + 36L)
            let ba = readF32 (pDesc + 40L)
            let minLod = readF32 (pDesc + 44L)
            let maxLod = readF32 (pDesc + 48L)
            // D3D11_FILTER_MIN_MAG_MIP_LINEAR = 0x15, MIN_MAG_LINEAR_MIP_POINT = 0x14, ANISOTROPIC = 0x55
            let isLinear = (filter &&& 0x14) <> 0
            let cfg : SamplerCfg = {
                LinearFilter = isLinear
                AddressU = addrU
                AddressV = addrV
                BorderR = br; BorderG = bg; BorderB = bb; BorderA = ba
                MipLodBias = bias
            }
            let st : SamplerStateObj = {
                DevicePtr = self; Filter = filter; AddressU = addrU; AddressV = addrV; AddressW = addrW
                MipLodBias = bias; MaxAnisotropy = maxAniso; ComparisonFunc = comp
                BorderR = br; BorderG = bg; BorderB = bb; BorderA = ba
                MinLod = minLod; MaxLod = maxLod; Cfg = cfg
            }
            let ptr = allocD3dObj vtblSamplerState KindSamplerState (ObjSamplerState st)
            if ptr = 0L then E_OUTOFMEMORY else write64 ppState ptr; S_OK

[<NativeCallable>]
let private devCheckFormatSupport (_self: int64) (_fmt: int) (pSupport: int64) : int =
    if pSupport = 0L then E_INVALIDARG
    else
        // Buffer | Texture2D | ShaderSample | RenderTarget | DepthStencil | Blendable | Display
        write32 pSupport 0x00037F3F
        S_OK

[<NativeCallable>]
let private devCheckMsaa (_self: int64) (_fmt: int) (sampleCount: uint32) (pNumLevels: int64) : int =
    if pNumLevels = 0L then E_INVALIDARG
    else
        write32 pNumLevels (if sampleCount = 1u then 1 else 0)
        S_OK

[<NativeCallable>]
let private devGetFeatureLevel (self: int64) : int =
    match tryGetSlot self with
    | Some { Obj = ObjDevice d } -> d.FeatureLevel
    | _ -> D3D_FEATURE_LEVEL_11_0

[<NativeCallable>]
let private devGetCreationFlags (self: int64) : uint32 =
    match tryGetSlot self with
    | Some { Obj = ObjDevice d } -> d.CreationFlags
    | _ -> 0u

[<NativeCallable>]
let private devGetDeviceRemovedReason (_self: int64) : int = S_OK

let private makeFreshContext (devPtr: int64) : int64 =
    let ctx : ContextState = {
        DevicePtr = devPtr
        VS = 0L; PS = 0L; InputLayout = 0L
        VertexBufs = Array.zeroCreate<int64> 16
        VertexStrides = Array.zeroCreate<int> 16
        VertexOffsets = Array.zeroCreate<int> 16
        IndexBuf = 0L; IndexFormat = DXGI_FORMAT_UNKNOWN; IndexOffset = 0
        Topology = D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST
        VSCBs = Array.zeroCreate<int64> 14
        PSCBs = Array.zeroCreate<int64> 14
        VSSRVs = Array.zeroCreate<int64> 16
        PSSRVs = Array.zeroCreate<int64> 16
        VSSamplers = Array.zeroCreate<int64> 16
        PSSamplers = Array.zeroCreate<int64> 16
        RTVs = Array.zeroCreate<int64> 8
        DSV = 0L
        BlendState = 0L
        BlendR = 1.0; BlendG = 1.0; BlendB = 1.0; BlendA = 1.0
        SampleMask = 0xFFFFFFFFu
        DepthStencilState = 0L
        StencilRef = 0u
        RasterizerState = 0L
        Viewport = { TopLeftX = 0.0; TopLeftY = 0.0; Width = 0.0; Height = 0.0; MinDepth = 0.0; MaxDepth = 1.0 }
        HasViewport = false
        Scissor = { Left = 0; Top = 0; Right = 0; Bottom = 0 }
    }
    allocD3dObj vtblContext KindContext (ObjContext ctx)

[<NativeCallable>]
let private devGetImmediateContext (self: int64) (ppCtx: int64) : unit =
    if ppCtx <> 0L then
        write64 ppCtx 0L
        match tryGetSlot self with
        | Some { Obj = ObjDevice d } ->
            if d.ImmediateContextPtr = 0L then
                d.ImmediateContextPtr <- makeFreshContext self
                if d.ImmediateContextPtr <> 0L then write64 ppCtx d.ImmediateContextPtr
            else
                addRefD3dComPtr d.ImmediateContextPtr |> ignore
                write64 ppCtx d.ImmediateContextPtr
        | _ -> ()

[<NativeCallable>]
let private devSetExceptionMode (self: int64) (flags: uint32) : int =
    match tryGetSlot self with
    | Some { Obj = ObjDevice d } -> d.ExceptionMode <- flags; S_OK
    | _ -> E_INVALIDARG

[<NativeCallable>]
let private devGetExceptionMode (self: int64) : uint32 =
    match tryGetSlot self with
    | Some { Obj = ObjDevice d } -> d.ExceptionMode
    | _ -> 0u

// ---- ID3D11DeviceContext State Binding Methods ------------------------------

let private bindArray (dst: int64[]) (startSlot: uint32) (num: uint32) (ppArr: int64) : unit =
    let s0 = int startSlot
    let count = int num
    for i in 0 .. count - 1 do
        let slot = s0 + i
        if slot >= 0 && slot < dst.Length then
            let ptr = if ppArr <> 0L then read64 (ppArr + int64 i * 8L) else 0L
            dst.[slot] <- replaceRef dst.[slot] ptr

let private getArray (src: int64[]) (startSlot: uint32) (num: uint32) (ppOut: int64) : unit =
    if ppOut <> 0L then
        let s0 = int startSlot
        let count = int num
        for i in 0 .. count - 1 do
            let slot = s0 + i
            let ptr = if slot >= 0 && slot < src.Length then src.[slot] else 0L
            if ptr <> 0L then addRefD3dComPtr ptr |> ignore
            write64 (ppOut + int64 i * 8L) ptr

[<NativeCallable>]
let private ctxVSSetConstantBuffers (self: int64) (startSlot: uint32) (num: uint32) (ppBufs: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> bindArray c.VSCBs startSlot num ppBufs | _ -> ()

[<NativeCallable>]
let private ctxPSSetShaderResources (self: int64) (startSlot: uint32) (num: uint32) (ppViews: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> bindArray c.PSSRVs startSlot num ppViews | _ -> ()

[<NativeCallable>]
let private ctxPSSetShader (self: int64) (psPtr: int64) (_ppCls: int64) (_numCls: uint32) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> c.PS <- replaceRef c.PS psPtr | _ -> ()

[<NativeCallable>]
let private ctxPSSetSamplers (self: int64) (startSlot: uint32) (num: uint32) (ppSamps: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> bindArray c.PSSamplers startSlot num ppSamps | _ -> ()

[<NativeCallable>]
let private ctxVSSetShader (self: int64) (vsPtr: int64) (_ppCls: int64) (_numCls: uint32) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> c.VS <- replaceRef c.VS vsPtr | _ -> ()

[<NativeCallable>]
let private ctxPSSetConstantBuffers (self: int64) (startSlot: uint32) (num: uint32) (ppBufs: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> bindArray c.PSCBs startSlot num ppBufs | _ -> ()

[<NativeCallable>]
let private ctxIASetInputLayout (self: int64) (ilPtr: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> c.InputLayout <- replaceRef c.InputLayout ilPtr | _ -> ()

[<NativeCallable>]
let private ctxIASetVertexBuffers (self: int64) (startSlot: uint32) (num: uint32)
                                  (ppBufs: int64) (pStrides: int64) (pOffsets: int64) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        let s0 = int startSlot
        let count = int num
        for i in 0 .. count - 1 do
            let slot = s0 + i
            if slot >= 0 && slot < c.VertexBufs.Length then
                let ptr = if ppBufs <> 0L then read64 (ppBufs + int64 i * 8L) else 0L
                c.VertexBufs.[slot] <- replaceRef c.VertexBufs.[slot] ptr
                c.VertexStrides.[slot] <- if pStrides <> 0L then read32 (pStrides + int64 i * 4L) else 0
                c.VertexOffsets.[slot] <- if pOffsets <> 0L then read32 (pOffsets + int64 i * 4L) else 0
    | _ -> ()

[<NativeCallable>]
let private ctxIASetIndexBuffer (self: int64) (ibPtr: int64) (fmt: int) (offset: uint32) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        c.IndexBuf <- replaceRef c.IndexBuf ibPtr
        c.IndexFormat <- fmt
        c.IndexOffset <- int offset
    | _ -> ()

[<NativeCallable>]
let private ctxIASetPrimitiveTopology (self: int64) (topo: int) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> c.Topology <- topo | _ -> ()

[<NativeCallable>]
let private ctxVSSetShaderResources (self: int64) (startSlot: uint32) (num: uint32) (ppViews: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> bindArray c.VSSRVs startSlot num ppViews | _ -> ()

[<NativeCallable>]
let private ctxVSSetSamplers (self: int64) (startSlot: uint32) (num: uint32) (ppSamps: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> bindArray c.VSSamplers startSlot num ppSamps | _ -> ()

[<NativeCallable>]
let private ctxOMSetRenderTargets (self: int64) (numViews: uint32) (ppRTVs: int64) (pDSV: int64) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        let n = int numViews
        for i in 0 .. c.RTVs.Length - 1 do
            let ptr = if i < n && ppRTVs <> 0L then read64 (ppRTVs + int64 i * 8L) else 0L
            c.RTVs.[i] <- replaceRef c.RTVs.[i] ptr
        c.DSV <- replaceRef c.DSV pDSV
    | _ -> ()

[<NativeCallable>]
let private ctxOMSetBlendState (self: int64) (bsPtr: int64) (pBlendFactor: int64) (sampleMask: uint32) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        c.BlendState <- replaceRef c.BlendState bsPtr
        if pBlendFactor <> 0L then
            c.BlendR <- readF32 pBlendFactor
            c.BlendG <- readF32 (pBlendFactor + 4L)
            c.BlendB <- readF32 (pBlendFactor + 8L)
            c.BlendA <- readF32 (pBlendFactor + 12L)
        else
            c.BlendR <- 1.0; c.BlendG <- 1.0; c.BlendB <- 1.0; c.BlendA <- 1.0
        c.SampleMask <- sampleMask
    | _ -> ()

[<NativeCallable>]
let private ctxOMSetDepthStencilState (self: int64) (dssPtr: int64) (stencilRef: uint32) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        c.DepthStencilState <- replaceRef c.DepthStencilState dssPtr
        c.StencilRef <- stencilRef
    | _ -> ()

[<NativeCallable>]
let private ctxRSSetState (self: int64) (rsPtr: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> c.RasterizerState <- replaceRef c.RasterizerState rsPtr | _ -> ()

[<NativeCallable>]
let private ctxRSSetViewports (self: int64) (numVps: uint32) (pVps: int64) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        if numVps > 0u && pVps <> 0L then
            c.Viewport <- {
                TopLeftX = readF32 (pVps + 0L)
                TopLeftY = readF32 (pVps + 4L)
                Width = readF32 (pVps + 8L)
                Height = readF32 (pVps + 12L)
                MinDepth = readF32 (pVps + 16L)
                MaxDepth = readF32 (pVps + 20L)
            }
            c.HasViewport <- true
        else
            c.HasViewport <- false
    | _ -> ()

[<NativeCallable>]
let private ctxRSSetScissorRects (self: int64) (numRects: uint32) (pRects: int64) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        if numRects > 0u && pRects <> 0L then
            c.Scissor <- {
                Left = read32 (pRects + 0L)
                Top = read32 (pRects + 4L)
                Right = read32 (pRects + 8L)
                Bottom = read32 (pRects + 12L)
            }
    | _ -> ()

// ---- Map / Unmap / UpdateSubresource / CopyResource / Clears ----------------

[<NativeCallable>]
let private ctxMap (_self: int64) (pRes: int64) (_subres: uint32) (_mapType: int) (_mapFlags: uint32) (pMapped: int64) : int =
    if pRes = 0L || pMapped = 0L then E_INVALIDARG
    else
        match tryGetSlot pRes with
        | Some { Obj = ObjBuffer b } ->
            let ptr = EnvironmentBuffers.addr b.Buf
            if ptr = 0L then E_FAIL
            else
                b.Mapped <- true
                write64 (pMapped + 0L) ptr
                write32 (pMapped + 8L) b.ByteWidth
                write32 (pMapped + 12L) b.ByteWidth
                S_OK
        | Some { Obj = ObjTexture2D t } ->
            let ptr = EnvironmentBuffers.addr t.Buf
            if ptr = 0L then E_FAIL
            else
                t.Mapped <- true
                write64 (pMapped + 0L) ptr
                write32 (pMapped + 8L) t.RowPitch
                write32 (pMapped + 12L) (t.RowPitch * t.Height)
                S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private ctxUnmap (_self: int64) (pRes: int64) (_subres: uint32) : unit =
    match tryGetSlot pRes with
    | Some { Obj = ObjBuffer b } -> b.Mapped <- false
    | Some { Obj = ObjTexture2D t } -> t.Mapped <- false
    | _ -> ()

[<NativeCallable>]
let private ctxUpdateSubresource (_self: int64) (pDstRes: int64) (_dstSub: uint32) (pDstBox: int64)
                                 (pSrcData: int64) (srcRowPitch: uint32) (_srcDepthPitch: uint32) : unit =
    if pDstRes <> 0L && pSrcData <> 0L then
        match tryGetSlot pDstRes with
        | Some { Obj = ObjBuffer b } ->
            let dstBase = EnvironmentBuffers.addr b.Buf
            if dstBase <> 0L then
                let x0 = if pDstBox <> 0L then read32 (pDstBox + 0L) else 0
                let x1 = if pDstBox <> 0L then read32 (pDstBox + 12L) else b.ByteWidth
                let lo = max 0 x0
                let hi = min b.ByteWidth x1
                if hi > lo then copyMem (dstBase + int64 lo) pSrcData (int64 (hi - lo))
        | Some { Obj = ObjTexture2D t } ->
            let dstBase = EnvironmentBuffers.addr t.Buf
            if dstBase <> 0L then
                let bpp = dxgiFormatBytes t.Format
                let x0 = if pDstBox <> 0L then max 0 (read32 (pDstBox + 0L)) else 0
                let y0 = if pDstBox <> 0L then max 0 (read32 (pDstBox + 4L)) else 0
                let x1 = if pDstBox <> 0L then min t.Width (read32 (pDstBox + 12L)) else t.Width
                let y1 = if pDstBox <> 0L then min t.Height (read32 (pDstBox + 16L)) else t.Height
                let copyW = (x1 - x0) * bpp
                let srcPitch = if srcRowPitch > 0u then int srcRowPitch else copyW
                if copyW > 0 && y1 > y0 then
                    for row in 0 .. (y1 - y0) - 1 do
                        let dstOff = int64 (y0 + row) * int64 t.RowPitch + int64 x0 * int64 bpp
                        let srcOff = int64 row * int64 srcPitch
                        copyMem (dstBase + dstOff) (pSrcData + srcOff) (int64 copyW)
        | _ -> ()

[<NativeCallable>]
let private ctxCopyResource (_self: int64) (pDstRes: int64) (pSrcRes: int64) : unit =
    if pDstRes <> 0L && pSrcRes <> 0L && pDstRes <> pSrcRes then
        match tryGetSlot pDstRes, tryGetSlot pSrcRes with
        | Some { Obj = ObjBuffer d }, Some { Obj = ObjBuffer s } ->
            let n = min d.ByteWidth s.ByteWidth
            let da, sa = EnvironmentBuffers.addr d.Buf, EnvironmentBuffers.addr s.Buf
            if da <> 0L && sa <> 0L && n > 0 then
                copyMem da sa (int64 n)
                recordCmd (RCmdCopyResource (d.ResId, s.ResId))
        | Some { Obj = ObjTexture2D d }, Some { Obj = ObjTexture2D s } ->
            let da, sa = EnvironmentBuffers.addr d.Buf, EnvironmentBuffers.addr s.Buf
            if da <> 0L && sa <> 0L then
                let h = min d.Height s.Height
                let rowBytes = min d.RowPitch s.RowPitch
                for y in 0 .. h - 1 do
                    copyMem (da + int64 y * int64 d.RowPitch) (sa + int64 y * int64 s.RowPitch) (int64 rowBytes)
                recordCmd (RCmdCopyResource (d.ResId, s.ResId))
        | _ -> ()

[<NativeCallable>]
let private ctxCopySubresourceRegion (_self: int64) (pDstRes: int64) (_dstSub: uint32)
                                     (dstX: uint32) (dstY: uint32) (_dstZ: uint32)
                                     (pSrcRes: int64) (_srcSub: uint32) (pSrcBox: int64) : unit =
    if pDstRes <> 0L && pSrcRes <> 0L then
        match tryGetSlot pDstRes, tryGetSlot pSrcRes with
        | Some { Obj = ObjBuffer d }, Some { Obj = ObjBuffer s } ->
            let da, sa = EnvironmentBuffers.addr d.Buf, EnvironmentBuffers.addr s.Buf
            if da <> 0L && sa <> 0L then
                let sx0 = if pSrcBox <> 0L then max 0 (read32 (pSrcBox + 0L)) else 0
                let sx1 = if pSrcBox <> 0L then min s.ByteWidth (read32 (pSrcBox + 12L)) else s.ByteWidth
                let dx = int dstX
                let count = min (sx1 - sx0) (d.ByteWidth - dx)
                if count > 0 && dx >= 0 then
                    copyMem (da + int64 dx) (sa + int64 sx0) (int64 count)
        | Some { Obj = ObjTexture2D d }, Some { Obj = ObjTexture2D s } ->
            let da, sa = EnvironmentBuffers.addr d.Buf, EnvironmentBuffers.addr s.Buf
            if da <> 0L && sa <> 0L then
                let bpp = dxgiFormatBytes s.Format
                let sx0 = if pSrcBox <> 0L then max 0 (read32 (pSrcBox + 0L)) else 0
                let sy0 = if pSrcBox <> 0L then max 0 (read32 (pSrcBox + 4L)) else 0
                let sx1 = if pSrcBox <> 0L then min s.Width (read32 (pSrcBox + 12L)) else s.Width
                let sy1 = if pSrcBox <> 0L then min s.Height (read32 (pSrcBox + 16L)) else s.Height
                let dx0 = int dstX
                let dy0 = int dstY
                let w = min (sx1 - sx0) (d.Width - dx0)
                let h = min (sy1 - sy0) (d.Height - dy0)
                if w > 0 && h > 0 && dx0 >= 0 && dy0 >= 0 then
                    let rowBytes = int64 (w * bpp)
                    for r in 0 .. h - 1 do
                        let dOff = int64 (dy0 + r) * int64 d.RowPitch + int64 dx0 * int64 bpp
                        let sOff = int64 (sy0 + r) * int64 s.RowPitch + int64 sx0 * int64 bpp
                        copyMem (da + dOff) (sa + sOff) rowBytes
        | _ -> ()

let private texViewToOffHeap (viewPtr: int64) : (OffHeapTex * int) option =
    match tryGetSlot viewPtr with
    | Some { Obj = ObjRTV v } | Some { Obj = ObjDSV v } | Some { Obj = ObjSRV v } ->
        match tryGetSlot v.ResourcePtr with
        | Some { Obj = ObjTexture2D t } ->
            let addr = EnvironmentBuffers.addr t.Buf
            if addr = 0L then None
            else Some ({ Addr = addr; Width = t.Width; Height = t.Height; RowPitch = t.RowPitch; Format = v.Format }, t.ResId)
        | _ -> None
    | _ -> None

[<NativeCallable>]
let private ctxClearRenderTargetView (_self: int64) (rtvPtr: int64) (pColorRGBA: int64) : unit =
    if rtvPtr <> 0L && pColorRGBA <> 0L then
        match texViewToOffHeap rtvPtr with
        | Some (tex, resId) ->
            let r = readF32 (pColorRGBA + 0L)
            let g = readF32 (pColorRGBA + 4L)
            let b = readF32 (pColorRGBA + 8L)
            let a = readF32 (pColorRGBA + 12L)
            clearColorTexture tex r g b a
            recordCmd (RCmdClearRtv (resId, r, g, b, a))
        | None -> ()

[<NativeCallable>]
let private ctxClearDepthStencilView (_self: int64) (dsvPtr: int64) (clearFlags: uint32) (depth: float32) (stencil: int) : unit =
    if dsvPtr <> 0L then
        match texViewToOffHeap dsvPtr with
        | Some (tex, resId) ->
            let d = float depth
            let fl = int clearFlags
            let st = stencil &&& 0xFF
            clearDepthTexture tex fl d st
            recordCmd (RCmdClearDsv (resId, fl, d, st))
        | None -> ()

// ---- Draw Execution (Real `rbt-gpu` IR Software Rasterizer + Render/1 Log) --

let private buildStageBindings (cbs: int64[]) (srvs: int64[]) (samps: int64[]) : StageBindings =
    let sb = emptyStageBindings ()
    for i in 0 .. min 13 (cbs.Length - 1) do
        if cbs.[i] <> 0L then
            match tryGetSlot cbs.[i] with
            | Some { Obj = ObjBuffer b } ->
                let a = EnvironmentBuffers.addr b.Buf
                if a <> 0L then sb.ConstantBufs.[i] <- Some { Addr = a; Size = b.ByteWidth }
            | _ -> ()
    for i in 0 .. min 15 (srvs.Length - 1) do
        if srvs.[i] <> 0L then
            match texViewToOffHeap srvs.[i] with
            | Some (t, _) -> sb.Textures.[i] <- Some t
            | None -> ()
    for i in 0 .. min 15 (samps.Length - 1) do
        if samps.[i] <> 0L then
            match tryGetSlot samps.[i] with
            | Some { Obj = ObjSamplerState s } -> sb.Samplers.[i] <- Some s.Cfg
            | _ -> ()
    sb

let private dispatchDraw (self: int64) (indexed: bool) (count: int) (instances: int)
                         (startLoc: int) (baseVertex: int) (startInst: int) : unit =
    if count > 0 && instances > 0 then
        match tryGetSlot self with
        | Some { Obj = ObjContext c } ->
            match tryGetSlot c.VS with
            | Some { Obj = ObjVertexShader vs } ->
                let psOpt, psId =
                    match tryGetSlot c.PS with
                    | Some { Obj = ObjPixelShader ps } -> Some ps.Compiled, ps.ShaderId
                    | _ -> None, 0
                let elems =
                    match tryGetSlot c.InputLayout with
                    | Some { Obj = ObjInputLayout il } -> il.Elements
                    | _ -> [||]
                let vbs = Array.create 16 None
                for i in 0 .. 15 do
                    if c.VertexBufs.[i] <> 0L then
                        match tryGetSlot c.VertexBufs.[i] with
                        | Some { Obj = ObjBuffer b } ->
                            let a = EnvironmentBuffers.addr b.Buf
                            if a <> 0L then vbs.[i] <- Some ({ Addr = a; Size = b.ByteWidth }, c.VertexStrides.[i], c.VertexOffsets.[i])
                        | _ -> ()
                let ibOpt =
                    if not indexed || c.IndexBuf = 0L then None
                    else
                        match tryGetSlot c.IndexBuf with
                        | Some { Obj = ObjBuffer b } ->
                            let a = EnvironmentBuffers.addr b.Buf
                            if a <> 0L then Some ({ Addr = a; Size = b.ByteWidth }, c.IndexFormat, c.IndexOffset) else None
                        | _ -> None
                let rts = Array.create 8 None
                let mutable firstW = 0
                let mutable firstH = 0
                for i in 0 .. 7 do
                    if c.RTVs.[i] <> 0L then
                        match texViewToOffHeap c.RTVs.[i] with
                        | Some (t, _) ->
                            rts.[i] <- Some t
                            if firstW = 0 then firstW <- t.Width; firstH <- t.Height
                        | None -> ()
                let dsvOpt =
                    if c.DSV = 0L then None
                    else
                        match texViewToOffHeap c.DSV with
                        | Some (t, _) ->
                            if firstW = 0 then firstW <- t.Width; firstH <- t.Height
                            Some t
                        | None -> None
                let vp =
                    if c.HasViewport then c.Viewport
                    else { TopLeftX = 0.0; TopLeftY = 0.0; Width = float firstW; Height = float firstH; MinDepth = 0.0; MaxDepth = 1.0 }
                let rsCfg =
                    match tryGetSlot c.RasterizerState with
                    | Some { Obj = ObjRasterizerState r } -> r.Cfg
                    | _ -> { CullMode = 3; FrontCCW = false; ScissorEnable = false }
                let dsCfg =
                    match tryGetSlot c.DepthStencilState with
                    | Some { Obj = ObjDepthStencilState d } -> d.Cfg
                    | _ -> { DepthEnable = true; DepthWriteEnable = true; DepthFunc = 2 } // D3D11 default: depth enabled, LESS
                let blendCfg =
                    match tryGetSlot c.BlendState with
                    | Some { Obj = ObjBlendState b } -> b.RT0
                    | _ -> { BlendEnable = false; SrcBlend = 2; DestBlend = 1; BlendOp = 1; SrcBlendAlpha = 2; DestBlendAlpha = 1; BlendOpAlpha = 1; WriteMask = 15 }
                let dp : DrawParams = {
                    VS = vs.Compiled
                    PS = psOpt
                    InputElems = elems
                    VertexBufs = vbs
                    IndexBuf = ibOpt
                    Topology = if c.Topology <> 0 then c.Topology else D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST
                    VSBindings = buildStageBindings c.VSCBs c.VSSRVs c.VSSamplers
                    PSBindings = buildStageBindings c.PSCBs c.PSSRVs c.PSSamplers
                    Viewport = vp
                    Scissor = c.Scissor
                    Rasterizer = rsCfg
                    DepthStencil = dsCfg
                    Blend = blendCfg
                    BlendFactor = (c.BlendR, c.BlendG, c.BlendB, c.BlendA)
                    ColorTargets = rts
                    DepthTarget = dsvOpt
                    Count = count
                    Instances = instances
                    StartLocation = startLoc
                    BaseVertex = baseVertex
                    StartInstance = startInst
                    Indexed = indexed
                }
                if indexed then
                    recordCmd (RCmdDrawIndexed (vs.ShaderId, psId, count, instances, startLoc, baseVertex, startInst))
                else
                    recordCmd (RCmdDraw (vs.ShaderId, psId, count, instances, startLoc, startInst))
                executeDraw dp
            | _ -> ()
        | _ -> ()

[<NativeCallable>]
let private ctxDrawIndexed (self: int64) (indexCount: uint32) (startIndex: uint32) (baseVertex: int) : unit =
    dispatchDraw self true (int indexCount) 1 (int startIndex) baseVertex 0

[<NativeCallable>]
let private ctxDraw (self: int64) (vertexCount: uint32) (startVertex: uint32) : unit =
    dispatchDraw self false (int vertexCount) 1 (int startVertex) 0 0

[<NativeCallable>]
let private ctxDrawIndexedInstanced (self: int64) (idxPerInst: uint32) (instCount: uint32)
                                    (startIdx: uint32) (baseVert: int) (startInst: uint32) : unit =
    dispatchDraw self true (int idxPerInst) (int instCount) (int startIdx) baseVert (int startInst)

[<NativeCallable>]
let private ctxDrawInstanced (self: int64) (vertPerInst: uint32) (instCount: uint32)
                             (startVert: uint32) (startInst: uint32) : unit =
    dispatchDraw self false (int vertPerInst) (int instCount) (int startVert) 0 (int startInst)

// ---- ID3D11DeviceContext Getters, ClearState, Flush -------------------------

[<NativeCallable>]
let private ctxVSGetConstantBuffers (self: int64) (s: uint32) (n: uint32) (pp: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> getArray c.VSCBs s n pp | _ -> ()

[<NativeCallable>]
let private ctxPSGetShaderResources (self: int64) (s: uint32) (n: uint32) (pp: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> getArray c.PSSRVs s n pp | _ -> ()

[<NativeCallable>]
let private ctxPSGetShader (self: int64) (ppPS: int64) (_ppCls: int64) (pNum: int64) : unit =
    if pNum <> 0L then write32 pNum 0
    if ppPS <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjContext c } ->
            if c.PS <> 0L then addRefD3dComPtr c.PS |> ignore
            write64 ppPS c.PS
        | _ -> write64 ppPS 0L

[<NativeCallable>]
let private ctxPSGetSamplers (self: int64) (s: uint32) (n: uint32) (pp: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> getArray c.PSSamplers s n pp | _ -> ()

[<NativeCallable>]
let private ctxVSGetShader (self: int64) (ppVS: int64) (_ppCls: int64) (pNum: int64) : unit =
    if pNum <> 0L then write32 pNum 0
    if ppVS <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjContext c } ->
            if c.VS <> 0L then addRefD3dComPtr c.VS |> ignore
            write64 ppVS c.VS
        | _ -> write64 ppVS 0L

[<NativeCallable>]
let private ctxPSGetConstantBuffers (self: int64) (s: uint32) (n: uint32) (pp: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> getArray c.PSCBs s n pp | _ -> ()

[<NativeCallable>]
let private ctxIAGetInputLayout (self: int64) (ppIL: int64) : unit =
    if ppIL <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjContext c } ->
            if c.InputLayout <> 0L then addRefD3dComPtr c.InputLayout |> ignore
            write64 ppIL c.InputLayout
        | _ -> write64 ppIL 0L

[<NativeCallable>]
let private ctxIAGetVertexBuffers (self: int64) (s: uint32) (n: uint32) (ppBufs: int64) (pStrides: int64) (pOffsets: int64) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        getArray c.VertexBufs s n ppBufs
        let s0 = int s
        for i in 0 .. int n - 1 do
            let slot = s0 + i
            if slot >= 0 && slot < 16 then
                if pStrides <> 0L then write32 (pStrides + int64 i * 4L) c.VertexStrides.[slot]
                if pOffsets <> 0L then write32 (pOffsets + int64 i * 4L) c.VertexOffsets.[slot]
    | _ -> ()

[<NativeCallable>]
let private ctxIAGetIndexBuffer (self: int64) (ppIB: int64) (pFmt: int64) (pOff: int64) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        if ppIB <> 0L then
            if c.IndexBuf <> 0L then addRefD3dComPtr c.IndexBuf |> ignore
            write64 ppIB c.IndexBuf
        if pFmt <> 0L then write32 pFmt c.IndexFormat
        if pOff <> 0L then write32 pOff c.IndexOffset
    | _ -> ()

[<NativeCallable>]
let private ctxIAGetPrimitiveTopology (self: int64) (pTopo: int64) : unit =
    if pTopo <> 0L then
        match tryGetSlot self with Some { Obj = ObjContext c } -> write32 pTopo c.Topology | _ -> write32 pTopo 0

[<NativeCallable>]
let private ctxVSGetShaderResources (self: int64) (s: uint32) (n: uint32) (pp: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> getArray c.VSSRVs s n pp | _ -> ()

[<NativeCallable>]
let private ctxVSGetSamplers (self: int64) (s: uint32) (n: uint32) (pp: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> getArray c.VSSamplers s n pp | _ -> ()

[<NativeCallable>]
let private ctxOMGetRenderTargets (self: int64) (numViews: uint32) (ppRTVs: int64) (ppDSV: int64) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        getArray c.RTVs 0u numViews ppRTVs
        if ppDSV <> 0L then
            if c.DSV <> 0L then addRefD3dComPtr c.DSV |> ignore
            write64 ppDSV c.DSV
    | _ -> ()

[<NativeCallable>]
let private ctxOMGetBlendState (self: int64) (ppBS: int64) (pFactor: int64) (pMask: int64) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        if ppBS <> 0L then
            if c.BlendState <> 0L then addRefD3dComPtr c.BlendState |> ignore
            write64 ppBS c.BlendState
        if pFactor <> 0L then
            writeF32 (pFactor + 0L) c.BlendR
            writeF32 (pFactor + 4L) c.BlendG
            writeF32 (pFactor + 8L) c.BlendB
            writeF32 (pFactor + 12L) c.BlendA
        if pMask <> 0L then write32 pMask (int c.SampleMask)
    | _ -> ()

[<NativeCallable>]
let private ctxOMGetDepthStencilState (self: int64) (ppDSS: int64) (pRef: int64) : unit =
    match tryGetSlot self with
    | Some { Obj = ObjContext c } ->
        if ppDSS <> 0L then
            if c.DepthStencilState <> 0L then addRefD3dComPtr c.DepthStencilState |> ignore
            write64 ppDSS c.DepthStencilState
        if pRef <> 0L then write32 pRef (int c.StencilRef)
    | _ -> ()

[<NativeCallable>]
let private ctxRSGetState (self: int64) (ppRS: int64) : unit =
    if ppRS <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjContext c } ->
            if c.RasterizerState <> 0L then addRefD3dComPtr c.RasterizerState |> ignore
            write64 ppRS c.RasterizerState
        | _ -> write64 ppRS 0L

[<NativeCallable>]
let private ctxRSGetViewports (self: int64) (pNum: int64) (pVps: int64) : unit =
    if pNum <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjContext c } ->
            let avail = if c.HasViewport then 1 else 0
            if pVps = 0L then write32 pNum avail
            else
                let req = read32 pNum
                if req > 0 && avail > 0 then
                    writeF32 (pVps + 0L) c.Viewport.TopLeftX
                    writeF32 (pVps + 4L) c.Viewport.TopLeftY
                    writeF32 (pVps + 8L) c.Viewport.Width
                    writeF32 (pVps + 12L) c.Viewport.Height
                    writeF32 (pVps + 16L) c.Viewport.MinDepth
                    writeF32 (pVps + 20L) c.Viewport.MaxDepth
                    write32 pNum 1
                else write32 pNum 0
        | _ -> write32 pNum 0

[<NativeCallable>]
let private ctxRSGetScissorRects (self: int64) (pNum: int64) (pRects: int64) : unit =
    if pNum <> 0L then
        match tryGetSlot self with
        | Some { Obj = ObjContext c } ->
            if pRects = 0L then write32 pNum 1
            elif read32 pNum > 0 then
                write32 (pRects + 0L) c.Scissor.Left
                write32 (pRects + 4L) c.Scissor.Top
                write32 (pRects + 8L) c.Scissor.Right
                write32 (pRects + 12L) c.Scissor.Bottom
                write32 pNum 1
        | _ -> write32 pNum 0

[<NativeCallable>]
let private ctxClearState (self: int64) : unit =
    match tryGetSlot self with Some { Obj = ObjContext c } -> clearContextBindings c | _ -> ()

[<NativeCallable>]
let private ctxFlush (_self: int64) : unit = ()

[<NativeCallable>]
let private ctxGetType (_self: int64) : int = 0 // D3D11_DEVICE_CONTEXT_IMMEDIATE

// ---- Lazy Vtable Initialization & DXGI Hook Registration --------------------

let ensureD3dVtables () : unit =
    if vtblDevice = 0L then
        ensureDxgiVtables ()
        // Register DXGI <-> D3D11 cross-module hooks at runtime (safe for rbtc --shared!)
        createBackBufferTexHook <- Some createBackBufferTex2D
        addRefExternalComHook <- Some (fun p -> addRefD3dComPtr p |> ignore)
        releaseExternalComHook <- Some (fun p -> releaseD3dComPtr p |> ignore)
        qiExternalComHook <- Some d3dQueryInterface
        recordPresentHook <- Some (fun id w h frame -> recordCmd (RCmdPresent (id, w, h, frame)))

        let totalSlots = 43 + 115 + 11 + 11 + 9 + 9 + 9 + 7 + 7 + 7 + 8 + 8 + 8 + 8
        let mem = allocNativePages (int64 totalSlots * 8L)
        if mem <> 0L then
            let qi = nativeFnPtr d3dQueryInterface
            let addRef = nativeFnPtr d3dAddRef
            let rel = nativeFnPtr d3dRelease
            let getDev = nativeFnPtr childGetDevice
            let getPD = nativeFnPtr childGetPrivateData
            let setPD = nativeFnPtr childSetPrivateData
            let setPDI = nativeFnPtr childSetPrivateDataInterface
            let notImpl = nativeFnPtr d3dStubNotImpl
            let vstub = nativeFnPtr d3dStubVoid
            let zstub = nativeFnPtr d3dStubZero

            let mutable cur = mem
            let allocVtbl (n: int) (defaultFn: int64) (isChild: bool) =
                let v = cur
                cur <- cur + int64 n * 8L
                for i in 0 .. n - 1 do setVtblSlot v i defaultFn
                setVtblSlot v 0 qi
                setVtblSlot v 1 addRef
                setVtblSlot v 2 rel
                if isChild then
                    setVtblSlot v 3 getDev
                    setVtblSlot v 4 getPD
                    setVtblSlot v 5 setPD
                    setVtblSlot v 6 setPDI
                v

            // 1. ID3D11Device (43 slots)
            let vd = allocVtbl 43 notImpl false
            setVtblSlot vd 3 (nativeFnPtr devCreateBuffer)
            setVtblSlot vd 5 (nativeFnPtr devCreateTexture2D)
            setVtblSlot vd 7 (nativeFnPtr devCreateSRV)
            setVtblSlot vd 9 (nativeFnPtr devCreateRTV)
            setVtblSlot vd 10 (nativeFnPtr devCreateDSV)
            setVtblSlot vd 11 (nativeFnPtr devCreateInputLayout)
            setVtblSlot vd 12 (nativeFnPtr devCreateVertexShader)
            setVtblSlot vd 15 (nativeFnPtr devCreatePixelShader)
            setVtblSlot vd 20 (nativeFnPtr devCreateBlendState)
            setVtblSlot vd 21 (nativeFnPtr devCreateDepthStencilState)
            setVtblSlot vd 22 (nativeFnPtr devCreateRasterizerState)
            setVtblSlot vd 23 (nativeFnPtr devCreateSamplerState)
            setVtblSlot vd 29 (nativeFnPtr devCheckFormatSupport)
            setVtblSlot vd 30 (nativeFnPtr devCheckMsaa)
            setVtblSlot vd 34 getPD
            setVtblSlot vd 35 setPD
            setVtblSlot vd 36 setPDI
            setVtblSlot vd 37 (nativeFnPtr devGetFeatureLevel)
            setVtblSlot vd 38 (nativeFnPtr devGetCreationFlags)
            setVtblSlot vd 39 (nativeFnPtr devGetDeviceRemovedReason)
            setVtblSlot vd 40 (nativeFnPtr devGetImmediateContext)
            setVtblSlot vd 41 (nativeFnPtr devSetExceptionMode)
            setVtblSlot vd 42 (nativeFnPtr devGetExceptionMode)
            vtblDevice <- vd

            // 2. ID3D11DeviceContext (115 slots - exact d3d11.h slot numbers)
            let vc = allocVtbl 115 vstub true
            setVtblSlot vc 7 (nativeFnPtr ctxVSSetConstantBuffers)
            setVtblSlot vc 8 (nativeFnPtr ctxPSSetShaderResources)
            setVtblSlot vc 9 (nativeFnPtr ctxPSSetShader)
            setVtblSlot vc 10 (nativeFnPtr ctxPSSetSamplers)
            setVtblSlot vc 11 (nativeFnPtr ctxVSSetShader)
            setVtblSlot vc 12 (nativeFnPtr ctxDrawIndexed)
            setVtblSlot vc 13 (nativeFnPtr ctxDraw)
            setVtblSlot vc 14 (nativeFnPtr ctxMap)
            setVtblSlot vc 15 (nativeFnPtr ctxUnmap)
            setVtblSlot vc 16 (nativeFnPtr ctxPSSetConstantBuffers)
            setVtblSlot vc 17 (nativeFnPtr ctxIASetInputLayout)
            setVtblSlot vc 18 (nativeFnPtr ctxIASetVertexBuffers)
            setVtblSlot vc 19 (nativeFnPtr ctxIASetIndexBuffer)
            setVtblSlot vc 20 (nativeFnPtr ctxDrawIndexedInstanced)
            setVtblSlot vc 21 (nativeFnPtr ctxDrawInstanced)
            setVtblSlot vc 24 (nativeFnPtr ctxIASetPrimitiveTopology)
            setVtblSlot vc 25 (nativeFnPtr ctxVSSetShaderResources)
            setVtblSlot vc 26 (nativeFnPtr ctxVSSetSamplers)
            setVtblSlot vc 33 (nativeFnPtr ctxOMSetRenderTargets)
            setVtblSlot vc 35 (nativeFnPtr ctxOMSetBlendState)
            setVtblSlot vc 36 (nativeFnPtr ctxOMSetDepthStencilState)
            setVtblSlot vc 43 (nativeFnPtr ctxRSSetState)
            setVtblSlot vc 44 (nativeFnPtr ctxRSSetViewports)
            setVtblSlot vc 45 (nativeFnPtr ctxRSSetScissorRects)
            setVtblSlot vc 46 (nativeFnPtr ctxCopySubresourceRegion)
            setVtblSlot vc 47 (nativeFnPtr ctxCopyResource)
            setVtblSlot vc 48 (nativeFnPtr ctxUpdateSubresource)
            setVtblSlot vc 50 (nativeFnPtr ctxClearRenderTargetView)
            setVtblSlot vc 53 (nativeFnPtr ctxClearDepthStencilView)
            setVtblSlot vc 72 (nativeFnPtr ctxVSGetConstantBuffers)
            setVtblSlot vc 73 (nativeFnPtr ctxPSGetShaderResources)
            setVtblSlot vc 74 (nativeFnPtr ctxPSGetShader)
            setVtblSlot vc 75 (nativeFnPtr ctxPSGetSamplers)
            setVtblSlot vc 76 (nativeFnPtr ctxVSGetShader)
            setVtblSlot vc 77 (nativeFnPtr ctxPSGetConstantBuffers)
            setVtblSlot vc 78 (nativeFnPtr ctxIAGetInputLayout)
            setVtblSlot vc 79 (nativeFnPtr ctxIAGetVertexBuffers)
            setVtblSlot vc 80 (nativeFnPtr ctxIAGetIndexBuffer)
            setVtblSlot vc 83 (nativeFnPtr ctxIAGetPrimitiveTopology)
            setVtblSlot vc 84 (nativeFnPtr ctxVSGetShaderResources)
            setVtblSlot vc 85 (nativeFnPtr ctxVSGetSamplers)
            setVtblSlot vc 89 (nativeFnPtr ctxOMGetRenderTargets)
            setVtblSlot vc 91 (nativeFnPtr ctxOMGetBlendState)
            setVtblSlot vc 92 (nativeFnPtr ctxOMGetDepthStencilState)
            setVtblSlot vc 94 (nativeFnPtr ctxRSGetState)
            setVtblSlot vc 95 (nativeFnPtr ctxRSGetViewports)
            setVtblSlot vc 96 (nativeFnPtr ctxRSGetScissorRects)
            setVtblSlot vc 110 (nativeFnPtr ctxClearState)
            setVtblSlot vc 111 (nativeFnPtr ctxFlush)
            setVtblSlot vc 112 (nativeFnPtr ctxGetType)
            setVtblSlot vc 113 zstub // GetContextFlags
            setVtblSlot vc 114 notImpl // FinishCommandList
            vtblContext <- vc

            // 3. ID3D11Buffer (11 slots)
            let vb = allocVtbl 11 vstub true
            setVtblSlot vb 7 (nativeFnPtr resGetType)
            setVtblSlot vb 8 vstub
            setVtblSlot vb 9 zstub
            setVtblSlot vb 10 (nativeFnPtr bufGetDesc)
            vtblBuffer <- vb

            // 4. ID3D11Texture2D (11 slots)
            let vt = allocVtbl 11 vstub true
            setVtblSlot vt 7 (nativeFnPtr resGetType)
            setVtblSlot vt 8 vstub
            setVtblSlot vt 9 zstub
            setVtblSlot vt 10 (nativeFnPtr tex2dGetDesc)
            vtblTexture2D <- vt

            // 5. ID3D11ShaderResourceView (9 slots)
            let vsrv = allocVtbl 9 vstub true
            setVtblSlot vsrv 7 (nativeFnPtr viewGetResource)
            setVtblSlot vsrv 8 (nativeFnPtr srvGetDesc)
            vtblSRV <- vsrv

            // 6. ID3D11RenderTargetView (9 slots)
            let vrtv = allocVtbl 9 vstub true
            setVtblSlot vrtv 7 (nativeFnPtr viewGetResource)
            setVtblSlot vrtv 8 (nativeFnPtr rtvGetDesc)
            vtblRTV <- vrtv

            // 7. ID3D11DepthStencilView (9 slots)
            let vdsv = allocVtbl 9 vstub true
            setVtblSlot vdsv 7 (nativeFnPtr viewGetResource)
            setVtblSlot vdsv 8 (nativeFnPtr dsvGetDesc)
            vtblDSV <- vdsv

            // 8-10. ID3D11InputLayout, VertexShader, PixelShader (7 slots each)
            vtblInputLayout <- allocVtbl 7 vstub true
            vtblVertexShader <- allocVtbl 7 vstub true
            vtblPixelShader <- allocVtbl 7 vstub true

            // 11-14. State objects (8 slots each)
            let vbs = allocVtbl 8 vstub true
            setVtblSlot vbs 7 (nativeFnPtr blendGetDesc)
            vtblBlendState <- vbs

            let vdss = allocVtbl 8 vstub true
            setVtblSlot vdss 7 (nativeFnPtr dssGetDesc)
            vtblDepthStencilState <- vdss

            let vrs = allocVtbl 8 vstub true
            setVtblSlot vrs 7 (nativeFnPtr rsGetDesc)
            vtblRasterizerState <- vrs

            let vsmp = allocVtbl 8 vstub true
            setVtblSlot vsmp 7 (nativeFnPtr samplerGetDesc)
            vtblSamplerState <- vsmp

// ---- Public DLL Exports (d3d11.dll -> rbt_nt.dll) ---------------------------

let d3d11CreateDeviceImpl (_pAdapter: int64) (_driverType: int) (_software: int64) (flags: uint32)
                          (pFeatureLevels: int64) (numFeatureLevels: uint32) (_sdkVersion: uint32)
                          (ppDevice: int64) (pFeatureLevel: int64) (ppImmediateContext: int64) : int =
    ensureD3dVtables ()
    if ppDevice <> 0L then write64 ppDevice 0L
    if ppImmediateContext <> 0L then write64 ppImmediateContext 0L
    let mutable chosenFL = D3D_FEATURE_LEVEL_11_0
    if pFeatureLevels <> 0L && numFeatureLevels > 0u then
        let mutable picked = 0
        for i in 0 .. int numFeatureLevels - 1 do
            if picked = 0 then
                let fl = read32 (pFeatureLevels + int64 i * 4L)
                if fl = D3D_FEATURE_LEVEL_11_0 || fl = D3D_FEATURE_LEVEL_10_1 || fl = D3D_FEATURE_LEVEL_10_0 then
                    picked <- fl
        if picked <> 0 then chosenFL <- picked
    if pFeatureLevel <> 0L then write32 pFeatureLevel chosenFL
    if ppDevice = 0L && ppImmediateContext = 0L then S_OK
    else
        let devState : DeviceState = {
            CreationFlags = flags
            FeatureLevel = chosenFL
            ExceptionMode = 0u
            ImmediateContextPtr = 0L
        }
        let devPtr = allocD3dObj vtblDevice KindDevice (ObjDevice devState)
        if devPtr = 0L then E_OUTOFMEMORY
        else
            let ctxPtr = makeFreshContext devPtr
            if ctxPtr = 0L then
                releaseD3dComPtr devPtr |> ignore
                E_OUTOFMEMORY
            else
                devState.ImmediateContextPtr <- ctxPtr
                if ppImmediateContext <> 0L then
                    write64 ppImmediateContext ctxPtr
                else
                    // Context stays internal (refcount 0) until GetImmediateContext is called
                    match tryGetSlot ctxPtr with
                    | Some cs -> cs.RefCount <- 0
                    | None -> ()
                if ppDevice <> 0L then
                    write64 ppDevice devPtr
                else
                    releaseD3dComPtr devPtr |> ignore
                S_OK

let d3d11CreateDeviceAndSwapChainImpl (pAdapter: int64) (driverType: int) (software: int64) (flags: uint32)
                                      (pFeatureLevels: int64) (numFeatureLevels: uint32) (sdkVersion: uint32)
                                      (pSwapChainDesc: int64) (ppSwapChain: int64)
                                      (ppDevice: int64) (pFeatureLevel: int64) (ppImmediateContext: int64) : int =
    if ppSwapChain <> 0L then write64 ppSwapChain 0L
    let hr = d3d11CreateDeviceImpl pAdapter driverType software flags pFeatureLevels numFeatureLevels sdkVersion ppDevice pFeatureLevel ppImmediateContext
    if hr <> S_OK then hr
    elif pSwapChainDesc <> 0L && ppSwapChain <> 0L then
        let devPtr = if ppDevice <> 0L then read64 ppDevice else 0L
        let hrSc = createSwapChainForDevice devPtr pSwapChainDesc ppSwapChain
        if hrSc <> S_OK then
            if ppImmediateContext <> 0L then
                let c = read64 ppImmediateContext
                if c <> 0L then releaseD3dComPtr c |> ignore; write64 ppImmediateContext 0L
            if devPtr <> 0L then
                releaseD3dComPtr devPtr |> ignore
                write64 ppDevice 0L
            hrSc
        else S_OK
    else S_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_D3D11CreateDevice")>]
#endif
let D3D11CreateDevice (pAdapter: int64) (driverType: int) (software: int64) (flags: uint32)
                      (pFeatureLevels: int64) (numFeatureLevels: uint32) (sdkVersion: uint32)
                      (ppDevice: int64) (pFeatureLevel: int64) (ppImmediateContext: int64) : int =
    d3d11CreateDeviceImpl pAdapter driverType software flags pFeatureLevels numFeatureLevels sdkVersion ppDevice pFeatureLevel ppImmediateContext

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_D3D11CreateDeviceAndSwapChain")>]
#endif
let D3D11CreateDeviceAndSwapChain (pAdapter: int64) (driverType: int) (software: int64) (flags: uint32)
                                  (pFeatureLevels: int64) (numFeatureLevels: uint32) (sdkVersion: uint32)
                                  (pSwapChainDesc: int64) (ppSwapChain: int64)
                                  (ppDevice: int64) (pFeatureLevel: int64) (ppImmediateContext: int64) : int =
    d3d11CreateDeviceAndSwapChainImpl pAdapter driverType software flags pFeatureLevels numFeatureLevels sdkVersion pSwapChainDesc ppSwapChain ppDevice pFeatureLevel ppImmediateContext

// ---- Private Diagnostic & Direct FSI Helpers --------------------------------

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtD3d11EnvBufLiveBuffers")>]
#endif
let RbtD3d11EnvBufLiveBuffers () : int64 = envBufLiveBuffers ()

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtD3d11EnvBufLiveBytes")>]
#endif
let RbtD3d11EnvBufLiveBytes () : int64 = envBufLiveBytes ()

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtD3d11EnvBufDrainCleaners")>]
#endif
let RbtD3d11EnvBufDrainCleaners () : int64 = envBufDrainCleaners ()

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtD3d11LiveComCount")>]
#endif
let RbtD3d11LiveComCount () : int64 = d3dLiveComCount ()

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtD3d11RenderCmdCount")>]
#endif
let RbtD3d11RenderCmdCount () : int64 = renderCmdCount ()

// Direct managed entry points for hosted FSI tests (bypassing native vtable dispatch)
let fsiCreateBuffer dev pDesc pInit pp = devCreateBuffer dev pDesc pInit pp
let fsiCreateTexture2D dev pDesc pInit pp = devCreateTexture2D dev pDesc pInit pp
let fsiCreateSRV dev res pDesc pp = devCreateSRV dev res pDesc pp
let fsiCreateRTV dev res pDesc pp = devCreateRTV dev res pDesc pp
let fsiCreateDSV dev res pDesc pp = devCreateDSV dev res pDesc pp
let fsiCreateInputLayout dev pEl n pBc len pp = devCreateInputLayout dev pEl n pBc len pp
let fsiCreateVertexShader dev pBc len pp = devCreateVertexShader dev pBc len 0L pp
let fsiCreatePixelShader dev pBc len pp = devCreatePixelShader dev pBc len 0L pp
let fsiCreateBlendState dev pDesc pp = devCreateBlendState dev pDesc pp
let fsiCreateDepthStencilState dev pDesc pp = devCreateDepthStencilState dev pDesc pp
let fsiCreateRasterizerState dev pDesc pp = devCreateRasterizerState dev pDesc pp
let fsiCreateSamplerState dev pDesc pp = devCreateSamplerState dev pDesc pp
let fsiVSSetShader ctx vs = ctxVSSetShader ctx vs 0L 0u
let fsiPSSetShader ctx ps = ctxPSSetShader ctx ps 0L 0u
let fsiVSSetCBs ctx s n pp = ctxVSSetConstantBuffers ctx s n pp
let fsiPSSetCBs ctx s n pp = ctxPSSetConstantBuffers ctx s n pp
let fsiPSSetSRVs ctx s n pp = ctxPSSetShaderResources ctx s n pp
let fsiPSSetSamplers ctx s n pp = ctxPSSetSamplers ctx s n pp
let fsiIASetInputLayout ctx il = ctxIASetInputLayout ctx il
let fsiIASetVertexBuffers ctx s n pp ps po = ctxIASetVertexBuffers ctx s n pp ps po
let fsiIASetIndexBuffer ctx ib f o = ctxIASetIndexBuffer ctx ib f o
let fsiIASetTopology ctx t = ctxIASetPrimitiveTopology ctx t
let fsiOMSetRenderTargets ctx n pp dsv = ctxOMSetRenderTargets ctx n pp dsv
let fsiOMSetBlendState ctx bs pf m = ctxOMSetBlendState ctx bs pf m
let fsiOMSetDepthStencilState ctx dss r = ctxOMSetDepthStencilState ctx dss r
let fsiRSSetState ctx rs = ctxRSSetState ctx rs
let fsiRSSetViewports ctx n p = ctxRSSetViewports ctx n p
let fsiClearRTV ctx rtv pc = ctxClearRenderTargetView ctx rtv pc
let fsiClearDSV ctx dsv fl d st = ctxClearDepthStencilView ctx dsv fl d st
let fsiDraw ctx vc sv = ctxDraw ctx vc sv
let fsiDrawIndexed ctx ic si bv = ctxDrawIndexed ctx ic si bv
let fsiDrawInstanced ctx vpi ic sv si = ctxDrawInstanced ctx vpi ic sv si
let fsiDrawIndexedInstanced ctx ipi ic si bv sinst = ctxDrawIndexedInstanced ctx ipi ic si bv sinst
let fsiCopyResource ctx dst src = ctxCopyResource ctx dst src
let fsiUpdateSubresource ctx dst sub pBox pSrc rp dp = ctxUpdateSubresource ctx dst sub pBox pSrc rp dp
let fsiMap ctx res sub mt mf pm = ctxMap ctx res sub mt mf pm
let fsiUnmap ctx res sub = ctxUnmap ctx res sub
let fsiClearState ctx = ctxClearState ctx
let fsiGetTex2DBufAddr (texPtr: int64) : int64 * int * int * int =
    match tryGetSlot texPtr with
    | Some { Obj = ObjTexture2D t } -> (EnvironmentBuffers.addr t.Buf, t.Width, t.Height, t.RowPitch)
    | _ -> (0L, 0, 0, 0)

/// Wrap an externally-backed zero-copy off-heap BufRef (e.g. VideoCodec/1 NV12/P010 surface)
/// into a real ID3D11Texture2D with zero CPU pixel copies.
let createZeroCopyVideoTexture2D (devObj: int64) (w: int) (h: int) (fmt: int) (rowPitch: int) (buf: BufRef) : int64 =
    ensureD3dVtables ()
    let resId = nextResId
    nextResId <- nextResId + 1
    let texState : Texture2DState = {
        ResId = resId
        DevicePtr = devObj
        Width = w
        Height = h
        MipLevels = 1
        ArraySize = 1
        Format = fmt
        SampleCount = 1
        SampleQuality = 0
        Usage = D3D11_USAGE_DEFAULT
        BindFlags = 0x08
        CpuAccessFlags = 0
        MiscFlags = 0
        RowPitch = rowPitch
        Buf = buf
        Mapped = false
    }
    recordCmd (RCmdCreateTexture (resId, w, h, fmt))
    allocD3dObj vtblTexture2D KindTexture2D (ObjTexture2D texState)

/// Inspect a live ID3D11Texture2D's zero-copy off-heap BufRef and geometry for IMFDXGIBuffer interop.
let tryGetTexture2DInfo (texObj: int64) : (BufRef * int * int * int * int) option =
    match tryGetSlot texObj with
    | Some { Obj = ObjTexture2D t } -> Some (t.Buf, t.Width, t.Height, t.Format, t.RowPitch)
    | _ -> None
