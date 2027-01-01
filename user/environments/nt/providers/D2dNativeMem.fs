/// Pure-F# Win64 native memory, COM header slab, IEEE-754 float32 marshaling,
/// GUID/UTF-16 helpers, and EnvironmentBuffers (`EnvBuf.BufRef`) bridge for
/// DirectWrite (`dwrite.dll`), Direct2D (`d2d1.dll`), and DWM (`dwmapi.dll`)
/// inside `rbt_nt.dll`.
///
/// Compiles cleanly under BOTH pinned `rbtc` (`--define RBT --define RBT_NT`)
/// AND hosted .NET / FSI (`!RBT_NT`). Zero C production code.
module Rbt.Nt.D2dNativeMem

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

[<CompilerIntrinsic("win64:CreateFileW")>]
let winCreateFileW (fileName: int64) (desiredAccess: int64) (shareMode: int64) (secAttrs: int64)
                   (creationDisp: int64) (flagsAndAttrs: int64) (templateFile: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:GetFileSizeEx")>]
let winGetFileSizeEx (hFile: int64) (lpFileSize: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:ReadFile")>]
let winReadFile (hFile: int64) (lpBuffer: int64) (nBytes: int64) (lpBytesRead: int64) (lpOverlapped: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:CloseHandle")>]
let winCloseHandle (hObject: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:QueryPerformanceCounter")>]
let winQueryPerformanceCounter (lpPerfCount: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:QueryPerformanceFrequency")>]
let winQueryPerformanceFrequency (lpFrequency: int64) : int64 =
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

let winCreateFileW (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) (_f: int64) (_g: int64) : int64 = -1L
let winGetFileSizeEx (_a: int64) (_b: int64) : int64 = 0L
let winReadFile (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) : int64 = 0L
let winCloseHandle (_a: int64) : int64 = 1L

let mutable private hostQpcTicks = 1000000L
let winQueryPerformanceCounter (lpPerfCount: int64) : int64 =
    hostQpcTicks <- hostQpcTicks + 166667L
    if lpPerfCount <> 0L then write64 lpPerfCount hostQpcTicks
    1L

let winQueryPerformanceFrequency (lpFrequency: int64) : int64 =
    if lpFrequency <> 0L then write64 lpFrequency 10000000L
    1L

#endif

// ---- Standard HRESULTs ------------------------------------------------------

let [<Literal>] S_OK = 0
let [<Literal>] S_FALSE = 1
let [<Literal>] E_NOTIMPL = -2147467263              // 0x80004001
let [<Literal>] E_NOINTERFACE = -2147467262          // 0x80004002
let [<Literal>] E_POINTER = -2147467261              // 0x80004003
let [<Literal>] E_HANDLE = -2147024890               // 0x80070006
let [<Literal>] E_FAIL = -2147467259                 // 0x80004005
let [<Literal>] E_ACCESSDENIED = -2147024891         // 0x80070005
let [<Literal>] E_OUTOFMEMORY = -2147024882          // 0x8007000E
let [<Literal>] E_INVALIDARG = -2147024809           // 0x80070057
let [<Literal>] ERROR_INSUFFICIENT_BUFFER_HR = -2147024774 // 0x8007007A
let [<Literal>] D2DERR_WRONG_STATE = -2003238911     // 0x88990001
let [<Literal>] D2DERR_UNSUPPORTED_OPERATION = -2003238909 // 0x88990003
let [<Literal>] D2DERR_INVALID_CALL = -2003238902    // 0x8899000A
let [<Literal>] D2DERR_WRONG_FACTORY = -2003238894   // 0x88990012
let [<Literal>] DWRITE_E_NOFONT = -2003283966        // 0x88985002
let [<Literal>] DWRITE_E_FILENOTFOUND = -2003283965  // 0x88985003
let [<Literal>] DWRITE_E_FILEACCESS = -2003283964    // 0x88985004

// ---- Raw memory helpers -----------------------------------------------------

let inline readU8 (addr: int64) : int = read8 addr &&& 0xFF
let inline readU16 (addr: int64) : int = read16 addr &&& 0xFFFF
let inline readU32 (addr: int64) : uint32 = uint32 (read32 addr)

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
                // Round to nearest even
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

let readF32 (addr: int64) : float = f32BitsToFloat (read32 addr)
let writeF32 (addr: int64) (v: float) : unit = write32 addr (floatToF32Bits v)

let packF32Pair (a: float) (b: float) : int64 =
    let lo = int64 (floatToF32Bits a) &&& 0xFFFFFFFFL
    let hi = int64 (floatToF32Bits b) &&& 0xFFFFFFFFL
    lo ||| (hi <<< 32)

let unpackF32Pair (packed: int64) : float * float =
    let lo = f32BitsToFloat (int (packed &&& 0xFFFFFFFFL))
    let hi = f32BitsToFloat (int ((packed >>> 32) &&& 0xFFFFFFFFL))
    (lo, hi)

let packU32Pair (a: uint32) (b: uint32) : int64 =
    (int64 a &&& 0xFFFFFFFFL) ||| ((int64 b &&& 0xFFFFFFFFL) <<< 32)

let unpackU32Pair (packed: int64) : uint32 * uint32 =
    (uint32 (packed &&& 0xFFFFFFFFL), uint32 ((packed >>> 32) &&& 0xFFFFFFFFL))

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
// Every Win64 COM interface pointer points to a 24-byte header in VirtualAlloc memory:
//   +0  : int64 lpVtbl
//   +8  : int64 slotId (1-based index into managed COM table)
//   +16 : int64 kind   (object kind tag)

let [<Literal>] ComHdrVtbl = 0L
let [<Literal>] ComHdrSlot = 8L
let [<Literal>] ComHdrKind = 16L
let [<Literal>] ComHdrSize = 24L
let [<Literal>] MaxComHeaders = 8192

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

let inline comHeaderVtbl (self: int64) : int64 =
    if self = 0L then 0L else read64 (self + ComHdrVtbl)

let inline setVtblSlot (vtbl: int64) (idx: int) (fnPtr: int64) : unit =
    write64 (vtbl + int64 idx * 8L) fnPtr

// ---- GUID utilities (128-bit packed as two little-endian int64s) ------------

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

let readWideStringLen (ptr: int64) (count: int) : string =
    if ptr = 0L || count <= 0 then ""
    else
        let chars = Array.zeroCreate<char> count
        for i in 0 .. count - 1 do
            chars.[i] <- char (readU16 (ptr + int64 i * 2L))
        String(chars)

let writeWideString (dst: int64) (bufChars: int) (s: string) : int =
    if dst = 0L || bufChars <= 0 then 0
    else
        let count = if s.Length < bufChars - 1 then s.Length else bufChars - 1
        for i in 0 .. count - 1 do
            write16 (dst + int64 i * 2L) (int s.[i])
        write16 (dst + int64 count * 2L) 0
        count

// ---- File reading helper (for explicitly granted font files) ----------------

let readNativeFileBytes (pathPtr: int64) : byte[] option =
#if RBT_NT
    if pathPtr = 0L then None
    else
        let h = winCreateFileW pathPtr 0x80000000L 1L 0L 3L 0x80L 0L // GENERIC_READ, FILE_SHARE_READ, OPEN_EXISTING
        if h = -1L || h = 0L then None
        else
            let scratch = allocNativePages 4096L
            if scratch = 0L then
                let _ = winCloseHandle h
                None
            else
                let okSz = winGetFileSizeEx h scratch
                let fsize = if okSz <> 0L then read64 scratch else -1L
                if fsize <= 0L || fsize > 33554432L then
                    freeNativePages scratch
                    let _ = winCloseHandle h
                    None
                else
                    match EnvironmentBuffers.allocRaw fsize with
                    | None ->
                        freeNativePages scratch
                        let _ = winCloseHandle h
                        None
                    | Some tmpBuf ->
                        let rawAddr = EnvironmentBuffers.addr tmpBuf
                        let mutable total = 0L
                        let mutable ok = true
                        while ok && total < fsize do
                            let remain = fsize - total
                            let chunk = if remain > 1048576L then 1048576L else remain
                            write32 (scratch + 16L) 0
                            let r = winReadFile h (rawAddr + total) chunk (scratch + 16L) 0L
                            let got = int64 (readU32 (scratch + 16L))
                            if r = 0L || got <= 0L then ok <- false
                            else total <- total + got
                        let _ = winCloseHandle h
                        freeNativePages scratch
                        if total = fsize then
                            let arr = Array.zeroCreate<byte> (int fsize)
                            for i in 0 .. int fsize - 1 do
                                arr.[i] <- byte (readU8 (rawAddr + int64 i))
                            EnvironmentBuffers.release tmpBuf
                            Some arr
                        else
                            EnvironmentBuffers.release tmpBuf
                            None
#else
    let path = readWideString pathPtr 1024
    if String.IsNullOrEmpty(path) || not (System.IO.File.Exists(path)) then None
    else Some (System.IO.File.ReadAllBytes(path))
#endif

// ---- EnvBuf diagnostics exported on rbt_nt.dll ------------------------------

let envBufLiveBuffers () : int64 = int64 (EnvironmentBuffers.stats ()).LiveBuffers
let envBufLiveBytes () : int64 = (EnvironmentBuffers.stats ()).LiveBytes
let envBufDrainCleaners () : int64 = int64 (EnvironmentBuffers.collectAndDrain ())
