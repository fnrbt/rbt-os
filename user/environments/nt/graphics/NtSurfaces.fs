/// IDirect3DSurface9 for the back buffer and one system memory surface, for readback.
/// Both are X8R8G8B8, single-sampled and as large as the back buffer. The objects and pixels are in
/// the memory NtGraphicsMemory borrows, so their addresses are stable. The references an application
/// holds on a surface, taken together, hold one on the device.
/// Methods use the Win64 convention with every parameter and result widened to int64: the upper half
/// of a 32-bit parameter is undefined. Unsupported surface methods fail without side effects.
module NtSurfaces

type NativeCallableAttribute() =
    inherit System.Attribute()

[<D3d9.CompilerIntrinsic("nativeFunctionPointer")>]
let nativeFunctionPointer (fn: 'T) : nativeint = failwith "intrinsic"

/// The device's render target. D3d9Com sets it when it creates or resets the device.
let mutable target: EnvGraphics.Target option = None

// A render submission lets other threads in: they must not lock the surface being filled.
let mutable private copying = false

// Offsets from the end of D3d9Com's region: the vtable, then the two objects.
[<Literal>]
let private BackOffset = 256L
[<Literal>]
let private MemoryOffset = 512L

// Object fields. The vtable pointer is at 0.
[<Literal>]
let private Refs = 8L
[<Literal>]
let private Locked = 16L
[<Literal>]
let private Width = 24L
[<Literal>]
let private Height = 32L

[<Literal>]
let private FormatX8R8G8B8 = 22L
[<Literal>]
let private PoolSystemMemory = 2L
[<Literal>]
let private DriverInternalError = 0x88760827
[<Literal>]
let private NotFound = 0x88760866

let private state () : int64 = NtGraphicsMemory.address ()
let private objects () : int64 = state () + NtGraphicsMemory.RegionBytes
let private backBuffer () : int64 = objects () + BackOffset
let private memorySurface () : int64 = objects () + MemoryOffset
let private pixels () : int64 = objects () + NtGraphicsMemory.SurfaceBytes

let private low32 (value: int64) : int64 = value &&& 0xFFFFFFFFL

let private isDevice (self: int64) : bool =
    let s = state ()
    s <> 0L && self = D3d9.get s D3d9.Device && D3d9.get s D3d9.DeviceRefs > 0L

/// Has a render operation or Reset failed? The target may then be stale until a Reset succeeds.
/// The state must be bound.
let private isLost () : bool = D3d9.get (state ()) D3d9.Lost <> 0L

let private isBackBuffer (self: int64) : bool =
    state () <> 0L && self = backBuffer () && D3d9.get self Refs > 0L

let private isMemory (self: int64) : bool =
    state () <> 0L && self = memorySurface () && D3d9.get self Refs > 0L

let private isSurface (self: int64) : bool = isBackBuffer self || isMemory self

/// Does the application hold the back buffer? Then the device cannot be reset.
let backBufferHeld () : bool = isBackBuffer (backBuffer ())

/// Destroy the target, if any. Is there none now? On failure it stays set, since it is still live.
let destroyTarget () : bool =
    match target with
    | None -> true
    | Some t ->
        let destroyed = EnvGraphics.destroy t
        if destroyed then target <- None
        destroyed

/// Destroy the target once nothing refers to the device. If that fails, D3d9Com refuses to create
/// another device over it.
let retire () : unit =
    let s = state ()
    if s <> 0L && D3d9.get s D3d9.DeviceRefs = 0L then destroyTarget () |> ignore

let private acquire (surface: int64) : int64 =
    let refs = D3d9.get surface Refs + 1L
    if refs = 1L then
        let s = state ()
        D3d9.put surface Locked 0L
        D3d9.put surface Width (D3d9.get s D3d9.BackWidth)
        D3d9.put surface Height (D3d9.get s D3d9.BackHeight)
        D3d9.addRef s 0L D3d9.KindDevice |> ignore
    D3d9.put surface Refs refs
    refs

let private drop (surface: int64) : int64 =
    let refs = D3d9.get surface Refs - 1L
    D3d9.put surface Refs refs
    if refs = 0L then
        D3d9.release (state ()) 0L D3d9.KindDevice |> ignore
        retire ()
    refs

// --- IDirect3DResource9 --------------------------------------------------------
// Shared by surfaces and buffers. As in d3d9.c, resources have no private data. Priorities apply to
// managed video memory, of which there is none, so SetPriority reports the previous priority of zero.

[<NativeCallable>]
let resourceSetPrivateData (self: int64) (guid: int64) (data: int64) (size: int64) (flags: int64) : int64 =
    int64 D3d9.NotAvailable

[<NativeCallable>]
let resourceGetPrivateData (self: int64) (guid: int64) (data: int64) (size: int64) : int64 = int64 NotFound

[<NativeCallable>]
let resourceFreePrivateData (self: int64) (guid: int64) : int64 = int64 NotFound

[<NativeCallable>]
let resourceSetPriority (self: int64) (priority: int64) : int64 = 0L

[<NativeCallable>]
let resourceGetPriority (self: int64) : int64 = 0L

/// Contents are always resident and no upload is ever pending, so there is nothing to load.
[<NativeCallable>]
let resourcePreLoad (self: int64) : unit = ()

/// Write slots 4 to 9 of a resource's vtable.
let installResource (vt: int64) : unit =
    D3d9.ptrWrite64 (vt + 4L * 8L) (int64 (nativeFunctionPointer resourceSetPrivateData))
    D3d9.ptrWrite64 (vt + 5L * 8L) (int64 (nativeFunctionPointer resourceGetPrivateData))
    D3d9.ptrWrite64 (vt + 6L * 8L) (int64 (nativeFunctionPointer resourceFreePrivateData))
    D3d9.ptrWrite64 (vt + 7L * 8L) (int64 (nativeFunctionPointer resourceSetPriority))
    D3d9.ptrWrite64 (vt + 8L * 8L) (int64 (nativeFunctionPointer resourceGetPriority))
    D3d9.ptrWrite64 (vt + 9L * 8L) (int64 (nativeFunctionPointer resourcePreLoad))

// --- IDirect3DSurface9 ---------------------------------------------------------

/// IID_IDirect3DSurface9: 0CFBAF3A-9FF6-429A-99B3-A2796AF8B89B
let private isSurfaceIid (iid: int64) : bool =
    D3d9.ptrRead64 iid = 0x429A9FF60CFBAF3AL && D3d9.ptrRead64 (iid + 8L) = 0x9BB8F86A79A2B399L

[<NativeCallable>]
let surfaceQuery (self: int64) (iid: int64) (out: int64) : int64 =
    if out = 0L then int64 D3d9.BadPointer
    else
        D3d9.ptrWrite64 out 0L
        if iid = 0L then int64 D3d9.BadPointer
        elif not (isSurface self) then int64 D3d9.InvalidCall
        elif isSurfaceIid iid || D3d9.sameIid (state ()) iid 0L || D3d9.sameIid (state ()) iid D3d9.IidResource then
            acquire self |> ignore
            D3d9.ptrWrite64 out self
            int64 D3d9.Ok
        else int64 D3d9.NoInterface

[<NativeCallable>]
let surfaceAddRef (self: int64) : int64 = if isSurface self then acquire self else 0L

[<NativeCallable>]
let surfaceRelease (self: int64) : int64 = if isSurface self then drop self else 0L

[<NativeCallable>]
let surfaceGetDevice (self: int64) (out: int64) : int64 =
    if isSurface self then int64 (D3d9.getParent (state ()) D3d9.KindDevice out)
    else int64 D3d9.InvalidCall

/// D3DRTYPE_SURFACE
[<NativeCallable>]
let surfaceGetType (self: int64) : int64 = 1L

/// As in textures.c, the container of a surface outside a texture is the device. There is no swap
/// chain object, so asking for one gives E_NOINTERFACE.
[<NativeCallable>]
let surfaceGetContainer (self: int64) (iid: int64) (out: int64) : int64 =
    if out = 0L then int64 D3d9.InvalidCall
    else
        D3d9.ptrWrite64 out 0L
        if not (isSurface self) then int64 D3d9.InvalidCall
        else
            let s = state ()
            int64 (D3d9.query s (D3d9.get s D3d9.Device) D3d9.KindDevice iid out)

/// D3DSURFACE_DESC
[<NativeCallable>]
let surfaceGetDesc (self: int64) (out: int64) : int64 =
    if out = 0L || not (isSurface self) then int64 D3d9.InvalidCall
    else
        let memory = isMemory self
        D3d9.write32 out FormatX8R8G8B8
        D3d9.write32 (out + 4L) 1L                                          // D3DRTYPE_SURFACE
        D3d9.write32 (out + 8L) (if memory then 0L else 1L)                 // D3DUSAGE_RENDERTARGET
        D3d9.write32 (out + 12L) (if memory then PoolSystemMemory else 0L)  // D3DPOOL_DEFAULT
        D3d9.write32 (out + 16L) 0L
        D3d9.write32 (out + 20L) 0L
        D3d9.write32 (out + 24L) (D3d9.get self Width)
        D3d9.write32 (out + 28L) (D3d9.get self Height)
        int64 D3d9.Ok

/// The byte offset of a RECT, which may be null, or -1 if it is not inside the surface.
let private rectOffset (surface: int64) (rect: int64) : int64 =
    if rect = 0L then 0L
    else
        let left = int64 (D3d9.ptrRead32 rect)
        let top = int64 (D3d9.ptrRead32 (rect + 4L))
        let right = int64 (D3d9.ptrRead32 (rect + 8L))
        let bottom = int64 (D3d9.ptrRead32 (rect + 12L))
        let width = D3d9.get surface Width
        if left < 0L || top < 0L || right <= left || bottom <= top ||
           right > width || bottom > D3d9.get surface Height then -1L
        else (top * width + left) * 4L

[<NativeCallable>]
let surfaceLockRect (self: int64) (out: int64) (rect: int64) (flags: int64) : int64 =
    if out = 0L then int64 D3d9.InvalidCall
    else
        // D3DLOCKED_RECT: Pitch, pBits
        D3d9.write32 out 0L
        D3d9.ptrWrite64 (out + 8L) 0L
        // READONLY, NOSYSLOCK, DONOTWAIT, NO_DIRTY_UPDATE. DISCARD needs a dynamic surface.
        if not (isMemory self) || copying || D3d9.get self Locked <> 0L ||
           (low32 flags &&& 0xC810L) <> low32 flags then int64 D3d9.InvalidCall
        else
            let offset = rectOffset self rect
            if offset < 0L then int64 D3d9.InvalidCall
            else
                D3d9.put self Locked 1L
                D3d9.write32 out (D3d9.get self Width * 4L)
                D3d9.ptrWrite64 (out + 8L) (pixels () + offset)
                int64 D3d9.Ok

[<NativeCallable>]
let surfaceUnlockRect (self: int64) : int64 =
    if not (isMemory self) || D3d9.get self Locked = 0L then int64 D3d9.InvalidCall
    else
        D3d9.put self Locked 0L
        int64 D3d9.Ok

/// There is no GDI.
[<NativeCallable>]
let surfaceGetDC (self: int64) (out: int64) : int64 =
    if out <> 0L then D3d9.ptrWrite64 out 0L
    int64 D3d9.NotAvailable

/// As in textures.c
[<NativeCallable>]
let surfaceReleaseDC (self: int64) (dc: int64) : int64 = int64 D3d9.NotAvailable

// --- IDirect3DDevice9 ----------------------------------------------------------

/// Return the back buffer if `valid` holds for the other arguments.
let private getBackBuffer (self: int64) (valid: bool) (out: int64) : int64 =
    if out = 0L then int64 D3d9.InvalidCall
    else
        D3d9.ptrWrite64 out 0L
        if not valid || not (isDevice self) then int64 D3d9.InvalidCall
        elif isLost () then int64 D3d9.DeviceLost
        elif target.IsNone then int64 D3d9.InvalidCall
        else
            acquire (backBuffer ()) |> ignore
            D3d9.ptrWrite64 out (backBuffer ())
            int64 D3d9.Ok

/// The only type is D3DBACKBUFFER_TYPE_MONO, 0.
[<NativeCallable>]
let deviceGetBackBuffer (self: int64) (chain: int64) (index: int64) (kind: int64) (out: int64) : int64 =
    getBackBuffer self (low32 chain = 0L && low32 index = 0L && low32 kind = 0L) out

/// The one render target is always the back buffer.
[<NativeCallable>]
let deviceGetRenderTarget (self: int64) (index: int64) (out: int64) : int64 =
    getBackBuffer self (low32 index = 0L) out

/// Devices have no depth surface.
[<NativeCallable>]
let deviceGetDepthStencilSurface (self: int64) (out: int64) : int64 =
    if out = 0L then int64 D3d9.InvalidCall
    else
        D3d9.ptrWrite64 out 0L
        int64 NotFound

[<NativeCallable>]
let deviceCreateOffscreenPlainSurface (self: int64) (width: int64) (height: int64) (format: int64) (pool: int64)
                                      (out: int64) (shared: int64) : int64 =
    if out = 0L then int64 D3d9.InvalidCall
    else
        D3d9.ptrWrite64 out 0L
        if not (isDevice self) || shared <> 0L || low32 width = 0L || low32 height = 0L then int64 D3d9.InvalidCall
        else
            let s = state ()
            let backWidth = D3d9.get s D3d9.BackWidth
            let backHeight = D3d9.get s D3d9.BackHeight
            if low32 format <> FormatX8R8G8B8 || low32 pool <> PoolSystemMemory ||
               low32 width <> backWidth || low32 height <> backHeight then int64 D3d9.NotAvailable
            // There is memory for one surface, of the size that was bound.
            elif D3d9.get (memorySurface ()) Refs <> 0L ||
                 backWidth * backHeight > NtGraphicsMemory.width () * NtGraphicsMemory.height () then
                int64 D3d9.OutOfVideoMemory
            else
                acquire (memorySurface ()) |> ignore
                D3d9.ptrWrite64 out (memorySurface ())
                int64 D3d9.Ok

[<NativeCallable>]
let deviceGetRenderTargetData (self: int64) (source: int64) (destination: int64) : int64 =
    if not (isDevice self) then int64 D3d9.InvalidCall
    // Before the surfaces: after a failed Reset the application cannot hold a valid source.
    elif isLost () then int64 D3d9.DeviceLost
    elif not (isBackBuffer source) || not (isMemory destination) ||
       copying || D3d9.get destination Locked <> 0L ||
       D3d9.get source Width <> D3d9.get destination Width ||
       D3d9.get source Height <> D3d9.get destination Height then int64 D3d9.InvalidCall
    else
        match target with
        | None -> int64 D3d9.InvalidCall
        | Some t ->
            let width = D3d9.get destination Width
            let height = D3d9.get destination Height
            let bits = pixels ()
            // Another thread may release the surfaces, and with them the device, during the copy.
            acquire source |> ignore
            acquire destination |> ignore
            copying <- true
            let copied : bool =
                EnvGraphics.readPixels t 0 0 (int width) (int height) (fun x y (argb: uint32) ->
                    D3d9.ptrWrite32 (bits + (int64 y * width + int64 x) * 4L) (int argb))
            copying <- false
            drop destination |> ignore
            drop source |> ignore
            if copied then int64 D3d9.Ok else int64 DriverInternalError

// --- installation --------------------------------------------------------------

/// The surface vtable: 17 slots
let methods () : int64 = objects ()

/// Install the surface methods, and the device methods that return or read surfaces.
/// The memory must be bound. Repeating this is harmless.
let initialize (deviceVtable: int64) : unit =
    if state () <> 0L && deviceVtable <> 0L then
        let vt = methods ()
        installResource vt
        D3d9.ptrWrite64 vt (int64 (nativeFunctionPointer surfaceQuery))
        D3d9.ptrWrite64 (vt + 1L * 8L) (int64 (nativeFunctionPointer surfaceAddRef))
        D3d9.ptrWrite64 (vt + 2L * 8L) (int64 (nativeFunctionPointer surfaceRelease))
        D3d9.ptrWrite64 (vt + 3L * 8L) (int64 (nativeFunctionPointer surfaceGetDevice))
        D3d9.ptrWrite64 (vt + 10L * 8L) (int64 (nativeFunctionPointer surfaceGetType))
        D3d9.ptrWrite64 (vt + 11L * 8L) (int64 (nativeFunctionPointer surfaceGetContainer))
        D3d9.ptrWrite64 (vt + 12L * 8L) (int64 (nativeFunctionPointer surfaceGetDesc))
        D3d9.ptrWrite64 (vt + 13L * 8L) (int64 (nativeFunctionPointer surfaceLockRect))
        D3d9.ptrWrite64 (vt + 14L * 8L) (int64 (nativeFunctionPointer surfaceUnlockRect))
        D3d9.ptrWrite64 (vt + 15L * 8L) (int64 (nativeFunctionPointer surfaceGetDC))
        D3d9.ptrWrite64 (vt + 16L * 8L) (int64 (nativeFunctionPointer surfaceReleaseDC))
        D3d9.ptrWrite64 (backBuffer ()) vt
        D3d9.ptrWrite64 (memorySurface ()) vt
        D3d9.ptrWrite64 (deviceVtable + 18L * 8L) (int64 (nativeFunctionPointer deviceGetBackBuffer))
        D3d9.ptrWrite64 (deviceVtable + 32L * 8L) (int64 (nativeFunctionPointer deviceGetRenderTargetData))
        D3d9.ptrWrite64 (deviceVtable + 36L * 8L) (int64 (nativeFunctionPointer deviceCreateOffscreenPlainSurface))
        D3d9.ptrWrite64 (deviceVtable + 38L * 8L) (int64 (nativeFunctionPointer deviceGetRenderTarget))
        D3d9.ptrWrite64 (deviceVtable + 40L * 8L) (int64 (nativeFunctionPointer deviceGetDepthStencilSurface))
