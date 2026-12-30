/// Win64 COM surface of Direct3D 9 for pretransformed, diffuse-colored triangles.
///
/// D3d9.fs owns validation, buffers, vertex processing and lifetimes; EnvGraphics renders. This
/// module lays out the native objects that D3d9.fs expects and connects the two. There is one
/// device, used from one thread. NtSurfaces, NtMethods and NtRejections fill the other vtable
/// slots; no factory is created unless every slot is filled.
module NtD3d9

open NtSurfaces

// --- region layout -----------------------------------------------------------
// Offsets in the zeroed region of NtGraphicsMemory. struct State, 2216 bytes, comes first.

[<Literal>]
let FactoryObject = 2304L
[<Literal>]
let DeviceObject = 2312L
/// Pointers to the IIDs, by object kind
[<Literal>]
let IidTable = 2320L
[<Literal>]
let IidData = 2384L
/// 17 slots
[<Literal>]
let FactoryMethods = 2496L
/// 119 slots
[<Literal>]
let DeviceMethods = 2640L
/// 14 slots
[<Literal>]
let VertexMethods = 3600L
/// 14 slots
[<Literal>]
let IndexMethods = 3712L
/// BufferCount entries of D3d9.BufferStride bytes, which end at FrameData
[<Literal>]
let BufferTable = 4096L
[<Literal>]
let BufferCount = 64L
/// D3d9.Capacity bytes, which end at ArenaData
[<Literal>]
let FrameData = 10240L
[<Literal>]
let ArenaData = 43008L

/// D3DFVF_XYZRHW | D3DFVF_DIFFUSE
[<Literal>]
let SupportedFvf = 0x44L

/// D3DRS_CULLMODE
[<Literal>]
let CullMode = 22L

// --- state -------------------------------------------------------------------

/// Address of struct State, or 0 before the first factory.
let mutable private state = 0L

/// A UINT, DWORD, BOOL or enum argument: the upper half of its register or stack slot is undefined.
let private low (value: int64) : int64 = value &&& 0xFFFFFFFFL

let private isLost () : bool = D3d9.get state D3d9.Lost <> 0L

/// The result of a render operation. A failed one loses the device until a Reset succeeds.
let private rendered (succeeded: bool) : int64 =
    if succeeded then int64 D3d9.Ok
    else
        D3d9.put state D3d9.Lost 1L
        int64 D3d9.DeviceLost

/// Any object may hold the last device reference, so each release may retire the target.
let private releaseObject (self: int64) (kind: int64) : int64 =
    let refs = D3d9.release state self kind
    NtSurfaces.retire ()
    refs

// --- draws -------------------------------------------------------------------

let private packetVertex (index: int) : EnvGraphics.Vertex =
    let at = D3d9.get state D3d9.Frame + int64 index * D3d9.VertexBytes
    let r = EnvGraphics.unorm8 (D3d9.ptrRead32 (at + 16L))
    let g = EnvGraphics.unorm8 (D3d9.ptrRead32 (at + 20L))
    let b = EnvGraphics.unorm8 (D3d9.ptrRead32 (at + 24L))
    let a = EnvGraphics.unorm8 (D3d9.ptrRead32 (at + 28L))
    { X = D3d9.ptrRead32 at
      Y = D3d9.ptrRead32 (at + 4L)
      Z = D3d9.ptrRead32 (at + 8L)
      W = D3d9.ptrRead32 (at + 12L)
      Argb = (uint32 a <<< 24) ||| (uint32 r <<< 16) ||| (uint32 g <<< 8) ||| uint32 b }

/// D3DCULL values are the cull modes of EnvGraphics.
let private drawPacket () : bool =
    match NtSurfaces.target with
    | None -> false
    | Some t ->
        EnvGraphics.drawCulled t (int (D3d9.get state D3d9.Cull)) (int (D3d9.get state D3d9.PacketVertices)) packetVertex

/// Render the packets of a draw. Each step takes at least one more triangle, so this ends.
let private finishDraw (first: int) : int64 =
    let mutable step = first
    let mutable result = int64 first
    while step = D3d9.NeedFlush do
        result <- rendered (drawPacket ())
        if result = int64 D3d9.Ok then
            step <- D3d9.drawStep state
            result <- int64 step
        else step <- D3d9.DeviceLost
    result

// --- IDirect3D9 --------------------------------------------------------------

[<NativeCallable>]
let factoryQuery (self: int64) (iid: int64) (out: int64) : int64 =
    int64 (D3d9.query state self D3d9.KindFactory iid out)

[<NativeCallable>]
let factoryAddRef (self: int64) : int64 = D3d9.addRef state self D3d9.KindFactory

[<NativeCallable>]
let factoryRelease (self: int64) : int64 = releaseObject self D3d9.KindFactory

/// Create a target with the back buffer size that D3d9.fs has accepted. There must be none.
let private createTarget () : bool =
    NtSurfaces.target <- EnvGraphics.create (int (D3d9.get state D3d9.BackWidth)) (int (D3d9.get state D3d9.BackHeight))
    NtSurfaces.target.IsSome

/// Create the target of the device that D3d9.fs has accepted, or take the device back.
let private startTarget (out: int64) : int64 =
    if createTarget () then int64 D3d9.Ok
    else
        D3d9.ptrWrite64 out 0L
        releaseObject (D3d9.get state D3d9.Device) D3d9.KindDevice |> ignore
        int64 D3d9.NotAvailable

/// Is there a target without a device, because destroying it failed? Creating another would leak it.
let private targetStranded () : bool =
    D3d9.get state D3d9.DeviceRefs = 0L && NtSurfaces.target.IsSome

/// Does it ask for a depth surface, a format other than UNKNOWN (the default) or X8R8G8B8, or more
/// than the granted render target? D3d9.fs would also accept A8R8G8B8.
let private unsupportedTarget (pp: int64) : bool =
    let format = D3d9.read32 (pp + 8L)
    (format <> 0L && format <> 22L) ||
    D3d9.read32 (pp + 44L) <> 0L ||
    D3d9.read32 pp > NtGraphicsMemory.width () ||
    D3d9.read32 (pp + 4L) > NtGraphicsMemory.height ()

[<NativeCallable>]
let factoryCreateDevice (self: int64) (adapter: int64) (kind: int64) (focus: int64) (flags: int64)
                        (pp: int64) (out: int64) : int64 =
    if out = 0L || pp = 0L then
        if out <> 0L then D3d9.ptrWrite64 out 0L
        int64 D3d9.InvalidCall
    else
        D3d9.ptrWrite64 out 0L
        let requested = D3d9.ptrRead64 (pp + 32L)
        let window = if requested <> 0L then requested else focus
        let exists = D3d9.flag (window <> 0L && window = NtGraphicsMemory.window ())
        if exists = 0L then int64 D3d9.InvalidCall
        elif unsupportedTarget pp then int64 D3d9.NotAvailable
        elif targetStranded () then int64 D3d9.DeviceLost
        else
            D3d9.put state D3d9.ClientWidth (NtGraphicsMemory.width ())
            D3d9.put state D3d9.ClientHeight (NtGraphicsMemory.height ())
            let created = D3d9.createDevice state (low adapter) (low kind) window exists (low flags) pp out
            if created <> D3d9.Ok then int64 created
            else
                D3d9.put state D3d9.FocusWindow focus
                startTarget out

// --- IDirect3DDevice9 --------------------------------------------------------

[<NativeCallable>]
let deviceQuery (self: int64) (iid: int64) (out: int64) : int64 =
    int64 (D3d9.query state self D3d9.KindDevice iid out)

[<NativeCallable>]
let deviceAddRef (self: int64) : int64 = D3d9.addRef state self D3d9.KindDevice

[<NativeCallable>]
let deviceRelease (self: int64) : int64 = releaseObject self D3d9.KindDevice

[<NativeCallable>]
let deviceCooperativeLevel (self: int64) : int64 =
    let window = D3d9.get state D3d9.Window
    let exists = window <> 0L && window = NtGraphicsMemory.window ()
    int64 (D3d9.cooperativeLevel state (D3d9.flag exists))

/// A refused Reset changes nothing. Once D3d9.reset has accepted one, failing to replace the target
/// loses the device, and a later Reset may recover it. A target that cannot be destroyed is kept, so
/// that the next attempt, or the last release, can destroy it.
[<NativeCallable>]
let deviceReset (self: int64) (pp: int64) : int64 =
    if pp = 0L || D3d9.get state D3d9.DeviceRefs = 0L || D3d9.get state D3d9.InScene <> 0L ||
       NtSurfaces.backBufferHeld () then int64 D3d9.InvalidCall
    elif unsupportedTarget pp then int64 D3d9.NotAvailable
    else
        let accepted = D3d9.reset state pp
        if accepted <> D3d9.Ok then int64 accepted
        else rendered (NtSurfaces.destroyTarget () && createTarget ())

[<NativeCallable>]
let deviceGetDirect3D (self: int64) (out: int64) : int64 =
    int64 (D3d9.getParent state D3d9.KindFactory out)

[<NativeCallable>]
let deviceGetCreation (self: int64) (out: int64) : int64 = int64 (D3d9.getCreation state out)

/// Without an exporter nothing can be shown, but the device stays usable for draws and readback.
[<NativeCallable>]
let devicePresent (self: int64) (src: int64) (dst: int64) (window: int64) (dirty: int64) : int64 =
    let allowed = D3d9.checkPresent state src dst window dirty
    if allowed <> D3d9.Ok then int64 allowed
    elif not (EnvironmentRuntime.renderPresentReady ()) then int64 D3d9.NotAvailable
    else
        match NtSurfaces.target with
        | None -> int64 D3d9.DeviceLost
        | Some t -> rendered (EnvGraphics.present t)

[<NativeCallable>]
let deviceCreateVertexBuffer (self: int64) (length: int64) (usage: int64) (fvf: int64) (pool: int64)
                             (out: int64) (shared: int64) : int64 =
    int64 (D3d9.createBuffer state D3d9.KindVertex (low length) (low usage) (low fvf) (low pool) out shared)

[<NativeCallable>]
let deviceCreateIndexBuffer (self: int64) (length: int64) (usage: int64) (format: int64) (pool: int64)
                            (out: int64) (shared: int64) : int64 =
    int64 (D3d9.createBuffer state D3d9.KindIndex (low length) (low usage) (low format) (low pool) out shared)

[<NativeCallable>]
let deviceBeginScene (self: int64) : int64 = int64 (D3d9.beginScene state)

[<NativeCallable>]
let deviceEndScene (self: int64) : int64 = int64 (D3d9.endScene state)

/// Z and stencil arrive on the stack, Z as its float32 bits. Without a depth surface D3d9.clear
/// only accepts D3DCLEAR_TARGET, and the viewport is always the whole target.
[<NativeCallable>]
let deviceClear (self: int64) (count: int64) (rects: int64) (flags: int64) (color: int64) (z: int64)
                (stencil: int64) : int64 =
    if isLost () then int64 D3d9.DeviceLost
    else
        let allowed = D3d9.clear state (low count) rects (low flags) (low color) (low z)
        if allowed = D3d9.NeedFlush then int64 D3d9.NotAvailable // Rectangles
        elif allowed <> D3d9.Ok then int64 allowed
        else
            match NtSurfaces.target with
            | None -> int64 D3d9.DeviceLost
            | Some t -> rendered (EnvGraphics.clear t (uint32 (low color)))

/// Only D3DRS_CULLMODE is supported; D3d9.fs would also accept states that draws here ignore.
[<NativeCallable>]
let deviceSetRenderState (self: int64) (key: int64) (value: int64) : int64 =
    if low key <> CullMode then int64 D3d9.InvalidCall
    else int64 (D3d9.setRenderState state CullMode (low value))

[<NativeCallable>]
let deviceGetRenderState (self: int64) (key: int64) (out: int64) : int64 =
    if low key <> CullMode then int64 D3d9.InvalidCall
    else int64 (D3d9.getRenderState state CullMode out)

[<NativeCallable>]
let deviceDrawPrimitive (self: int64) (kind: int64) (start: int64) (count: int64) : int64 =
    if isLost () then int64 D3d9.DeviceLost
    else finishDraw (D3d9.drawPrimitive state (low kind) (low start) (low count))

[<NativeCallable>]
let deviceDrawPrimitiveUP (self: int64) (kind: int64) (count: int64) (data: int64) (stride: int64) : int64 =
    if isLost () then int64 D3d9.DeviceLost
    else finishDraw (D3d9.drawUP state (low kind) (low count) data (low stride))

/// The base vertex is an INT: it may be negative.
[<NativeCallable>]
let deviceDrawIndexed (self: int64) (kind: int64) (baseVertex: int64) (lowest: int64) (vertices: int64)
                      (start: int64) (count: int64) : int64 =
    if isLost () then int64 D3d9.DeviceLost
    else
        finishDraw (D3d9.drawIndexed state (low kind) (D3d9.signed32 baseVertex) (low lowest) (low vertices)
                        (low start) (low count))

[<NativeCallable>]
let deviceDrawIndexedUP (self: int64) (kind: int64) (lowest: int64) (vertices: int64) (count: int64)
                        (indices: int64) (format: int64) (data: int64) (stride: int64) : int64 =
    if isLost () then int64 D3d9.DeviceLost
    else
        finishDraw (D3d9.drawIndexedUP state (low kind) (low lowest) (low vertices) (low count) indices
                        (low format) data (low stride))

/// Every draw needs an FVF, so refusing the others here keeps them out of draws too.
[<NativeCallable>]
let deviceSetFVF (self: int64) (fvf: int64) : int64 =
    if low fvf = SupportedFvf then int64 (D3d9.setFVF state SupportedFvf)
    elif D3d9.fvfSize (low fvf) < 0L then int64 D3d9.InvalidCall
    else int64 D3d9.NotAvailable

[<NativeCallable>]
let deviceGetFVF (self: int64) (out: int64) : int64 = int64 (D3d9.getFVF state out)

[<NativeCallable>]
let deviceSetStreamSource (self: int64) (stream: int64) (buffer: int64) (offset: int64) (stride: int64) : int64 =
    int64 (D3d9.setStream state (low stream) buffer (low offset) (low stride))

[<NativeCallable>]
let deviceGetStreamSource (self: int64) (stream: int64) (out: int64) (offset: int64) (stride: int64) : int64 =
    int64 (D3d9.getStream state (low stream) out offset stride)

[<NativeCallable>]
let deviceSetIndices (self: int64) (buffer: int64) : int64 = int64 (D3d9.setIndices state buffer)

[<NativeCallable>]
let deviceGetIndices (self: int64) (out: int64) : int64 = int64 (D3d9.getIndices state out)

// --- IDirect3DVertexBuffer9 and IDirect3DIndexBuffer9 ------------------------

[<NativeCallable>]
let bufferQuery (self: int64) (iid: int64) (out: int64) : int64 =
    int64 (D3d9.query state self (D3d9.get self D3d9.BufferKind) iid out)

[<NativeCallable>]
let bufferAddRef (self: int64) : int64 = D3d9.addRef state self (D3d9.get self D3d9.BufferKind)

[<NativeCallable>]
let bufferRelease (self: int64) : int64 = releaseObject self (D3d9.get self D3d9.BufferKind)

[<NativeCallable>]
let bufferGetDevice (self: int64) (out: int64) : int64 = int64 (D3d9.getParent state D3d9.KindDevice out)

/// D3DRTYPE_VERTEXBUFFER or D3DRTYPE_INDEXBUFFER
[<NativeCallable>]
let bufferGetType (self: int64) : int64 =
    if D3d9.get self D3d9.BufferKind = D3d9.KindVertex then 6L else 7L

[<NativeCallable>]
let bufferLock (self: int64) (offset: int64) (size: int64) (out: int64) (flags: int64) : int64 =
    int64 (D3d9.lockBuffer state self (low offset) (low size) out (low flags))

[<NativeCallable>]
let bufferUnlock (self: int64) : int64 = int64 (D3d9.unlockBuffer self)

[<NativeCallable>]
let bufferGetDesc (self: int64) (out: int64) : int64 = int64 (D3d9.bufferDesc self out)

// --- native state ------------------------------------------------------------

/// Write an IID as its four little-endian words.
let private putIid (region: int64) (kind: int64) (a: int64) (b: int64) (c: int64) (d: int64) : unit =
    let iid = region + IidData + kind * 16L
    D3d9.write32 iid a
    D3d9.write32 (iid + 4L) b
    D3d9.write32 (iid + 8L) c
    D3d9.write32 (iid + 12L) d
    D3d9.ptrWrite64 (region + IidTable + kind * 8L) iid

let private putIids (region: int64) : unit =
    // IUnknown: 00000000-0000-0000-C000-000000000046
    putIid region 0L 0L 0L 0x000000C0L 0x46000000L
    // IDirect3D9: 81BDCBCA-64D4-426D-AE8D-AD0147F4275C
    putIid region D3d9.KindFactory 0x81BDCBCAL 0x426D64D4L 0x01AD8DAEL 0x5C27F447L
    // IDirect3DDevice9: D0223B96-BF7A-43FD-92BD-A43B0D82B9EB
    putIid region D3d9.KindDevice 0xD0223B96L 0x43FDBF7AL 0x3BA4BD92L 0xEBB9820DL
    // IDirect3DResource9: 05EEC05D-8F7D-4362-B999-D1BAF357C704
    putIid region D3d9.IidResource 0x05EEC05DL 0x43628F7DL 0xBAD199B9L 0x04C757F3L
    // IDirect3DVertexBuffer9: B64BB1B5-FD70-4DF6-BF91-19D0A12455E3
    putIid region D3d9.KindVertex 0xB64BB1B5L 0x4DF6FD70L 0xD01991BFL 0xE35524A1L
    // IDirect3DIndexBuffer9: 7C9DD65E-D3F7-4529-ACEE-785830ACDE35
    putIid region D3d9.KindIndex 0x7C9DD65EL 0x4529D3F7L 0x5878EEACL 0x35DEAC30L

let private putFactoryMethods (vt: int64) : unit =
    D3d9.ptrWrite64 (vt + 0L * 8L) (int64 (nativeFunctionPointer factoryQuery))
    D3d9.ptrWrite64 (vt + 1L * 8L) (int64 (nativeFunctionPointer factoryAddRef))
    D3d9.ptrWrite64 (vt + 2L * 8L) (int64 (nativeFunctionPointer factoryRelease))
    D3d9.ptrWrite64 (vt + 16L * 8L) (int64 (nativeFunctionPointer factoryCreateDevice))

let private putDeviceMethods (vt: int64) : unit =
    D3d9.ptrWrite64 (vt + 0L * 8L) (int64 (nativeFunctionPointer deviceQuery))
    D3d9.ptrWrite64 (vt + 1L * 8L) (int64 (nativeFunctionPointer deviceAddRef))
    D3d9.ptrWrite64 (vt + 2L * 8L) (int64 (nativeFunctionPointer deviceRelease))
    D3d9.ptrWrite64 (vt + 3L * 8L) (int64 (nativeFunctionPointer deviceCooperativeLevel))
    D3d9.ptrWrite64 (vt + 6L * 8L) (int64 (nativeFunctionPointer deviceGetDirect3D))
    D3d9.ptrWrite64 (vt + 9L * 8L) (int64 (nativeFunctionPointer deviceGetCreation))
    D3d9.ptrWrite64 (vt + 16L * 8L) (int64 (nativeFunctionPointer deviceReset))
    D3d9.ptrWrite64 (vt + 17L * 8L) (int64 (nativeFunctionPointer devicePresent))
    D3d9.ptrWrite64 (vt + 26L * 8L) (int64 (nativeFunctionPointer deviceCreateVertexBuffer))
    D3d9.ptrWrite64 (vt + 27L * 8L) (int64 (nativeFunctionPointer deviceCreateIndexBuffer))
    D3d9.ptrWrite64 (vt + 41L * 8L) (int64 (nativeFunctionPointer deviceBeginScene))
    D3d9.ptrWrite64 (vt + 42L * 8L) (int64 (nativeFunctionPointer deviceEndScene))
    D3d9.ptrWrite64 (vt + 43L * 8L) (int64 (nativeFunctionPointer deviceClear))
    D3d9.ptrWrite64 (vt + 57L * 8L) (int64 (nativeFunctionPointer deviceSetRenderState))
    D3d9.ptrWrite64 (vt + 58L * 8L) (int64 (nativeFunctionPointer deviceGetRenderState))
    D3d9.ptrWrite64 (vt + 81L * 8L) (int64 (nativeFunctionPointer deviceDrawPrimitive))
    D3d9.ptrWrite64 (vt + 82L * 8L) (int64 (nativeFunctionPointer deviceDrawIndexed))
    D3d9.ptrWrite64 (vt + 83L * 8L) (int64 (nativeFunctionPointer deviceDrawPrimitiveUP))
    D3d9.ptrWrite64 (vt + 84L * 8L) (int64 (nativeFunctionPointer deviceDrawIndexedUP))
    D3d9.ptrWrite64 (vt + 89L * 8L) (int64 (nativeFunctionPointer deviceSetFVF))
    D3d9.ptrWrite64 (vt + 90L * 8L) (int64 (nativeFunctionPointer deviceGetFVF))
    D3d9.ptrWrite64 (vt + 100L * 8L) (int64 (nativeFunctionPointer deviceSetStreamSource))
    D3d9.ptrWrite64 (vt + 101L * 8L) (int64 (nativeFunctionPointer deviceGetStreamSource))
    D3d9.ptrWrite64 (vt + 104L * 8L) (int64 (nativeFunctionPointer deviceSetIndices))
    D3d9.ptrWrite64 (vt + 105L * 8L) (int64 (nativeFunctionPointer deviceGetIndices))

/// The vtable of vertex or of index buffers
let private putBufferMethods (vt: int64) : unit =
    D3d9.ptrWrite64 (vt + 0L * 8L) (int64 (nativeFunctionPointer bufferQuery))
    D3d9.ptrWrite64 (vt + 1L * 8L) (int64 (nativeFunctionPointer bufferAddRef))
    D3d9.ptrWrite64 (vt + 2L * 8L) (int64 (nativeFunctionPointer bufferRelease))
    D3d9.ptrWrite64 (vt + 3L * 8L) (int64 (nativeFunctionPointer bufferGetDevice))
    NtSurfaces.installResource vt
    D3d9.ptrWrite64 (vt + 10L * 8L) (int64 (nativeFunctionPointer bufferGetType))
    D3d9.ptrWrite64 (vt + 11L * 8L) (int64 (nativeFunctionPointer bufferLock))
    D3d9.ptrWrite64 (vt + 12L * 8L) (int64 (nativeFunctionPointer bufferUnlock))
    D3d9.ptrWrite64 (vt + 13L * 8L) (int64 (nativeFunctionPointer bufferGetDesc))

let private isFilled (vt: int64) (slots: int64) : bool =
    let mutable slot = 0L
    while slot < slots && D3d9.ptrRead64 (vt + slot * 8L) <> 0L do
        slot <- slot + 1L
    slot = slots

/// Write every vtable, then check that no slot was missed: a null one would crash its caller.
let private installMethods (region: int64) : bool =
    let factory = region + FactoryMethods
    let device = region + DeviceMethods
    putFactoryMethods factory
    putDeviceMethods device
    putBufferMethods (region + VertexMethods)
    putBufferMethods (region + IndexMethods)
    NtSurfaces.initialize device
    NtMethods.install factory device
    NtRejections.install device
    isFilled factory 17L && isFilled device 119L &&
    isFilled (region + VertexMethods) 14L && isFilled (region + IndexMethods) 14L &&
    isFilled (NtSurfaces.methods ()) 17L

/// Lay out the region for the first factory. It then serves every later one.
let private ready () : bool =
    if state <> 0L then true
    else
        let region = NtGraphicsMemory.address ()
        if region = 0L || not (installMethods region) then false
        else
            putIids region
            D3d9.ptrWrite64 (region + FactoryObject) (region + FactoryMethods)
            D3d9.ptrWrite64 (region + DeviceObject) (region + DeviceMethods)
            D3d9.put region D3d9.Full 1L
            D3d9.put region D3d9.Factory (region + FactoryObject)
            D3d9.put region D3d9.Device (region + DeviceObject)
            D3d9.put region D3d9.Vtables (region + VertexMethods)
            D3d9.put region (D3d9.Vtables + 8L) (region + IndexMethods)
            D3d9.put region D3d9.Iids (region + IidTable)
            D3d9.put region D3d9.Buffers (region + BufferTable)
            D3d9.put region D3d9.BufferLimit BufferCount
            D3d9.put region D3d9.Frame (region + FrameData)
            D3d9.put region D3d9.Arena (region + ArenaData)
            D3d9.put region D3d9.ArenaBytes (NtGraphicsMemory.RegionBytes - ArenaData)
            state <- region
            true

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_nt_Direct3DCreate9")>]
let direct3DCreate9 (version: int64) : int64 =
    if ready () then D3d9.createFactory state (low version) else 0L
