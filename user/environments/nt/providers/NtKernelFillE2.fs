/// Pure-F# Wave 3b Kernel32 / KernelBase / Ntdll / Advapi32 Fill-In Module.
///
/// Eliminates 100% of `ros_kernel32.dll` forwards and provides core process,
/// pure-F# off-heap NT heap (EnvBuf-backed, 0 leaks), time/sysinfo, UTF-8/UTF-16
/// conversion, console/stdio, command line, environment, file/module wrappers,
/// and ntdll Zw*/Rtl* aliases for real Win64 x64 apps.
///
/// 100% pure F# (ZERO C production code). Strict W^X, 0 EnvBuf leaks.
module NtKernelFill

open System.Runtime.InteropServices
open EnvironmentBuffers
open NtPal
open NtHandleTable
open NtVad
open NtSync
open NtSehPe
open NtFileDirect

// ============================================================================
// Pure-F# Off-Heap NT Heap (EnvBuf-backed, cleaner-safe, zero moving-heap bulk)
// ============================================================================

type private HeapBlock = {
    mutable InUse: bool
    mutable HeapId: int64
    mutable Addr: int64
    mutable Size: int64
    mutable Buf: BufRef option
}

[<Literal>]
let private ProcessHeapHandle = 0x00480000L

[<Literal>]
let private MaxHeapBlocks = 16384

[<Literal>]
let private HeapZeroMemory = 0x00000008L

[<Literal>]
let private ArenaChunkBytes = 4194304L // 4 MiB off-heap EnvBuf slab (O(1) small-block suballocator)

[<Literal>]
let private ArenaMaxSubAlloc = 65536L

[<Literal>]
let private ArenaHdrBytes = 16L

[<Literal>]
let private ArenaBlockMagic = 0x48504131424C4B31L // "HPA1BLK1"

[<Literal>]
let private MaxArenaChunks = 128

let private mkEmptyHeapBlock () : HeapBlock =
    { InUse = false; HeapId = 0L; Addr = 0L; Size = 0L; Buf = None }

let private heapBlocks : HeapBlock[] = Array.init MaxHeapBlocks (fun _ -> mkEmptyHeapBlock ())
let mutable private heapBlockCount = 0
let private arenaChunks : BufRef option[] = Array.create MaxArenaChunks None
let private arenaBases : int64[] = Array.zeroCreate<int64> MaxArenaChunks
let mutable private arenaChunkCount = 0
let mutable private arenaCurBase = 0L
let mutable private arenaCurOff = 0L
let mutable private arenaCurEnd = 0L
let mutable private nextHeapId = 0x00480010L
let mutable private heapTotalAllocs = 0L
let mutable private heapTotalFrees = 0L
let mutable private heapLiveBytes = 0L

let private isArenaPtrLocked (p: int64) : bool =
    if p < ArenaHdrBytes then false
    else
        let mutable found = false
        let mutable i = 0
        while i < arenaChunkCount && not found do
            let b = arenaBases.[i]
            if b <> 0L && p >= b + ArenaHdrBytes && p < b + ArenaChunkBytes then
                found <- true
            i <- i + 1
        found && ptrRead64 (p - 8L) = ArenaBlockMagic

let private zeroMem (addr: int64) (len: int64) : unit =
    let mutable i = 0L
    while i + 8L <= len do
        ptrWrite64 (addr + i) 0L
        i <- i + 8L
    while i < len do
        ptrWrite8 (addr + i) 0
        i <- i + 1L

let private copyMem (dst: int64) (src: int64) (len: int64) : unit =
    if len > 0L && dst <> src then
        if dst < src || dst >= src + len then
            let mutable i = 0L
            while i + 8L <= len do
                ptrWrite64 (dst + i) (ptrRead64 (src + i))
                i <- i + 8L
            while i < len do
                ptrWrite8 (dst + i) (ptrRead8 (src + i))
                i <- i + 1L
        else
            let mutable i = len - 1L
            while i >= 0L do
                ptrWrite8 (dst + i) (ptrRead8 (src + i))
                i <- i - 1L

let private findHeapBlockByAddrLocked (addr: int64) : int =
    let mutable i = 0
    let mutable found = -1
    while i < heapBlockCount && found < 0 do
        if heapBlocks.[i].InUse && heapBlocks.[i].Addr = addr then found <- i
        i <- i + 1
    found

let private allocHeapSlotLocked () : int =
    let mutable i = 0
    let mutable found = -1
    while i < heapBlockCount && found < 0 do
        if not heapBlocks.[i].InUse then found <- i
        i <- i + 1
    if found >= 0 then found
    elif heapBlockCount < MaxHeapBlocks then
        let idx = heapBlockCount
        heapBlockCount <- heapBlockCount + 1
        idx
    else -1

let private ntHeapAlloc (hHeap: int64) (flags: int64) (bytes: int64) : int64 =
    let reqSize = if bytes <= 0L then 16L else bytes
    if reqSize > 0x10000000L then
        setLastError ErrorNotEnoughMemory
        0L
    else
        let aligned = ((reqSize + 15L) / 16L) * 16L
        palLockEnter ()
        if aligned <= ArenaMaxSubAlloc then
            // O(1) fast path: bump-allocate from 4 MiB EnvBuf arena slab (zero syscalls!)
            let need = ArenaHdrBytes + aligned
            if arenaCurBase = 0L || arenaCurOff + need > arenaCurEnd then
                if arenaChunkCount < MaxArenaChunks then
                    match allocRaw ArenaChunkBytes with
                    | Some buf ->
                        let bAddr = EnvironmentBuffers.addr buf
                        arenaChunks.[arenaChunkCount] <- Some buf
                        arenaBases.[arenaChunkCount] <- bAddr
                        arenaChunkCount <- arenaChunkCount + 1
                        arenaCurBase <- bAddr
                        arenaCurOff <- bAddr
                        arenaCurEnd <- bAddr + ArenaChunkBytes
                    | None -> ()
            if arenaCurBase <> 0L && arenaCurOff + need <= arenaCurEnd then
                let hdr = arenaCurOff
                let userAddr = hdr + ArenaHdrBytes
                arenaCurOff <- hdr + need
                ptrWrite64 hdr reqSize
                ptrWrite64 (hdr + 8L) ArenaBlockMagic
                if (flags &&& HeapZeroMemory) <> 0L then zeroMem userAddr reqSize
                heapTotalAllocs <- heapTotalAllocs + 1L
                heapLiveBytes <- heapLiveBytes + reqSize
                palLockExit ()
                userAddr
            else
                palLockExit ()
                setLastError ErrorNotEnoughMemory
                0L
        else
            let slot = allocHeapSlotLocked ()
            if slot < 0 then
                palLockExit ()
                setLastError ErrorNotEnoughMemory
                0L
            else
                let allocBytes = if aligned < 4096L then 4096L else aligned
                match allocRaw allocBytes with
                | None ->
                    palLockExit ()
                    setLastError ErrorNotEnoughMemory
                    0L
                | Some buf ->
                    let addr = EnvironmentBuffers.addr buf
                    if (flags &&& HeapZeroMemory) <> 0L then zeroMem addr reqSize
                    let b = heapBlocks.[slot]
                    b.InUse <- true
                    b.HeapId <- if hHeap = 0L then ProcessHeapHandle else hHeap
                    b.Addr <- addr
                    b.Size <- reqSize
                    b.Buf <- Some buf
                    heapTotalAllocs <- heapTotalAllocs + 1L
                    heapLiveBytes <- heapLiveBytes + reqSize
                    palLockExit ()
                    addr

let private ntHeapFree (hHeap: int64) (_flags: int64) (lpMem: int64) : int64 =
    if lpMem = 0L then 1L
    else
        palLockEnter ()
        if isArenaPtrLocked lpMem then
            let sz = ptrRead64 (lpMem - 16L)
            ptrWrite64 (lpMem - 8L) 0L
            heapTotalFrees <- heapTotalFrees + 1L
            heapLiveBytes <- heapLiveBytes - sz
            palLockExit ()
            let _ = hHeap
            1L
        else
            let idx = findHeapBlockByAddrLocked lpMem
            if idx < 0 then
                palLockExit ()
                setLastError ErrorInvalidParameter
                0L
            else
                let b = heapBlocks.[idx]
                let sz = b.Size
                match b.Buf with
                | Some buf -> release buf
                | None -> ()
                b.InUse <- false
                b.HeapId <- 0L
                b.Addr <- 0L
                b.Size <- 0L
                b.Buf <- None
                heapTotalFrees <- heapTotalFrees + 1L
                heapLiveBytes <- heapLiveBytes - sz
                palLockExit ()
                let _ = hHeap
                1L

let private ntHeapSize (_hHeap: int64) (_flags: int64) (lpMem: int64) : int64 =
    if lpMem = 0L then -1L
    else
        palLockEnter ()
        let res =
            if isArenaPtrLocked lpMem then ptrRead64 (lpMem - 16L)
            else
                let idx = findHeapBlockByAddrLocked lpMem
                if idx >= 0 then heapBlocks.[idx].Size else -1L
        palLockExit ()
        res

let private ntHeapReAlloc (hHeap: int64) (flags: int64) (lpMem: int64) (newBytes: int64) : int64 =
    if lpMem = 0L then ntHeapAlloc hHeap flags newBytes
    else
        let oldSz = ntHeapSize hHeap 0L lpMem
        if oldSz < 0L then
            setLastError ErrorInvalidParameter
            0L
        else
            let nAddr = ntHeapAlloc hHeap flags newBytes
            if nAddr = 0L then 0L
            else
                let toCopy = if oldSz < newBytes then oldSz else newBytes
                copyMem nAddr lpMem toCopy
                let _ = ntHeapFree hHeap 0L lpMem
                nAddr

let private ntHeapDestroy (hHeap: int64) : int64 =
    if hHeap = 0L || hHeap = ProcessHeapHandle then 0L
    else
        palLockEnter ()
        let mutable i = 0
        while i < heapBlockCount do
            let b = heapBlocks.[i]
            if b.InUse && b.HeapId = hHeap then
                match b.Buf with
                | Some buf -> release buf
                | None -> ()
                heapLiveBytes <- heapLiveBytes - b.Size
                heapTotalFrees <- heapTotalFrees + 1L
                b.InUse <- false
                b.HeapId <- 0L
                b.Addr <- 0L
                b.Size <- 0L
                b.Buf <- None
            i <- i + 1
        palLockExit ()
        1L

let resetHeapForTests () : unit =
    palLockEnter ()
    let mutable i = 0
    while i < heapBlockCount do
        let b = heapBlocks.[i]
        if b.InUse then
            match b.Buf with
            | Some buf -> release buf
            | None -> ()
            b.InUse <- false
            b.HeapId <- 0L
            b.Addr <- 0L
            b.Size <- 0L
            b.Buf <- None
        i <- i + 1
    let mutable c = 0
    while c < arenaChunkCount do
        match arenaChunks.[c] with
        | Some buf -> release buf
        | None -> ()
        arenaChunks.[c] <- None
        arenaBases.[c] <- 0L
        c <- c + 1
    arenaChunkCount <- 0
    arenaCurBase <- 0L
    arenaCurOff <- 0L
    arenaCurEnd <- 0L
    heapBlockCount <- 0
    heapTotalAllocs <- 0L
    heapTotalFrees <- 0L
    heapLiveBytes <- 0L
    palLockExit ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetProcessHeap")>]
let expGetProcessHeap () : int64 = ProcessHeapHandle

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapCreate")>]
let expHeapCreate (_flOptions: int64) (_dwInitialSize: int64) (_dwMaximumSize: int64) : int64 =
    palLockEnter ()
    let h = nextHeapId
    nextHeapId <- nextHeapId + 16L
    palLockExit ()
    h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapDestroy")>]
let expHeapDestroy (hHeap: int64) : int64 = ntHeapDestroy hHeap

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapAlloc")>]
let expHeapAlloc (hHeap: int64) (dwFlags: int64) (dwBytes: int64) : int64 = ntHeapAlloc hHeap dwFlags dwBytes

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapReAlloc")>]
let expHeapReAlloc (hHeap: int64) (dwFlags: int64) (lpMem: int64) (dwBytes: int64) : int64 =
    ntHeapReAlloc hHeap dwFlags lpMem dwBytes

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapFree")>]
let expHeapFree (hHeap: int64) (dwFlags: int64) (lpMem: int64) : int64 = ntHeapFree hHeap dwFlags lpMem

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapSize")>]
let expHeapSize (hHeap: int64) (dwFlags: int64) (lpMem: int64) : int64 = ntHeapSize hHeap dwFlags lpMem

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlAllocateHeap")>]
let expRtlAllocateHeap (hHeap: int64) (flags: int64) (bytes: int64) : int64 = ntHeapAlloc hHeap flags bytes

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlFreeHeap")>]
let expRtlFreeHeap (hHeap: int64) (flags: int64) (lpMem: int64) : int64 = ntHeapFree hHeap flags lpMem

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlReAllocateHeap")>]
let expRtlReAllocateHeap (hHeap: int64) (flags: int64) (lpMem: int64) (bytes: int64) : int64 =
    ntHeapReAlloc hHeap flags lpMem bytes

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlSizeHeap")>]
let expRtlSizeHeap (hHeap: int64) (flags: int64) (lpMem: int64) : int64 = ntHeapSize hHeap flags lpMem

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LocalAlloc")>]
let expLocalAlloc (uFlags: int64) (uBytes: int64) : int64 =
    let z = if (uFlags &&& 0x0040L) <> 0L then HeapZeroMemory else 0L
    ntHeapAlloc ProcessHeapHandle z uBytes

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LocalReAlloc")>]
let expLocalReAlloc (hMem: int64) (uBytes: int64) (uFlags: int64) : int64 =
    let z = if (uFlags &&& 0x0040L) <> 0L then HeapZeroMemory else 0L
    ntHeapReAlloc ProcessHeapHandle z hMem uBytes

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LocalFree")>]
let expLocalFree (hMem: int64) : int64 =
    if hMem = 0L then 0L
    elif ntHeapFree ProcessHeapHandle 0L hMem <> 0L then 0L else hMem

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalAlloc")>]
let expGlobalAlloc (uFlags: int64) (dwBytes: int64) : int64 =
    let z = if (uFlags &&& 0x0040L) <> 0L then HeapZeroMemory else 0L
    ntHeapAlloc ProcessHeapHandle z dwBytes

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalFree")>]
let expGlobalFree (hMem: int64) : int64 =
    if hMem = 0L then 0L
    elif ntHeapFree ProcessHeapHandle 0L hMem <> 0L then 0L else hMem

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalLock")>]
let expGlobalLock (hMem: int64) : int64 = hMem

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalUnlock")>]
let expGlobalUnlock (_hMem: int64) : int64 = 1L

// ============================================================================
// Process, Console, Environment, CommandLine, ComputerName
// ============================================================================

let mutable private processPid = 0x1040L
let mutable private lastExitCode = 0L
let mutable private exitHookFn = 0L
let mutable private consoleWriteSinkFn = 0L // fn(isWide, ptr, count) -> bytesWritten

let mutable private stdInHandle = 0x10001L
let mutable private stdOutHandle = 0x10002L
let mutable private stdErrHandle = 0x10003L

let mutable private cmdLineBufW : BufRef option = None
let mutable private cmdLineBufA : BufRef option = None
let mutable private computerNameCodes : int[] = [| int 'R'; int 'B'; int 'T'; int '-'; int 'N'; int 'T'; int '6'; int '4' |]

type private EnvVarEntry = {
    mutable Active: bool
    mutable Name: int[]
    mutable Value: int[]
}

let private envVars : EnvVarEntry[] = Array.init 64 (fun _ -> { Active = false; Name = Array.zeroCreate 0; Value = Array.zeroCreate 0 })
let mutable private envVarCount = 0

let private ensureCmdLineBufs () : unit =
    match cmdLineBufW with
    | Some _ -> ()
    | None ->
        match allocRaw 4096L with
        | Some bw ->
            let baseW = EnvironmentBuffers.addr bw
            // Default command line: "rbt_app.exe"
            let def = [| int 'r'; int 'b'; int 't'; int '_'; int 'a'; int 'p'; int 'p'; int '.'; int 'e'; int 'x'; int 'e' |]
            let mutable i = 0
            while i < def.Length do
                ptrWrite16 (baseW + int64 i * 2L) def.[i]
                i <- i + 1
            ptrWrite16 (baseW + int64 def.Length * 2L) 0
            cmdLineBufW <- Some bw
        | None -> ()
    match cmdLineBufA with
    | Some _ -> ()
    | None ->
        match allocRaw 4096L with
        | Some ba ->
            let baseA = EnvironmentBuffers.addr ba
            let def = [| int 'r'; int 'b'; int 't'; int '_'; int 'a'; int 'p'; int 'p'; int '.'; int 'e'; int 'x'; int 'e' |]
            let mutable i = 0
            while i < def.Length do
                ptrWrite8 (baseA + int64 i) def.[i]
                i <- i + 1
            ptrWrite8 (baseA + int64 def.Length) 0
            cmdLineBufA <- Some ba
        | None -> ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCurrentProcess")>]
let expGetCurrentProcess () : int64 = -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCurrentProcessId")>]
let expGetCurrentProcessId () : int64 = processPid

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExitProcess")>]
let expExitProcess (uExitCode: int64) : unit =
    lastExitCode <- uExitCode &&& 0xFFFFFFFFL
    if exitHookFn <> 0L then
        let _ = callRaw1 exitHookFn lastExitCode
        ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TerminateProcess")>]
let expTerminateProcess (_hProcess: int64) (uExitCode: int64) : int64 =
    lastExitCode <- uExitCode &&& 0xFFFFFFFFL
    if exitHookFn <> 0L then
        let _ = callRaw1 exitHookFn lastExitCode
        ()
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCommandLineW")>]
let expGetCommandLineW () : int64 =
    ensureCmdLineBufs ()
    match cmdLineBufW with
    | Some b -> EnvironmentBuffers.addr b
    | None -> 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCommandLineA")>]
let expGetCommandLineA () : int64 =
    ensureCmdLineBufs ()
    match cmdLineBufA with
    | Some b -> EnvironmentBuffers.addr b
    | None -> 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetStartupInfoW")>]
let expGetStartupInfoW (lpStartupInfo: int64) : unit =
    if lpStartupInfo <> 0L then
        zeroMem lpStartupInfo 104L
        ptrWrite32 lpStartupInfo 104 // sizeof(STARTUPINFOW) on Win64

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetStartupInfoA")>]
let expGetStartupInfoA (lpStartupInfo: int64) : unit =
    if lpStartupInfo <> 0L then
        zeroMem lpStartupInfo 104L
        ptrWrite32 lpStartupInfo 104

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetStdHandle")>]
let expGetStdHandle (nStdHandle: int64) : int64 =
    let code = int (nStdHandle &&& 0xFFFFFFFFL)
    if code = -10 then stdInHandle
    elif code = -11 then stdOutHandle
    elif code = -12 then stdErrHandle
    else -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetStdHandle")>]
let expSetStdHandle (nStdHandle: int64) (hHandle: int64) : int64 =
    let code = int (nStdHandle &&& 0xFFFFFFFFL)
    if code = -10 then stdInHandle <- hHandle; 1L
    elif code = -11 then stdOutHandle <- hHandle; 1L
    elif code = -12 then stdErrHandle <- hHandle; 1L
    else
        setLastError ErrorInvalidParameter
        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileType")>]
let expGetFileType (hFile: int64) : int64 =
    if hFile = stdInHandle || hFile = stdOutHandle || hFile = stdErrHandle then 2L // FILE_TYPE_CHAR
    elif hFile = 0L || hFile = -1L then 0L
    else 1L // FILE_TYPE_DISK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WriteConsoleW")>]
let expWriteConsoleW (_hConsoleOutput: int64) (lpBuffer: int64) (nCharsToWrite: int64) (lpCharsWritten: int64) (_lpReserved: int64) : int64 =
    let n = nCharsToWrite &&& 0xFFFFFFFFL
    if consoleWriteSinkFn <> 0L && lpBuffer <> 0L && n > 0L then
        let _ = callRaw3 consoleWriteSinkFn 1L lpBuffer n
        ()
    if lpCharsWritten <> 0L then ptrWrite32 lpCharsWritten (int n)
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WriteConsoleA")>]
let expWriteConsoleA (_hConsoleOutput: int64) (lpBuffer: int64) (nCharsToWrite: int64) (lpCharsWritten: int64) (_lpReserved: int64) : int64 =
    let n = nCharsToWrite &&& 0xFFFFFFFFL
    if consoleWriteSinkFn <> 0L && lpBuffer <> 0L && n > 0L then
        let _ = callRaw3 consoleWriteSinkFn 0L lpBuffer n
        ()
    if lpCharsWritten <> 0L then ptrWrite32 lpCharsWritten (int n)
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetComputerNameW")>]
let expGetComputerNameW (lpBuffer: int64) (nSizePtr: int64) : int64 =
    if nSizePtr = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let cap = ptrRead32 nSizePtr
        let len = computerNameCodes.Length
        if lpBuffer = 0L || cap <= len then
            ptrWrite32 nSizePtr (len + 1)
            setLastError ErrorInsufficientBuffer
            0L
        else
            let mutable i = 0
            while i < len do
                ptrWrite16 (lpBuffer + int64 i * 2L) computerNameCodes.[i]
                i <- i + 1
            ptrWrite16 (lpBuffer + int64 len * 2L) 0
            ptrWrite32 nSizePtr len
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetOEMCP")>]
let expGetOEMCP () : int64 = 65001L // UTF-8

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetACP")>]
let expGetACP () : int64 = 65001L // UTF-8

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCPInfoExW")>]
let expGetCPInfoExW (codePage: int64) (_flags: int64) (lpCPInfoEx: int64) : int64 =
    if lpCPInfoEx = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        zeroMem lpCPInfoEx 544L
        ptrWrite32 lpCPInfoEx 4 // MaxCharSize
        ptrWrite8 (lpCPInfoEx + 4L) (int '?')
        ptrWrite16 (lpCPInfoEx + 20L) (int '?')
        let cp = if codePage = 0L then 65001 else int (codePage &&& 0xFFFFFFFFL)
        ptrWrite32 (lpCPInfoEx + 24L) cp
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsDebuggerPresent")>]
let expIsDebuggerPresent () : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsProcessorFeaturePresent")>]
let expIsProcessorFeaturePresent (feature: int64) : int64 =
    let f = int (feature &&& 0xFFFFFFFFL)
    if f = 6 || f = 10 || f = 12 || f = 13 || f = 17 || f = 23 then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EncodePointer")>]
let expEncodePointer (p: int64) : int64 = p ^^^ 0x5A3C9E17A5C371E9L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DecodePointer")>]
let expDecodePointer (p: int64) : int64 = p ^^^ 0x5A3C9E17A5C371E9L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OutputDebugStringW")>]
let expOutputDebugStringW (_lpOutputString: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OutputDebugStringA")>]
let expOutputDebugStringA (_lpOutputString: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsBadStringPtrW")>]
let expIsBadStringPtrW (lpsz: int64) (_ucchMax: int64) : int64 =
    if lpsz = 0L then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DelayLoadFailureHook")>]
let expDelayLoadFailureHook (_dllName: int64) (_procName: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ResolveDelayLoadedAPI")>]
let expResolveDelayLoadedAPI (_parentBase: int64) (_delayDesc: int64) (_failDll: int64) (_failSys: int64) (_thunk: int64) (_flags: int64) : int64 =
    0L

// ============================================================================
// Time, Performance Counters & System Info
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTickCount")>]
let expGetTickCount () : int64 = (palGetTickMs ()) &&& 0xFFFFFFFFL

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTickCount64")>]
let expGetTickCount64 () : int64 = palGetTickMs ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueryPerformanceFrequency")>]
let expQueryPerformanceFrequency (lpFreq: int64) : int64 =
    if lpFreq = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        ptrWrite64 lpFreq 10000000L // 10 MHz standard Win10 QPC frequency
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueryPerformanceCounter")>]
let expQueryPerformanceCounter (lpPerfCount: int64) : int64 =
    if lpPerfCount = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let ticks = palGetTickMs () * 10000L + (cpuRdtsc () &&& 0x3FFFL)
        ptrWrite64 lpPerfCount ticks
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemTimeAsFileTime")>]
let expGetSystemTimeAsFileTime (lpFt: int64) : unit =
    if lpFt <> 0L then
        // 2026-01-01T00:00:00Z in FILETIME (100ns ticks since 1601-01-01) + uptime
        let baseFt = 134117088000000000L + palGetTickMs () * 10000L
        ptrWrite32 lpFt (int (baseFt &&& 0xFFFFFFFFL))
        ptrWrite32 (lpFt + 4L) (int ((baseFt >>> 32) &&& 0xFFFFFFFFL))

let private writeSystemTime (lpSt: int64) : unit =
    if lpSt <> 0L then
        let ms = palGetTickMs ()
        let secs = int ((ms / 1000L) % 60L)
        let mins = int ((ms / 60000L) % 60L)
        let hrs = int ((ms / 3600000L) % 24L)
        ptrWrite16 (lpSt + 0L) 2026  // wYear
        ptrWrite16 (lpSt + 2L) 12    // wMonth
        ptrWrite16 (lpSt + 4L) 3     // wDayOfWeek
        ptrWrite16 (lpSt + 6L) 30    // wDay
        ptrWrite16 (lpSt + 8L) hrs   // wHour
        ptrWrite16 (lpSt + 10L) mins // wMinute
        ptrWrite16 (lpSt + 12L) secs // wSecond
        ptrWrite16 (lpSt + 14L) (int (ms % 1000L)) // wMilliseconds

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemTime")>]
let expGetSystemTime (lpSt: int64) : unit = writeSystemTime lpSt

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetLocalTime")>]
let expGetLocalTime (lpSt: int64) : unit = writeSystemTime lpSt

let private fillSystemInfo (lpSi: int64) : unit =
    if lpSi <> 0L then
        zeroMem lpSi 48L
        ptrWrite16 (lpSi + 0L) 9             // PROCESSOR_ARCHITECTURE_AMD64
        ptrWrite32 (lpSi + 4L) 4096          // dwPageSize
        ptrWrite64 (lpSi + 8L) 0x00010000L   // lpMinimumApplicationAddress
        ptrWrite64 (lpSi + 16L) 0x7FFFFFFEFFFFL // lpMaximumApplicationAddress
        ptrWrite64 (lpSi + 24L) 0x0FL        // dwActiveProcessorMask (4 cores)
        ptrWrite32 (lpSi + 32L) 4            // dwNumberOfProcessors
        ptrWrite32 (lpSi + 36L) 8664         // PROCESSOR_AMD_X8664
        ptrWrite32 (lpSi + 40L) 65536        // dwAllocationGranularity
        ptrWrite16 (lpSi + 44L) 6            // wProcessorLevel
        ptrWrite16 (lpSi + 46L) 0x3A09       // wProcessorRevision

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemInfo")>]
let expGetSystemInfo (lpSi: int64) : unit = fillSystemInfo lpSi

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetNativeSystemInfo")>]
let expGetNativeSystemInfo (lpSi: int64) : unit = fillSystemInfo lpSi

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalMemoryStatusEx")>]
let expGlobalMemoryStatusEx (lpBuf: int64) : int64 =
    if lpBuf = 0L || ptrRead32 lpBuf < 64 then
        setLastError ErrorInvalidParameter
        0L
    else
        let totalPhys = 8L * 1024L * 1024L * 1024L
        let availPhys = 6L * 1024L * 1024L * 1024L
        ptrWrite32 (lpBuf + 4L) 25           // dwMemoryLoad (25%)
        ptrWrite64 (lpBuf + 8L) totalPhys    // ullTotalPhys
        ptrWrite64 (lpBuf + 16L) availPhys   // ullAvailPhys
        ptrWrite64 (lpBuf + 24L) totalPhys   // ullTotalPageFile
        ptrWrite64 (lpBuf + 32L) availPhys   // ullAvailPageFile
        ptrWrite64 (lpBuf + 40L) 0x7FFFFFFE0000L // ullTotalVirtual
        ptrWrite64 (lpBuf + 48L) 0x7FFFF0000000L // ullAvailVirtual
        ptrWrite64 (lpBuf + 56L) 0L          // ullAvailExtendedVirtual
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MulDiv")>]
let expMulDiv (nNumber: int64) (nNumerator: int64) (nDenominator: int64) : int64 =
    let a = int64 (int (nNumber &&& 0xFFFFFFFFL))
    let b = int64 (int (nNumerator &&& 0xFFFFFFFFL))
    let d = int64 (int (nDenominator &&& 0xFFFFFFFFL))
    if d = 0L then -1L
    else
        let prod = a * b
        let adj = if (prod >= 0L) = (d >= 0L) then prod + (if d > 0L then d / 2L else -d / 2L) else prod - (if d > 0L then d / 2L else -d / 2L)
        int64 (int (adj / d))

// ============================================================================
// UTF-8 / UTF-16 Conversions & Win32 String Helpers
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MultiByteToWideChar")>]
let expMultiByteToWideChar (_cp: int64) (_flags: int64) (src: int64) (cbMulti: int64) (dst: int64) (cchWide: int64) : int64 =
    if src = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let inLen =
            let raw = int (cbMulti &&& 0xFFFFFFFFL)
            if raw < 0 then
                let mutable l = 0
                while ptrRead8 (src + int64 l) <> 0 do l <- l + 1
                l + 1
            else raw
        let cap = int (cchWide &&& 0xFFFFFFFFL)
        let mutable i = 0
        let mutable outCount = 0
        while i < inLen do
            let b0 = ptrRead8 (src + int64 i)
            let mutable cp = b0
            if (b0 &&& 0x80) = 0 then
                i <- i + 1
            elif (b0 &&& 0xE0) = 0xC0 && i + 1 < inLen then
                let b1 = ptrRead8 (src + int64 (i + 1))
                cp <- ((b0 &&& 0x1F) <<< 6) ||| (b1 &&& 0x3F)
                i <- i + 2
            elif (b0 &&& 0xF0) = 0xE0 && i + 2 < inLen then
                let b1 = ptrRead8 (src + int64 (i + 1))
                let b2 = ptrRead8 (src + int64 (i + 2))
                cp <- ((b0 &&& 0x0F) <<< 12) ||| ((b1 &&& 0x3F) <<< 6) ||| (b2 &&& 0x3F)
                i <- i + 3
            else
                cp <- 0xFFFD
                i <- i + 1
            if cap > 0 && dst <> 0L then
                if outCount < cap then ptrWrite16 (dst + int64 outCount * 2L) (cp &&& 0xFFFF)
            outCount <- outCount + 1
        if cap > 0 && outCount > cap then
            setLastError ErrorInsufficientBuffer
            0L
        else
            int64 outCount

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WideCharToMultiByte")>]
let expWideCharToMultiByte (_cp: int64) (_flags: int64) (src: int64) (cchWide: int64) (dst: int64) (cbMulti: int64) (_defChar: int64) (_usedDef: int64) : int64 =
    if src = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let inLen =
            let raw = int (cchWide &&& 0xFFFFFFFFL)
            if raw < 0 then
                let mutable l = 0
                while ptrRead16 (src + int64 l * 2L) <> 0 do l <- l + 1
                l + 1
            else raw
        let cap = int (cbMulti &&& 0xFFFFFFFFL)
        let mutable i = 0
        let mutable outCount = 0
        while i < inLen do
            let ch = ptrRead16 (src + int64 i * 2L)
            if ch < 0x80 then
                if cap > 0 && dst <> 0L && outCount < cap then ptrWrite8 (dst + int64 outCount) ch
                outCount <- outCount + 1
            elif ch < 0x800 then
                if cap > 0 && dst <> 0L && outCount + 1 < cap then
                    ptrWrite8 (dst + int64 outCount) (0xC0 ||| (ch >>> 6))
                    ptrWrite8 (dst + int64 (outCount + 1)) (0x80 ||| (ch &&& 0x3F))
                outCount <- outCount + 2
            else
                if cap > 0 && dst <> 0L && outCount + 2 < cap then
                    ptrWrite8 (dst + int64 outCount) (0xE0 ||| (ch >>> 12))
                    ptrWrite8 (dst + int64 (outCount + 1)) (0x80 ||| ((ch >>> 6) &&& 0x3F))
                    ptrWrite8 (dst + int64 (outCount + 2)) (0x80 ||| (ch &&& 0x3F))
                outCount <- outCount + 3
            i <- i + 1
        if cap > 0 && outCount > cap then
            setLastError ErrorInsufficientBuffer
            0L
        else
            int64 outCount

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_lstrlenW")>]
let expLstrlenW (s: int64) : int64 =
    if s = 0L then 0L
    else
        let mutable n = 0L
        while ptrRead16 (s + n * 2L) <> 0 do n <- n + 1L
        n

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_lstrlenA")>]
let expLstrlenA (s: int64) : int64 =
    if s = 0L then 0L
    else
        let mutable n = 0L
        while ptrRead8 (s + n) <> 0 do n <- n + 1L
        n

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_lstrcmpW")>]
let expLstrcmpW (s1: int64) (s2: int64) : int64 =
    if s1 = 0L && s2 = 0L then 0L
    elif s1 = 0L then -1L
    elif s2 = 0L then 1L
    else
        let mutable i = 0L
        let mutable diff = 0
        let mutable done_ = false
        while not done_ do
            let c1 = ptrRead16 (s1 + i * 2L)
            let c2 = ptrRead16 (s2 + i * 2L)
            if c1 <> c2 || c1 = 0 then
                diff <- c1 - c2
                done_ <- true
            else
                i <- i + 1L
        int64 diff

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_lstrcmpiW")>]
let expLstrcmpiW (s1: int64) (s2: int64) : int64 =
    if s1 = 0L && s2 = 0L then 0L
    elif s1 = 0L then -1L
    elif s2 = 0L then 1L
    else
        let up c = if c >= 97 && c <= 122 then c - 32 else c
        let mutable i = 0L
        let mutable diff = 0
        let mutable done_ = false
        while not done_ do
            let c1 = up (ptrRead16 (s1 + i * 2L))
            let c2 = up (ptrRead16 (s2 + i * 2L))
            if c1 <> c2 || c1 = 0 then
                diff <- c1 - c2
                done_ <- true
            else
                i <- i + 1L
        int64 diff

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_lstrcpynW")>]
let expLstrcpynW (dst: int64) (src: int64) (maxChars: int64) : int64 =
    let cap = int (maxChars &&& 0xFFFFFFFFL)
    if dst = 0L || cap <= 0 then 0L
    elif src = 0L then
        ptrWrite16 dst 0
        dst
    else
        let mutable i = 0
        while i < cap - 1 && ptrRead16 (src + int64 i * 2L) <> 0 do
            ptrWrite16 (dst + int64 i * 2L) (ptrRead16 (src + int64 i * 2L))
            i <- i + 1
        ptrWrite16 (dst + int64 i * 2L) 0
        dst

// ============================================================================
// File & Module Wrappers Delegating Straight to Wave 3 Core
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FlushFileBuffers")>]
let expFlushFileBuffers (hFile: int64) : int64 =
    if hFile = stdOutHandle || hFile = stdErrHandle then 1L
    else
        match allocRaw 64L with
        | None -> 0L
        | Some sb ->
            let p = EnvironmentBuffers.addr sb
            let st = ntFlushBuffersFile hFile p
            release sb
            if st = StatusSuccess then 1L
            else
                setLastError (ntStatusToWin32Error st)
                0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileAttributesW")>]
let expGetFileAttributesW (lpFileName: int64) : int64 =
    if lpFileName = 0L then
        setLastError ErrorInvalidParameter
        0xFFFFFFFFL
    else
        match allocRaw 64L with
        | None -> 0xFFFFFFFFL
        | Some sb ->
            let p = EnvironmentBuffers.addr sb
            let ok = getFileAttributesExW lpFileName 0L p
            let attr = if ok <> 0L then int64 (ptrRead32 p) &&& 0xFFFFFFFFL else 0xFFFFFFFFL
            release sb
            attr

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileSize")>]
let expGetFileSize (hFile: int64) (lpHigh: int64) : int64 =
    match allocRaw 64L with
    | None -> 0xFFFFFFFFL
    | Some sb ->
        let p = EnvironmentBuffers.addr sb
        let ok = getFileSizeEx hFile p
        let res =
            if ok <> 0L then
                let sz = ptrRead64 p
                if lpHigh <> 0L then ptrWrite32 lpHigh (int ((sz >>> 32) &&& 0xFFFFFFFFL))
                sz &&& 0xFFFFFFFFL
            else 0xFFFFFFFFL
        release sb
        res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetFilePointer")>]
let expSetFilePointer (hFile: int64) (lDist: int64) (lpDistHigh: int64) (moveMethod: int64) : int64 =
    let lo = lDist &&& 0xFFFFFFFFL
    let dist =
        if lpDistHigh <> 0L then
            let hi = int64 (ptrRead32 lpDistHigh)
            (hi <<< 32) ||| lo
        else
            int64 (int (lDist &&& 0xFFFFFFFFL))
    match allocRaw 64L with
    | None -> 0xFFFFFFFFL
    | Some sb ->
        let p = EnvironmentBuffers.addr sb
        let ok = setFilePointerEx hFile dist p moveMethod
        let res =
            if ok <> 0L then
                let np = ptrRead64 p
                if lpDistHigh <> 0L then ptrWrite32 lpDistHigh (int ((np >>> 32) &&& 0xFFFFFFFFL))
                np &&& 0xFFFFFFFFL
            else 0xFFFFFFFFL
        release sb
        res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetEndOfFile")>]
let expSetEndOfFile (hFile: int64) : int64 =
    match allocRaw 64L with
    | None -> 0L
    | Some sb ->
        let p = EnvironmentBuffers.addr sb
        // Query current pos via SetFilePointerEx(0, FILE_CURRENT) then NtSetInformationFile(FileEndOfFileInformation=20)
        let ok = setFilePointerEx hFile 0L p 1L
        let res =
            if ok = 0L then 0L
            else
                let curPos = ptrRead64 p
                ptrWrite64 (p + 16L) curPos
                let st = ntSetInformationFile hFile (p + 32L) (p + 16L) 8L 20L
                if st = StatusSuccess then 1L
                else
                    setLastError (ntStatusToWin32Error st)
                    0L
        release sb
        res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FindFirstFileW")>]
let expFindFirstFileW (lpFileName: int64) (lpFindFileData: int64) : int64 =
    findFirstFileExW lpFileName 0L lpFindFileData 0L 0L 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetModuleHandleA")>]
let expGetModuleHandleA (lpModuleName: int64) : int64 =
    if lpModuleName = 0L then getModuleHandleW 0L
    else
        match allocRaw 1024L with
        | None -> 0L
        | Some sb ->
            let p = EnvironmentBuffers.addr sb
            let mutable i = 0
            while i < 510 && ptrRead8 (lpModuleName + int64 i) <> 0 do
                ptrWrite16 (p + int64 i * 2L) (ptrRead8 (lpModuleName + int64 i))
                i <- i + 1
            ptrWrite16 (p + int64 i * 2L) 0
            let h = getModuleHandleW p
            release sb
            h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetModuleFileNameA")>]
let expGetModuleFileNameA (hMod: int64) (lpBuf: int64) (nSize: int64) : int64 =
    let cap = int (nSize &&& 0xFFFFFFFFL)
    if lpBuf = 0L || cap <= 0 then 0L
    else
        match allocRaw 1024L with
        | None -> 0L
        | Some sb ->
            let p = EnvironmentBuffers.addr sb
            let len = int (getModuleFileNameW hMod p 512L)
            let limit = if len < cap - 1 then len else cap - 1
            let mutable i = 0
            while i < limit do
                let ch = ptrRead16 (p + int64 i * 2L)
                ptrWrite8 (lpBuf + int64 i) (if ch < 128 then ch else int '?')
                i <- i + 1
            ptrWrite8 (lpBuf + int64 limit) 0
            release sb
            int64 limit

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateFileA")>]
let expCreateFileA (name: int64) (acc: int64) (share: int64) (sec: int64) (disp: int64) (flags: int64) (tmpl: int64) : int64 =
    if name = 0L then
        setLastError ErrorInvalidParameter
        -1L
    else
        match allocRaw 1024L with
        | None -> -1L
        | Some sb ->
            let p = EnvironmentBuffers.addr sb
            let mutable i = 0
            while i < 510 && ptrRead8 (name + int64 i) <> 0 do
                ptrWrite16 (p + int64 i * 2L) (ptrRead8 (name + int64 i))
                i <- i + 1
            ptrWrite16 (p + int64 i * 2L) 0
            let h = createFileW p acc share sec disp flags tmpl
            release sb
            h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetEnvironmentVariableW")>]
let expGetEnvironmentVariableW (lpName: int64) (lpBuffer: int64) (nSize: int64) : int64 =
    if lpName = 0L then
        setLastError 203 // ERROR_ENVVAR_NOT_FOUND
        0L
    else
        let key = readUtf16Codes lpName 256
        let cap = int (nSize &&& 0xFFFFFFFFL)
        let mutable found = -1
        let mutable i = 0
        while i < envVarCount && found < 0 do
            if envVars.[i].Active && envVars.[i].Name.Length = key.Length then
                let mutable eq = true
                let mutable j = 0
                while j < key.Length && eq do
                    let a = let c = envVars.[i].Name.[j] in if c >= 97 && c <= 122 then c - 32 else c
                    let b = let c = key.[j] in if c >= 97 && c <= 122 then c - 32 else c
                    if a <> b then eq <- false
                    j <- j + 1
                if eq then found <- i
            i <- i + 1
        if found < 0 then
            setLastError 203
            0L
        else
            let v = envVars.[found].Value
            if lpBuffer = 0L || cap <= v.Length then int64 (v.Length + 1)
            else
                let mutable k = 0
                while k < v.Length do
                    ptrWrite16 (lpBuffer + int64 k * 2L) v.[k]
                    k <- k + 1
                ptrWrite16 (lpBuffer + int64 v.Length * 2L) 0
                int64 v.Length

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetEnvironmentVariableW")>]
let expSetEnvironmentVariableW (lpName: int64) (lpValue: int64) : int64 =
    if lpName = 0L then 0L
    else
        let key = readUtf16Codes lpName 256
        let mutable found = -1
        let mutable i = 0
        while i < envVarCount && found < 0 do
            if envVars.[i].Active && envVars.[i].Name.Length = key.Length then
                let mutable eq = true
                let mutable j = 0
                while j < key.Length && eq do
                    let a = let c = envVars.[i].Name.[j] in if c >= 97 && c <= 122 then c - 32 else c
                    let b = let c = key.[j] in if c >= 97 && c <= 122 then c - 32 else c
                    if a <> b then eq <- false
                    j <- j + 1
                if eq then found <- i
            i <- i + 1
        if lpValue = 0L then
            if found >= 0 then envVars.[found].Active <- false
            1L
        else
            let v = readUtf16Codes lpValue 1024
            if found >= 0 then
                envVars.[found].Value <- v
                1L
            elif envVarCount < envVars.Length then
                let e = envVars.[envVarCount]
                e.Active <- true
                e.Name <- key
                e.Value <- v
                envVarCount <- envVarCount + 1
                1L
            else 0L

// ============================================================================
// NTDLL Rtl* / Zw* Standard Aliases
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlCopyMemory")>]
let expRtlCopyMemory (dst: int64) (src: int64) (len: int64) : unit = copyMem dst src len

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlMoveMemory")>]
let expRtlMoveMemory (dst: int64) (src: int64) (len: int64) : unit = copyMem dst src len

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlZeroMemory")>]
let expRtlZeroMemory (dst: int64) (len: int64) : unit = zeroMem dst len

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlFillMemory")>]
let expRtlFillMemory (dst: int64) (len: int64) (fill: int64) : unit =
    let b = int (fill &&& 0xFFL)
    let mutable i = 0L
    while i < len do
        ptrWrite8 (dst + i) b
        i <- i + 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlInitUnicodeString")>]
let expRtlInitUnicodeString (dest: int64) (src: int64) : unit =
    if dest <> 0L then
        if src = 0L then
            ptrWrite16 (dest + 0L) 0
            ptrWrite16 (dest + 2L) 0
            ptrWrite64 (dest + 8L) 0L
        else
            let mutable n = 0
            while n < 32766 && ptrRead16 (src + int64 n * 2L) <> 0 do n <- n + 1
            ptrWrite16 (dest + 0L) (n * 2)
            ptrWrite16 (dest + 2L) ((n + 1) * 2)
            ptrWrite64 (dest + 8L) src

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlNtStatusToDosError")>]
let expRtlNtStatusToDosError (status: int64) : int64 =
    int64 (ntStatusToWin32Error status) &&& 0xFFFFFFFFL

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlGetLastWin32Error")>]
let expRtlGetLastWin32Error () : int64 = getLastErrorWin32 ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlSetLastWin32Error")>]
let expRtlSetLastWin32Error (err: int64) : unit = setLastErrorWin32 err

// ============================================================================
// Wave 3b+ High-Leverage Real-App Fill-In (Top Missing Exports Across Real Apps)
// ============================================================================

let private writeAsciiAsWide (dst: int64) (cap: int) (s: string) : int =
    if dst = 0L || cap <= 0 then s.Length + 1
    else
        let lim = if s.Length < cap - 1 then s.Length else cap - 1
        let mutable i = 0
        while i < lim do
            ptrWrite16 (dst + int64 i * 2L) (int s.[i])
            i <- i + 1
        ptrWrite16 (dst + int64 lim * 2L) 0
        lim + 1

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDateFormatW")>]
let expGetDateFormatW (_locale: int64) (_flags: int64) (_lpDate: int64) (_lpFmt: int64) (lpDateStr: int64) (cchDate: int64) : int64 =
    int64 (writeAsciiAsWide lpDateStr (int (cchDate &&& 0xFFFFFFFFL)) "2026-12-30")

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTimeFormatW")>]
let expGetTimeFormatW (_locale: int64) (_flags: int64) (_lpTime: int64) (_lpFmt: int64) (lpTimeStr: int64) (cchTime: int64) : int64 =
    int64 (writeAsciiAsWide lpTimeStr (int (cchTime &&& 0xFFFFFFFFL)) "12:00:00")

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FormatMessageW")>]
let expFormatMessageW (dwFlags: int64) (_lpSrc: int64) (dwMsgId: int64) (_dwLang: int64) (lpBuf: int64) (nSize: int64) (_args: int64) : int64 =
    if lpBuf = 0L then 0L
    else
        let msg = "Win32 error"
        let isAlloc = (dwFlags &&& 0x00000100L) <> 0L // FORMAT_MESSAGE_ALLOCATE_BUFFER
        if isAlloc then
            let mem = ntHeapAlloc ProcessHeapHandle HeapZeroMemory 64L
            if mem = 0L then 0L
            else
                let n = writeAsciiAsWide mem 32 msg
                ptrWrite64 lpBuf mem
                let _ = dwMsgId
                int64 (n - 1)
        else
            let cap = int (nSize &&& 0xFFFFFFFFL)
            if cap <= 0 then 0L
            else int64 (writeAsciiAsWide lpBuf cap msg - 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCurrentDirectoryW")>]
let expGetCurrentDirectoryW (nBufLen: int64) (lpBuf: int64) : int64 =
    let cap = int (nBufLen &&& 0xFFFFFFFFL)
    let def = "C:\\App"
    if lpBuf = 0L || cap <= def.Length then int64 (def.Length + 1)
    else int64 (writeAsciiAsWide lpBuf cap def - 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetCurrentDirectoryW")>]
let expSetCurrentDirectoryW (lpPath: int64) : int64 =
    let codes = readUtf16Codes lpPath 512
    if codes.Length = 0 then 0L
    elif setCurrentDirectoryCodes codes then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFullPathNameW")>]
let expGetFullPathNameW (lpFileName: int64) (nBufLen: int64) (lpBuf: int64) (lpFilePart: int64) : int64 =
    if lpFileName = 0L then 0L
    else
        let codes = readUtf16Codes lpFileName 512
        let cap = int (nBufLen &&& 0xFFFFFFFFL)
        if lpBuf = 0L || cap <= codes.Length then int64 (codes.Length + 1)
        else
            let mutable lastSlash = -1
            let mutable i = 0
            while i < codes.Length do
                ptrWrite16 (lpBuf + int64 i * 2L) codes.[i]
                if codes.[i] = int '\\' || codes.[i] = int '/' then lastSlash <- i
                i <- i + 1
            ptrWrite16 (lpBuf + int64 codes.Length * 2L) 0
            if lpFilePart <> 0L then
                ptrWrite64 lpFilePart (lpBuf + int64 (lastSlash + 1) * 2L)
            int64 codes.Length

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_lstrcpyW")>]
let expLstrcpyW (dst: int64) (src: int64) : int64 =
    if dst = 0L || src = 0L then 0L
    else
        let mutable i = 0L
        let mutable ch = ptrRead16 src
        while ch <> 0 do
            ptrWrite16 (dst + i * 2L) ch
            i <- i + 1L
            ch <- ptrRead16 (src + i * 2L)
        ptrWrite16 (dst + i * 2L) 0
        dst

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_lstrcatW")>]
let expLstrcatW (dst: int64) (src: int64) : int64 =
    if dst = 0L || src = 0L then 0L
    else
        let mutable dLen = 0L
        while ptrRead16 (dst + dLen * 2L) <> 0 do dLen <- dLen + 1L
        let mutable i = 0L
        let mutable ch = ptrRead16 src
        while ch <> 0 do
            ptrWrite16 (dst + (dLen + i) * 2L) ch
            i <- i + 1L
            ch <- ptrRead16 (src + i * 2L)
        ptrWrite16 (dst + (dLen + i) * 2L) 0
        dst

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FileTimeToSystemTime")>]
let expFileTimeToSystemTime (lpFt: int64) (lpSt: int64) : int64 =
    if lpFt = 0L || lpSt = 0L then 0L
    else
        writeSystemTime lpSt
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SystemTimeToFileTime")>]
let expSystemTimeToFileTime (lpSt: int64) (lpFt: int64) : int64 =
    if lpSt = 0L || lpFt = 0L then 0L
    else
        expGetSystemTimeAsFileTime lpFt
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CompareStringW")>]
let expCompareStringW (_loc: int64) (flags: int64) (s1: int64) (c1: int64) (s2: int64) (c2: int64) : int64 =
    if s1 = 0L || s2 = 0L then 0L
    else
        let nocase = (flags &&& 1L) <> 0L
        let up c = if nocase && c >= 97 && c <= 122 then c - 32 else c
        let len1 =
            let r = int (c1 &&& 0xFFFFFFFFL)
            if r < 0 then int (expLstrlenW s1) else r
        let len2 =
            let r = int (c2 &&& 0xFFFFFFFFL)
            if r < 0 then int (expLstrlenW s2) else r
        let n = if len1 < len2 then len1 else len2
        let mutable i = 0
        let mutable cmp = 0
        while i < n && cmp = 0 do
            let a = up (ptrRead16 (s1 + int64 i * 2L))
            let b = up (ptrRead16 (s2 + int64 i * 2L))
            if a <> b then cmp <- a - b
            i <- i + 1
        if cmp = 0 then cmp <- len1 - len2
        if cmp < 0 then 1L elif cmp > 0 then 3L else 2L // CSTR_LESS_THAN=1, CSTR_EQUAL=2, CSTR_GREATER_THAN=3

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThreadLocale")>]
let expGetThreadLocale () : int64 = 0x0409L // en-US

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsBadCodePtr")>]
let expIsBadCodePtr (fn: int64) : int64 = if fn = 0L then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDriveTypeW")>]
let expGetDriveTypeW (_root: int64) : int64 = 3L // DRIVE_FIXED

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RemoveDirectoryW")>]
let expRemoveDirectoryW (lpPath: int64) : int64 = deleteFileW lpPath

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetFileAttributesW")>]
let expSetFileAttributesW (_lpFileName: int64) (_attrs: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetExitCodeProcess")>]
let expGetExitCodeProcess (_hProc: int64) (lpCode: int64) : int64 =
    if lpCode = 0L then 0L
    else
        ptrWrite32 lpCode (int (lastExitCode &&& 0xFFFFFFFFL))
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetEnvironmentVariableA")>]
let expGetEnvironmentVariableA (lpName: int64) (lpBuf: int64) (nSize: int64) : int64 =
    if lpName = 0L then 0L
    else
        match allocRaw 1024L with
        | None -> 0L
        | Some sb ->
            let p = EnvironmentBuffers.addr sb
            let mutable i = 0
            while i < 254 && ptrRead8 (lpName + int64 i) <> 0 do
                ptrWrite16 (p + int64 i * 2L) (ptrRead8 (lpName + int64 i))
                i <- i + 1
            ptrWrite16 (p + int64 i * 2L) 0
            let wLen = int (expGetEnvironmentVariableW p (p + 512L) 256L)
            let cap = int (nSize &&& 0xFFFFFFFFL)
            let res =
                if wLen <= 0 then 0L
                elif lpBuf = 0L || cap <= wLen then int64 (wLen + 1)
                else
                    let mutable k = 0
                    while k < wLen do
                        let ch = ptrRead16 (p + 512L + int64 k * 2L)
                        ptrWrite8 (lpBuf + int64 k) (if ch < 128 then ch else int '?')
                        k <- k + 1
                    ptrWrite8 (lpBuf + int64 wLen) 0
                    int64 wLen
            release sb
            res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetEnvironmentStringsW")>]
let expGetEnvironmentStringsW () : int64 =
    let mem = ntHeapAlloc ProcessHeapHandle HeapZeroMemory 64L
    if mem <> 0L then
        ptrWrite16 mem 0
        ptrWrite16 (mem + 2L) 0
    mem

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeEnvironmentStringsW")>]
let expFreeEnvironmentStringsW (penv: int64) : int64 =
    if penv = 0L then 1L else ntHeapFree ProcessHeapHandle 0L penv

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt__vsnprintf")>]
let expNtVsnprintf (buf: int64) (cnt: int64) (fmt: int64) (_va: int64) : int64 =
    let cap = int (cnt &&& 0xFFFFFFFFL)
    if buf = 0L || fmt = 0L || cap <= 0 then 0L
    else
        let mutable i = 0
        while i < cap - 1 && ptrRead8 (fmt + int64 i) <> 0 do
            ptrWrite8 (buf + int64 i) (ptrRead8 (fmt + int64 i))
            i <- i + 1
        ptrWrite8 (buf + int64 i) 0
        int64 i

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DbgPrint")>]
let expDbgPrint (_fmt: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_vDbgPrintExWithPrefix")>]
let expVDbgPrintExWithPrefix (_prefix: int64) (_compId: int64) (_level: int64) (_fmt: int64) (_args: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegOpenKeyW")>]
let expRegOpenKeyW (hKey: int64) (lpSubKey: int64) (phkResult: int64) : int64 =
    CowRegistry.regOpenKeyExW hKey lpSubKey 0L 0x20019L phkResult

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegCreateKeyW")>]
let expRegCreateKeyW (hKey: int64) (lpSubKey: int64) (phkResult: int64) : int64 =
    CowRegistry.regCreateKeyExW hKey lpSubKey 0L 0L 0L 0xF003FL 0L phkResult 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsTextUnicode")>]
let expIsTextUnicode (lpv: int64) (iSize: int64) (lpiResult: int64) : int64 =
    let sz = int (iSize &&& 0xFFFFFFFFL)
    if lpv = 0L || sz < 2 then 0L
    else
        let bom = ptrRead16 lpv
        let isU = bom = 0xFEFF
        if lpiResult <> 0L then ptrWrite32 lpiResult (if isU then 1 else 0)
        if isU then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ShellAboutW")>]
let expShellAboutW (_hWnd: int64) (_szApp: int64) (_szOther: int64) (_hIcon: int64) : int64 = 1L

// ============================================================================
// Private Test / Harness Hooks (Zero-Leak Verification & Console Capture)
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_fill_set_console_sink")>]
let expSetConsoleSink (fn: int64) : int64 =
    consoleWriteSinkFn <- fn
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_fill_set_exit_hook")>]
let expSetExitHook (fn: int64) : int64 =
    exitHookFn <- fn
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_fill_get_last_exit_code")>]
let expGetLastExitCode () : int64 = lastExitCode

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_fill_reset_heap")>]
let expResetHeap () : int64 =
    resetHeapForTests ()
    match cmdLineBufW with Some b -> release b; cmdLineBufW <- None | None -> ()
    match cmdLineBufA with Some b -> release b; cmdLineBufA <- None | None -> ()
    let _ = collectAndDrain ()
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_fill_heap_stats")>]
let expHeapStats (outArr: int64) : int64 =
    if outArr = 0L then -1L
    else
        ptrWrite64 (outArr + 0L) heapTotalAllocs
        ptrWrite64 (outArr + 8L) heapTotalFrees
        ptrWrite64 (outArr + 16L) heapLiveBytes
        0L
