/// Pure-F# Platform Abstraction Layer (PAL) & Syscall ABI for Wave 3 NT Core.
///
/// Supports two runtime backends with identical upper-layer semantics:
///   1. RBT-OS Native SMP Ring-3 Backend targeting the 5 RBT-OS syscalls:
///        - 0x63: Extended EnvMemory (alloc / free / protect / low-VA / shm map)
///        - 0x64: futex (wait / wake / wake_all)
///        - 0x65: thread_ctl (FS_BASE / GS_BASE / CREATE_THREAD / EXIT / YIELD / GET_TID)
///        - 0x66: exception_ctl (register / unregister / continue)
///        - NtFileWire / Vfs/1 capability channel
///   2. Host / Wine 9 Backend:
///        - Under `rbtc --define RBT_NT`: real Win64 PE DLL running under Wine 9
///        - Under Host .NET FSI: pure F# unit test execution
///
/// 100% pure F# (ZERO C production code). Bulk buffers use EnvironmentBuffers (EnvBuf).
module NtPal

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

[<CompilerIntrinsic("call_raw0")>]
let callRaw0 (fn: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw1")>]
let callRaw1 (fn: int64) (a: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw2")>]
let callRaw2 (fn: int64) (a: int64) (b: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw3")>]
let callRaw3 (fn: int64) (a: int64) (b: int64) (c: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw4")>]
let callRaw4 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw5")>]
let callRaw5 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) (e: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw6")>]
let callRaw6 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) (e: int64) (f: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("cpu_mfence")>]
let cpuMfence () : unit = failwith "intrinsic"

[<CompilerIntrinsic("cpu_rdtsc")>]
let cpuRdtsc () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:VirtualAlloc")>]
let private hostWinVirtualAlloc (lpAddress: int64) (dwSize: int64) (flAllocationType: int64) (flProtect: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:VirtualFree")>]
let private hostWinVirtualFree (lpAddress: int64) (dwSize: int64) (dwFreeType: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:VirtualProtect")>]
let private hostWinVirtualProtect (lpAddress: int64) (dwSize: int64) (flNewProtect: int64) (lpflOldProtect: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:CreateThread")>]
let private hostWinCreateThread (sec: int64) (stackSize: int64) (startAddr: int64) (param: int64) (flags: int64) (outTid: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:GetCurrentThreadId")>]
let private hostWinGetCurrentThreadId () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:Sleep")>]
let private hostWinSleep (ms: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("win64:SwitchToThread")>]
let private hostWinSwitchToThread () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:InitializeCriticalSection")>]
let private hostWinInitCS (cs: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("win64:EnterCriticalSection")>]
let private hostWinEnterCS (cs: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("win64:LeaveCriticalSection")>]
let private hostWinLeaveCS (cs: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("win64:CreateEventW")>]
let private hostWinCreateEventW (sec: int64) (manualReset: int64) (initState: int64) (name: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:SetEvent")>]
let private hostWinSetEvent (h: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:ResetEvent")>]
let private hostWinResetEvent (h: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:WaitForSingleObject")>]
let private hostWinWaitSingle (h: int64) (ms: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:QueryPerformanceCounter")>]
let private hostWinQpc (outPtr: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:QueryPerformanceFrequency")>]
let private hostWinQpf (outPtr: int64) : int64 = failwith "intrinsic"

#else

open System
open System.Diagnostics
open System.Runtime.InteropServices
open System.Threading

let ptrRead8 (addr: int64) : int = int (Marshal.ReadByte(nativeint addr)) &&& 0xFF
let ptrRead16 (addr: int64) : int = int (uint16 (Marshal.ReadInt16(nativeint addr))) &&& 0xFFFF
let ptrRead32 (addr: int64) : int = Marshal.ReadInt32(nativeint addr)
let ptrRead64 (addr: int64) : int64 = Marshal.ReadInt64(nativeint addr)
let ptrWrite8 (addr: int64) (value: int) : unit = Marshal.WriteByte(nativeint addr, byte (value &&& 0xFF))
let ptrWrite16 (addr: int64) (value: int) : unit = Marshal.WriteInt16(nativeint addr, int16 (value &&& 0xFFFF))
let ptrWrite32 (addr: int64) (value: int) : unit = Marshal.WriteInt32(nativeint addr, value)
let ptrWrite64 (addr: int64) (value: int64) : unit = Marshal.WriteInt64(nativeint addr, value)

let cpuMfence () : unit = Thread.MemoryBarrier()
let cpuRdtsc () : int64 = Stopwatch.GetTimestamp()

// Host FSI callback registry so synthetic function pointers work identically in FSI tests!
let mutable private hostFnCounter = 0x10000L
let private hostFnTable = System.Collections.Generic.Dictionary<int64, int64[] -> int64>()

let registerHostCallback (fn: int64[] -> int64) : int64 =
    lock hostFnTable (fun () ->
        let id = hostFnCounter
        hostFnCounter <- hostFnCounter + 16L
        hostFnTable.[id] <- fn
        id)

let clearHostCallbacks () : unit =
    lock hostFnTable (fun () -> hostFnTable.Clear())

let private invokeHostCallback (fn: int64) (args: int64[]) : int64 =
    let found =
        lock hostFnTable (fun () ->
            match hostFnTable.TryGetValue(fn) with
            | true, cb -> Some cb
            | _ -> None)
    match found with
    | Some cb -> cb args
    | None -> 0L

let callRaw0 (fn: int64) : int64 = invokeHostCallback fn [||]
let callRaw1 (fn: int64) (a: int64) : int64 = invokeHostCallback fn [| a |]
let callRaw2 (fn: int64) (a: int64) (b: int64) : int64 = invokeHostCallback fn [| a; b |]
let callRaw3 (fn: int64) (a: int64) (b: int64) (c: int64) : int64 = invokeHostCallback fn [| a; b; c |]
let callRaw4 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) : int64 = invokeHostCallback fn [| a; b; c; d |]
let callRaw5 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) (e: int64) : int64 = invokeHostCallback fn [| a; b; c; d; e |]
let callRaw6 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) (e: int64) (f: int64) : int64 = invokeHostCallback fn [| a; b; c; d; e; f |]

#endif

// ============================================================================
// RBT-OS 5 SMP Ring-3 Syscall Numbers & Sub-Operations
// ============================================================================

[<Literal>]
let SysEnvMemory = 0x63L
[<Literal>]
let SysFutex = 0x64L
[<Literal>]
let SysThreadCtl = 0x65L
[<Literal>]
let SysExceptionCtl = 0x66L

// 0x63 EnvMemory ops
[<Literal>]
let EnvMemOpAlloc = 1L
[<Literal>]
let EnvMemOpFree = 2L
[<Literal>]
let EnvMemOpProtect = 3L
[<Literal>]
let EnvMemOpAllocLowVa = 4L
[<Literal>]
let EnvMemOpMapShm = 5L
[<Literal>]
let EnvMemOpUnmapShm = 6L

// 0x64 Futex ops
[<Literal>]
let FutexOpWait = 0L
[<Literal>]
let FutexOpWake = 1L
[<Literal>]
let FutexOpWakeAll = 2L

// 0x65 ThreadCtl ops
[<Literal>]
let ThreadCtlSetFsBase = 1L
[<Literal>]
let ThreadCtlSetGsBase = 2L
[<Literal>]
let ThreadCtlCreateThread = 3L
[<Literal>]
let ThreadCtlExitThread = 4L
[<Literal>]
let ThreadCtlYield = 5L
[<Literal>]
let ThreadCtlGetTid = 6L

// 0x66 ExceptionCtl ops
[<Literal>]
let ExcCtlRegisterUpcall = 1L
[<Literal>]
let ExcCtlUnregisterUpcall = 2L
[<Literal>]
let ExcCtlContinue = 3L

// NtFileWire / Vfs/1 wire constants
[<Literal>]
let NtFileWireMagic = 0x3146544EL // "NTF1"
[<Literal>]
let NtFileWireFrameBytes = 4096L
[<Literal>]
let NtFileWireHeaderBytes = 128L
[<Literal>]
let NtFileWirePayloadBytes = 3968L

// RBT-OS strict W^X page protections
[<Literal>]
let RbtProtNoAccess = 0L
[<Literal>]
let RbtProtReadOnly = 1L
[<Literal>]
let RbtProtReadWrite = 2L
[<Literal>]
let RbtProtExecRead = 3L

// ============================================================================
// Standard NTSTATUS & Win32 Error Constants
// ============================================================================

[<Literal>]
let StatusSuccess = 0L
[<Literal>]
let StatusWait0 = 0L
[<Literal>]
let StatusAbandonedWait0 = 0x00000080L
[<Literal>]
let StatusUserApc = 0x000000C0L
[<Literal>]
let StatusTimeout = 0x00000102L
[<Literal>]
let StatusPending = 0x00000103L

// Sign-extended 32-bit NTSTATUS values (as returned in Win64 int64)
[<Literal>]
let StatusGuardPageViolation = -2147483647L      // 0x80000001
[<Literal>]
let StatusNoMoreFiles = -2147483642L             // 0x80000006
[<Literal>]
let StatusUnsuccessful = -1073741823L            // 0xC0000001
[<Literal>]
let StatusNotImplemented = -1073741822L          // 0xC0000002
[<Literal>]
let StatusAccessViolation = -1073741819L         // 0xC0000005
[<Literal>]
let StatusInvalidHandle = -1073741816L           // 0xC0000008
[<Literal>]
let StatusInvalidParameter = -1073741811L        // 0xC000000D
[<Literal>]
let StatusNoSuchFile = -1073741809L              // 0xC000000F
[<Literal>]
let StatusEndOfFile = -1073741807L               // 0xC0000011
[<Literal>]
let StatusConflictingAddresses = -1073741800L    // 0xC0000018
[<Literal>]
let StatusNotMappedView = -1073741799L           // 0xC0000019
[<Literal>]
let StatusUnableToFreeVm = -1073741798L          // 0xC000001A
[<Literal>]
let StatusNoMemory = -1073741801L                // 0xC0000017
[<Literal>]
let StatusAccessDenied = -1073741790L            // 0xC0000022
[<Literal>]
let StatusBufferTooSmall = -1073741789L          // 0xC0000023
[<Literal>]
let StatusObjectTypeMismatch = -1073741788L      // 0xC0000024
[<Literal>]
let StatusNotCommitted = -1073741779L            // 0xC000002D
[<Literal>]
let StatusObjectNameInvalid = -1073741773L       // 0xC0000033
[<Literal>]
let StatusObjectNameNotFound = -1073741772L      // 0xC0000034
[<Literal>]
let StatusObjectNameCollision = -1073741771L     // 0xC0000035
[<Literal>]
let StatusObjectPathNotFound = -1073741766L      // 0xC000003A
[<Literal>]
let StatusSharingViolation = -1073741757L        // 0xC0000043
[<Literal>]
let StatusMutantNotOwned = -1073741754L          // 0xC0000046
[<Literal>]
let StatusSemaphoreLimitExceeded = -1073741753L  // 0xC0000047
[<Literal>]
let StatusInvalidPageProtection = -1073741755L   // 0xC0000045
[<Literal>]
let StatusMemoryNotAllocated = -1073741664L      // 0xC00000A0
[<Literal>]
let StatusNotSupported = -1073741637L            // 0xC00000BB
[<Literal>]
let StatusDllNotFound = -1073741515L             // 0xC0000135
[<Literal>]
let StatusEntrypointNotFound = -1073741511L      // 0xC0000139
[<Literal>]
let StatusInvalidImageFormat = -1073741701L      // 0xC000007B
[<Literal>]
let StatusDirectoryNotEmpty = -1073741567L       // 0xC0000101
[<Literal>]
let StatusNotADirectory = -1073741565L           // 0xC0000103
[<Literal>]
let StatusFileIsADirectory = -1073741638L        // 0xC00000BA
[<Literal>]
let StatusHandleNotClosable = -1073741259L       // 0xC0000235

// Win32 Error Codes
[<Literal>]
let ErrorSuccess = 0
[<Literal>]
let ErrorFileNotFound = 2
[<Literal>]
let ErrorPathNotFound = 3
[<Literal>]
let ErrorAccessDenied = 5
[<Literal>]
let ErrorInvalidHandle = 6
[<Literal>]
let ErrorNotEnoughMemory = 8
[<Literal>]
let ErrorInvalidData = 13
[<Literal>]
let ErrorNoMoreFiles = 18
[<Literal>]
let ErrorSharingViolation = 32
[<Literal>]
let ErrorHandleEof = 38
[<Literal>]
let ErrorNotSupported = 50
[<Literal>]
let ErrorFileExists = 80
[<Literal>]
let ErrorInvalidParameter = 87
[<Literal>]
let ErrorInsufficientBuffer = 122
[<Literal>]
let ErrorModNotFound = 126
[<Literal>]
let ErrorProcNotFound = 127
[<Literal>]
let ErrorDirNotEmpty = 145
[<Literal>]
let ErrorAlreadyExists = 183
[<Literal>]
let ErrorBadExeFormat = 193
[<Literal>]
let ErrorDirectory = 267
[<Literal>]
let ErrorNotOwner = 288
[<Literal>]
let ErrorTooManyPosts = 298
[<Literal>]
let ErrorInvalidAddress = 487
[<Literal>]
let ErrorIoIncomplete = 996
[<Literal>]
let ErrorIoPending = 997
[<Literal>]
let ErrorTimeout = 1460

// Wait return values
[<Literal>]
let WaitObject0 = 0L
[<Literal>]
let WaitAbandoned0 = 0x80L
[<Literal>]
let WaitIoCompletion = 0xC0L
[<Literal>]
let WaitTimeout = 0x102L
[<Literal>]
let WaitFailed = 0xFFFFFFFFL
[<Literal>]
let InfiniteTimeout = 0xFFFFFFFFL

// Win32 memory protection constants
[<Literal>]
let PageNoAccess = 0x01L
[<Literal>]
let PageReadOnly = 0x02L
[<Literal>]
let PageReadWrite = 0x04L
[<Literal>]
let PageWriteCopy = 0x08L
[<Literal>]
let PageExecute = 0x10L
[<Literal>]
let PageExecuteRead = 0x20L
[<Literal>]
let PageExecuteReadWrite = 0x40L
[<Literal>]
let PageExecuteWriteCopy = 0x80L
[<Literal>]
let PageGuard = 0x100L
[<Literal>]
let PageNoCache = 0x200L
[<Literal>]
let PageWriteCombine = 0x400L

[<Literal>]
let MemCommit = 0x1000L
[<Literal>]
let MemReserve = 0x2000L
[<Literal>]
let MemDecommit = 0x4000L
[<Literal>]
let MemRelease = 0x8000L
[<Literal>]
let MemFree = 0x10000L
[<Literal>]
let MemPrivate = 0x20000L
[<Literal>]
let MemMapped = 0x40000L
[<Literal>]
let MemImage = 0x1000000L
[<Literal>]
let MemTopDown = 0x100000L

[<Literal>]
let PageSize = 4096L
[<Literal>]
let AllocGranularity = 65536L

let ntStatusToWin32Error (status: int64) : int =
    if status = StatusSuccess then ErrorSuccess
    elif status = StatusAccessDenied then ErrorAccessDenied
    elif status = StatusInvalidHandle || status = StatusHandleNotClosable then ErrorInvalidHandle
    elif status = StatusInvalidParameter || status = StatusInvalidPageProtection then ErrorInvalidParameter
    elif status = StatusNoMemory then ErrorNotEnoughMemory
    elif status = StatusObjectNameNotFound || status = StatusNoSuchFile then ErrorFileNotFound
    elif status = StatusObjectPathNotFound then ErrorPathNotFound
    elif status = StatusObjectNameCollision then ErrorAlreadyExists
    elif status = StatusEndOfFile then ErrorHandleEof
    elif status = StatusNoMoreFiles then ErrorNoMoreFiles
    elif status = StatusBufferTooSmall then ErrorInsufficientBuffer
    elif status = StatusPending then ErrorIoPending
    elif status = StatusTimeout then ErrorTimeout
    elif status = StatusSharingViolation then ErrorSharingViolation
    elif status = StatusDirectoryNotEmpty then ErrorDirNotEmpty
    elif status = StatusNotADirectory || status = StatusFileIsADirectory then ErrorDirectory
    elif status = StatusMutantNotOwned then ErrorNotOwner
    elif status = StatusSemaphoreLimitExceeded then ErrorTooManyPosts
    elif status = StatusDllNotFound then ErrorModNotFound
    elif status = StatusEntrypointNotFound then ErrorProcNotFound
    elif status = StatusInvalidImageFormat then ErrorBadExeFormat
    elif status = StatusConflictingAddresses || status = StatusNotCommitted || status = StatusMemoryNotAllocated || status = StatusNotMappedView then ErrorInvalidAddress
    elif status = StatusNotSupported || status = StatusNotImplemented then ErrorNotSupported
    else ErrorInvalidParameter

// ============================================================================
// PAL Backend Configuration (RBT-OS Native 5 Syscalls vs Host/Wine9)
// ============================================================================

type PalBackendKind =
    | HostWineBackend = 0
    | RbtNativeBackend = 1

let mutable private backendKind = PalBackendKind.HostWineBackend
let mutable private rbtSyscallFn = 0L       // fn(sysNr, op, a1, a2, a3, a4) -> int64
let mutable private rbtFileWireFn = 0L      // fn(frameAddr) -> int64 (0 = ok)
let mutable private rbtSyscallCount = 0L

// Per-thread last error fallback before TEB is bound
let mutable private tebLastErrorSetter : (int -> unit) option = None
let mutable private tebLastErrorGetter : (unit -> int) option = None
let mutable private fallbackLastError = 0

let bindLastErrorHooks (getter: unit -> int) (setter: int -> unit) : unit =
    tebLastErrorGetter <- Some getter
    tebLastErrorSetter <- Some setter

let setLastError (err: int) : unit =
    match tebLastErrorSetter with
    | Some f -> f err
    | None -> fallbackLastError <- err

let getLastError () : int =
    match tebLastErrorGetter with
    | Some f -> f ()
    | None -> fallbackLastError

let bindRbtNativeBackend (syscallTrampoline: int64) (fileWireTrampoline: int64) : unit =
    rbtSyscallFn <- syscallTrampoline
    rbtFileWireFn <- fileWireTrampoline
    backendKind <-
        if syscallTrampoline <> 0L then PalBackendKind.RbtNativeBackend
        else PalBackendKind.HostWineBackend

let getBackendKind () : PalBackendKind = backendKind
let getRbtSyscallCount () : int64 = rbtSyscallCount

let rbtSyscall (sysNr: int64) (op: int64) (a1: int64) (a2: int64) (a3: int64) (a4: int64) : int64 =
    rbtSyscallCount <- rbtSyscallCount + 1L
    if rbtSyscallFn <> 0L then
        callRaw6 rbtSyscallFn sysNr op a1 a2 a3 a4
    else
        -38L // -ENOSYS

let rbtFileWireTransact (frameAddr: int64) : int64 =
    if rbtFileWireFn <> 0L then callRaw1 rbtFileWireFn frameAddr
    else -38L

// ============================================================================
// PAL Internal Concurrency Lock & Futex Wait/Wake
// ============================================================================

#if RBT_NT
let mutable private palCsAddr = 0L
let mutable private palFutexCsAddr = 0L
let mutable private palTimeScratch = 0L
let mutable private palQpfHz = 0L

let private ensurePalLocks () : unit =
    if palCsAddr = 0L then
        let mem = hostWinVirtualAlloc 0L 4096L (MemCommit ||| MemReserve) PageReadWrite
        if mem <> 0L then
            palCsAddr <- mem
            palFutexCsAddr <- mem + 64L
            palTimeScratch <- mem + 128L
            hostWinInitCS palCsAddr
            hostWinInitCS palFutexCsAddr
            let _ = hostWinQpf palTimeScratch
            palQpfHz <- ptrRead64 palTimeScratch
            if palQpfHz <= 0L then palQpfHz <- 10000000L

type private FutexWaitSlot = {
    mutable InUse: bool
    mutable WordAddr: int64
    mutable EventHandle: int64
}

[<Literal>]
let private MaxFutexWaitSlots = 64

let private futexSlots : FutexWaitSlot[] =
    Array.init MaxFutexWaitSlots (fun _ -> { InUse = false; WordAddr = 0L; EventHandle = 0L })

let palLockEnter () : unit =
    if backendKind = PalBackendKind.HostWineBackend then
        ensurePalLocks ()
        if palCsAddr <> 0L then hostWinEnterCS palCsAddr

let palLockExit () : unit =
    if backendKind = PalBackendKind.HostWineBackend then
        if palCsAddr <> 0L then hostWinLeaveCS palCsAddr

let palGetTickMs () : int64 =
    if backendKind = PalBackendKind.RbtNativeBackend then
        cpuRdtsc () / 2000000L
    else
        ensurePalLocks ()
        if palTimeScratch <> 0L && hostWinQpc palTimeScratch <> 0L && palQpfHz > 0L then
            let ticks = ptrRead64 palTimeScratch
            (ticks * 1000L) / palQpfHz
        else
            cpuRdtsc () / 1000000L

let palFutexWait (wordAddr: int64) (expected: int) (timeoutMs: int64) : int =
    if backendKind = PalBackendKind.RbtNativeBackend then
        let ns = if timeoutMs < 0L || timeoutMs = InfiniteTimeout then 0L else timeoutMs * 1000000L
        int (rbtSyscall SysFutex FutexOpWait wordAddr (int64 expected) ns 0L)
    else
        ensurePalLocks ()
        hostWinEnterCS palFutexCsAddr
        let cur = ptrRead32 wordAddr
        if cur <> expected then
            hostWinLeaveCS palFutexCsAddr
            0
        elif timeoutMs = 0L then
            hostWinLeaveCS palFutexCsAddr
            -110
        else
            let mutable slotIdx = -1
            let mutable i = 0
            while i < MaxFutexWaitSlots && slotIdx < 0 do
                if not futexSlots.[i].InUse then slotIdx <- i
                i <- i + 1
            if slotIdx < 0 then
                hostWinLeaveCS palFutexCsAddr
                hostWinSleep 1L
                0
            else
                let s = futexSlots.[slotIdx]
                if s.EventHandle = 0L then
                    s.EventHandle <- hostWinCreateEventW 0L 0L 0L 0L
                let _ = hostWinResetEvent s.EventHandle
                s.WordAddr <- wordAddr
                s.InUse <- true
                hostWinLeaveCS palFutexCsAddr
                let wms = if timeoutMs < 0L || timeoutMs = InfiniteTimeout then InfiniteTimeout else timeoutMs
                let wr = hostWinWaitSingle s.EventHandle wms
                hostWinEnterCS palFutexCsAddr
                s.InUse <- false
                s.WordAddr <- 0L
                hostWinLeaveCS palFutexCsAddr
                if wr = WaitTimeout then -110 else 0

let palFutexWake (wordAddr: int64) (maxWake: int) : int =
    if backendKind = PalBackendKind.RbtNativeBackend then
        let op = if maxWake >= 0x7FFFFFFF then FutexOpWakeAll else FutexOpWake
        int (rbtSyscall SysFutex op wordAddr (int64 maxWake) 0L 0L)
    else
        ensurePalLocks ()
        hostWinEnterCS palFutexCsAddr
        let mutable woken = 0
        let mutable i = 0
        while i < MaxFutexWaitSlots && woken < maxWake do
            let s = futexSlots.[i]
            if s.InUse && s.WordAddr = wordAddr && s.EventHandle <> 0L then
                let _ = hostWinSetEvent s.EventHandle
                woken <- woken + 1
            i <- i + 1
        hostWinLeaveCS palFutexCsAddr
        woken

let palSleepMs (ms: int64) : unit =
    if backendKind = PalBackendKind.RbtNativeBackend then
        let _ = rbtSyscall SysThreadCtl ThreadCtlYield ms 0L 0L 0L
        ()
    else
        hostWinSleep ms

let palYield () : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysThreadCtl ThreadCtlYield 0L 0L 0L 0L >= 0L
    else
        hostWinSwitchToThread () <> 0L

let palGetCurrentTid () : int64 =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysThreadCtl ThreadCtlGetTid 0L 0L 0L 0L
    else
        hostWinGetCurrentThreadId ()

let palSetGsBase (gsBase: int64) : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysThreadCtl ThreadCtlSetGsBase gsBase 0L 0L 0L = 0L
    else
        true

let palSetFsBase (fsBase: int64) : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysThreadCtl ThreadCtlSetFsBase fsBase 0L 0L 0L = 0L
    else
        true

let palSpawnOsThread (startAddr: int64) (param: int64) (stackSize: int64) : int64 * int64 =
    if backendKind = PalBackendKind.RbtNativeBackend then
        let tid = rbtSyscall SysThreadCtl ThreadCtlCreateThread startAddr param stackSize 0L
        (tid, tid)
    else
        ensurePalLocks ()
        let tidSlot = hostWinVirtualAlloc 0L 4096L (MemCommit ||| MemReserve) PageReadWrite
        let h = hostWinCreateThread 0L stackSize startAddr param 0L tidSlot
        let tid = if tidSlot <> 0L then int64 (ptrRead32 tidSlot) &&& 0xFFFFFFFFL else 0L
        if tidSlot <> 0L then let _ = hostWinVirtualFree tidSlot 0L MemRelease in ()
        (h, tid)

let palRegisterExceptionUpcall (handlerAddr: int64) : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysExceptionCtl ExcCtlRegisterUpcall handlerAddr 0L 0L 0L = 0L
    else
        true

let palVmAlloc (hint: int64) (bytes: int64) (allocType: int64) (winProt: int64) (lowVa: bool) : int64 =
    if backendKind = PalBackendKind.RbtNativeBackend then
        let op = if lowVa then EnvMemOpAllocLowVa else EnvMemOpAlloc
        rbtSyscall SysEnvMemory op hint bytes allocType winProt
    else
        hostWinVirtualAlloc hint bytes allocType winProt

let palVmFree (baseAddr: int64) (bytes: int64) (freeType: int64) : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysEnvMemory EnvMemOpFree baseAddr bytes freeType 0L = 0L
    else
        hostWinVirtualFree baseAddr bytes freeType <> 0L

let palVmProtect (baseAddr: int64) (bytes: int64) (newProt: int64) (oldProtOut: int64) : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysEnvMemory EnvMemOpProtect baseAddr bytes newProt oldProtOut = 0L
    else
        hostWinVirtualProtect baseAddr bytes newProt oldProtOut <> 0L

#else

let private hostLockObj = obj ()
let private hostFutexLock = obj ()
let private hostWatch = Stopwatch.StartNew()
let mutable private hostSyntheticClockMs = -1L

let setHostSyntheticClockMs (ms: int64) : unit =
    hostSyntheticClockMs <- ms

let advanceHostSyntheticClockMs (deltaMs: int64) : unit =
    if hostSyntheticClockMs < 0L then hostSyntheticClockMs <- deltaMs
    else hostSyntheticClockMs <- hostSyntheticClockMs + deltaMs

let palLockEnter () : unit = Monitor.Enter(hostLockObj)
let palLockExit () : unit = Monitor.Exit(hostLockObj)

let palGetTickMs () : int64 =
    if hostSyntheticClockMs >= 0L then hostSyntheticClockMs
    else hostWatch.ElapsedMilliseconds

let palFutexWait (wordAddr: int64) (expected: int) (timeoutMs: int64) : int =
    if backendKind = PalBackendKind.RbtNativeBackend then
        let ns = if timeoutMs < 0L || timeoutMs = InfiniteTimeout then 0L else timeoutMs * 1000000L
        int (rbtSyscall SysFutex FutexOpWait wordAddr (int64 expected) ns 0L)
    else
        lock hostFutexLock (fun () ->
            if ptrRead32 wordAddr <> expected then 0
            elif timeoutMs = 0L then -110
            else
                let ms =
                    if timeoutMs < 0L || timeoutMs = InfiniteTimeout then -1
                    elif timeoutMs > int64 Int32.MaxValue then Int32.MaxValue
                    else int timeoutMs
                let signaled = Monitor.Wait(hostFutexLock, ms)
                if signaled then 0 else -110)

let palFutexWake (wordAddr: int64) (maxWake: int) : int =
    if backendKind = PalBackendKind.RbtNativeBackend then
        let op = if maxWake >= 0x7FFFFFFF then FutexOpWakeAll else FutexOpWake
        int (rbtSyscall SysFutex op wordAddr (int64 maxWake) 0L 0L)
    else
        lock hostFutexLock (fun () ->
            Monitor.PulseAll(hostFutexLock)
            maxWake)

let palSleepMs (ms: int64) : unit =
    if backendKind = PalBackendKind.RbtNativeBackend then
        let _ = rbtSyscall SysThreadCtl ThreadCtlYield ms 0L 0L 0L
        ()
    elif hostSyntheticClockMs >= 0L then
        hostSyntheticClockMs <- hostSyntheticClockMs + ms
    else
        let ims = if ms < 0L then 0 elif ms > 60000L then 60000 else int ms
        Thread.Sleep(ims)

let palYield () : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysThreadCtl ThreadCtlYield 0L 0L 0L 0L >= 0L
    else
        Thread.Yield()

let mutable private hostTidOverride = 0L
let setHostTidOverride (tid: int64) : unit = hostTidOverride <- tid

let palGetCurrentTid () : int64 =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysThreadCtl ThreadCtlGetTid 0L 0L 0L 0L
    elif hostTidOverride > 0L then hostTidOverride
    else int64 Thread.CurrentThread.ManagedThreadId

let palSetGsBase (gsBase: int64) : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysThreadCtl ThreadCtlSetGsBase gsBase 0L 0L 0L = 0L
    else true

let palSetFsBase (fsBase: int64) : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysThreadCtl ThreadCtlSetFsBase fsBase 0L 0L 0L = 0L
    else true

let palSpawnOsThread (startAddr: int64) (param: int64) (stackSize: int64) : int64 * int64 =
    if backendKind = PalBackendKind.RbtNativeBackend then
        let tid = rbtSyscall SysThreadCtl ThreadCtlCreateThread startAddr param stackSize 0L
        (tid, tid)
    else
        let mutable startedTid = 0L
        use ready = new ManualResetEventSlim(false)
        let t = Thread(ThreadStart(fun () ->
            startedTid <- int64 Thread.CurrentThread.ManagedThreadId
            ready.Set()
            let _ = callRaw1 startAddr param
            ()))
        t.IsBackground <- true
        t.Start()
        ready.Wait()
        (startedTid, startedTid)

let palRegisterExceptionUpcall (handlerAddr: int64) : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysExceptionCtl ExcCtlRegisterUpcall handlerAddr 0L 0L 0L = 0L
    else true

// Host FSI VM backing: keeps a map of allocated blocks (page-aligned via over-allocation)
let private hostVmMap = System.Collections.Generic.Dictionary<int64, nativeint * int64>()

let palVmAlloc (hint: int64) (bytes: int64) (allocType: int64) (winProt: int64) (lowVa: bool) : int64 =
    if backendKind = PalBackendKind.RbtNativeBackend then
        let op = if lowVa then EnvMemOpAllocLowVa else EnvMemOpAlloc
        rbtSyscall SysEnvMemory op hint bytes allocType winProt
    else
        let alignedBytes = ((bytes + PageSize - 1L) / PageSize) * PageSize
        let raw = Marshal.AllocHGlobal(nativeint (alignedBytes + PageSize))
        if raw = nativeint 0 then 0L
        else
            let rawI = int64 raw
            let aligned = ((rawI + PageSize - 1L) / PageSize) * PageSize
            let mutable i = 0L
            while i + 8L <= alignedBytes do
                ptrWrite64 (aligned + i) 0L
                i <- i + 8L
            while i < alignedBytes do
                ptrWrite8 (aligned + i) 0
                i <- i + 1L
            lock hostVmMap (fun () -> hostVmMap.[aligned] <- (raw, alignedBytes))
            aligned

let palVmFree (baseAddr: int64) (bytes: int64) (freeType: int64) : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysEnvMemory EnvMemOpFree baseAddr bytes freeType 0L = 0L
    else
        if (freeType &&& MemRelease) <> 0L then
            let found =
                lock hostVmMap (fun () ->
                    match hostVmMap.TryGetValue(baseAddr) with
                    | true, v ->
                        hostVmMap.Remove(baseAddr) |> ignore
                        Some v
                    | _ -> None)
            match found with
            | Some (raw, _) ->
                Marshal.FreeHGlobal(raw)
                true
            | None -> true
        else true

let palVmProtect (baseAddr: int64) (bytes: int64) (newProt: int64) (oldProtOut: int64) : bool =
    if backendKind = PalBackendKind.RbtNativeBackend then
        rbtSyscall SysEnvMemory EnvMemOpProtect baseAddr bytes newProt oldProtOut = 0L
    else
        true

#endif

// ============================================================================
// Pure-F# Raw Memory, Alignment, W^X & String Helpers (Zero BCL Dependencies)
// ============================================================================

let alignDown (value: int64) (align: int64) : int64 =
    value &&& (~~~(align - 1L))

let alignUp (value: int64) (align: int64) : int64 =
    (value + align - 1L) &&& (~~~(align - 1L))

/// Strict W^X check: PAGE_EXECUTE_READWRITE (0x40) and PAGE_EXECUTE_WRITECOPY (0x80)
/// MUST ALWAYS fail closed.
let isWxViolation (winProt: int64) : bool =
    let baseProt = winProt &&& 0xFFL
    baseProt = PageExecuteReadWrite || baseProt = PageExecuteWriteCopy

let isValidWinProtect (winProt: int64) : bool =
    let baseProt = winProt &&& 0xFFL
    match baseProt with
    | PageNoAccess
    | PageReadOnly
    | PageReadWrite
    | PageWriteCopy
    | PageExecute
    | PageExecuteRead -> true
    | _ -> false

let winProtToRbtProt (winProt: int64) : int64 =
    let baseProt = winProt &&& 0xFFL
    match baseProt with
    | PageNoAccess -> RbtProtNoAccess
    | PageReadOnly -> RbtProtReadOnly
    | PageReadWrite | PageWriteCopy -> RbtProtReadWrite
    | PageExecute | PageExecuteRead -> RbtProtExecRead
    | _ -> -1L

let copyRaw (dst: int64) (src: int64) (count: int64) : unit =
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
            let mutable i = count
            while i >= 8L do
                i <- i - 8L
                ptrWrite64 (dst + i) (ptrRead64 (src + i))
            while i > 0L do
                i <- i - 1L
                ptrWrite8 (dst + i) (ptrRead8 (src + i))

let zeroRaw (dst: int64) (count: int64) : unit =
    let mutable i = 0L
    while i + 8L <= count do
        ptrWrite64 (dst + i) 0L
        i <- i + 8L
    while i < count do
        ptrWrite8 (dst + i) 0
        i <- i + 1L

let toLowerAscii (c: int) : int =
    if c >= 65 && c <= 90 then c + 32 else c

/// Read a NUL-terminated UTF-16LE string from raw memory into an int[] of code units.
let readUtf16Codes (addr: int64) (maxChars: int) : int[] =
    if addr = 0L || maxChars <= 0 then [||]
    else
        let mutable len = 0
        while len < maxChars && ptrRead16 (addr + int64 (len * 2)) <> 0 do
            len <- len + 1
        let out = Array.zeroCreate<int> len
        let mutable i = 0
        while i < len do
            out.[i] <- ptrRead16 (addr + int64 (i * 2))
            i <- i + 1
        out

/// Read a counted UTF-16LE UNICODE_STRING (Length in bytes at +0, Buffer ptr at +8).
let readUnicodeStringCodes (ustrAddr: int64) (maxChars: int) : int[] =
    if ustrAddr = 0L then [||]
    else
        let byteLen = ptrRead16 ustrAddr
        let buf = ptrRead64 (ustrAddr + 8L)
        if buf = 0L || byteLen <= 0 then [||]
        else
            let chars = min (byteLen / 2) maxChars
            let out = Array.zeroCreate<int> chars
            let mutable i = 0
            while i < chars do
                out.[i] <- ptrRead16 (buf + int64 (i * 2))
                i <- i + 1
            out

/// Read a NUL-terminated ASCII string from raw memory into an int[] of code units.
let readAsciiCodes (addr: int64) (maxChars: int) : int[] =
    if addr = 0L || maxChars <= 0 then [||]
    else
        let mutable len = 0
        while len < maxChars && ptrRead8 (addr + int64 len) <> 0 do
            len <- len + 1
        let out = Array.zeroCreate<int> len
        let mutable i = 0
        while i < len do
            out.[i] <- ptrRead8 (addr + int64 i)
            i <- i + 1
        out

let writeUtf16Codes (dstAddr: int64) (dstCapChars: int) (codes: int[]) : int =
    if dstAddr = 0L || dstCapChars <= 0 then 0
    else
        let n = min codes.Length (dstCapChars - 1)
        let mutable i = 0
        while i < n do
            ptrWrite16 (dstAddr + int64 (i * 2)) codes.[i]
            i <- i + 1
        ptrWrite16 (dstAddr + int64 (n * 2)) 0
        n

let stringToCodes (s: string) : int[] =
    let out = Array.zeroCreate<int> s.Length
    let mutable i = 0
    while i < s.Length do
        out.[i] <- int s.[i]
        i <- i + 1
    out

let codesEqual (a: int[]) (b: int[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while i < a.Length && eq do
            if a.[i] <> b.[i] then eq <- false
            i <- i + 1
        eq

let codesEqualIgnoreCase (a: int[]) (b: int[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while i < a.Length && eq do
            if toLowerAscii a.[i] <> toLowerAscii b.[i] then eq <- false
            i <- i + 1
        eq

let codesStartsWithIgnoreCase (s: int[]) (prefix: int[]) : bool =
    if prefix.Length > s.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while i < prefix.Length && eq do
            if toLowerAscii s.[i] <> toLowerAscii prefix.[i] then eq <- false
            i <- i + 1
        eq

let sliceCodes (a: int[]) (startIdx: int) (count: int) : int[] =
    if count <= 0 || startIdx < 0 || startIdx >= a.Length then [||]
    else
        let n = min count (a.Length - startIdx)
        let out = Array.zeroCreate<int> n
        let mutable i = 0
        while i < n do
            out.[i] <- a.[startIdx + i]
            i <- i + 1
        out

let concatCodes (a: int[]) (b: int[]) : int[] =
    let out = Array.zeroCreate<int> (a.Length + b.Length)
    let mutable i = 0
    while i < a.Length do
        out.[i] <- a.[i]
        i <- i + 1
    let mutable j = 0
    while j < b.Length do
        out.[a.Length + j] <- b.[j]
        j <- j + 1
    out
