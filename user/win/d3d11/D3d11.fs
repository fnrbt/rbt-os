/// C-callable entry points used by abi.c. Every argument is an int64: an
/// address, or a zero-extended UINT. `s` is the address of the static block.
module D3d11

open System.Runtime.InteropServices
open D3dMemory

// --- creation and COM -------------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint="CoreCreateDevice")>]
let internalCreateDevice (s: int64) (vtables: int64) (interfaces: int64)
                         (adapter: int64) (driver: int64) (software: int64) (flags: int64)
                         (levels: int64) (levelCount: int64) (sdk: int64)
                         (chainDesc: int64) (chainOut: int64) (deviceOut: int64) (levelOut: int64) (contextOut: int64) : int =
    D3dDevice.createDevice s vtables interfaces adapter (int driver) software (int flags) levels levelCount (int sdk)
        chainDesc chainOut deviceOut levelOut contextOut

[<UnmanagedCallersOnly(EntryPoint="CoreCreateSwapChain")>]
let internalCreateSwapChain (s: int64) (device: int64) (desc: int64) (out: int64) : int =
    D3dDevice.createChain s device desc out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateSwapChainForHwnd")>]
let internalCreateSwapChainForHwnd (s: int64) (device: int64) (hwnd: int64) (desc1: int64)
                                   (fsDesc: int64) (restrictOut: int64) (out: int64) : int =
    D3dDevice.createChainForHwnd s device hwnd desc1 fsDesc restrictOut out

[<UnmanagedCallersOnly(EntryPoint="CoreQuery")>]
let internalQuery (s: int64) (o: int64) (iid: int64) (out: int64) : int = D3dObjects.query s o iid out

[<UnmanagedCallersOnly(EntryPoint="CoreAddRef")>]
let internalAddRef (s: int64) (o: int64) : int = D3dObjects.addRef s o

[<UnmanagedCallersOnly(EntryPoint="CoreRelease")>]
let internalRelease (s: int64) (o: int64) : int = D3dObjects.releaseRef s o

[<UnmanagedCallersOnly(EntryPoint="CoreGive")>]
let internalGive (s: int64) (o: int64) (out: int64) : unit = D3dObjects.giveObject s o out

[<UnmanagedCallersOnly(EntryPoint="CoreZero")>]
let internalZero (address: int64) (bytes: int64) : unit = zero address bytes

// --- device & DXGI device ---------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint="CoreCreateBuffer")>]
let internalCreateBuffer (s: int64) (desc: int64) (initial: int64) (out: int64) : int =
    D3dDevice.createBuffer s desc initial out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateTexture2D")>]
let internalCreateTexture2D (s: int64) (desc: int64) (initial: int64) (out: int64) : int =
    D3dDevice.createTexture2D s desc initial out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateView")>]
let internalCreateView (s: int64) (resource: int64) (desc: int64) (out: int64) : int =
    D3dDevice.createView s resource desc out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateSrv")>]
let internalCreateSrv (s: int64) (resource: int64) (desc: int64) (out: int64) : int =
    D3dDevice.createSrv s resource desc out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateDsv")>]
let internalCreateDsv (s: int64) (resource: int64) (desc: int64) (out: int64) : int =
    D3dDevice.createDsv s resource desc out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateBlendState")>]
let internalCreateBlendState (s: int64) (desc: int64) (isV1: int64) (out: int64) : int =
    D3dDevice.createBlendState s desc (isV1 <> 0L) out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateDepthState")>]
let internalCreateDepthState (s: int64) (desc: int64) (out: int64) : int =
    D3dDevice.createDepthState s desc out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateRasterState")>]
let internalCreateRasterState (s: int64) (desc: int64) (isV1: int64) (out: int64) : int =
    D3dDevice.createRasterState s desc (isV1 <> 0L) out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateSamplerState")>]
let internalCreateSamplerState (s: int64) (desc: int64) (out: int64) : int =
    D3dDevice.createSamplerState s desc out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateLayout")>]
let internalCreateLayout (s: int64) (descs: int64) (count: int64) (code: int64) (length: int64) (out: int64) : int =
    D3dShader.createLayout s descs count code length out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateShader")>]
let internalCreateShader (s: int64) (kind: int64) (code: int64) (length: int64) (linkage: int64) (out: int64) : int =
    D3dShader.createShader s (int kind) code length linkage out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateQuery")>]
let internalCreateQuery (s: int64) (desc: int64) (out: int64) : int =
    D3dDevice.createQuery s desc out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateContextState")>]
let internalCreateContextState (s: int64) (flags: int64) (levels: int64) (levelCount: int64)
                               (sdk: int64) (emulatedIid: int64) (chosenOut: int64) (out: int64) : int =
    D3dDevice.createContextState s (int flags) levels levelCount (int sdk) emulatedIid chosenOut out

[<UnmanagedCallersOnly(EntryPoint="CoreFormatSupport")>]
let internalFormatSupport (format: int64) (out: int64) : int = D3dDevice.formatSupport (int format) out

[<UnmanagedCallersOnly(EntryPoint="CoreMultisampleLevels")>]
let internalMultisampleLevels (format: int64) (count: int64) (out: int64) : int =
    D3dDevice.multisampleLevels (int format) (int count) out

[<UnmanagedCallersOnly(EntryPoint="CoreFeatureSupport")>]
let internalFeatureSupport (feature: int64) (data: int64) (size: int64) : int =
    D3dDevice.featureSupport (int feature) data size

[<UnmanagedCallersOnly(EntryPoint="CoreDescribe")>]
let internalDescribe (o: int64) (out: int64) : unit = D3dDevice.describe o out

[<UnmanagedCallersOnly(EntryPoint="CoreQueryDataSize")>]
let internalQueryDataSize (o: int64) : int = D3dContext.queryDataSize (read32 (o + ODesc))

[<UnmanagedCallersOnly(EntryPoint="CoreSetMaxFrameLatency")>]
let internalSetMaxFrameLatency (s: int64) (maxLatency: int64) : int =
    D3dDevice.setMaxFrameLatency s (int maxLatency)

[<UnmanagedCallersOnly(EntryPoint="CoreGetMaxFrameLatency")>]
let internalGetMaxFrameLatency (s: int64) (out: int64) : int =
    D3dDevice.getMaxFrameLatency s out

[<UnmanagedCallersOnly(EntryPoint="CoreSetGpuPriority")>]
let internalSetGpuPriority (s: int64) (priority: int64) : int =
    D3dDevice.setGpuPriority s (int priority)

[<UnmanagedCallersOnly(EntryPoint="CoreGetGpuPriority")>]
let internalGetGpuPriority (s: int64) (out: int64) : int =
    D3dDevice.getGpuPriority s out

// --- ID3D10Multithread ------------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint="CoreMtEnter")>]
let internalMtEnter (s: int64) : unit = D3dDevice.mtEnter s

[<UnmanagedCallersOnly(EntryPoint="CoreMtLeave")>]
let internalMtLeave (s: int64) : unit = D3dDevice.mtLeave s

[<UnmanagedCallersOnly(EntryPoint="CoreMtSetProtected")>]
let internalMtSetProtected (s: int64) (enable: int64) : int = D3dDevice.mtSetProtected s (int enable)

[<UnmanagedCallersOnly(EntryPoint="CoreMtGetProtected")>]
let internalMtGetProtected (s: int64) : int = D3dDevice.mtGetProtected s

// --- context ----------------------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint="CoreUnsupported")>]
let internalUnsupported (s: int64) : unit = D3dContext.unsupported s

[<UnmanagedCallersOnly(EntryPoint="CoreSetObject")>]
let internalSetObject (s: int64) (field: int64) (kind: int64) (o: int64) : unit =
    D3dContext.setObject s field (int kind) o

[<UnmanagedCallersOnly(EntryPoint="CoreSetVertexBuffers")>]
let internalSetVertexBuffers (s: int64) (start: int64) (count: int64) (buffers: int64) (strides: int64) (offsets: int64) : unit =
    D3dContext.setVertexBuffers s start count buffers strides offsets

[<UnmanagedCallersOnly(EntryPoint="CoreGetVertexBuffers")>]
let internalGetVertexBuffers (s: int64) (start: int64) (count: int64) (buffers: int64) (strides: int64) (offsets: int64) : unit =
    D3dContext.getVertexBuffers s start count buffers strides offsets

[<UnmanagedCallersOnly(EntryPoint="CoreSetIndexBuffer")>]
let internalSetIndexBuffer (s: int64) (buffer: int64) (format: int64) (offset: int64) : unit =
    D3dContext.setIndexBuffer s buffer (int format) (int offset)

[<UnmanagedCallersOnly(EntryPoint="CoreGetIndexBuffer")>]
let internalGetIndexBuffer (s: int64) (buffer: int64) (format: int64) (offset: int64) : unit =
    D3dContext.getIndexBuffer s buffer format offset

[<UnmanagedCallersOnly(EntryPoint="CoreSetConstantBuffers")>]
let internalSetConstantBuffers (s: int64) (stage: int64) (start: int64) (count: int64)
                               (buffers: int64) (firstConstants: int64) (numConstants: int64) : unit =
    D3dContext.setConstantBuffers s (int stage) start count buffers firstConstants numConstants

[<UnmanagedCallersOnly(EntryPoint="CoreGetConstantBuffers")>]
let internalGetConstantBuffers (s: int64) (stage: int64) (start: int64) (count: int64)
                               (buffers: int64) (firstConstants: int64) (numConstants: int64) : unit =
    D3dContext.getConstantBuffers s (int stage) start count buffers firstConstants numConstants

[<UnmanagedCallersOnly(EntryPoint="CoreSetShaderResources")>]
let internalSetShaderResources (s: int64) (stage: int64) (start: int64) (count: int64) (views: int64) : unit =
    D3dContext.setShaderResources s (int stage) start count views

[<UnmanagedCallersOnly(EntryPoint="CoreGetShaderResources")>]
let internalGetShaderResources (s: int64) (stage: int64) (start: int64) (count: int64) (views: int64) : unit =
    D3dContext.getShaderResources s (int stage) start count views

[<UnmanagedCallersOnly(EntryPoint="CoreSetSamplers")>]
let internalSetSamplers (s: int64) (stage: int64) (start: int64) (count: int64) (samplers: int64) : unit =
    D3dContext.setSamplers s (int stage) start count samplers

[<UnmanagedCallersOnly(EntryPoint="CoreGetSamplers")>]
let internalGetSamplers (s: int64) (stage: int64) (start: int64) (count: int64) (samplers: int64) : unit =
    D3dContext.getSamplers s (int stage) start count samplers

[<UnmanagedCallersOnly(EntryPoint="CoreSetTopology")>]
let internalSetTopology (s: int64) (topology: int64) : unit = write32 (s + STopology) (int topology)

[<UnmanagedCallersOnly(EntryPoint="CoreSetTargets")>]
let internalSetTargets (s: int64) (count: int64) (views: int64) (depth: int64) : unit =
    D3dContext.setTargets s count views depth

[<UnmanagedCallersOnly(EntryPoint="CoreGetTargets")>]
let internalGetTargets (s: int64) (count: int64) (views: int64) (depth: int64) : unit =
    D3dContext.getTargets s count views depth

[<UnmanagedCallersOnly(EntryPoint="CoreSetBlend")>]
let internalSetBlend (s: int64) (state: int64) (factor: int64) (mask: int64) : unit =
    D3dContext.setBlend s state factor (int mask)

[<UnmanagedCallersOnly(EntryPoint="CoreGetBlend")>]
let internalGetBlend (s: int64) (state: int64) (factor: int64) (mask: int64) : unit =
    D3dContext.getBlend s state factor mask

[<UnmanagedCallersOnly(EntryPoint="CoreSetDepthState")>]
let internalSetDepthState (s: int64) (state: int64) (reference: int64) : unit =
    D3dContext.setDepthState s state (int reference)

[<UnmanagedCallersOnly(EntryPoint="CoreGetDepthState")>]
let internalGetDepthState (s: int64) (state: int64) (reference: int64) : unit =
    D3dContext.getDepthState s state reference

[<UnmanagedCallersOnly(EntryPoint="CoreSetRasterState")>]
let internalSetRasterState (s: int64) (state: int64) : unit =
    D3dContext.setRasterState s state

[<UnmanagedCallersOnly(EntryPoint="CoreGetRasterState")>]
let internalGetRasterState (s: int64) (state: int64) : unit =
    D3dContext.getRasterState s state

[<UnmanagedCallersOnly(EntryPoint="CoreSetViewports")>]
let internalSetViewports (s: int64) (count: int64) (source: int64) : unit = D3dContext.setViewports s count source

[<UnmanagedCallersOnly(EntryPoint="CoreGetViewports")>]
let internalGetViewports (s: int64) (count: int64) (target: int64) : unit = D3dContext.getViewports s count target

[<UnmanagedCallersOnly(EntryPoint="CoreSetScissors")>]
let internalSetScissors (s: int64) (count: int64) (source: int64) : unit = D3dContext.setScissors s count source

[<UnmanagedCallersOnly(EntryPoint="CoreGetScissors")>]
let internalGetScissors (s: int64) (count: int64) (target: int64) : unit = D3dContext.getScissors s count target

[<UnmanagedCallersOnly(EntryPoint="CoreMap")>]
let internalMap (s: int64) (resource: int64) (subresource: int64) (kind: int64) (flags: int64) (out: int64) : int =
    D3dContext.map s resource (int subresource) (int kind) (int flags) out

[<UnmanagedCallersOnly(EntryPoint="CoreUnmap")>]
let internalUnmap (s: int64) (resource: int64) (subresource: int64) : unit =
    D3dContext.unmap s resource (int subresource)

[<UnmanagedCallersOnly(EntryPoint="CoreUpdate")>]
let internalUpdate (s: int64) (resource: int64) (subresource: int64) (box: int64)
                   (source: int64) (srcRowPitch: int64) (srcDepthPitch: int64) : unit =
    D3dContext.update s resource (int subresource) box source srcRowPitch srcDepthPitch

[<UnmanagedCallersOnly(EntryPoint="CoreCopySubresourceRegion")>]
let internalCopySubresourceRegion (s: int64) (dst: int64) (dstSub: int64) (dstX: int64) (dstY: int64) (dstZ: int64)
                                  (src: int64) (srcSub: int64) (srcBox: int64) : unit =
    D3dContext.copySubresourceRegion s dst (int dstSub) dstX dstY dstZ src (int srcSub) srcBox

[<UnmanagedCallersOnly(EntryPoint="CoreCopyResource")>]
let internalCopyResource (s: int64) (dst: int64) (src: int64) : unit =
    D3dContext.copyResource s dst src

[<UnmanagedCallersOnly(EntryPoint="CoreDiscardView")>]
let internalDiscardView (s: int64) (view: int64) (rects: int64) (numRects: int64) : unit =
    D3dContext.discardView s view rects numRects

[<UnmanagedCallersOnly(EntryPoint="CoreDiscardResource")>]
let internalDiscardResource (s: int64) (resource: int64) : unit =
    D3dContext.discardResource s resource

[<UnmanagedCallersOnly(EntryPoint="CoreClearView")>]
let internalClearView (s: int64) (view: int64) (color: int64) (rects: int64) (numRects: int64) : unit =
    D3dContext.clearView s view color rects numRects

[<UnmanagedCallersOnly(EntryPoint="CoreSwapContextState")>]
let internalSwapContextState (s: int64) (nextState: int64) (prevOut: int64) : unit =
    D3dContext.swapDeviceContextState s nextState prevOut

[<UnmanagedCallersOnly(EntryPoint="CoreBeginQuery")>]
let internalBeginQuery (s: int64) (asyncObj: int64) : unit = D3dContext.beginQuery s asyncObj

[<UnmanagedCallersOnly(EntryPoint="CoreEndQuery")>]
let internalEndQuery (s: int64) (asyncObj: int64) : unit = D3dContext.endQuery s asyncObj

[<UnmanagedCallersOnly(EntryPoint="CoreGetData")>]
let internalGetData (s: int64) (asyncObj: int64) (data: int64) (dataSize: int64) (flags: int64) : int =
    D3dContext.getData s asyncObj data (int dataSize) (int flags)

[<UnmanagedCallersOnly(EntryPoint="CoreClearTarget")>]
let internalClearTarget (s: int64) (view: int64) (color: int64) : unit = D3dContext.clearTarget s view color

[<UnmanagedCallersOnly(EntryPoint="CoreClearDepthStencil")>]
let internalClearDepthStencil (s: int64) (dsv: int64) (flags: int64) (depthBits: int64) (stencil: int64) : unit =
    D3dContext.clearDepthStencil s dsv (int flags) (int depthBits) (int stencil)

[<UnmanagedCallersOnly(EntryPoint="CoreClearState")>]
let internalClearState (s: int64) : unit = D3dObjects.clearState s

[<UnmanagedCallersOnly(EntryPoint="CoreDraw")>]
let internalDraw (s: int64) (indexed: int64) (count: int64) (instances: int64) (first: int64) (baseVertex: int64) (firstInstance: int64) : unit =
    D3dContext.draw s (indexed <> 0L) count instances first (int baseVertex) firstInstance

// --- swap chain -------------------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint="CorePresent")>]
let internalPresent (s: int64) (chain: int64) (interval: int64) (flags: int64) : int =
    D3dDevice.present s chain interval (int flags)

[<UnmanagedCallersOnly(EntryPoint="CorePresent1")>]
let internalPresent1 (s: int64) (chain: int64) (interval: int64) (flags: int64) (parameters: int64) : int =
    D3dDevice.present1 s chain interval (int flags) parameters

[<UnmanagedCallersOnly(EntryPoint="CoreGetBuffer")>]
let internalGetBuffer (s: int64) (chain: int64) (index: int64) (iid: int64) (out: int64) : int =
    D3dDevice.getBuffer s chain (int index) iid out

[<UnmanagedCallersOnly(EntryPoint="CoreResize")>]
let internalResize (s: int64) (chain: int64) (count: int64) (width: int64) (height: int64) (format: int64) (flags: int64) : int =
    D3dDevice.resize s chain (int count) (int width) (int height) (int format) (int flags)

[<UnmanagedCallersOnly(EntryPoint="CoreGetChainDesc1")>]
let internalGetChainDesc1 (s: int64) (chain: int64) (out: int64) : int =
    D3dDevice.getChainDesc1 s chain out

[<UnmanagedCallersOnly(EntryPoint="CoreGetChainHwnd")>]
let internalGetChainHwnd (chain: int64) (out: int64) : int =
    D3dDevice.getChainHwnd chain out

[<UnmanagedCallersOnly(EntryPoint="CoreSetBgColor")>]
let internalSetBgColor (s: int64) (color: int64) : int = D3dDevice.setBackgroundColor s color

[<UnmanagedCallersOnly(EntryPoint="CoreGetBgColor")>]
let internalGetBgColor (s: int64) (out: int64) : int = D3dDevice.getBackgroundColor s out

[<UnmanagedCallersOnly(EntryPoint="CoreSetRotation")>]
let internalSetRotation (s: int64) (rotation: int64) : int = D3dDevice.setRotation s (int rotation)

[<UnmanagedCallersOnly(EntryPoint="CoreGetRotation")>]
let internalGetRotation (s: int64) (out: int64) : int = D3dDevice.getRotation s out
