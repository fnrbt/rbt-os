/// The capability queries and simple state methods of IDirect3D9 and IDirect3DDevice9.
///
/// D3d9.fs validates and stores; this module only narrows its answers, which describe the desktop
/// DLL, to what NtD3d9 renders: X8R8G8B8 targets without depth, textures, shaders or a desktop.
/// Methods use the Win64 convention with every parameter widened to int64, as in NtSurfaces.
module NtMethods

open NtSurfaces

/// D3DCAPS9, in the surface control block, after the objects of NtSurfaces
[<Literal>]
let private CapsOffset = 1024L
[<Literal>]
let private CapsBytes = 304L

[<Literal>]
let private X8R8G8B8 = 22L

let private state () : int64 = NtGraphicsMemory.address ()

/// A UINT, DWORD, BOOL or enum argument: the upper half of its register or stack slot is undefined.
let private low (value: int64) : int64 = value &&& 0xFFFFFFFFL

/// Withdraw D3d9.fs's approval of something that is not supported here. Its errors stand.
let private onlyIf (supported: bool) (result: int) : int64 =
    if result = D3d9.Ok && not supported then int64 D3d9.NotAvailable else int64 result

// --- IDirect3D9 --------------------------------------------------------------
// There is one adapter, without a desktop: it has no identity, display modes or monitor to report.
// These answers are those of the compact DLL in d3d9.c. Failures leave the output untouched.

/// There are no software rasterizers to plug in.
[<NativeCallable>]
let factoryRegisterSoftwareDevice (self: int64) (entry: int64) : int64 = int64 D3d9.NotAvailable

[<NativeCallable>]
let factoryGetAdapterCount (self: int64) : int64 = 1L

[<NativeCallable>]
let factoryGetAdapterIdentifier (self: int64) (adapter: int64) (flags: int64) (out: int64) : int64 =
    int64 D3d9.NotAvailable

[<NativeCallable>]
let factoryGetAdapterModeCount (self: int64) (adapter: int64) (format: int64) : int64 = 0L

/// With no modes, every index is out of range.
[<NativeCallable>]
let factoryEnumAdapterModes (self: int64) (adapter: int64) (format: int64) (mode: int64) (out: int64) : int64 =
    int64 D3d9.InvalidCall

[<NativeCallable>]
let factoryGetAdapterDisplayMode (self: int64) (adapter: int64) (out: int64) : int64 = int64 D3d9.NotAvailable

/// Presenting converts nothing.
[<NativeCallable>]
let factoryCheckDeviceFormatConversion (self: int64) (adapter: int64) (kind: int64) (source: int64)
                                       (destination: int64) : int64 =
    int64 D3d9.NotAvailable

/// A null HMONITOR
[<NativeCallable>]
let factoryGetAdapterMonitor (self: int64) (adapter: int64) : int64 = 0L

[<NativeCallable>]
let factoryCheckType (self: int64) (adapter: int64) (kind: int64) (display: int64) (buffer: int64)
                     (windowed: int64) : int64 =
    let format = low buffer
    D3d9.checkType (state ()) (low adapter) (low kind) (low display) format (low windowed)
    |> onlyIf (format = 0L || format = X8R8G8B8)

/// D3d9.fs already refuses everything but render target and depth surfaces.
[<NativeCallable>]
let factoryCheckFormat (self: int64) (adapter: int64) (kind: int64) (display: int64) (usage: int64)
                       (resource: int64) (format: int64) : int64 =
    D3d9.checkFormat (state ()) (low adapter) (low kind) (low display) (low usage) (low resource) (low format)
    |> onlyIf (low format = X8R8G8B8)

/// The number of quality levels is only written for a supported format.
[<NativeCallable>]
let factoryCheckSamples (self: int64) (adapter: int64) (kind: int64) (format: int64) (windowed: int64)
                        (samples: int64) (levels: int64) : int64 =
    let supported = low format = X8R8G8B8
    let out = if supported then levels else 0L
    D3d9.checkSamples (state ()) (low adapter) (low kind) (low format) (low windowed) (low samples) out
    |> onlyIf supported

[<NativeCallable>]
let factoryCheckDepth (self: int64) (adapter: int64) (kind: int64) (display: int64) (buffer: int64)
                      (depth: int64) : int64 =
    D3d9.checkDepth (state ()) (low adapter) (low kind) (low display) (low buffer) (low depth)
    |> onlyIf false

[<NativeCallable>]
let factoryGetCaps (self: int64) (adapter: int64) (kind: int64) (out: int64) : int64 =
    int64 (D3d9.getCaps (state ()) (low adapter) (low kind) out CapsBytes)

// --- IDirect3DDevice9 --------------------------------------------------------

/// The renderer does not report its memory, so none is claimed.
[<NativeCallable>]
let deviceGetAvailableTextureMem (self: int64) : int64 = 0L

/// The implicit one
[<NativeCallable>]
let deviceGetNumberOfSwapChains (self: int64) : int64 = 1L

// The device owns neither the cursor nor display gamma, and its caps advertise neither. As in
// d3d9.c, these methods do nothing. All but ShowCursor return void, so they cannot report that.

[<NativeCallable>]
let deviceSetCursorPosition (self: int64) (x: int64) (y: int64) (flags: int64) : unit = ()

/// The result is the previous visibility: FALSE, since there is never a device cursor.
[<NativeCallable>]
let deviceShowCursor (self: int64) (visible: int64) : int64 = 0L

[<NativeCallable>]
let deviceSetGammaRamp (self: int64) (chain: int64) (flags: int64) (ramp: int64) : unit = ()

/// There is no ramp to return: the caller's is left untouched.
[<NativeCallable>]
let deviceGetGammaRamp (self: int64) (chain: int64) (ramp: int64) : unit = ()

/// There are no patches. The result is in XMM0.
[<NativeCallable>]
let deviceGetNPatchMode (self: int64) : float32 = 0.0f

/// The default adapter, D3DDEVTYPE_HAL
[<NativeCallable>]
let deviceGetCaps (self: int64) (out: int64) : int64 =
    int64 (D3d9.getCaps (state ()) 0L 1L out CapsBytes)

[<NativeCallable>]
let deviceSetTransform (self: int64) (key: int64) (matrix: int64) : int64 =
    int64 (D3d9.setTransform (state ()) (low key) matrix)

[<NativeCallable>]
let deviceGetTransform (self: int64) (key: int64) (out: int64) : int64 =
    int64 (D3d9.getTransform (state ()) (low key) out)

[<NativeCallable>]
let deviceMultiplyTransform (self: int64) (key: int64) (matrix: int64) : int64 =
    int64 (D3d9.multiplyTransform (state ()) (low key) matrix)

/// Is it valid, but only part of the target? One that fits and has the target's size is all of it.
let private isPartial (s: int64) (viewport: int64) : bool =
    D3d9.validViewport viewport && D3d9.viewportFits s viewport &&
    (D3d9.read32 (viewport + 8L) <> D3d9.get s D3d9.TargetWidth ||
     D3d9.read32 (viewport + 12L) <> D3d9.get s D3d9.TargetHeight)

/// Draws and clears always cover the whole target.
[<NativeCallable>]
let deviceSetViewport (self: int64) (viewport: int64) : int64 =
    let s = state ()
    if viewport <> 0L && isPartial s viewport then int64 D3d9.NotAvailable
    else int64 (D3d9.setViewport s viewport)

[<NativeCallable>]
let deviceGetViewport (self: int64) (out: int64) : int64 = int64 (D3d9.getViewport (state ()) out)

[<NativeCallable>]
let deviceGetTexture (self: int64) (stage: int64) (out: int64) : int64 =
    int64 (D3d9.getNothing (low stage) out)

[<NativeCallable>]
let deviceSetTexture (self: int64) (stage: int64) (texture: int64) : int64 =
    int64 (D3d9.bindNothing (low stage) texture)

/// SetVertexShader and SetPixelShader
[<NativeCallable>]
let deviceSetShader (self: int64) (shader: int64) : int64 = int64 (D3d9.bindNothing 0L shader)

/// GetVertexShader and GetPixelShader
[<NativeCallable>]
let deviceGetShader (self: int64) (out: int64) : int64 = int64 (D3d9.getNothing 0L out)

/// Only stored: the scissor test cannot be enabled.
[<NativeCallable>]
let deviceSetScissorRect (self: int64) (rect: int64) : int64 = int64 (D3d9.setScissorRect (state ()) rect)

[<NativeCallable>]
let deviceGetScissorRect (self: int64) (out: int64) : int64 = int64 (D3d9.getScissorRect (state ()) out)

[<NativeCallable>]
let deviceSetSoftwareVP (self: int64) (software: int64) : int64 =
    int64 (D3d9.setSoftwareVP (state ()) (low software))

/// D3DCREATE_SOFTWARE_VERTEXPROCESSING
[<NativeCallable>]
let deviceGetSoftwareVP (self: int64) : int64 =
    D3d9.flag ((D3d9.get (state ()) D3d9.CreationFlags &&& 0x20L) <> 0L)

// --- installation ------------------------------------------------------------

/// Fill in D3DCAPS9. The memory is zeroed when it is bound, and zero claims nothing. Whether
/// presents are possible is settled before that.
let private putCaps (s: int64) : unit =
    let caps = s + NtGraphicsMemory.RegionBytes + CapsOffset
    D3d9.write32 caps 1L                                    // DeviceType: HAL
    if EnvironmentRuntime.renderPresentReady () then
        D3d9.write32 (caps + 20L) 0x80000000L               // PresentationIntervals: IMMEDIATE
    D3d9.write32 (caps + 28L) 0x400L                        // DevCaps: DRAWPRIMTLVERTEX
    D3d9.write32 (caps + 32L) 0x70L                         // PrimitiveMiscCaps: CULLNONE, CULLCW, CULLCCW
    D3d9.write32 (caps + 180L) D3d9.MaxFullPrimitives       // MaxPrimitiveCount
    D3d9.write32 (caps + 184L) 0xFFFFL                      // MaxVertexIndex
    D3d9.write32 (caps + 188L) 1L                           // MaxStreams
    D3d9.write32 (caps + 192L) D3d9.MaxStride               // MaxStreamStride
    D3d9.write32 (caps + 232L) 1L                           // NumberOfAdaptersInGroup
    D3d9.write32 (caps + 240L) 1L                           // NumSimultaneousRTs
    D3d9.put s D3d9.Caps caps

let private putFactoryMethods (vt: int64) : unit =
    D3d9.ptrWrite64 (vt + 3L * 8L) (int64 (nativeFunctionPointer factoryRegisterSoftwareDevice))
    D3d9.ptrWrite64 (vt + 4L * 8L) (int64 (nativeFunctionPointer factoryGetAdapterCount))
    D3d9.ptrWrite64 (vt + 5L * 8L) (int64 (nativeFunctionPointer factoryGetAdapterIdentifier))
    D3d9.ptrWrite64 (vt + 6L * 8L) (int64 (nativeFunctionPointer factoryGetAdapterModeCount))
    D3d9.ptrWrite64 (vt + 7L * 8L) (int64 (nativeFunctionPointer factoryEnumAdapterModes))
    D3d9.ptrWrite64 (vt + 8L * 8L) (int64 (nativeFunctionPointer factoryGetAdapterDisplayMode))
    D3d9.ptrWrite64 (vt + 9L * 8L) (int64 (nativeFunctionPointer factoryCheckType))
    D3d9.ptrWrite64 (vt + 10L * 8L) (int64 (nativeFunctionPointer factoryCheckFormat))
    D3d9.ptrWrite64 (vt + 11L * 8L) (int64 (nativeFunctionPointer factoryCheckSamples))
    D3d9.ptrWrite64 (vt + 12L * 8L) (int64 (nativeFunctionPointer factoryCheckDepth))
    D3d9.ptrWrite64 (vt + 13L * 8L) (int64 (nativeFunctionPointer factoryCheckDeviceFormatConversion))
    D3d9.ptrWrite64 (vt + 14L * 8L) (int64 (nativeFunctionPointer factoryGetCaps))
    D3d9.ptrWrite64 (vt + 15L * 8L) (int64 (nativeFunctionPointer factoryGetAdapterMonitor))

let private putDeviceMethods (vt: int64) : unit =
    D3d9.ptrWrite64 (vt + 4L * 8L) (int64 (nativeFunctionPointer deviceGetAvailableTextureMem))
    D3d9.ptrWrite64 (vt + 7L * 8L) (int64 (nativeFunctionPointer deviceGetCaps))
    D3d9.ptrWrite64 (vt + 11L * 8L) (int64 (nativeFunctionPointer deviceSetCursorPosition))
    D3d9.ptrWrite64 (vt + 12L * 8L) (int64 (nativeFunctionPointer deviceShowCursor))
    D3d9.ptrWrite64 (vt + 15L * 8L) (int64 (nativeFunctionPointer deviceGetNumberOfSwapChains))
    D3d9.ptrWrite64 (vt + 21L * 8L) (int64 (nativeFunctionPointer deviceSetGammaRamp))
    D3d9.ptrWrite64 (vt + 22L * 8L) (int64 (nativeFunctionPointer deviceGetGammaRamp))
    D3d9.ptrWrite64 (vt + 44L * 8L) (int64 (nativeFunctionPointer deviceSetTransform))
    D3d9.ptrWrite64 (vt + 45L * 8L) (int64 (nativeFunctionPointer deviceGetTransform))
    D3d9.ptrWrite64 (vt + 46L * 8L) (int64 (nativeFunctionPointer deviceMultiplyTransform))
    D3d9.ptrWrite64 (vt + 47L * 8L) (int64 (nativeFunctionPointer deviceSetViewport))
    D3d9.ptrWrite64 (vt + 48L * 8L) (int64 (nativeFunctionPointer deviceGetViewport))
    D3d9.ptrWrite64 (vt + 64L * 8L) (int64 (nativeFunctionPointer deviceGetTexture))
    D3d9.ptrWrite64 (vt + 65L * 8L) (int64 (nativeFunctionPointer deviceSetTexture))
    D3d9.ptrWrite64 (vt + 75L * 8L) (int64 (nativeFunctionPointer deviceSetScissorRect))
    D3d9.ptrWrite64 (vt + 76L * 8L) (int64 (nativeFunctionPointer deviceGetScissorRect))
    D3d9.ptrWrite64 (vt + 77L * 8L) (int64 (nativeFunctionPointer deviceSetSoftwareVP))
    D3d9.ptrWrite64 (vt + 78L * 8L) (int64 (nativeFunctionPointer deviceGetSoftwareVP))
    D3d9.ptrWrite64 (vt + 80L * 8L) (int64 (nativeFunctionPointer deviceGetNPatchMode))
    D3d9.ptrWrite64 (vt + 92L * 8L) (int64 (nativeFunctionPointer deviceSetShader))    // SetVertexShader
    D3d9.ptrWrite64 (vt + 93L * 8L) (int64 (nativeFunctionPointer deviceGetShader))    // GetVertexShader
    D3d9.ptrWrite64 (vt + 107L * 8L) (int64 (nativeFunctionPointer deviceSetShader))   // SetPixelShader
    D3d9.ptrWrite64 (vt + 108L * 8L) (int64 (nativeFunctionPointer deviceGetShader))   // GetPixelShader

/// Set D3d9.Caps and write this module's slots into the two vtables, given their addresses.
/// The memory must be bound. Repeating this is harmless.
let install (factory: int64) (device: int64) : unit =
    let s = state ()
    if s <> 0L && factory <> 0L && device <> 0L then
        putCaps s
        putFactoryMethods factory
        putDeviceMethods device
