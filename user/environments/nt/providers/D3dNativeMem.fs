/// Pure-F# Win64 native memory, non-moving COM header slab, IEEE-754 float32
/// bit-exact marshaling, GUID/string utilities, DXGI/D3D11 constants, and
/// `EnvironmentBuffers` (`EnvBuf.BufRef`) bridge for `dxgi.dll` + `d3d11.dll`.
///
/// Compiles cleanly under BOTH pinned `rbtc --shared --target x86_64-windows`
/// (`RBT_NT`) AND hosted .NET / FSI (`!RBT_NT`). Zero C production code.
module Rbt.Nt.D3dNativeMem

open System
open System.Runtime.InteropServices
open EnvironmentBuffers

#if RBT_NT

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

type NativeCallableAttribute() =
    inherit System.Attribute()

[<CompilerIntrinsic("nativeFunctionPointer")>]
let nativeFnPtr (fn: 'a) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read8")>]
let read8 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read16")>]
let read16 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read32")>]
let read32 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read64")>]
let read64 (addr: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write8")>]
let write8 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write16")>]
let write16 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write32")>]
let write32 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let write64 (addr: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("win64:VirtualAlloc")>]
let private winVirtualAlloc (addr: int64) (size: int64) (allocType: int64) (prot: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:VirtualFree")>]
let private winVirtualFree (addr: int64) (size: int64) (freeType: int64) : int64 =
    failwith "intrinsic"

#else

type NativeCallableAttribute() =
    inherit System.Attribute()

let nativeFnPtr (_fn: 'a) : int64 = 0L

let read8 (addr: int64) : int = int (Marshal.ReadByte(nativeint addr))
let read16 (addr: int64) : int = int (uint16 (Marshal.ReadInt16(nativeint addr)))
let read32 (addr: int64) : int = Marshal.ReadInt32(nativeint addr)
let read64 (addr: int64) : int64 = Marshal.ReadInt64(nativeint addr)
let write8 (addr: int64) (value: int) : unit = Marshal.WriteByte(nativeint addr, byte (value &&& 0xFF))
let write16 (addr: int64) (value: int) : unit = Marshal.WriteInt16(nativeint addr, int16 (value &&& 0xFFFF))
let write32 (addr: int64) (value: int) : unit = Marshal.WriteInt32(nativeint addr, value)
let write64 (addr: int64) (value: int64) : unit = Marshal.WriteInt64(nativeint addr, value)

let private winVirtualAlloc (_addr: int64) (size: int64) (_allocType: int64) (_prot: int64) : int64 =
    if size <= 0L then 0L
    else
        let p = Marshal.AllocHGlobal(nativeint size)
        let a = int64 p
        let mutable i = 0L
        while i + 8L <= size do
            Marshal.WriteInt64(nativeint (a + i), 0L)
            i <- i + 8L
        while i < size do
            Marshal.WriteByte(nativeint (a + i), 0uy)
            i <- i + 1L
        a

let private winVirtualFree (addr: int64) (_size: int64) (_freeType: int64) : int64 =
    if addr <> 0L then Marshal.FreeHGlobal(nativeint addr)
    1L

#endif

// ---- Standard HRESULTs & DXGI/D3D11 Status Codes ----------------------------

let [<Literal>] S_OK = 0
let [<Literal>] S_FALSE = 1
let [<Literal>] E_NOTIMPL = -2147467263              // 0x80004001
let [<Literal>] E_NOINTERFACE = -2147467262          // 0x80004002
let [<Literal>] E_POINTER = -2147467261              // 0x80004003
let [<Literal>] E_FAIL = -2147467259                 // 0x80004005
let [<Literal>] E_OUTOFMEMORY = -2147024882          // 0x8007000E
let [<Literal>] E_INVALIDARG = -2147024809           // 0x80070057
let [<Literal>] DXGI_ERROR_INVALID_CALL = -2005270527     // 0x887A0001
let [<Literal>] DXGI_ERROR_NOT_FOUND = -2005270526        // 0x887A0002
let [<Literal>] DXGI_ERROR_MORE_DATA = -2005270525        // 0x887A0003
let [<Literal>] DXGI_ERROR_UNSUPPORTED = -2005270524      // 0x887A0004

// ---- DXGI_FORMAT constants --------------------------------------------------

let [<Literal>] DXGI_FORMAT_UNKNOWN = 0
let [<Literal>] DXGI_FORMAT_R32G32B32A32_TYPELESS = 1
let [<Literal>] DXGI_FORMAT_R32G32B32A32_FLOAT = 2
let [<Literal>] DXGI_FORMAT_R32G32B32A32_UINT = 3
let [<Literal>] DXGI_FORMAT_R32G32B32A32_SINT = 4
let [<Literal>] DXGI_FORMAT_R32G32B32_FLOAT = 6
let [<Literal>] DXGI_FORMAT_R32G32B32_UINT = 7
let [<Literal>] DXGI_FORMAT_R32G32B32_SINT = 8
let [<Literal>] DXGI_FORMAT_R16G16B16A16_FLOAT = 10
let [<Literal>] DXGI_FORMAT_R32G32_FLOAT = 16
let [<Literal>] DXGI_FORMAT_R32G32_UINT = 17
let [<Literal>] DXGI_FORMAT_R32G32_SINT = 18
let [<Literal>] DXGI_FORMAT_R8G8B8A8_TYPELESS = 27
let [<Literal>] DXGI_FORMAT_R8G8B8A8_UNORM = 28
let [<Literal>] DXGI_FORMAT_R8G8B8A8_UNORM_SRGB = 29
let [<Literal>] DXGI_FORMAT_R8G8B8A8_UINT = 30
let [<Literal>] DXGI_FORMAT_D32_FLOAT = 40
let [<Literal>] DXGI_FORMAT_R32_FLOAT = 41
let [<Literal>] DXGI_FORMAT_R32_UINT = 42
let [<Literal>] DXGI_FORMAT_R32_SINT = 43
let [<Literal>] DXGI_FORMAT_D24_UNORM_S8_UINT = 45
let [<Literal>] DXGI_FORMAT_R8G8_UNORM = 49
let [<Literal>] DXGI_FORMAT_D16_UNORM = 55
let [<Literal>] DXGI_FORMAT_R16_UINT = 57
let [<Literal>] DXGI_FORMAT_R8_UNORM = 61
let [<Literal>] DXGI_FORMAT_B8G8R8A8_UNORM = 87
let [<Literal>] DXGI_FORMAT_B8G8R8X8_UNORM = 88
let [<Literal>] DXGI_FORMAT_B8G8R8A8_UNORM_SRGB = 91

let dxgiFormatBytes (fmt: int) : int =
    match fmt with
    | DXGI_FORMAT_R32G32B32A32_TYPELESS
    | DXGI_FORMAT_R32G32B32A32_FLOAT
    | DXGI_FORMAT_R32G32B32A32_UINT
    | DXGI_FORMAT_R32G32B32A32_SINT -> 16
    | DXGI_FORMAT_R32G32B32_FLOAT
    | DXGI_FORMAT_R32G32B32_UINT
    | DXGI_FORMAT_R32G32B32_SINT -> 12
    | DXGI_FORMAT_R16G16B16A16_FLOAT
    | DXGI_FORMAT_R32G32_FLOAT
    | DXGI_FORMAT_R32G32_UINT
    | DXGI_FORMAT_R32G32_SINT -> 8
    | DXGI_FORMAT_R8G8_UNORM
    | DXGI_FORMAT_D16_UNORM
    | DXGI_FORMAT_R16_UINT -> 2
    | DXGI_FORMAT_R8_UNORM -> 1
    | _ -> 4

let isDepthDxgiFormat (fmt: int) : bool =
    fmt = DXGI_FORMAT_D32_FLOAT || fmt = DXGI_FORMAT_D24_UNORM_S8_UINT || fmt = DXGI_FORMAT_D16_UNORM

// ---- D3D11 constants --------------------------------------------------------

let [<Literal>] D3D_FEATURE_LEVEL_11_0 = 0xb000
let [<Literal>] D3D_FEATURE_LEVEL_10_1 = 0xa100
let [<Literal>] D3D_FEATURE_LEVEL_10_0 = 0xa000

let [<Literal>] D3D11_RESOURCE_DIMENSION_BUFFER = 1
let [<Literal>] D3D11_RESOURCE_DIMENSION_TEXTURE1D = 2
let [<Literal>] D3D11_RESOURCE_DIMENSION_TEXTURE2D = 3
let [<Literal>] D3D11_RESOURCE_DIMENSION_TEXTURE3D = 4

let [<Literal>] D3D11_USAGE_DEFAULT = 0
let [<Literal>] D3D11_USAGE_IMMUTABLE = 1
let [<Literal>] D3D11_USAGE_DYNAMIC = 2
let [<Literal>] D3D11_USAGE_STAGING = 3

let [<Literal>] D3D11_CLEAR_DEPTH = 1
let [<Literal>] D3D11_CLEAR_STENCIL = 2

let [<Literal>] D3D11_PRIMITIVE_TOPOLOGY_POINTLIST = 1
let [<Literal>] D3D11_PRIMITIVE_TOPOLOGY_LINELIST = 2
let [<Literal>] D3D11_PRIMITIVE_TOPOLOGY_LINESTRIP = 3
let [<Literal>] D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4
let [<Literal>] D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP = 5

let [<Literal>] D3D11_APPEND_ALIGNED_ELEMENT = -1 // 0xFFFFFFFF

// ---- Raw memory helpers -----------------------------------------------------

let inline readU8 (addr: int64) : int = read8 addr &&& 0xFF
let inline readU16 (addr: int64) : int = read16 addr &&& 0xFFFF
let inline readU32 (addr: int64) : uint32 = uint32 (read32 addr)

let copyMem (dst: int64) (src: int64) (count: int64) : unit =
    if count > 0L && dst <> src then
        let mutable i = 0L
        while i + 8L <= count do
            write64 (dst + i) (read64 (src + i))
            i <- i + 8L
        while i < count do
            write8 (dst + i) (readU8 (src + i))
            i <- i + 1L

let zeroMem (dst: int64) (count: int64) : unit =
    let mutable i = 0L
    while i + 8L <= count do
        write64 (dst + i) 0L
        i <- i + 8L
    while i < count do
        write8 (dst + i) 0
        i <- i + 1L

// ---- IEEE-754 float32 <-> float64 bit helpers (rbtc + .NET compatible) ------

let floatToF32Bits (value: float) : int =
    let wide = System.BitConverter.DoubleToInt64Bits(value)
    let sign = (wide >>> 32) &&& 0x80000000L
    let exp = int ((wide >>> 52) &&& 0x7FFL)
    let frac = wide &&& 0xFFFFFFFFFFFFFL
    let mag =
        if exp = 0x7FF then
            0x7F800000L ||| (frac >>> 29)
        elif exp >= 897 then
            let e32 = exp - 896
            if e32 >= 0xFF then 0x7F800000L
            else
                let shifted = frac >>> 29
                let roundBit = (frac >>> 28) &&& 1L
                let sticky = if (frac &&& 0xFFFFFFFL) <> 0L then 1L else 0L
                let inc = if roundBit = 1L && (sticky = 1L || (shifted &&& 1L) = 1L) then 1L else 0L
                let m = (int64 e32 <<< 23) + shifted + inc
                if m >= 0x7F800000L then 0x7F800000L else m
        elif exp >= 874 then
            (frac ||| 0x10000000000000L) >>> (926 - exp)
        else
            0L
    int (sign ||| mag)

let f32BitsToFloat (bits: int) : float =
    let u = int64 bits &&& 0xFFFFFFFFL
    let sign = (u &&& 0x80000000L) <<< 32
    let exp = int ((u >>> 23) &&& 0xFFL)
    let frac = u &&& 0x7FFFFFL
    let dBits =
        if exp = 0 then
            if frac = 0L then sign
            else
                let mutable m = frac
                let mutable e = -126
                while (m &&& 0x800000L) = 0L do
                    m <- m <<< 1
                    e <- e - 1
                m <- m &&& 0x7FFFFFL
                sign ||| (int64 (e + 1023) <<< 52) ||| (m <<< 29)
        elif exp = 0xFF then
            sign ||| (0x7FFL <<< 52) ||| (frac <<< 29)
        else
            sign ||| (int64 (exp - 127 + 1023) <<< 52) ||| (frac <<< 29)
    System.BitConverter.Int64BitsToDouble(dBits)

let inline floatToU32Bits (v: float) : uint32 = uint32 (floatToF32Bits v)
let inline u32BitsToFloat (u: uint32) : float = f32BitsToFloat (int u)
let inline readF32 (addr: int64) : float = f32BitsToFloat (read32 addr)
let inline writeF32 (addr: int64) (v: float) : unit = write32 addr (floatToF32Bits v)

// ---- Native page allocator (for permanent vtables & COM headers only) -------

let private roundUpPage (bytes: int64) : int64 =
    if bytes <= 0L then 4096L
    else (bytes + 4095L) &&& ~~~4095L

let allocNativePages (bytes: int64) : int64 =
    let cap = roundUpPage bytes
    winVirtualAlloc 0L cap 0x3000L 4L

let freeNativePages (ptr: int64) : unit =
    if ptr <> 0L then let _ = winVirtualFree ptr 0L 0x8000L in ()

// ---- Non-moving 24-byte COM header slab -------------------------------------
//   +0  : int64 lpVtbl
//   +8  : int64 slotId (1-based index into managed COM table)
//   +16 : int64 kind   (object kind tag)

let [<Literal>] ComHdrVtbl = 0L
let [<Literal>] ComHdrSlot = 8L
let [<Literal>] ComHdrKind = 16L
let [<Literal>] ComHdrSize = 24L
let [<Literal>] MaxComHeaders = 16384

let mutable private comSlabBase = 0L
let mutable private comSlabNext = 0
let private comFreeList = ResizeArray<int64>()

let allocComHeader (vtable: int64) (slotId: int) (kind: int) : int64 =
    let ptr =
        if comFreeList.Count > 0 then
            let last = comFreeList.Count - 1
            let p = comFreeList.[last]
            comFreeList.RemoveAt(last)
            p
        else
            if comSlabBase = 0L then
                comSlabBase <- allocNativePages (int64 MaxComHeaders * ComHdrSize)
            if comSlabBase = 0L || comSlabNext >= MaxComHeaders then 0L
            else
                let p = comSlabBase + int64 comSlabNext * ComHdrSize
                comSlabNext <- comSlabNext + 1
                p
    if ptr <> 0L then
        write64 (ptr + ComHdrVtbl) vtable
        write64 (ptr + ComHdrSlot) (int64 slotId)
        write64 (ptr + ComHdrKind) (int64 kind)
    ptr

let freeComHeader (ptr: int64) : unit =
    if ptr <> 0L then
        write64 (ptr + ComHdrVtbl) 0L
        write64 (ptr + ComHdrSlot) 0L
        write64 (ptr + ComHdrKind) 0L
        comFreeList.Add(ptr)

let inline comHeaderSlot (self: int64) : int =
    if self = 0L then 0 else int (read64 (self + ComHdrSlot))

let inline comHeaderKind (self: int64) : int =
    if self = 0L then 0 else int (read64 (self + ComHdrKind))

let inline setVtblSlot (vtbl: int64) (idx: int) (fnPtr: int64) : unit =
    write64 (vtbl + int64 idx * 8L) fnPtr

// ---- GUID utilities ---------------------------------------------------------

let makeGuid (d1: uint32) (d2: uint16) (d3: uint16)
             (b0: byte) (b1: byte) (b2: byte) (b3: byte)
             (b4: byte) (b5: byte) (b6: byte) (b7: byte) : int64 * int64 =
    let lo =
        (int64 d1 &&& 0xFFFFFFFFL)
        ||| ((int64 d2 &&& 0xFFFFL) <<< 32)
        ||| ((int64 d3 &&& 0xFFFFL) <<< 48)
    let hi =
        (int64 b0 &&& 0xFFL)
        ||| ((int64 b1 &&& 0xFFL) <<< 8)
        ||| ((int64 b2 &&& 0xFFL) <<< 16)
        ||| ((int64 b3 &&& 0xFFL) <<< 24)
        ||| ((int64 b4 &&& 0xFFL) <<< 32)
        ||| ((int64 b5 &&& 0xFFL) <<< 40)
        ||| ((int64 b6 &&& 0xFFL) <<< 48)
        ||| ((int64 b7 &&& 0xFFL) <<< 56)
    (lo, hi)

let guidEquals (addr: int64) (guid: int64 * int64) : bool =
    if addr = 0L then false
    else
        let lo, hi = guid
        read64 addr = lo && read64 (addr + 8L) = hi

let IID_IUnknown = makeGuid 0x00000000u 0x0000us 0x0000us 0xc0uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x46uy

// ---- DXGI IIDs (exact mingw dxgi.h / dxgi1_2.h) -----------------------------

let IID_IDXGIObject          = makeGuid 0xaec22fb8u 0x76f3us 0x4639us 0x9buy 0xe0uy 0x28uy 0xebuy 0x43uy 0xa6uy 0x7auy 0x2euy
let IID_IDXGIDeviceSubObject = makeGuid 0x3d3e0379u 0xf9deus 0x4d58us 0xbbuy 0x6cuy 0x18uy 0xd6uy 0x29uy 0x92uy 0xf1uy 0xa6uy
let IID_IDXGIResource        = makeGuid 0x035f3ab4u 0x482eus 0x4e50us 0xb4uy 0x1fuy 0x8auy 0x7fuy 0x8buy 0xd8uy 0x96uy 0x0buy
let IID_IDXGISurface         = makeGuid 0xcafcb56cu 0x6ac3us 0x4889us 0xbfuy 0x47uy 0x9euy 0x23uy 0xbbuy 0xd2uy 0x60uy 0xecuy
let IID_IDXGIOutput          = makeGuid 0xae02eedbu 0xc735us 0x4690us 0x8duy 0x52uy 0x5auy 0x8duy 0xc2uy 0x02uy 0x13uy 0xaauy
let IID_IDXGISwapChain       = makeGuid 0x310d36a0u 0xd2e7us 0x4c0aus 0xaauy 0x04uy 0x6auy 0x9duy 0x23uy 0xb8uy 0x88uy 0x6auy
let IID_IDXGISwapChain1      = makeGuid 0x790a45f7u 0x0d42us 0x4876us 0x98uy 0x3auy 0x0auy 0x55uy 0xcfuy 0xe6uy 0xf4uy 0xaauy
let IID_IDXGIAdapter         = makeGuid 0x2411e7e1u 0x12acus 0x4ccfus 0xbduy 0x14uy 0x97uy 0x98uy 0xe8uy 0x53uy 0x4duy 0xc0uy
let IID_IDXGIAdapter1        = makeGuid 0x29038f61u 0x3839us 0x4626us 0x91uy 0xfduy 0x08uy 0x68uy 0x79uy 0x01uy 0x1auy 0x05uy
let IID_IDXGIFactory         = makeGuid 0x7b7166ecu 0x21c7us 0x44aeus 0xb2uy 0x1auy 0xc9uy 0xaeuy 0x32uy 0x1auy 0xe3uy 0x69uy
let IID_IDXGIFactory1        = makeGuid 0x770aae78u 0xf26fus 0x4dbaus 0xa8uy 0x29uy 0x25uy 0x3cuy 0x83uy 0xd1uy 0xb3uy 0x87uy
let IID_IDXGIFactory2        = makeGuid 0x50c83a1cu 0xe072us 0x4c48us 0x87uy 0xb0uy 0x36uy 0x30uy 0xfauy 0x36uy 0xa6uy 0xd0uy
let IID_IDXGIDevice          = makeGuid 0x54ec77fau 0x1377us 0x44e6us 0x8cuy 0x32uy 0x88uy 0xfduy 0x5fuy 0x44uy 0xc8uy 0x4cuy
let IID_IDXGIDevice1         = makeGuid 0x77db970fu 0x6276us 0x48baus 0xbauy 0x28uy 0x07uy 0x01uy 0x43uy 0xb4uy 0x39uy 0x2cuy

// ---- D3D11 IIDs (exact mingw d3d11.h) ---------------------------------------

let IID_ID3D11DeviceChild        = makeGuid 0x1841e5c8u 0x16b0us 0x489bus 0xbcuy 0xc8uy 0x44uy 0xcfuy 0xb0uy 0xd5uy 0xdeuy 0xaeuy
let IID_ID3D11Resource           = makeGuid 0xdc8e63f3u 0xd12bus 0x4952us 0xb4uy 0x7buy 0x5euy 0x45uy 0x02uy 0x6auy 0x86uy 0x2duy
let IID_ID3D11Buffer             = makeGuid 0x48570b85u 0xd1eeus 0x4fcdus 0xa2uy 0x50uy 0xebuy 0x35uy 0x07uy 0x22uy 0xb0uy 0x37uy
let IID_ID3D11Texture2D          = makeGuid 0x6f15aaf2u 0xd208us 0x4e89us 0x9auy 0xb4uy 0x48uy 0x95uy 0x35uy 0xd3uy 0x4fuy 0x9cuy
let IID_ID3D11View               = makeGuid 0x839d1216u 0xbb2eus 0x412bus 0xb7uy 0xf4uy 0xa9uy 0xdbuy 0xebuy 0xe0uy 0x8euy 0xd1uy
let IID_ID3D11ShaderResourceView = makeGuid 0xb0e06fe0u 0x8192us 0x4e1aus 0xb1uy 0xcauy 0x36uy 0xd7uy 0x41uy 0x47uy 0x10uy 0xb2uy
let IID_ID3D11RenderTargetView   = makeGuid 0xdfdba067u 0x0b8dus 0x4865us 0x87uy 0x5buy 0xd7uy 0xb4uy 0x51uy 0x6cuy 0xc1uy 0x64uy
let IID_ID3D11DepthStencilView   = makeGuid 0x9fdac92au 0x1876us 0x48c3us 0xafuy 0xaduy 0x25uy 0xb9uy 0x4fuy 0x84uy 0xa9uy 0xb6uy
let IID_ID3D11InputLayout        = makeGuid 0xe4819ddcu 0x4cf0us 0x4025us 0xbduy 0x26uy 0x5duy 0xe8uy 0x2auy 0x3euy 0x07uy 0xb7uy
let IID_ID3D11VertexShader       = makeGuid 0x3b301d64u 0xd678us 0x4289us 0x88uy 0x97uy 0x22uy 0xf8uy 0x92uy 0x8buy 0x72uy 0xf3uy
let IID_ID3D11PixelShader        = makeGuid 0xea82e40du 0x51dcus 0x4f33us 0x93uy 0xd4uy 0xdbuy 0x7cuy 0x91uy 0x25uy 0xaeuy 0x8cuy
let IID_ID3D11BlendState         = makeGuid 0x75b68faau 0x347dus 0x4159us 0x8fuy 0x45uy 0xa0uy 0x64uy 0x0fuy 0x01uy 0xcduy 0x9auy
let IID_ID3D11DepthStencilState  = makeGuid 0x03823efbu 0x8d8fus 0x4e1cus 0x9auy 0xa2uy 0xf6uy 0x4buy 0xb2uy 0xcbuy 0xfduy 0xf1uy
let IID_ID3D11RasterizerState    = makeGuid 0x9bb4ab81u 0xab1aus 0x4d8fus 0xb5uy 0x06uy 0xfcuy 0x04uy 0x20uy 0x0buy 0x6euy 0xe7uy
let IID_ID3D11SamplerState       = makeGuid 0xda6fea51u 0x564cus 0x4487us 0x98uy 0x10uy 0xf0uy 0xd0uy 0xf9uy 0xb4uy 0xe3uy 0xa5uy
let IID_ID3D11Device             = makeGuid 0xdb6f6ddbu 0xac77us 0x4e88us 0x82uy 0x53uy 0x81uy 0x9duy 0xf9uy 0xbbuy 0xf1uy 0x40uy
let IID_ID3D11DeviceContext      = makeGuid 0xc0bfa96cu 0xe089us 0x44fbus 0x8euy 0xafuy 0x26uy 0xf8uy 0x79uy 0x61uy 0x90uy 0xdauy

// ---- ASCII & UTF-16 string helpers ------------------------------------------

let readAsciiString (ptr: int64) (maxChars: int) : string =
    if ptr = 0L then ""
    else
        let mutable len = 0
        while len < maxChars && readU8 (ptr + int64 len) <> 0 do
            len <- len + 1
        let chars = Array.zeroCreate<char> len
        for i in 0 .. len - 1 do
            chars.[i] <- char (readU8 (ptr + int64 i))
        String(chars)

let asciiUpper (s: string) : string =
    let chars = Array.zeroCreate<char> s.Length
    for i in 0 .. s.Length - 1 do
        let c = s.[i]
        chars.[i] <- if c >= 'a' && c <= 'z' then char (int c - 32) else c
    String(chars)

let asciiEqIgnoreCase (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable eq = true
        let mutable i = 0
        while eq && i < a.Length do
            let ca = let c = a.[i] in if c >= 'a' && c <= 'z' then int c - 32 else int c
            let cb = let c = b.[i] in if c >= 'a' && c <= 'z' then int c - 32 else int c
            if ca <> cb then eq <- false
            i <- i + 1
        eq

let writeWideString (dst: int64) (bufChars: int) (s: string) : int =
    if dst = 0L || bufChars <= 0 then 0
    else
        let count = if s.Length < bufChars - 1 then s.Length else bufChars - 1
        for i in 0 .. count - 1 do
            write16 (dst + int64 i * 2L) (int s.[i])
        write16 (dst + int64 count * 2L) 0
        count

let readNativeBytes (ptr: int64) (len: int) : byte[] =
    if ptr = 0L || len <= 0 then [||]
    else
        let arr = Array.zeroCreate<byte> len
        for i in 0 .. len - 1 do
            arr.[i] <- byte (readU8 (ptr + int64 i))
        arr

// ---- EnvBuf diagnostics -----------------------------------------------------

let envBufLiveBuffers () : int64 = int64 (EnvironmentBuffers.stats ()).LiveBuffers
let envBufLiveBytes () : int64 = (EnvironmentBuffers.stats ()).LiveBytes
let envBufDrainCleaners () : int64 = int64 (EnvironmentBuffers.collectAndDrain ())
