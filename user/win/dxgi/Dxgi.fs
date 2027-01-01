/// DXGI 1.2 for RBT-OS & ANGLE: one factory, one hardware adapter and one output.
/// abi.c owns the static objects and vtables and asserts every offset used here.
/// The PE has one thread, so reference counts are not interlocked.
module Dxgi

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let read8 (address: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read16")>]
let read16 (address: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read32")>]
let read32 (address: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read64")>]
let read64 (address: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write8")>]
let write8 (address: int64) (value: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write16")>]
let write16 (address: int64) (value: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write32")>]
let write32 (address: int64) (value: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write64")>]
let write64 (address: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("win64:DxgiCallAddRef")>]
let callAddRef (unknown: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:DxgiCallRelease")>]
let callRelease (unknown: int64) : int64 = failwith "intrinsic"
/// d3d11.dll: HRESULT RbtD3D11CreateSwapChain(IUnknown *, const DXGI_SWAP_CHAIN_DESC *, IDXGISwapChain **)
[<CompilerIntrinsic("win64:RbtD3D11CreateSwapChain")>]
let createDeviceSwapChain (device: int64) (desc: int64) (out: int64) : int64 = failwith "intrinsic"
/// d3d11.dll: HRESULT RbtD3D11CreateSwapChainHwnd(IUnknown *, HWND, const DXGI_SWAP_CHAIN_DESC1 *,
///            const DXGI_SWAP_CHAIN_FULLSCREEN_DESC *, IDXGIOutput *, IDXGISwapChain1 **)
[<CompilerIntrinsic("win64:RbtD3D11CreateSwapChainHwnd")>]
let createDeviceSwapChainForHwnd (device: int64) (hwnd: int64) (desc: int64) (fsDesc: int64) (restrictOut: int64) (out: int64) : int64 = failwith "intrinsic"
/// d3d11.dll: HRESULT RbtD3D11RegisterDxgi(IDXGIAdapter *, IDXGIFactory *); takes no references.
[<CompilerIntrinsic("win64:RbtD3D11RegisterDxgi")>]
let registerDxgi (adapter: int64) (factory: int64) : int64 = failwith "intrinsic"

[<Literal>]
let Ok = 0
[<Literal>]
let False = 1 // S_FALSE
[<Literal>]
let NoInterface = 0x80004002
[<Literal>]
let NullPointer = 0x80004003
[<Literal>]
let OutOfMemory = 0x8007000E
[<Literal>]
let InvalidCall = 0x887A0001
[<Literal>]
let NotFound = 0x887A0002
[<Literal>]
let MoreData = 0x887A0003
[<Literal>]
let Unsupported = 0x887A0004
[<Literal>]
let NotCurrentlyAvailable = 0x887A0022

[<Literal>]
let Width = 320L
[<Literal>]
let Height = 200L
[<Literal>]
let Bgra8Unorm = 87L

// struct Object
[<Literal>]
let Parent = 8L
[<Literal>]
let Child = 16L
[<Literal>]
let Interfaces = 24L
[<Literal>]
let PrivateData = 32L
[<Literal>]
let Name = 40L
[<Literal>]
let Window = 48L
[<Literal>]
let Refs = 56L

// struct PrivateData
[<Literal>]
let SlotSize = 4L
[<Literal>]
let SlotName = 8L
[<Literal>]
let SlotData = 24L
[<Literal>]
let SlotStride = 280L
[<Literal>]
let SlotCount = 8
[<Literal>]
let SlotCapacity = 256L
[<Literal>]
let KindFree = 0L
[<Literal>]
let KindBytes = 1L
[<Literal>]
let KindInterface = 2L

let copyBytes (dst: int64) (src: int64) (count: int64) : unit =
    let mutable i = 0L
    while i < count do
        write8 (dst + i) (read8 (src + i))
        i <- i + 1L

/// Every zeroed structure is a whole number of 32-bit words.
let zero (dst: int64) (bytes: int64) : unit =
    let mutable i = 0L
    while i < bytes do
        write32 (dst + i) 0L
        i <- i + 4L

/// Copies a terminated WCHAR string into an already zeroed, larger field.
let copyText (dst: int64) (src: int64) : unit =
    let mutable i = 0L
    while read16 (src + i) <> 0L do
        write16 (dst + i) (read16 (src + i))
        i <- i + 2L

let sameGuid (a: int64) (b: int64) : bool =
    read64 a = read64 b && read64 (a + 8L) = read64 (b + 8L)

// ---- Private data ----

/// The slot holding `name`, or zero.
let findSlot (self: int64) (name: int64) : int64 =
    let slots = read64 (self + PrivateData)
    let mutable found = 0L
    for i in 0 .. SlotCount - 1 do
        let slot = slots + int64 i * SlotStride
        if found = 0L && read32 slot <> KindFree && sameGuid (slot + SlotName) name then found <- slot
    found

/// The first unused slot, or zero.
let freeSlot (self: int64) : int64 =
    let slots = read64 (self + PrivateData)
    let mutable found = 0L
    for i in 0 .. SlotCount - 1 do
        let slot = slots + int64 i * SlotStride
        if found = 0L && read32 slot = KindFree then found <- slot
    found

/// The interface a slot owns a reference to, or zero.
let heldInterface (slot: int64) : int64 =
    if read32 slot = KindInterface then read64 (slot + SlotData) else 0L

let releaseHeld (unknown: int64) : unit =
    if unknown <> 0L then callRelease unknown |> ignore

/// Empties the slot before calling out, so a reentrant call sees it unused.
let clearSlot (slot: int64) : unit =
    let held = heldInterface slot
    write32 slot KindFree
    releaseHeld held

let clearPrivateData (self: int64) : unit =
    let slots = read64 (self + PrivateData)
    for i in 0 .. SlotCount - 1 do
        clearSlot (slots + int64 i * SlotStride)

/// Chooses the slot to (over)write for `name`; zero when the object is full.
let targetSlot (self: int64) (name: int64) : int64 =
    let slot = findSlot self name
    if slot <> 0L then slot else freeSlot self

let publishSlot (slot: int64) (kind: int64) (name: int64) (size: int64) : unit =
    copyBytes (slot + SlotName) name 16L
    write32 (slot + SlotSize) size
    write32 slot kind

[<UnmanagedCallersOnly(EntryPoint = "DxgiSetPrivateData")>]
let setPrivateData (self: int64) (name: int64) (size: uint32) (data: int64) : int =
    if name = 0L then InvalidCall
    elif data = 0L then
        let slot = findSlot self name
        if slot = 0L then False
        else
            clearSlot slot
            Ok
    elif int64 size > SlotCapacity then OutOfMemory
    else
        let slot = targetSlot self name
        if slot = 0L then OutOfMemory
        else
            let previous = heldInterface slot
            copyBytes (slot + SlotData) data (int64 size)
            publishSlot slot KindBytes name (int64 size)
            releaseHeld previous
            Ok

/// As on Windows, a null interface is stored rather than removing the entry.
[<UnmanagedCallersOnly(EntryPoint = "DxgiSetPrivateDataInterface")>]
let setPrivateDataInterface (self: int64) (name: int64) (unknown: int64) : int =
    if name = 0L then InvalidCall
    else
        let slot = targetSlot self name
        if slot = 0L then OutOfMemory
        else
            let previous = heldInterface slot
            write64 (slot + SlotData) unknown
            publishSlot slot KindInterface name 8L
            // The new reference precedes the old release: they may be the same object.
            if unknown <> 0L then callAddRef unknown |> ignore
            releaseHeld previous
            Ok

[<UnmanagedCallersOnly(EntryPoint = "DxgiGetPrivateData")>]
let getPrivateData (self: int64) (name: int64) (size: int64) (data: int64) : int =
    if name = 0L || size = 0L then InvalidCall
    else
        let slot = findSlot self name
        if slot = 0L then
            write32 size 0L
            NotFound
        else
            let capacity = read32 size
            let stored = read32 (slot + SlotSize)
            write32 size stored
            if data = 0L then Ok
            elif capacity < stored then MoreData
            else
                copyBytes data (slot + SlotData) stored
                let held = heldInterface slot
                if held <> 0L then callAddRef held |> ignore
                Ok

// ---- Identity and lifetime ----

/// A live object holds one reference to its parent, taken with its own first reference.
let rec addRef (self: int64) : int64 =
    let refs = read64 (self + Refs) + 1L
    write64 (self + Refs) refs
    let parent = read64 (self + Parent)
    if refs = 1L && parent <> 0L then addRef parent |> ignore
    refs

/// The last release returns the static object to its initial state.
let rec release (self: int64) : int64 =
    let refs = read64 (self + Refs) - 1L
    if refs < 0L then 0L
    else
        write64 (self + Refs) refs
        if refs = 0L then
            clearPrivateData self
            write64 (self + Window) 0L
            let parent = read64 (self + Parent)
            if parent <> 0L then release parent |> ignore
        refs

let implements (self: int64) (iid: int64) : bool =
    let mutable entry = read64 (self + Interfaces)
    let mutable found = false
    while not found && read64 entry <> 0L do
        found <- sameGuid (read64 entry) iid
        entry <- entry + 8L
    found

let query (self: int64) (iid: int64) (out: int64) : int =
    if out = 0L then NullPointer
    else
        write64 out 0L
        if iid = 0L then NullPointer
        elif implements self iid then
            addRef self |> ignore
            write64 out self
            Ok
        else NoInterface

[<UnmanagedCallersOnly(EntryPoint = "DxgiQueryInterface")>]
let queryInterface (self: int64) (iid: int64) (out: int64) : int = query self iid out

[<UnmanagedCallersOnly(EntryPoint = "DxgiAddRef")>]
let addReference (self: int64) : uint32 = uint32 (addRef self)

[<UnmanagedCallersOnly(EntryPoint = "DxgiRelease")>]
let releaseReference (self: int64) : uint32 = uint32 (release self)

[<UnmanagedCallersOnly(EntryPoint = "DxgiGetParent")>]
let getParent (self: int64) (iid: int64) (out: int64) : int =
    let parent = read64 (self + Parent)
    if parent <> 0L then query parent iid out
    elif out = 0L then NullPointer
    else
        write64 out 0L
        NoInterface // A factory is the root object.

/// EnumAdapters, EnumAdapters1 and EnumOutputs: each level has exactly one child.
[<UnmanagedCallersOnly(EntryPoint = "DxgiEnumChild")>]
let enumChild (self: int64) (index: uint32) (out: int64) : int =
    if out = 0L then InvalidCall
    elif index <> 0u then
        write64 out 0L
        NotFound
    else
        let child = read64 (self + Child)
        addRef child |> ignore
        write64 out child
        Ok

// ---- Factory ----

/// CreateDXGIFactory and CreateDXGIFactory1. d3d11.dll learns the static adapter and
/// factory first, so its devices and swap chains can return their DXGI parents.
/// Both objects outlive every reference, so repeating the registration is harmless.
[<UnmanagedCallersOnly(EntryPoint = "DxgiCreateFactory")>]
let createFactory (factory: int64) (iid: int64) (out: int64) : int =
    let registered = int (registerDxgi (read64 (factory + Child)) factory)
    if registered < 0 then
        if out <> 0L then write64 out 0L
        registered
    else query factory iid out

[<UnmanagedCallersOnly(EntryPoint = "DxgiCreateFactory2")>]
let createFactory2 (factory: int64) (flags: uint32) (iid: int64) (out: int64) : int =
    if flags > 1u then
        if out <> 0L then write64 out 0L
        InvalidCall
    else createFactory factory iid out

/// There is no fullscreen transition or Alt+Enter hook, so every DXGI_MWA_* restriction already holds.
[<UnmanagedCallersOnly(EntryPoint = "DxgiMakeWindowAssociation")>]
let makeWindowAssociation (self: int64) (window: int64) (flags: uint32) : int =
    if flags > 7u || (window = 0L && flags <> 0u) then InvalidCall
    else
        write64 (self + Window) window
        Ok

[<UnmanagedCallersOnly(EntryPoint = "DxgiGetWindowAssociation")>]
let getWindowAssociation (self: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        write64 out (read64 (self + Window))
        Ok

/// d3d11.dll owns device recognition, description validation and the swap chain itself.
[<UnmanagedCallersOnly(EntryPoint = "DxgiCreateSwapChain")>]
let createSwapChain (_self: int64) (device: int64) (desc: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        write64 out 0L
        if device = 0L || desc = 0L || read64 (desc + 48L) = 0L then InvalidCall
        else int (createDeviceSwapChain device desc out)

/// No software rasterizer module can be loaded into this process.
[<UnmanagedCallersOnly(EntryPoint = "DxgiCreateSoftwareAdapter")>]
let createSoftwareAdapter (_self: int64) (_rasterizer: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        write64 out 0L
        Unsupported

/// The adapter set never changes during the process.
[<UnmanagedCallersOnly(EntryPoint = "DxgiIsCurrent")>]
let isCurrent (_self: int64) : int = 1

/// Windowed stereoscopic 3D is not enabled on the RBT-OS display surface.
[<UnmanagedCallersOnly(EntryPoint = "DxgiIsWindowedStereoEnabled")>]
let isWindowedStereoEnabled (_self: int64) : int = 0

/// DXGI 1.2 flip-model / HWND swap chain creation, delegated to d3d11.dll.
[<UnmanagedCallersOnly(EntryPoint = "DxgiCreateSwapChainForHwnd")>]
let createSwapChainForHwnd (_self: int64) (device: int64) (hwnd: int64) (desc: int64)
                           (fsDesc: int64) (restrictOut: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        write64 out 0L
        if device = 0L || hwnd = 0L || desc = 0L then InvalidCall
        else int (createDeviceSwapChainForHwnd device hwnd desc fsDesc restrictOut out)

[<UnmanagedCallersOnly(EntryPoint = "DxgiCreateSwapChainForCoreWindow")>]
let createSwapChainForCoreWindow (_self: int64) (_device: int64) (_window: int64) (_desc: int64)
                                 (_restrictOut: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        write64 out 0L
        Unsupported

[<UnmanagedCallersOnly(EntryPoint = "DxgiGetSharedResourceAdapterLuid")>]
let getSharedResourceAdapterLuid (_self: int64) (resource: int64) (luid: int64) : int =
    if resource = 0L || luid = 0L then InvalidCall
    else
        write32 luid 1L
        write32 (luid + 4L) 0L
        Ok

[<UnmanagedCallersOnly(EntryPoint = "DxgiRegisterStatusWindow")>]
let registerStatusWindow (_self: int64) (window: int64) (_msg: uint32) (cookie: int64) : int =
    if window = 0L || cookie = 0L then InvalidCall
    else
        write32 cookie 1L
        Ok

[<UnmanagedCallersOnly(EntryPoint = "DxgiRegisterStatusEvent")>]
let registerStatusEvent (_self: int64) (event: int64) (cookie: int64) : int =
    if event = 0L || cookie = 0L then InvalidCall
    else
        write32 cookie 1L
        Ok

[<UnmanagedCallersOnly(EntryPoint = "DxgiUnregisterStatus")>]
let unregisterStatus (_self: int64) (_cookie: uint32) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "DxgiCreateSwapChainForComposition")>]
let createSwapChainForComposition (_self: int64) (_device: int64) (_desc: int64)
                                  (_restrictOut: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        write64 out 0L
        Unsupported

// ---- Adapter ----

/// Hardware adapter metadata for RBT-OS GPU (D3D11.1 / ANGLE).
let describeAdapter (self: int64) (out: int64) (bytes: int64) : int =
    if out = 0L then InvalidCall
    else
        zero out bytes
        copyText out (read64 (self + Name))
        write32 (out + 256L) 0x1AB7L     // VendorId: RBT-OS virtual/hardware GPU
        write32 (out + 260L) 0x1100L     // DeviceId: RBT Render/1 D3D11.1
        write32 (out + 264L) 0x00011AB7L // SubSysId
        write32 (out + 268L) 1L          // Revision
        write64 (out + 272L) 0x20000000L // DedicatedVideoMemory: 512 MiB
        write64 (out + 280L) 0L          // DedicatedSystemMemory
        write64 (out + 288L) 0x40000000L // SharedSystemMemory: 1024 MiB
        write32 (out + 296L) 1L          // AdapterLuid.LowPart: process-local, non-null
        if bytes >= 320L then
            write32 (out + 308L) 1L      // DXGI_GRAPHICS_PREEMPTION_PRIMITIVE_BOUNDARY
            write32 (out + 312L) 1L      // DXGI_COMPUTE_PREEMPTION_DISPATCH_BOUNDARY
        Ok

[<UnmanagedCallersOnly(EntryPoint = "DxgiAdapterGetDesc")>]
let adapterDesc (self: int64) (out: int64) : int = describeAdapter self out 304L

[<UnmanagedCallersOnly(EntryPoint = "DxgiAdapterGetDesc1")>]
let adapterDesc1 (self: int64) (out: int64) : int = describeAdapter self out 312L

[<UnmanagedCallersOnly(EntryPoint = "DxgiAdapterGetDesc2")>]
let adapterDesc2 (self: int64) (out: int64) : int = describeAdapter self out 320L

/// Return a valid driver UMD version for IDXGIDevice so ANGLE's Renderer11::populateRenderer11DeviceCaps succeeds.
[<UnmanagedCallersOnly(EntryPoint = "DxgiCheckInterfaceSupport")>]
let checkInterfaceSupport (_self: int64) (name: int64) (version: int64) : int =
    if name = 0L then InvalidCall
    else
        // IID_IDXGIDevice = {54ec77fa-1377-44e6-8c32-88fd5f44c84c}
        let isDxgiDev = read64 name = 0x44e6137754ec77faL && read64 (name + 8L) = 0x4cc8445ffd88328cL
        if isDxgiDev then
            if version <> 0L then write64 version 0x001F000000010000L
            Ok
        else
            if version <> 0L then write64 version 0L
            Unsupported

// ---- Output ----

[<UnmanagedCallersOnly(EntryPoint = "DxgiOutputGetDesc")>]
let outputDesc (self: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        zero out 96L // Monitor stays null: USER32 has no monitor handles.
        copyText out (read64 (self + Name))
        write32 (out + 72L) Width // DesktopCoordinates.right
        write32 (out + 76L) Height
        write32 (out + 80L) 1L // AttachedToDesktop
        write32 (out + 84L) 1L // DXGI_MODE_ROTATION_IDENTITY
        Ok

/// The compositor publishes no refresh rate: 0/1, scanline order and scaling are unspecified.
let writeMode (out: int64) : unit =
    zero out 28L
    write32 out Width
    write32 (out + 4L) Height
    write32 (out + 12L) 1L
    write32 (out + 16L) Bgra8Unorm

[<UnmanagedCallersOnly(EntryPoint = "DxgiGetDisplayModeList")>]
let getDisplayModeList (_self: int64) (format: uint32) (_flags: uint32) (count: int64) (modes: int64) : int =
    if count = 0L then InvalidCall
    elif int64 format <> Bgra8Unorm then
        write32 count 0L
        Ok
    elif modes = 0L then
        write32 count 1L
        Ok
    elif read32 count = 0L then MoreData
    else
        writeMode modes
        write32 count 1L
        Ok

[<UnmanagedCallersOnly(EntryPoint = "DxgiFindClosestMatchingMode")>]
let findClosestMatchingMode (_self: int64) (wanted: int64) (closest: int64) (device: int64) : int =
    if wanted = 0L || closest = 0L then InvalidCall
    else
        let format = read32 (wanted + 16L)
        if (read32 wanted = 0L) <> (read32 (wanted + 4L) = 0L) then InvalidCall
        elif format = 0L && device = 0L then InvalidCall
        elif format <> 0L && format <> Bgra8Unorm then NotFound
        else
            writeMode closest
            Ok

/// The window protocol has no vertical blank event to wait for.
[<UnmanagedCallersOnly(EntryPoint = "DxgiWaitForVBlank")>]
let waitForVBlank (_self: int64) : int = Unsupported

/// The compositor always owns the display, so exclusive ownership cannot be granted.
[<UnmanagedCallersOnly(EntryPoint = "DxgiTakeOwnership")>]
let takeOwnership (_self: int64) (device: int64) (_exclusive: int) : int =
    if device = 0L then InvalidCall else NotCurrentlyAvailable

[<UnmanagedCallersOnly(EntryPoint = "DxgiReleaseOwnership")>]
let releaseOwnership (_self: int64) : unit = ()

/// No gamma ramp: zero control points over the converted range [0, 1].
[<UnmanagedCallersOnly(EntryPoint = "DxgiGetGammaCapabilities")>]
let getGammaCapabilities (_self: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        zero out 4116L
        write32 (out + 4L) 0x3F800000L // MaxConvertedValue = 1.0f
        Ok

[<UnmanagedCallersOnly(EntryPoint = "DxgiSetGammaControl")>]
let setGammaControl (_self: int64) (control: int64) : int =
    if control = 0L then InvalidCall else Unsupported

[<UnmanagedCallersOnly(EntryPoint = "DxgiGetGammaControl")>]
let getGammaControl (_self: int64) (out: int64) : int =
    if out = 0L then InvalidCall else Unsupported

// These three require an owned output, which TakeOwnership never grants.
[<UnmanagedCallersOnly(EntryPoint = "DxgiSetDisplaySurface")>]
let setDisplaySurface (_self: int64) (_surface: int64) : int = InvalidCall

[<UnmanagedCallersOnly(EntryPoint = "DxgiGetDisplaySurfaceData")>]
let getDisplaySurfaceData (_self: int64) (_surface: int64) : int = InvalidCall

[<UnmanagedCallersOnly(EntryPoint = "DxgiGetFrameStatistics")>]
let getFrameStatistics (_self: int64) (_out: int64) : int = InvalidCall
