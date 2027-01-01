/// Pure-F# Win64 native memory, off-heap VirtualAlloc buffer manager, COM header slab,
/// GUID helpers, UTF-16 string helpers, and Win32/HRESULT constants.
///
/// Compiles cleanly under BOTH pinned rbtc (--define RBT) into rbt_nt.dll AND hosted .NET / fsi
/// for unit tests. Zero C code.
module Rbt.Nt.NativeMem

open System
open System.Runtime.InteropServices

#if RBT || RBT_NT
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

[<CompilerIntrinsic("call_raw1")>]
let callRaw1 (fn: int64) (a0: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw2")>]
let callRaw2 (fn: int64) (a0: int64) (a1: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw3")>]
let callRaw3 (fn: int64) (a0: int64) (a1: int64) (a2: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw4")>]
let callRaw4 (fn: int64) (a0: int64) (a1: int64) (a2: int64) (a3: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw5")>]
let callRaw5 (fn: int64) (a0: int64) (a1: int64) (a2: int64) (a3: int64) (a4: int64) : int64 = failwith "intrinsic"

// Direct Win64 system DLL imports (kernel32.dll, ole32.dll) — zero C shims.
[<CompilerIntrinsic("win64:VirtualAlloc")>]
let private winVirtualAlloc (addr: int64) (size: int64) (allocType: int64) (prot: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:VirtualFree")>]
let private winVirtualFree (addr: int64) (size: int64) (freeType: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:LocalAlloc")>]
let private winLocalAlloc (flags: int64) (bytes: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:LocalFree")>]
let private winLocalFree (ptr: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:CoTaskMemAlloc")>]
let private winCoTaskMemAlloc (bytes: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:SetLastError")>]
let winSetLastError (code: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("win64:CreateFileW")>]
let winCreateFileW (fileName: int64) (desiredAccess: int64) (shareMode: int64) (secAttrs: int64)
                   (creationDisp: int64) (flagsAndAttrs: int64) (templateFile: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:GetFileSizeEx")>]
let winGetFileSizeEx (hFile: int64) (lpFileSize: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:ReadFile")>]
let winReadFile (hFile: int64) (lpBuffer: int64) (nBytes: int64) (lpBytesRead: int64) (lpOverlapped: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:CloseHandle")>]
let winCloseHandle (hObject: int64) : int64 = failwith "intrinsic"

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

let callRaw1 (_fn: int64) (_a0: int64) : int64 = 0L
let callRaw2 (_fn: int64) (_a0: int64) (_a1: int64) : int64 = 0L
let callRaw3 (_fn: int64) (_a0: int64) (_a1: int64) (_a2: int64) : int64 = 0L
let callRaw4 (_fn: int64) (_a0: int64) (_a1: int64) (_a2: int64) (_a3: int64) : int64 = 0L
let callRaw5 (_fn: int64) (_a0: int64) (_a1: int64) (_a2: int64) (_a3: int64) (_a4: int64) : int64 = 0L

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

let private winLocalAlloc (_flags: int64) (bytes: int64) : int64 =
    winVirtualAlloc 0L bytes 0x3000L 4L

let private winLocalFree (ptr: int64) : int64 =
    if ptr <> 0L then Marshal.FreeHGlobal(nativeint ptr)
    0L

let private winCoTaskMemAlloc (bytes: int64) : int64 =
    winVirtualAlloc 0L bytes 0x3000L 4L

let mutable lastWin32Error = 0L
let winSetLastError (code: int64) : unit = lastWin32Error <- code

let winCreateFileW (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) (_f: int64) (_g: int64) : int64 = -1L
let winGetFileSizeEx (_a: int64) (_b: int64) : int64 = 0L
let winReadFile (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) : int64 = 0L
let winCloseHandle (_a: int64) : int64 = 1L

#endif

// ---- Common HRESULTs --------------------------------------------------------

let [<Literal>] S_OK = 0
let [<Literal>] S_FALSE = 1
let [<Literal>] E_NOTIMPL = -2147467263        // 0x80004001
let [<Literal>] E_NOINTERFACE = -2147467262    // 0x80004002
let [<Literal>] E_POINTER = -2147467261        // 0x80004003
let [<Literal>] E_FAIL = -2147467259           // 0x80004005
let [<Literal>] E_UNEXPECTED = -2147418113     // 0x8000FFFF
let [<Literal>] E_ACCESSDENIED = -2147024891   // 0x80070005
let [<Literal>] E_OUTOFMEMORY = -2147024882    // 0x8007000E
let [<Literal>] E_INVALIDARG = -2147024809     // 0x80070057
let [<Literal>] E_FILENOTFOUND = -2147024894   // 0x80070002
let [<Literal>] CLASS_E_NOAGGREGATION = -2147221232 // 0x80040110
let [<Literal>] CLASS_E_CLASSNOTAVAILABLE = -2147221231 // 0x80040111
let [<Literal>] HRESULT_CANCELLED = -2147023673 // 0x800704C7 = HRESULT_FROM_WIN32(ERROR_CANCELLED)
let [<Literal>] STG_E_INVALIDFUNCTION = -2147287039 // 0x80030001
let [<Literal>] STG_E_ACCESSDENIED = -2147287035    // 0x80030005

// ---- Raw memory helpers -----------------------------------------------------

let readU8 (addr: int64) : int = read8 addr &&& 0xFF
let readU16 (addr: int64) : int = read16 addr &&& 0xFFFF
let readU32 (addr: int64) : int64 = int64 (read32 addr) &&& 0xFFFFFFFFL

let copyMem (dst: int64) (src: int64) (count: int64) : unit =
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

// ---- Off-heap VirtualAlloc buffer manager (never lives on moving GC heap) ---

/// Deterministic off-heap memory allocation backed by VirtualAlloc / VirtualFree.
/// Used for ALL WIC pixel buffers, stream stores, and frame encode staging buffers
/// so large image buffers never enter the moving F# GC heap and IWICBitmapLock
/// pointers remain permanently stable until COM Release() frees them.
type OffHeapBuffer =
    { mutable Ptr: int64
      mutable Size: int64
      mutable Capacity: int64
      mutable Owned: bool }

let mutable private offHeapLiveCount = 0L
let mutable private offHeapLiveBytes = 0L

let getOffHeapLiveCount () : int64 = offHeapLiveCount
let getOffHeapLiveBytes () : int64 = offHeapLiveBytes

let emptyOffHeap () : OffHeapBuffer =
    { Ptr = 0L; Size = 0L; Capacity = 0L; Owned = false }

let private roundUpPage (bytes: int64) : int64 =
    if bytes <= 0L then 4096L
    else (bytes + 4095L) &&& ~~~4095L

/// Allocate `size` bytes off-heap (page-rounded VirtualAlloc, zero-initialized).
let allocOffHeap (size: int64) : OffHeapBuffer =
    if size < 0L then emptyOffHeap ()
    else
        let cap = roundUpPage (if size = 0L then 4096L else size)
        let ptr = winVirtualAlloc 0L cap 0x3000L 4L // MEM_COMMIT|MEM_RESERVE, PAGE_READWRITE
        if ptr = 0L then emptyOffHeap ()
        else
            offHeapLiveCount <- offHeapLiveCount + 1L
            offHeapLiveBytes <- offHeapLiveBytes + cap
            { Ptr = ptr; Size = size; Capacity = cap; Owned = true }

/// Wrap an external caller-owned pointer without taking ownership.
let wrapOffHeap (ptr: int64) (size: int64) : OffHeapBuffer =
    { Ptr = ptr; Size = size; Capacity = size; Owned = false }

/// Deterministically release an owned off-heap buffer via VirtualFree.
let freeOffHeap (buf: OffHeapBuffer) : unit =
    if buf.Owned && buf.Ptr <> 0L then
        let _ = winVirtualFree buf.Ptr 0L 0x8000L // MEM_RELEASE
        offHeapLiveCount <- offHeapLiveCount - 1L
        offHeapLiveBytes <- offHeapLiveBytes - buf.Capacity
    buf.Ptr <- 0L
    buf.Size <- 0L
    buf.Capacity <- 0L
    buf.Owned <- false

/// Ensure an owned off-heap buffer has capacity >= `needed`, growing via VirtualAlloc.
let ensureOffHeapCapacity (buf: OffHeapBuffer) (needed: int64) : bool =
    if needed <= buf.Capacity && buf.Ptr <> 0L then true
    elif not buf.Owned && buf.Ptr <> 0L then false
    else
        let doubled = if buf.Capacity > 0L then buf.Capacity * 2L else 4096L
        let newCap = roundUpPage (if needed > doubled then needed else doubled)
        let newPtr = winVirtualAlloc 0L newCap 0x3000L 4L
        if newPtr = 0L then false
        else
            if buf.Ptr <> 0L && buf.Size > 0L then
                copyMem newPtr buf.Ptr buf.Size
            if buf.Owned && buf.Ptr <> 0L then
                let _ = winVirtualFree buf.Ptr 0L 0x8000L
                offHeapLiveCount <- offHeapLiveCount - 1L
                offHeapLiveBytes <- offHeapLiveBytes - buf.Capacity
            offHeapLiveCount <- offHeapLiveCount + 1L
            offHeapLiveBytes <- offHeapLiveBytes + newCap
            buf.Ptr <- newPtr
            buf.Capacity <- newCap
            buf.Owned <- true
            true

/// Allocate raw native page memory (for vtables and permanent COM slab pages; not counted as pixel buffers).
let allocNativePages (bytes: int64) : int64 =
    let cap = roundUpPage bytes
    winVirtualAlloc 0L cap 0x3000L 4L

let localAllocZero (bytes: int64) : int64 =
    winLocalAlloc 0x40L bytes // LMEM_FIXED | LMEM_ZEROINIT

let localFree (ptr: int64) : unit =
    if ptr <> 0L then let _ = winLocalFree ptr in ()

let coTaskMemAlloc (bytes: int64) : int64 =
    winCoTaskMemAlloc bytes

// ---- Non-moving 24-byte COM object header slab ------------------------------
// Every Win64 COM interface pointer points to a 24-byte struct in non-moving VirtualAlloc memory:
//   +0  : int64 lpVtbl
//   +8  : int64 slotId  (1-based index into managed COM object table)
//   +16 : int64 kind    (object kind tag)

let [<Literal>] ComHdrVtbl = 0L
let [<Literal>] ComHdrSlot = 8L
let [<Literal>] ComHdrKind = 16L
let [<Literal>] ComHdrSize = 24L
let [<Literal>] MaxComHeaders = 4096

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

let comHeaderSlot (self: int64) : int =
    if self = 0L then 0 else int (read64 (self + ComHdrSlot))

let comHeaderKind (self: int64) : int =
    if self = 0L then 0 else int (read64 (self + ComHdrKind))

let comHeaderVtbl (self: int64) : int64 =
    if self = 0L then 0L else read64 (self + ComHdrVtbl)

// ---- GUID utilities (128-bit packed as two little-endian int64s) ------------

/// Pack standard Windows GUID(d1, d2, d3, b0..b7) into (lo64, hi64) matching in-memory Win64 layout.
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

let writeGuid (addr: int64) (guid: int64 * int64) : unit =
    if addr <> 0L then
        let lo, hi = guid
        write64 addr lo
        write64 (addr + 8L) hi

// Standard COM base IIDs
let IID_IUnknown = makeGuid 0x00000000u 0x0000us 0x0000us 0xc0uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x46uy
let IID_IClassFactory = makeGuid 0x00000001u 0x0000us 0x0000us 0xc0uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x46uy
let IID_ISequentialStream = makeGuid 0x0c733a30u 0x2a1cus 0x11ceus 0xaduy 0xe5uy 0x00uy 0xaauy 0x00uy 0x44uy 0x77uy 0x3duy
let IID_IStream = makeGuid 0x0000000cu 0x0000us 0x0000us 0xc0uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x46uy

// ---- UTF-16 string helpers --------------------------------------------------

let readWideString (ptr: int64) (maxChars: int) : string =
    if ptr = 0L then ""
    else
        let mutable len = 0
        while len < maxChars && readU16 (ptr + int64 len * 2L) <> 0 do
            len <- len + 1
        let chars = Array.zeroCreate<char> len
        for i in 0 .. len - 1 do
            chars.[i] <- char (readU16 (ptr + int64 i * 2L))
        String(chars)

let writeWideString (dst: int64) (maxChars: int) (s: string) : int =
    if dst = 0L || maxChars <= 0 then 0
    else
        let count = if s.Length < maxChars - 1 then s.Length else maxChars - 1
        for i in 0 .. count - 1 do
            write16 (dst + int64 i * 2L) (int s.[i])
        write16 (dst + int64 count * 2L) 0
        count

let allocCoTaskWideString (s: string) : int64 =
    let bytes = int64 (s.Length + 1) * 2L
    let p = coTaskMemAlloc bytes
    if p <> 0L then
        for i in 0 .. s.Length - 1 do
            write16 (p + int64 i * 2L) (int s.[i])
        write16 (p + int64 s.Length * 2L) 0
    p
