/// Freestanding memory access and off-heap page allocator bridge for Pure-F# GDI32.
/// Follows the exact RBT-OS `rbt_env_pages` pattern (see user/environments/Runtime.fs &
/// posix/graphics/Storage.fs): large pixel buffers (HBITMAP / DIBSection / surface buffers)
/// live strictly off-heap in page-allocated unmanaged memory with deterministic free on
/// DeleteObject — NEVER on the moving managed F# GC heap.
///
/// Compiles identically under `rbtc --define RBT_NT` (unified single-heap rbt_nt.dll)
/// and under host .NET / FSI tests.
module RbtGdiMem

open EnvironmentBuffers

#if RBT_NT

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read16")>]
let ptrRead16 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (addr: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write16")>]
let ptrWrite16 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (addr: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("call_raw2")>]
let callRaw2 (fn: int64) (a: int64) (b: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw3")>]
let callRaw3 (fn: int64) (a: int64) (b: int64) (c: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw4")>]
let callRaw4 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw6")>]
let callRaw6 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) (e: int64) (f: int64) : int64 = failwith "intrinsic"

// Process-lifetime off-heap page callbacks (identical ABI to EnvironmentRuntime.startPages):
//   allocFn(hint: int64, pages: int64, prot: int64) -> addr (4 KiB aligned, zeroed; 0 on failure)
//   freeFn(addr: int64, pages: int64) -> 0 on success
let mutable private pagesAllocFn : int64 = 0L
let mutable private pagesFreeFn : int64 = 0L

[<CompilerIntrinsic("win64:VirtualAlloc")>]
let private winVirtualAlloc (lpAddress: int64) (dwSize: int64) (flAllocationType: int64) (flProtect: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:VirtualFree")>]
let private winVirtualFree (lpAddress: int64) (dwSize: int64) (dwFreeType: int64) : int64 =
    failwith "intrinsic"

#else

open System
open System.Runtime.InteropServices

let ptrRead8 (addr: int64) : int =
    int (Marshal.ReadByte(nativeint addr))

let ptrRead16 (addr: int64) : int =
    int (uint16 (Marshal.ReadInt16(nativeint addr)))

let ptrRead32 (addr: int64) : int =
    Marshal.ReadInt32(nativeint addr)

let ptrRead64 (addr: int64) : int64 =
    Marshal.ReadInt64(nativeint addr)

let ptrWrite8 (addr: int64) (value: int) : unit =
    Marshal.WriteByte(nativeint addr, byte value)

let ptrWrite16 (addr: int64) (value: int) : unit =
    Marshal.WriteInt16(nativeint addr, int16 value)

let ptrWrite32 (addr: int64) (value: int) : unit =
    Marshal.WriteInt32(nativeint addr, value)

let ptrWrite64 (addr: int64) (value: int64) : unit =
    Marshal.WriteInt64(nativeint addr, value)

let callRaw2 (_fn: int64) (_a: int64) (_b: int64) : int64 = 0L
let callRaw3 (_fn: int64) (_a: int64) (_b: int64) (_c: int64) : int64 = 0L
let callRaw4 (_fn: int64) (_a: int64) (_b: int64) (_c: int64) (_d: int64) : int64 = 0L
let callRaw6 (_fn: int64) (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) (_f: int64) : int64 = 0L

#endif

[<Literal>]

let MaxInt64 = 0x7FFFFFFFFFFFFFFFL

[<Literal>]

let PageBytes = 4096L

[<Literal>]

let ProtReadWrite = 2L // RBT_PROT_READWRITE

/// Reject null, negative, and wrapping native address ranges.
let validRange (addr: int64) (length: int64) : bool =
    addr > 0L && length >= 0L && addr <= MaxInt64 - length

let ptrReadU32 (addr: int64) : uint32 =
    uint32 (ptrRead32 addr)

let ptrReadI16 (addr: int64) : int =
    let u = ptrRead16 addr
    if u >= 32768 then u - 65536 else u

let ptrWriteU32 (addr: int64) (value: uint32) : unit =
    ptrWrite32 addr (int value)

/// Copy raw off-heap bytes between two valid ranges (supports overlapping forward/backward).
let copyNative (dst: int64) (src: int64) (count: int64) : unit =
    if count > 0L && dst <> src then
        if dst < src || dst >= src + count then
            let mutable i = 0L
            while i + 8L <= count do
                ptrWrite64 (dst + i) (ptrRead64 (src + i))
                i <- i + 8L
            while i < count do
                ptrWrite8 (dst + i) (ptrRead8 (src + i))
                i <- i + 1L
        else
            let mutable i = count - 1L
            while i >= 0L do
                ptrWrite8 (dst + i) (ptrRead8 (src + i))
                i <- i - 1L

/// Zero an off-heap range.
let zeroNative (dst: int64) (count: int64) : unit =
    let mutable i = 0L
    while i + 8L <= count do
        ptrWrite64 (dst + i) 0L
        i <- i + 8L
    while i < count do
        ptrWrite8 (dst + i) 0
        i <- i + 1L

// ---- Off-heap Page Allocator Accounting & API ----

let mutable private livePagesCount = 0L
let mutable private totalAllocCount = 0L
let mutable private totalFreeCount = 0L

let liveOffHeapPages () : int64 = livePagesCount
let totalOffHeapAllocs () : int64 = totalAllocCount
let totalOffHeapFrees () : int64 = totalFreeCount

/// Compute 4 KiB page count for `bytes` (0 when bytes <= 0, -1 on overflow/too large).
let pagesFor (bytes: int64) : int =
    if bytes <= 0L then 0
    elif bytes > 0x10000000L then -1 // Cap single bitmap allocation at 256 MiB
    else int ((bytes + PageBytes - 1L) / PageBytes)

/// Install the process-lifetime off-heap page callbacks once (exact RBT-OS `rbt_env_pages` ABI).
let registerPageAllocator (allocFn: int64) (freeFn: int64) : int64 =
    if allocFn = 0L || freeFn = 0L then
        -1L
    else
#if RBT_NT
        if pagesAllocFn <> 0L then
            -1L
        else
            pagesFreeFn <- freeFn
            pagesAllocFn <- allocFn
            0L
#else
        0L
#endif

/// Allocate `pages` zeroed 4 KiB off-heap pages, or return 0L on failure.
let allocatePages (pages: int) : int64 =
    if pages <= 0 || pages > 65536 then
        0L
    else
        let byteLen = int64 pages * PageBytes
#if RBT_NT
        let allocFn = pagesAllocFn
        let addr =
            if allocFn <> 0L then
                callRaw3 allocFn 0L (int64 pages) ProtReadWrite
            else
                winVirtualAlloc 0L byteLen 0x3000L 0x04L
        if validRange addr byteLen then
            zeroNative addr byteLen
            livePagesCount <- livePagesCount + int64 pages
            totalAllocCount <- totalAllocCount + 1L
            addr
        else
            0L
#else
        let addr = int64 (Marshal.AllocHGlobal(int byteLen))
        if addr <> 0L then
            zeroNative addr byteLen
            livePagesCount <- livePagesCount + int64 pages
            totalAllocCount <- totalAllocCount + 1L
        addr
#endif

/// Deterministically free `pages` previously returned by `allocatePages`.
let freePages (addr: int64) (pages: int) : bool =
    if addr = 0L || pages <= 0 then
        false
    else
        let byteLen = int64 pages * PageBytes
        if not (validRange addr byteLen) then
            false
        else
#if RBT_NT
            let freeFn = pagesFreeFn
            let ok =
                if freeFn <> 0L then
                    int (callRaw2 freeFn addr (int64 pages)) = 0
                else
                    winVirtualFree addr 0L 0x8000L <> 0L
            if ok then
                livePagesCount <- livePagesCount - int64 pages
                totalFreeCount <- totalFreeCount + 1L
            ok
#else
            Marshal.FreeHGlobal(nativeint addr)
            livePagesCount <- livePagesCount - int64 pages
            totalFreeCount <- totalFreeCount + 1L
            true
#endif

// ---- Canonical EnvBuf (BufRef + Cleaner-Driven Off-Heap Reclamation) Bridge ----

let mutable private envBufWired = false

let private envBufAlloc (bytes: int64) : int64 =
    let pages = pagesFor bytes
    if pages <= 0 then 0L
    else allocatePages pages

let private envBufFree (addr: int64) (bytes: int64) : unit =
    let pages = pagesFor bytes
    if pages > 0 then
        let _ = freePages addr pages
        ()

/// Wire EnvironmentBuffers onto our rbt_env_pages off-heap allocator lazily when
/// `rbt_env_pages` callbacks were installed (e.g. loader.py host tests).
/// Under Wine/Windows where `rbt_env_pages` is not installed, EnvBuf uses
/// genuine kernel32!VirtualAlloc/VirtualFree directly.
let ensureEnvBufWired () : unit =
    if not envBufWired then
#if RBT_NT
        if pagesAllocFn <> 0L then
            envBufWired <- true
            setRawAllocator envBufAlloc envBufFree
#else
        envBufWired <- true
        setRawAllocator envBufAlloc envBufFree
#endif

/// Allocate a cleaner-managed off-heap BufRef (zero pixel bytes on moving GC heap).
let allocOffHeapBuf (bytes: int64) : BufRef option =
    ensureEnvBufWired ()
    allocRaw bytes

let retainOffHeapBuf (b: BufRef) : BufRef option =
    tryRetain b

let releaseOffHeapBuf (b: BufRef) : unit =
    release b

let drainOffHeapCleaners () : int =
    drainCleaners ()

let collectAndDrainOffHeap () : int =
    collectAndDrain ()

let offHeapBufStats () : BufStats =
    stats ()

// ---- UTF-16LE / ANSI text marshaling helpers (PE boundary only) ----

let readWideCodeUnits (addr: int64) (maxChars: int) : int[] =
    if addr = 0L || maxChars <= 0 then
        Array.zeroCreate 0
    else
        let mutable len = 0
        while len < maxChars && ptrRead16 (addr + int64 len * 2L) <> 0 do
            len <- len + 1
        let out : int[] = Array.zeroCreate len
        let mutable i = 0
        while i < len do
            out.[i] <- ptrRead16 (addr + int64 i * 2L)
            i <- i + 1
        out

let readWideExact (addr: int64) (count: int) : int[] =
    if addr = 0L || count <= 0 then
        Array.zeroCreate 0
    else
        let out : int[] = Array.zeroCreate count
        let mutable i = 0
        while i < count do
            out.[i] <- ptrRead16 (addr + int64 i * 2L)
            i <- i + 1
        out

let readAnsiCodeUnits (addr: int64) (maxChars: int) : int[] =
    if addr = 0L || maxChars <= 0 then
        Array.zeroCreate 0
    else
        let mutable len = 0
        while len < maxChars && ptrRead8 (addr + int64 len) <> 0 do
            len <- len + 1
        let out : int[] = Array.zeroCreate len
        let mutable i = 0
        while i < len do
            out.[i] <- ptrRead8 (addr + int64 i)
            i <- i + 1
        out

let readAnsiExact (addr: int64) (count: int) : int[] =
    if addr = 0L || count <= 0 then
        Array.zeroCreate 0
    else
        let out : int[] = Array.zeroCreate count
        let mutable i = 0
        while i < count do
            out.[i] <- ptrRead8 (addr + int64 i)
            i <- i + 1
        out

let writeWideFixed (addr: int64) (chars: int[]) (capacity: int) : unit =
    let limit = if chars.Length < capacity - 1 then chars.Length else capacity - 1
    let mutable i = 0
    while i < limit do
        ptrWrite16 (addr + int64 i * 2L) chars.[i]
        i <- i + 1
    while i < capacity do
        ptrWrite16 (addr + int64 i * 2L) 0
        i <- i + 1

let writeAnsiFixed (addr: int64) (chars: int[]) (capacity: int) : unit =
    let limit = if chars.Length < capacity - 1 then chars.Length else capacity - 1
    let mutable i = 0
    while i < limit do
        let ch = chars.[i]
        ptrWrite8 (addr + int64 i) (if ch < 256 then ch else 63)
        i <- i + 1
    while i < capacity do
        ptrWrite8 (addr + int64 i) 0
        i <- i + 1

let asciiUpper (c: int) : int =
    if c >= 97 && c <= 122 then c - 32 else c

/// Compare a UTF-16LE code unit array against an ASCII string case-insensitively.
let equalsAsciiIgnoreCase (chars: int[]) (ascii: string) : bool =
    if chars.Length <> ascii.Length then
        false
    else
        let mutable i = 0
        let mutable eq = true
        while i < chars.Length && eq do
            if asciiUpper chars.[i] <> asciiUpper (int ascii.[i]) then
                eq <- false
            i <- i + 1
        eq

/// Convert a host F# string to UTF-16 code units.
let stringToCodeUnits (s: string) : int[] =
    let out : int[] = Array.zeroCreate s.Length
    let mutable i = 0
    while i < s.Length do
        out.[i] <- int s.[i]
        i <- i + 1
    out
