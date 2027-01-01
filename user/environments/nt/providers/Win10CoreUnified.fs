/// Pure-F# Windows 10+ kernelbase/sync/time/process primitives for rbt_nt.dll.
///
/// Lives in rbt_nt.dll's unified managed heap with zero external DLL imports.
/// Compiles cleanly with both pinned rbtc (--shared --target x86_64-windows --define RBT_NT)
/// and hosted dotnet fsi (--define:HOST_TEST) for unit testing.
module Win10Core

#if HOST_TEST
open System
open System.Runtime.InteropServices

let ptrRead8 (addr: int64) : int = int (Marshal.ReadByte(nativeint addr)) &&& 0xFF
let ptrRead16 (addr: int64) : int = int (Marshal.ReadInt16(nativeint addr)) &&& 0xFFFF
let ptrRead32 (addr: int64) : int = Marshal.ReadInt32(nativeint addr)
let ptrRead64 (addr: int64) : int64 = Marshal.ReadInt64(nativeint addr)
let ptrWrite8 (addr: int64) (value: int) : unit = Marshal.WriteByte(nativeint addr, byte (value &&& 0xFF))
let ptrWrite16 (addr: int64) (value: int) : unit = Marshal.WriteInt16(nativeint addr, int16 (value &&& 0xFFFF))
let ptrWrite32 (addr: int64) (value: int) : unit = Marshal.WriteInt32(nativeint addr, value)
let ptrWrite64 (addr: int64) (value: int64) : unit = Marshal.WriteInt64(nativeint addr, value)
let callRaw0 (_fn: int64) : int64 = 0L
let callRaw1 (_fn: int64) (_a: int64) : int64 = 0L
let callRaw2 (_fn: int64) (_a: int64) (_b: int64) : int64 = 0L
#else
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
#endif

// ============================================================================
// Win32 / NT constants
// ============================================================================

[<Literal>]
let ErrorSuccess = 0
[<Literal>]
let ErrorAccessDenied = 5
[<Literal>]
let ErrorInvalidHandle = 6
[<Literal>]
let ErrorNotEnoughMemory = 8
[<Literal>]
let ErrorInvalidParameter = 87
[<Literal>]
let ErrorTimeout = 1460

[<Literal>]
let StatusSuccess = 0L
[<Literal>]
let StatusInvalidParameter = -1073741811L // 0xC000000D sign-extended

[<Literal>]
let SOk = 0L
[<Literal>]
let EInvalidArg = -2147024809L // 0x80070057 sign-extended
[<Literal>]
let EHandle = -2147024890L     // 0x80070006 sign-extended
[<Literal>]
let EOutOfMemory = -2147024882L // 0x8007000E sign-extended

[<Literal>]
let InfiniteTimeout = 0xFFFFFFFFL
[<Literal>]
let CurrentProcessPseudo = -1L
[<Literal>]
let CurrentThreadPseudo = -2L

// Windows 10 22H2 (10.0.19045)
[<Literal>]
let Win10Major = 10
[<Literal>]
let Win10Minor = 0
[<Literal>]
let Win10Build = 19045
[<Literal>]
let VerPlatformWin32Nt = 2
[<Literal>]
let VerSuiteSingleUserTs = 0x0100
[<Literal>]
let VerNtWorkstation = 1
[<Literal>]
let OsVersionInfoWSize = 276
[<Literal>]
let OsVersionInfoExWSize = 284

// 2025-01-01T00:00:00Z in 100ns ticks since 1601-01-01T00:00:00Z
[<Literal>]
let DefaultFileTimeEpoch = 133801632000000000L

// Process mitigation policy enum values (Windows 10)
[<Literal>]
let ProcessDEPPolicy = 0
[<Literal>]
let ProcessASLRPolicy = 1
[<Literal>]
let ProcessDynamicCodePolicy = 2
[<Literal>]
let ProcessStrictHandleCheckPolicy = 3
[<Literal>]
let ProcessSystemCallDisablePolicy = 4
[<Literal>]
let ProcessExtensionPointDisablePolicy = 6
[<Literal>]
let ProcessControlFlowGuardPolicy = 7
[<Literal>]
let ProcessSignaturePolicy = 8
[<Literal>]
let ProcessFontDisablePolicy = 9
[<Literal>]
let ProcessImageLoadPolicy = 10
[<Literal>]
let ProcessChildProcessPolicy = 13
[<Literal>]
let ProcessUserShadowStackPolicy = 15
[<Literal>]
let MaxMitigationPolicies = 16

[<Literal>]
let MaxThreadDescChars = 32767

// ============================================================================
// Optional loader hooks (zero hard DLL imports; registered via rbt_win10_*)
// ============================================================================

let mutable private nativeClockNsFn = 0L     // int64 () -> nanoseconds since boot
let mutable private nativeSleepMsFn = 0L     // int64 (ms: int64) -> 0
let mutable private nativeLocalAllocFn = 0L  // int64 (flags: int64, bytes: int64) -> ptr
let mutable private nativeCurrentTidFn = 0L  // int64 () -> tid
let mutable private nativeSlabBase = 0L
let mutable private nativeSlabSize = 0L
let mutable private nativeSlabCursor = 0L

#if HOST_TEST
let mutable private hostClockNsHook : (unit -> int64) option = None
let mutable private hostWaitStepHook : (int64 -> int64 -> unit) option = None
let mutable private hostAllocatedPtrs : int64[] = Array.zeroCreate 64
let mutable private hostAllocatedCount = 0

let setHostClockNsHook (hook: (unit -> int64) option) : unit = hostClockNsHook <- hook
let setHostWaitStepHook (hook: (int64 -> int64 -> unit) option) : unit = hostWaitStepHook <- hook

let freeHostAllocations () : unit =
    let mutable i = 0
    while i < hostAllocatedCount do
        if hostAllocatedPtrs.[i] <> 0L then
            Marshal.FreeHGlobal(nativeint hostAllocatedPtrs.[i])
            hostAllocatedPtrs.[i] <- 0L
        i <- i + 1
    hostAllocatedCount <- 0
#endif

// ============================================================================
// Per-TID state & LastError
// ============================================================================

type private TidErrorSlot =
    { mutable Tid: int64
      mutable Error: int }

let mutable private defaultTid = 1L
let mutable private lastErrorSlots : TidErrorSlot[] = Array.init 16 (fun _ -> { Tid = 0L; Error = 0 })
let mutable private lastErrorCount = 0

let getCurrentTid () : int64 =
    if nativeCurrentTidFn <> 0L then
        let tid = callRaw0 nativeCurrentTidFn
        if tid > 0L then tid else defaultTid
    else
        defaultTid

let setCurrentTid (tid: int64) : unit =
    if tid > 0L then defaultTid <- tid

let setLastError (code: int) : unit =
    let tid = getCurrentTid ()
    let mutable i = 0
    let mutable found = -1
    while i < lastErrorCount && found < 0 do
        if lastErrorSlots.[i].Tid = tid then found <- i
        i <- i + 1
    if found >= 0 then
        lastErrorSlots.[found].Error <- code
    else
        if lastErrorCount = lastErrorSlots.Length then
            let grown = Array.init (lastErrorSlots.Length * 2) (fun idx ->
                if idx < lastErrorCount then lastErrorSlots.[idx]
                else { Tid = 0L; Error = 0 })
            lastErrorSlots <- grown
        lastErrorSlots.[lastErrorCount].Tid <- tid
        lastErrorSlots.[lastErrorCount].Error <- code
        lastErrorCount <- lastErrorCount + 1

let getLastError () : int =
    let tid = getCurrentTid ()
    let mutable i = 0
    let mutable found = -1
    while i < lastErrorCount && found < 0 do
        if lastErrorSlots.[i].Tid = tid then found <- i
        i <- i + 1
    if found >= 0 then lastErrorSlots.[found].Error else 0

// ============================================================================
// Monotonic precise clock (100ns FILETIME ticks)
// ============================================================================

let mutable private syntheticClockNs = 0L
let mutable private lastFileTime = DefaultFileTimeEpoch

let private readClockNs () : int64 =
#if HOST_TEST
    match hostClockNsHook with
    | Some fn -> fn ()
    | None ->
        syntheticClockNs <- syntheticClockNs + 1000L // +1 microsecond monotonic step
        syntheticClockNs
#else
    if nativeClockNsFn <> 0L then
        callRaw0 nativeClockNsFn
    else
        syntheticClockNs <- syntheticClockNs + 1000L
        syntheticClockNs
#endif

let preciseFileTime () : int64 =
    let ns = readClockNs ()
    let candidate = DefaultFileTimeEpoch + (ns / 100L)
    if candidate > lastFileTime then
        lastFileTime <- candidate
    else
        lastFileTime <- lastFileTime + 1L
    lastFileTime

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemTimePreciseAsFileTime")>]
#endif
let getSystemTimePreciseAsFileTime (lpSystemTimeAsFileTime: int64) : unit =
    if lpSystemTimeAsFileTime <> 0L then
        let ft = preciseFileTime ()
        ptrWrite32 lpSystemTimeAsFileTime (int (ft &&& 0xFFFFFFFFL))
        ptrWrite32 (lpSystemTimeAsFileTime + 4L) (int ((ft >>> 32) &&& 0xFFFFFFFFL))

// ============================================================================
// WaitOnAddress / WakeByAddressSingle / WakeByAddressAll (F# heap parking table)
// ============================================================================

type WaiterSlot =
    { mutable Active: bool
      mutable Address: int64
      mutable Woken: bool
      mutable Order: int64 }

let mutable private waiters : WaiterSlot[] =
    Array.init 64 (fun _ -> { Active = false; Address = 0L; Woken = false; Order = 0L })
let mutable private nextWaiterOrder = 1L
let mutable private totalWakes = 0L

let private readSizedValue (addr: int64) (size: int64) : int64 =
    if size = 1L then int64 (ptrRead8 addr &&& 0xFF)
    elif size = 2L then int64 (ptrRead16 addr &&& 0xFFFF)
    elif size = 4L then int64 (ptrRead32 addr) &&& 0xFFFFFFFFL
    else ptrRead64 addr

/// Parks a waiter on `address` in the F# heap parking table and returns its slot index.
let parkWaiter (address: int64) : int =
    let mutable slot = -1
    let mutable i = 0
    while i < waiters.Length && slot < 0 do
        if not waiters.[i].Active then slot <- i
        i <- i + 1
    if slot < 0 then
        let oldLen = waiters.Length
        let grown = Array.init (oldLen * 2) (fun idx ->
            if idx < oldLen then waiters.[idx]
            else { Active = false; Address = 0L; Woken = false; Order = 0L })
        waiters <- grown
        slot <- oldLen
    let order = nextWaiterOrder
    nextWaiterOrder <- order + 1L
    waiters.[slot].Active <- true
    waiters.[slot].Address <- address
    waiters.[slot].Woken <- false
    waiters.[slot].Order <- order
    slot

let unparkWaiter (slot: int) : unit =
    if slot >= 0 && slot < waiters.Length then
        waiters.[slot].Active <- false
        waiters.[slot].Address <- 0L
        waiters.[slot].Woken <- false
        waiters.[slot].Order <- 0L

let isWaiterWoken (slot: int) : bool =
    slot >= 0 && slot < waiters.Length && waiters.[slot].Active && waiters.[slot].Woken

let activeWaiterCount (address: int64) : int =
    let mutable count = 0
    let mutable i = 0
    while i < waiters.Length do
        if waiters.[i].Active && waiters.[i].Address = address then
            count <- count + 1
        i <- i + 1
    count

let totalWakeCount () : int64 = totalWakes

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_WakeByAddressSingle")>]
#endif
let wakeByAddressSingle (address: int64) : unit =
    if address <> 0L then
        let mutable bestIdx = -1
        let mutable bestOrder = 0x7FFFFFFFFFFFFFFFL
        let mutable i = 0
        while i < waiters.Length do
            let w = waiters.[i]
            if w.Active && not w.Woken && w.Address = address && w.Order < bestOrder then
                bestOrder <- w.Order
                bestIdx <- i
            i <- i + 1
        if bestIdx >= 0 then
            waiters.[bestIdx].Woken <- true
            totalWakes <- totalWakes + 1L

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_WakeByAddressAll")>]
#endif
let wakeByAddressAll (address: int64) : unit =
    if address <> 0L then
        let mutable i = 0
        while i < waiters.Length do
            let w = waiters.[i]
            if w.Active && not w.Woken && w.Address = address then
                w.Woken <- true
                totalWakes <- totalWakes + 1L
            i <- i + 1

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_WaitOnAddress")>]
#endif
let waitOnAddress (address: int64) (compareAddress: int64) (addressSize: int64) (dwMilliseconds: int64) : int64 =
    let timeoutMs = dwMilliseconds &&& 0xFFFFFFFFL
    if address = 0L || compareAddress = 0L
       || (addressSize <> 1L && addressSize <> 2L && addressSize <> 4L && addressSize <> 8L) then
        setLastError ErrorInvalidParameter
        0L
    else
        let expected = readSizedValue compareAddress addressSize
        if readSizedValue address addressSize <> expected then
            1L
        elif timeoutMs = 0L then
            setLastError ErrorTimeout
            0L
        else
            let slot = parkWaiter address
            let startNs = readClockNs ()
            let mutable doneWaiting = false
            let mutable result = 0L
            let mutable spins = 0L
            while not doneWaiting do
                if waiters.[slot].Woken || readSizedValue address addressSize <> expected then
                    doneWaiting <- true
                    result <- 1L
                else
                    let nowNs = readClockNs ()
                    let elapsedMs = if nowNs >= startNs then (nowNs - startNs) / 1000000L else 0L
                    if timeoutMs <> InfiniteTimeout && elapsedMs >= timeoutMs then
                        setLastError ErrorTimeout
                        doneWaiting <- true
                        result <- 0L
                    else
#if HOST_TEST
                        match hostWaitStepHook with
                        | Some step ->
                            step address elapsedMs
                        | None ->
                            // Without a host step hook, advance synthetic clock by 1 ms per iteration.
                            syntheticClockNs <- syntheticClockNs + 1000000L
                            spins <- spins + 1L
                            if timeoutMs = InfiniteTimeout && spins > 10000L then
                                setLastError ErrorTimeout
                                doneWaiting <- true
                                result <- 0L
#else
                        if nativeSleepMsFn <> 0L then
                            callRaw1 nativeSleepMsFn 1L |> ignore
                        else
                            syntheticClockNs <- syntheticClockNs + 1000000L
                            spins <- spins + 1L
                            if timeoutMs = InfiniteTimeout && spins > 10000L then
                                setLastError ErrorTimeout
                                doneWaiting <- true
                                result <- 0L
#endif
            unparkWaiter slot
            result

// ============================================================================
// SetThreadDescription / GetThreadDescription (per-TID F# map/table)
// ============================================================================

type private ThreadDescEntry =
    { mutable Tid: int64
      mutable Units: int[] }

let mutable private threadDescs : ThreadDescEntry[] =
    Array.init 16 (fun _ -> { Tid = 0L; Units = [||] })
let mutable private threadDescCount = 0

let private allocNativeBytes (bytes: int64) : int64 =
    if bytes <= 0L then 0L
    elif nativeLocalAllocFn <> 0L then
        // LMEM_ZEROINIT = 0x0040
        callRaw2 nativeLocalAllocFn 0x40L bytes
    elif nativeSlabBase <> 0L && nativeSlabCursor + ((bytes + 7L) &&& (-8L)) <= nativeSlabSize then
        let addr = nativeSlabBase + nativeSlabCursor
        nativeSlabCursor <- nativeSlabCursor + ((bytes + 7L) &&& (-8L))
        addr
    else
#if HOST_TEST
        let ptr = int64 (Marshal.AllocHGlobal(int bytes))
        if ptr <> 0L then
            if hostAllocatedCount = hostAllocatedPtrs.Length then
                let grown = Array.zeroCreate<int64> (hostAllocatedPtrs.Length * 2)
                Array.Copy(hostAllocatedPtrs, grown, hostAllocatedCount)
                hostAllocatedPtrs <- grown
            hostAllocatedPtrs.[hostAllocatedCount] <- ptr
            hostAllocatedCount <- hostAllocatedCount + 1
        ptr
#else
        0L
#endif

let private resolveThreadId (hThread: int64) : int64 =
    if hThread = 0L then 0L
    elif hThread = CurrentThreadPseudo || (hThread &&& 0xFFFFFFFFL) = 0xFFFFFFFEL then
        getCurrentTid ()
    elif hThread > 0L then hThread
    else 0L

let private readUtf16FromPtr (ptr: int64) : int[] =
    if ptr = 0L then [||]
    else
        let mutable len = 0
        while len < MaxThreadDescChars && ptrRead16 (ptr + int64 len * 2L) <> 0 do
            len <- len + 1
        let units = Array.zeroCreate<int> len
        let mutable i = 0
        while i < len do
            units.[i] <- ptrRead16 (ptr + int64 i * 2L)
            i <- i + 1
        units

let setThreadDescriptionUnits (tid: int64) (units: int[]) : unit =
    let mutable i = 0
    let mutable found = -1
    while i < threadDescCount && found < 0 do
        if threadDescs.[i].Tid = tid then found <- i
        i <- i + 1
    if found >= 0 then
        threadDescs.[found].Units <- units
    else
        if threadDescCount = threadDescs.Length then
            let grown = Array.init (threadDescs.Length * 2) (fun idx ->
                if idx < threadDescCount then threadDescs.[idx]
                else { Tid = 0L; Units = [||] })
            threadDescs <- grown
        threadDescs.[threadDescCount].Tid <- tid
        threadDescs.[threadDescCount].Units <- units
        threadDescCount <- threadDescCount + 1

let getThreadDescriptionUnits (tid: int64) : int[] =
    let mutable i = 0
    let mutable found = -1
    while i < threadDescCount && found < 0 do
        if threadDescs.[i].Tid = tid then found <- i
        i <- i + 1
    if found >= 0 then threadDescs.[found].Units else [||]

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetThreadDescription")>]
#endif
let setThreadDescription (hThread: int64) (lpThreadDescription: int64) : int64 =
    let tid = resolveThreadId hThread
    if tid = 0L then EHandle
    else
        let units = readUtf16FromPtr lpThreadDescription
        setThreadDescriptionUnits tid units
        SOk

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThreadDescription")>]
#endif
let getThreadDescription (hThread: int64) (ppszThreadDescription: int64) : int64 =
    if ppszThreadDescription = 0L then EInvalidArg
    else
        let tid = resolveThreadId hThread
        if tid = 0L then EHandle
        else
            let units = getThreadDescriptionUnits tid
            let byteLen = int64 (units.Length + 1) * 2L
            let buf = allocNativeBytes byteLen
            if buf = 0L then EOutOfMemory
            else
                let mutable i = 0
                while i < units.Length do
                    ptrWrite16 (buf + int64 i * 2L) units.[i]
                    i <- i + 1
                ptrWrite16 (buf + int64 units.Length * 2L) 0
                ptrWrite64 ppszThreadDescription buf
                SOk

// ============================================================================
// SetProcessMitigationPolicy / GetProcessMitigationPolicy
// ============================================================================

let mutable private mitigationStates : int64[] = Array.zeroCreate MaxMitigationPolicies
let mutable private mitigationSet : bool[] = Array.zeroCreate MaxMitigationPolicies

let private expectedPolicySize (policy: int) : int64 =
    if policy = ProcessDEPPolicy then 8L
    elif policy = ProcessASLRPolicy
         || policy = ProcessDynamicCodePolicy
         || policy = ProcessStrictHandleCheckPolicy
         || policy = ProcessSystemCallDisablePolicy
         || policy = ProcessExtensionPointDisablePolicy
         || policy = ProcessControlFlowGuardPolicy
         || policy = ProcessSignaturePolicy
         || policy = ProcessFontDisablePolicy
         || policy = ProcessImageLoadPolicy
         || policy = ProcessChildProcessPolicy
         || policy = ProcessUserShadowStackPolicy then 4L
    else 0L

let private isStickyPolicy (policy: int) : bool =
    policy = ProcessDEPPolicy
    || policy = ProcessDynamicCodePolicy
    || policy = ProcessStrictHandleCheckPolicy
    || policy = ProcessSystemCallDisablePolicy
    || policy = ProcessExtensionPointDisablePolicy
    || policy = ProcessSignaturePolicy
    || policy = ProcessImageLoadPolicy
    || policy = ProcessChildProcessPolicy

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetProcessMitigationPolicy")>]
#endif
let setProcessMitigationPolicy (mitigationPolicy: int64) (lpBuffer: int64) (dwLength: int64) : int64 =
    let policy = int (mitigationPolicy &&& 0xFFFFFFFFL)
    let expected = expectedPolicySize policy
    if lpBuffer = 0L || expected = 0L || dwLength <> expected then
        setLastError ErrorInvalidParameter
        0L
    else
        let incoming =
            if expected = 8L then ptrRead64 lpBuffer
            else int64 (ptrRead32 lpBuffer) &&& 0xFFFFFFFFL
        let current = mitigationStates.[policy]
        // Sticky hardening policies cannot clear already-enabled bits once locked in.
        if mitigationSet.[policy] && isStickyPolicy policy && ((current &&& incoming) <> current) then
            setLastError ErrorAccessDenied
            0L
        else
            mitigationStates.[policy] <- current ||| incoming
            mitigationSet.[policy] <- true
            1L

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetProcessMitigationPolicy")>]
#endif
let getProcessMitigationPolicy (hProcess: int64) (mitigationPolicy: int64) (lpBuffer: int64) (dwLength: int64) : int64 =
    let policy = int (mitigationPolicy &&& 0xFFFFFFFFL)
    let expected = expectedPolicySize policy
    if hProcess = 0L then
        setLastError ErrorInvalidHandle
        0L
    elif lpBuffer = 0L || expected = 0L || dwLength <> expected then
        setLastError ErrorInvalidParameter
        0L
    else
        let state = mitigationStates.[policy]
        if expected = 8L then ptrWrite64 lpBuffer state
        else ptrWrite32 lpBuffer (int (state &&& 0xFFFFFFFFL))
        1L

// ============================================================================
// CompareObjectHandles
// ============================================================================

type private HandleAlias =
    { mutable Handle: int64
      mutable CanonicalId: int64 }

let mutable private handleAliases : HandleAlias[] =
    Array.init 32 (fun _ -> { Handle = 0L; CanonicalId = 0L })
let mutable private handleAliasCount = 0

let registerObjectHandle (handle: int64) (canonicalId: int64) : unit =
    if handle <> 0L then
        let mutable i = 0
        let mutable found = -1
        while i < handleAliasCount && found < 0 do
            if handleAliases.[i].Handle = handle then found <- i
            i <- i + 1
        if found >= 0 then
            handleAliases.[found].CanonicalId <- canonicalId
        else
            if handleAliasCount = handleAliases.Length then
                let grown = Array.init (handleAliases.Length * 2) (fun idx ->
                    if idx < handleAliasCount then handleAliases.[idx]
                    else { Handle = 0L; CanonicalId = 0L })
                handleAliases <- grown
            handleAliases.[handleAliasCount].Handle <- handle
            handleAliases.[handleAliasCount].CanonicalId <- canonicalId
            handleAliasCount <- handleAliasCount + 1

let unregisterObjectHandle (handle: int64) : unit =
    let mutable i = 0
    while i < handleAliasCount do
        if handleAliases.[i].Handle = handle then
            let last = handleAliasCount - 1
            handleAliases.[i] <- handleAliases.[last]
            handleAliases.[last] <- { Handle = 0L; CanonicalId = 0L }
            handleAliasCount <- last
        else
            i <- i + 1

let private canonicalObjectId (h: int64) : int64 =
    if h = 0L then 0L
    elif h = CurrentProcessPseudo || (h &&& 0xFFFFFFFFL) = 0xFFFFFFFFL then -1L
    elif h = CurrentThreadPseudo || (h &&& 0xFFFFFFFFL) = 0xFFFFFFFEL then -2L - getCurrentTid ()
    else
        let mutable i = 0
        let mutable found = -1
        while i < handleAliasCount && found < 0 do
            if handleAliases.[i].Handle = h then found <- i
            i <- i + 1
        if found >= 0 then handleAliases.[found].CanonicalId else h

// Unified with Wave 3 NtHandleTable (rbt_nt_CompareObjectHandles exported by NtExports.fs)
let compareObjectHandles (hFirst: int64) (hSecond: int64) : int64 =
    if hFirst = 0L || hSecond = 0L then
        setLastError ErrorInvalidHandle
        0L
    else
        let id1 = canonicalObjectId hFirst
        let id2 = canonicalObjectId hSecond
        if id1 <> 0L && id1 = id2 then 1L else 0L

// ============================================================================
// RtlGetVersion / GetVersionExW (Windows 10 22H2: 10.0.19045)
// ============================================================================

let private fillOsVersionInfoW (lpInfo: int64) : bool =
    if lpInfo = 0L then false
    else
        let sz = ptrRead32 lpInfo
        if sz <> OsVersionInfoWSize && sz <> OsVersionInfoExWSize then false
        else
            ptrWrite32 (lpInfo + 4L) Win10Major
            ptrWrite32 (lpInfo + 8L) Win10Minor
            ptrWrite32 (lpInfo + 12L) Win10Build
            ptrWrite32 (lpInfo + 16L) VerPlatformWin32Nt
            // Zero szCSDVersion[128] (256 bytes at offset 20)
            let mutable off = 20L
            while off < 276L do
                ptrWrite64 (lpInfo + off) 0L
                off <- off + 8L
            if sz = OsVersionInfoExWSize then
                ptrWrite16 (lpInfo + 276L) 0 // wServicePackMajor
                ptrWrite16 (lpInfo + 278L) 0 // wServicePackMinor
                ptrWrite16 (lpInfo + 280L) VerSuiteSingleUserTs
                ptrWrite8 (lpInfo + 282L) VerNtWorkstation
                ptrWrite8 (lpInfo + 283L) 0 // wReserved
            true

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlGetVersion")>]
#endif
let rtlGetVersion (lpVersionInformation: int64) : int64 =
    if fillOsVersionInfoW lpVersionInformation then StatusSuccess
    else StatusInvalidParameter

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetVersionExW")>]
#endif
let getVersionExW (lpVersionInformation: int64) : int64 =
    if fillOsVersionInfoW lpVersionInformation then 1L
    else
        setLastError ErrorInvalidParameter
        0L

// ============================================================================
// LastError & Loader hook exports
// ============================================================================

// Unified with Wave 3 TEB-backed NtSync (rbt_nt_GetLastError / rbt_nt_SetLastError exported by NtExports.fs)
let win32GetLastError () : int64 = int64 (getLastError ()) &&& 0xFFFFFFFFL

let win32SetLastError (code: int64) : unit = setLastError (int (code &&& 0xFFFFFFFFL))

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_win10_set_hooks")>]
#endif
let setNativeHooks (clockNsFn: int64) (sleepMsFn: int64) (localAllocFn: int64) (currentTidFn: int64) : int64 =
    nativeClockNsFn <- clockNsFn
    nativeSleepMsFn <- sleepMsFn
    nativeLocalAllocFn <- localAllocFn
    nativeCurrentTidFn <- currentTidFn
    0L

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_win10_set_string_slab")>]
#endif
let setStringSlab (baseAddr: int64) (size: int64) : int64 =
    if baseAddr <= 0L || size <= 0L then -1L
    else
        nativeSlabBase <- baseAddr
        nativeSlabSize <- size
        nativeSlabCursor <- 0L
        0L

/// Reset all Win10Core state (for deterministic unit tests).
let resetAll () : unit =
    defaultTid <- 1L
    lastErrorSlots <- Array.init 16 (fun _ -> { Tid = 0L; Error = 0 })
    lastErrorCount <- 0
    syntheticClockNs <- 0L
    lastFileTime <- DefaultFileTimeEpoch
    waiters <- Array.init 64 (fun _ -> { Active = false; Address = 0L; Woken = false; Order = 0L })
    nextWaiterOrder <- 1L
    totalWakes <- 0L
    threadDescs <- Array.init 16 (fun _ -> { Tid = 0L; Units = [||] })
    threadDescCount <- 0
    mitigationStates <- Array.zeroCreate MaxMitigationPolicies
    mitigationSet <- Array.zeroCreate MaxMitigationPolicies
    handleAliases <- Array.init 32 (fun _ -> { Handle = 0L; CanonicalId = 0L })
    handleAliasCount <- 0
    nativeClockNsFn <- 0L
    nativeSleepMsFn <- 0L
    nativeLocalAllocFn <- 0L
    nativeCurrentTidFn <- 0L
    nativeSlabBase <- 0L
    nativeSlabSize <- 0L
    nativeSlabCursor <- 0L
#if HOST_TEST
    hostClockNsHook <- None
    hostWaitStepHook <- None
    freeHostAllocations ()
#endif
