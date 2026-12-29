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

[<UnmanagedCallersOnly(EntryPoint="CoreQuery")>]
let internalQuery (s: int64) (o: int64) (iid: int64) (out: int64) : int = D3dObjects.query s o iid out

[<UnmanagedCallersOnly(EntryPoint="CoreAddRef")>]
let internalAddRef (s: int64) (o: int64) : int = D3dObjects.addRef s o

[<UnmanagedCallersOnly(EntryPoint="CoreRelease")>]
let internalRelease (s: int64) (o: int64) : int = D3dObjects.releaseRef s o

/// Return an object with a new reference.
[<UnmanagedCallersOnly(EntryPoint="CoreGive")>]
let internalGive (s: int64) (o: int64) (out: int64) : unit = D3dObjects.giveObject s o out

/// Clear an out parameter, which may be null.
[<UnmanagedCallersOnly(EntryPoint="CoreZero")>]
let internalZero (address: int64) (bytes: int64) : unit = zero address bytes

// --- device -----------------------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint="CoreCreateBuffer")>]
let internalCreateBuffer (s: int64) (desc: int64) (initial: int64) (out: int64) : int =
    D3dDevice.createBuffer s desc initial out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateView")>]
let internalCreateView (s: int64) (resource: int64) (desc: int64) (out: int64) : int =
    D3dDevice.createView s resource desc out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateLayout")>]
let internalCreateLayout (s: int64) (descs: int64) (count: int64) (code: int64) (length: int64) (out: int64) : int =
    D3dShader.createLayout s descs count code length out

[<UnmanagedCallersOnly(EntryPoint="CoreCreateShader")>]
let internalCreateShader (s: int64) (kind: int64) (code: int64) (length: int64) (linkage: int64) (out: int64) : int =
    D3dShader.createShader s (int kind) code length linkage out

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
let internalUpdate (s: int64) (resource: int64) (subresource: int64) (box: int64) (source: int64) : unit =
    D3dContext.update s resource (int subresource) box source

[<UnmanagedCallersOnly(EntryPoint="CoreClearTarget")>]
let internalClearTarget (s: int64) (view: int64) (color: int64) : unit = D3dContext.clearTarget s view color

[<UnmanagedCallersOnly(EntryPoint="CoreClearState")>]
let internalClearState (s: int64) : unit = D3dObjects.clearState s

[<UnmanagedCallersOnly(EntryPoint="CoreDraw")>]
let internalDraw (s: int64) (indexed: int64) (count: int64) (instances: int64) (first: int64) (baseVertex: int64) (firstInstance: int64) : unit =
    D3dContext.draw s (indexed <> 0L) count instances first (int baseVertex) firstInstance

// --- swap chain -------------------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint="CorePresent")>]
let internalPresent (s: int64) (chain: int64) (interval: int64) (flags: int64) : int =
    D3dDevice.present s chain interval (int flags)

[<UnmanagedCallersOnly(EntryPoint="CoreGetBuffer")>]
let internalGetBuffer (s: int64) (chain: int64) (index: int64) (iid: int64) (out: int64) : int =
    D3dDevice.getBuffer s chain (int index) iid out

[<UnmanagedCallersOnly(EntryPoint="CoreResize")>]
let internalResize (s: int64) (chain: int64) (count: int64) (width: int64) (height: int64) (format: int64) (flags: int64) : int =
    D3dDevice.resize s chain (int count) (int width) (int height) (int format) (int flags)
