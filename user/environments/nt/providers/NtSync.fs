/// Module 3: SMP TEB, Dispatcher, Multi-Wait & IOCP (`NtSync.fs`).
///
/// Implements the NT threading, TLS/FLS, user-mode synchronization, kernel dispatcher,
/// atomic deadlock-free multi-wait, and I/O Completion Ports in 100% pure F#:
///   - Per-thread TEB (off-heap EnvBuf) at exact Windows x64 offsets:
///       +0x08 StackBase, +0x10 StackLimit, +0x30 Self, +0x40 UniqueProcess,
///       +0x48 UniqueThread, +0x60 PEB, +0x68 LastErrorValue,
///       +0x1480 TlsSlots[64], +0x1780 TlsExpansionSlots[1024]
///   - TlsAlloc/TlsFree/TlsGetValue/TlsSetValue & FlsAlloc/FlsFree/FlsGetValue/FlsSetValue
///   - SRWLock, CRITICAL_SECTION, CONDITION_VARIABLE, InitOnceExecuteOnce (futex-backed)
///   - Kernel dispatcher objects: Event (auto/manual), Mutex (recursive + abandoned),
///     Semaphore (count/max), WaitableTimer (due + periodic), Thread
///   - WaitForSingleObject / WaitForSingleObjectEx / WaitForMultipleObjects /
///     WaitForMultipleObjectsEx: WaitAny + atomic all-or-nothing WaitAll (zero deadlocks)
///     + alertable APC delivery + timeouts
///   - IOCP: CreateIoCompletionPort, GetQueuedCompletionStatus,
///     GetQueuedCompletionStatusEx, PostQueuedCompletionStatus (FIFO + concurrency + futex)
///   - Thread lifecycle: CreateThread, ExitThread, GetCurrentThreadId, GetCurrentThread,
///     GetExitCodeThread, SwitchToThread, Sleep, SleepEx, QueueUserAPC.
module NtSync

open EnvironmentBuffers
open NtPal
open NtHandleTable
open NtVad

// ============================================================================
// Windows x64 TEB & Sync Constants
// ============================================================================

[<Literal>]
let TebSizeBytes = 8192L
[<Literal>]
let TebOffStackBase = 0x08L
[<Literal>]
let TebOffStackLimit = 0x10L
[<Literal>]
let TebOffSelf = 0x30L
[<Literal>]
let TebOffUniqueProcess = 0x40L
[<Literal>]
let TebOffUniqueThread = 0x48L
[<Literal>]
let TebOffPeb = 0x60L
[<Literal>]
let TebOffLastError = 0x68L
[<Literal>]
let TebOffTlsSlots = 0x1480L
[<Literal>]
let TebOffTlsExpansion = 0x1780L

[<Literal>]
let TlsInlineCount = 64
[<Literal>]
let TlsExpansionCount = 1024
[<Literal>]
let TlsTotalSlots = 1088
[<Literal>]
let TlsOutOfIndexes = 0xFFFFFFFFL
[<Literal>]
let FlsMaxSlots = 128
[<Literal>]
let FlsOutOfIndexes = 0xFFFFFFFFL

[<Literal>]
let MaximumWaitObjects = 64
[<Literal>]
let StillActive = 259L
[<Literal>]
let CondVarLockModeShared = 1L

[<Literal>]
let InitOnceCheckOnly = 0x00000001L
[<Literal>]
let InitOnceAsync = 0x00000002L
[<Literal>]
let InitOnceInitFailed = 0x00000004L

[<Literal>]
let CreateSuspended = 0x00000004L

// ============================================================================
// Shared Off-Heap Futex & PEB Page (EnvBuf)
// ============================================================================

let mutable private syncSharedBuf : BufRef option = None
let mutable private dispEpochAddr = 0L       // +0x00: global dispatcher futex epoch
let mutable private pebBaseAddr = 0L         // +0x100: process PEB block

let private ensureSyncShared () : unit =
    if dispEpochAddr = 0L then
        match allocRaw 4096L with
        | Some b ->
            syncSharedBuf <- Some b
            dispEpochAddr <- addr b
            pebBaseAddr <- addr b + 0x100L
            ptrWrite32 dispEpochAddr 1
            // Populate basic PEB fields (BeingDebugged=0 at +2, ImageBase at +16)
            ptrWrite8 (pebBaseAddr + 2L) 0
        | None -> ()

let private bumpDispatcherEpochLocked () : unit =
    ensureSyncShared ()
    if dispEpochAddr <> 0L then
        let next = ptrRead32 dispEpochAddr + 1
        ptrWrite32 dispEpochAddr next
        cpuMfence ()

let private wakeDispatcherWaiters () : unit =
    if dispEpochAddr <> 0L then
        let _ = palFutexWake dispEpochAddr 0x7FFFFFFF
        ()

// ============================================================================
// Thread / TEB / TLS / FLS / APC State
// ============================================================================

[<NoEquality; NoComparison>]
type private ApcItem = {
    Func: int64
    Param: int64
}

[<NoEquality; NoComparison>]
type private ThreadEntry = {
    mutable Active: bool
    mutable Tid: int64
    mutable OsHandle: int64
    mutable Terminated: bool
    mutable ExitCode: int64
    mutable TebBuf: BufRef option
    mutable TlsExpBuf: BufRef option
    mutable StackRegionBase: int64
    mutable StackBase: int64
    mutable StackLimit: int64
    mutable FlsValues: int64[]
    mutable Apcs: ApcItem[]
    mutable ApcCount: int
}

let private mkEmptyThread () : ThreadEntry =
    { Active = false
      Tid = 0L
      OsHandle = 0L
      Terminated = false
      ExitCode = StillActive
      TebBuf = None
      TlsExpBuf = None
      StackRegionBase = 0L
      StackBase = 0L
      StackLimit = 0L
      FlsValues = [||]
      Apcs = [||]
      ApcCount = 0 }

let mutable private threads : ThreadEntry[] = Array.init 32 (fun _ -> mkEmptyThread ())
let mutable private threadCount = 0
let mutable private processPid = 1000L

// Global TLS / FLS bitmaps
let private tlsAllocated : bool[] = Array.zeroCreate TlsTotalSlots
let private flsAllocated : bool[] = Array.zeroCreate FlsMaxSlots
let private flsCallbacks : int64[] = Array.zeroCreate FlsMaxSlots

let private findThreadByTidLocked (tid: int64) : int =
    let mutable i = 0
    let mutable found = -1
    while i < threadCount && found < 0 do
        if threads.[i].Active && threads.[i].Tid = tid then found <- i
        i <- i + 1
    found

let private allocThreadSlotLocked () : int =
    if threadCount = threads.Length then
        let oldLen = threads.Length
        let next = Array.init (oldLen * 2) (fun idx ->
            if idx < oldLen then threads.[idx] else mkEmptyThread ())
        threads <- next
    let idx = threadCount
    threadCount <- threadCount + 1
    idx

let private ensureThreadForTidLocked (tid: int64) : int =
    ensureSyncShared ()
    let existing = findThreadByTidLocked tid
    if existing >= 0 then existing
    else
        let idx = allocThreadSlotLocked ()
        let te = threads.[idx]
        te.Active <- true
        te.Tid <- tid
        te.OsHandle <- 0L
        te.Terminated <- false
        te.ExitCode <- StillActive
        te.StackRegionBase <- 0L
        te.StackBase <- 0L
        te.StackLimit <- 0L
        te.FlsValues <- Array.zeroCreate FlsMaxSlots
        te.Apcs <- Array.init 8 (fun _ -> { Func = 0L; Param = 0L })
        te.ApcCount <- 0
        match allocRaw TebSizeBytes with
        | Some tb ->
            let tebAddr = addr tb
            te.TebBuf <- Some tb
            ptrWrite64 (tebAddr + TebOffStackBase) 0L
            ptrWrite64 (tebAddr + TebOffStackLimit) 0L
            ptrWrite64 (tebAddr + TebOffSelf) tebAddr
            ptrWrite64 (tebAddr + TebOffUniqueProcess) processPid
            ptrWrite64 (tebAddr + TebOffUniqueThread) tid
            ptrWrite64 (tebAddr + TebOffPeb) pebBaseAddr
            ptrWrite32 (tebAddr + TebOffLastError) 0
            ptrWrite64 (tebAddr + TebOffTlsExpansion) 0L
            let _ = palSetGsBase tebAddr
            ()
        | None ->
            te.TebBuf <- None
        te.TlsExpBuf <- None
        idx

let getCurrentTebAddress () : int64 =
    let tid = palGetCurrentTid ()
    palLockEnter ()
    let idx = ensureThreadForTidLocked tid
    let res =
        match threads.[idx].TebBuf with
        | Some tb -> addr tb
        | None -> 0L
    palLockExit ()
    res

let getCurrentPebAddress () : int64 =
    palLockEnter ()
    ensureSyncShared ()
    let p = pebBaseAddr
    palLockExit ()
    p

let private tebGetLastError () : int =
    let tid = palGetCurrentTid ()
    palLockEnter ()
    let idx = ensureThreadForTidLocked tid
    let err =
        match threads.[idx].TebBuf with
        | Some tb -> ptrRead32 (addr tb + TebOffLastError)
        | None -> 0
    palLockExit ()
    err

let private tebSetLastError (err: int) : unit =
    let tid = palGetCurrentTid ()
    palLockEnter ()
    let idx = ensureThreadForTidLocked tid
    match threads.[idx].TebBuf with
    | Some tb -> ptrWrite32 (addr tb + TebOffLastError) err
    | None -> ()
    palLockExit ()

let private onStackLimitUpdated (stackBase: int64) (newLimit: int64) : unit =
    palLockEnter ()
    let mutable i = 0
    while i < threadCount do
        let te = threads.[i]
        if te.Active && te.StackBase = stackBase then
            te.StackLimit <- newLimit
            match te.TebBuf with
            | Some tb -> ptrWrite64 (addr tb + TebOffStackLimit) newLimit
            | None -> ()
        i <- i + 1
    palLockExit ()

/// Associate a `NtVad.allocateThreadStack` stack with the current thread's TEB
/// (populates TEB+0x08 StackBase and TEB+0x10 StackLimit).
let bindCurrentThreadStack (stackBase: int64) (stackLimit: int64) (regionBase: int64) : unit =
    let tid = palGetCurrentTid ()
    palLockEnter ()
    let idx = ensureThreadForTidLocked tid
    let te = threads.[idx]
    te.StackBase <- stackBase
    te.StackLimit <- stackLimit
    te.StackRegionBase <- regionBase
    match te.TebBuf with
    | Some tb ->
        ptrWrite64 (addr tb + TebOffStackBase) stackBase
        ptrWrite64 (addr tb + TebOffStackLimit) stackLimit
    | None -> ()
    palLockExit ()

let initSyncSubsystem () : unit =
    bindLastErrorHooks tebGetLastError tebSetLastError
    bindStackLimitUpdateHook onStackLimitUpdated
    bindCurrentThreadObjResolver (fun () ->
        let tid = palGetCurrentTid ()
        palLockEnter ()
        let idx = ensureThreadForTidLocked tid
        palLockExit ()
        ThreadObj idx)

// ---- TLS API ----------------------------------------------------------------

let tlsAlloc () : int64 =
    palLockEnter ()
    let mutable found = -1
    let mutable i = 0
    while i < TlsTotalSlots && found < 0 do
        if not tlsAllocated.[i] then
            tlsAllocated.[i] <- true
            found <- i
        i <- i + 1
    // Zero this slot across all existing threads
    if found >= 0 then
        let mutable t = 0
        while t < threadCount do
            let te = threads.[t]
            if te.Active then
                if found < TlsInlineCount then
                    match te.TebBuf with
                    | Some tb -> ptrWrite64 (addr tb + TebOffTlsSlots + int64 (found * 8)) 0L
                    | None -> ()
                else
                    match te.TlsExpBuf with
                    | Some eb -> ptrWrite64 (addr eb + int64 ((found - TlsInlineCount) * 8)) 0L
                    | None -> ()
            t <- t + 1
    palLockExit ()
    if found >= 0 then int64 found
    else
        setLastError ErrorNotEnoughMemory
        TlsOutOfIndexes

let tlsFree (dwTlsIndex: int64) : int64 =
    let idx = int dwTlsIndex
    if dwTlsIndex < 0L || idx >= TlsTotalSlots then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let ok = tlsAllocated.[idx]
        if ok then tlsAllocated.[idx] <- false
        palLockExit ()
        if ok then 1L
        else
            setLastError ErrorInvalidParameter
            0L

let tlsSetValue (dwTlsIndex: int64) (lpTlsValue: int64) : int64 =
    let idx = int dwTlsIndex
    if dwTlsIndex < 0L || idx >= TlsTotalSlots then
        setLastError ErrorInvalidParameter
        0L
    else
        let tid = palGetCurrentTid ()
        palLockEnter ()
        let mutable ok = tlsAllocated.[idx]
        if ok then
            let tIdx = ensureThreadForTidLocked tid
            let te = threads.[tIdx]
            if idx < TlsInlineCount then
                match te.TebBuf with
                | Some tb -> ptrWrite64 (addr tb + TebOffTlsSlots + int64 (idx * 8)) lpTlsValue
                | None -> ok <- false
            else
                if te.TlsExpBuf.IsNone then
                    match allocRaw (int64 (TlsExpansionCount * 8)) with
                    | Some eb ->
                        te.TlsExpBuf <- Some eb
                        match te.TebBuf with
                        | Some tb -> ptrWrite64 (addr tb + TebOffTlsExpansion) (addr eb)
                        | None -> ()
                    | None -> ok <- false
                if ok then
                    match te.TlsExpBuf with
                    | Some eb -> ptrWrite64 (addr eb + int64 ((idx - TlsInlineCount) * 8)) lpTlsValue
                    | None -> ok <- false
        palLockExit ()
        if ok then 1L
        else
            setLastError ErrorInvalidParameter
            0L

let tlsGetValue (dwTlsIndex: int64) : int64 =
    let idx = int dwTlsIndex
    if dwTlsIndex < 0L || idx >= TlsTotalSlots then
        setLastError ErrorInvalidParameter
        0L
    else
        let tid = palGetCurrentTid ()
        palLockEnter ()
        let mutable valid = tlsAllocated.[idx]
        let mutable value = 0L
        if valid then
            let tIdx = ensureThreadForTidLocked tid
            let te = threads.[tIdx]
            if idx < TlsInlineCount then
                match te.TebBuf with
                | Some tb -> value <- ptrRead64 (addr tb + TebOffTlsSlots + int64 (idx * 8))
                | None -> ()
            else
                match te.TlsExpBuf with
                | Some eb -> value <- ptrRead64 (addr eb + int64 ((idx - TlsInlineCount) * 8))
                | None -> value <- 0L
        palLockExit ()
        if valid then
            setLastError ErrorSuccess
            value
        else
            setLastError ErrorInvalidParameter
            0L

// ---- FLS API ----------------------------------------------------------------

let flsAlloc (lpCallback: int64) : int64 =
    palLockEnter ()
    let mutable found = -1
    let mutable i = 0
    while i < FlsMaxSlots && found < 0 do
        if not flsAllocated.[i] then
            flsAllocated.[i] <- true
            flsCallbacks.[i] <- lpCallback
            found <- i
        i <- i + 1
    if found >= 0 then
        let mutable t = 0
        while t < threadCount do
            if threads.[t].Active && threads.[t].FlsValues.Length > found then
                threads.[t].FlsValues.[found] <- 0L
            t <- t + 1
    palLockExit ()
    if found >= 0 then int64 found
    else
        setLastError ErrorNotEnoughMemory
        FlsOutOfIndexes

let flsFree (dwFlsIndex: int64) : int64 =
    let idx = int dwFlsIndex
    if dwFlsIndex < 0L || idx >= FlsMaxSlots then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let ok = flsAllocated.[idx]
        let cb = if ok then flsCallbacks.[idx] else 0L
        let pendingVals = Array.zeroCreate<int64> (max 1 threadCount)
        let mutable pendingCount = 0
        if ok then
            flsAllocated.[idx] <- false
            flsCallbacks.[idx] <- 0L
            let mutable t = 0
            while t < threadCount do
                let te = threads.[t]
                if te.Active && not te.Terminated && te.FlsValues.Length > idx then
                    let v = te.FlsValues.[idx]
                    te.FlsValues.[idx] <- 0L
                    if cb <> 0L && v <> 0L then
                        pendingVals.[pendingCount] <- v
                        pendingCount <- pendingCount + 1
                t <- t + 1
        palLockExit ()
        if not ok then
            setLastError ErrorInvalidParameter
            0L
        else
            let mutable k = 0
            while k < pendingCount do
                let _ = callRaw1 cb pendingVals.[k]
                k <- k + 1
            1L

let flsSetValue (dwFlsIndex: int64) (lpFlsData: int64) : int64 =
    let idx = int dwFlsIndex
    if dwFlsIndex < 0L || idx >= FlsMaxSlots then
        setLastError ErrorInvalidParameter
        0L
    else
        let tid = palGetCurrentTid ()
        palLockEnter ()
        let ok = flsAllocated.[idx]
        if ok then
            let tIdx = ensureThreadForTidLocked tid
            threads.[tIdx].FlsValues.[idx] <- lpFlsData
        palLockExit ()
        if ok then 1L
        else
            setLastError ErrorInvalidParameter
            0L

let flsGetValue (dwFlsIndex: int64) : int64 =
    let idx = int dwFlsIndex
    if dwFlsIndex < 0L || idx >= FlsMaxSlots then
        setLastError ErrorInvalidParameter
        0L
    else
        let tid = palGetCurrentTid ()
        palLockEnter ()
        let ok = flsAllocated.[idx]
        let v =
            if ok then
                let tIdx = ensureThreadForTidLocked tid
                threads.[tIdx].FlsValues.[idx]
            else 0L
        palLockExit ()
        if ok then
            setLastError ErrorSuccess
            v
        else
            setLastError ErrorInvalidParameter
            0L

// ============================================================================
// User-Mode Futex Primitives: SRWLock, CRITICAL_SECTION, CondVar, InitOnce
// ============================================================================

// ---- SRWLock (8 bytes: low 32 = futex state [bit0=excl, bits1..29=sharedCnt, bit30=waiters], high 32 = ownerTid) ----

[<Literal>]
let private SrwExclBit = 1
[<Literal>]
let private SrwWaitersBit = 0x40000000
[<Literal>]
let private SrwSharedShift = 1
[<Literal>]
let private SrwSharedMask = 0x3FFFFFFE

let initializeSRWLock (srwPtr: int64) : unit =
    if srwPtr <> 0L then ptrWrite64 srwPtr 0L

let tryAcquireSRWLockExclusive (srwPtr: int64) : int64 =
    if srwPtr = 0L then 0L
    else
        let tid = int (palGetCurrentTid () &&& 0xFFFFFFFFL)
        palLockEnter ()
        let state = ptrRead32 srwPtr
        let ok =
            if (state &&& (SrwExclBit ||| SrwSharedMask)) = 0 then
                ptrWrite32 srwPtr (state ||| SrwExclBit)
                ptrWrite32 (srwPtr + 4L) tid
                true
            else false
        palLockExit ()
        if ok then 1L else 0L

let acquireSRWLockExclusive (srwPtr: int64) : unit =
    if srwPtr <> 0L then
        let tid = int (palGetCurrentTid () &&& 0xFFFFFFFFL)
        let mutable acquired = false
        while not acquired do
            palLockEnter ()
            let state = ptrRead32 srwPtr
            if (state &&& (SrwExclBit ||| SrwSharedMask)) = 0 then
                ptrWrite32 srwPtr (state ||| SrwExclBit)
                ptrWrite32 (srwPtr + 4L) tid
                acquired <- true
                palLockExit ()
            else
                let waitState = state ||| SrwWaitersBit
                if waitState <> state then ptrWrite32 srwPtr waitState
                palLockExit ()
                let _ = palFutexWait srwPtr waitState InfiniteTimeout
                ()

let releaseSRWLockExclusive (srwPtr: int64) : unit =
    if srwPtr <> 0L then
        palLockEnter ()
        let state = ptrRead32 srwPtr
        let hadWaiters = (state &&& SrwWaitersBit) <> 0
        ptrWrite32 srwPtr 0
        ptrWrite32 (srwPtr + 4L) 0
        palLockExit ()
        if hadWaiters then
            let _ = palFutexWake srwPtr 0x7FFFFFFF
            ()

let tryAcquireSRWLockShared (srwPtr: int64) : int64 =
    if srwPtr = 0L then 0L
    else
        palLockEnter ()
        let state = ptrRead32 srwPtr
        let ok =
            if (state &&& SrwExclBit) = 0 then
                let cnt = (state &&& SrwSharedMask) >>> SrwSharedShift
                let next = (state &&& SrwWaitersBit) ||| ((cnt + 1) <<< SrwSharedShift)
                ptrWrite32 srwPtr next
                true
            else false
        palLockExit ()
        if ok then 1L else 0L

let acquireSRWLockShared (srwPtr: int64) : unit =
    if srwPtr <> 0L then
        let mutable acquired = false
        while not acquired do
            palLockEnter ()
            let state = ptrRead32 srwPtr
            if (state &&& SrwExclBit) = 0 then
                let cnt = (state &&& SrwSharedMask) >>> SrwSharedShift
                let next = (state &&& SrwWaitersBit) ||| ((cnt + 1) <<< SrwSharedShift)
                ptrWrite32 srwPtr next
                acquired <- true
                palLockExit ()
            else
                let waitState = state ||| SrwWaitersBit
                if waitState <> state then ptrWrite32 srwPtr waitState
                palLockExit ()
                let _ = palFutexWait srwPtr waitState InfiniteTimeout
                ()

let releaseSRWLockShared (srwPtr: int64) : unit =
    if srwPtr <> 0L then
        palLockEnter ()
        let state = ptrRead32 srwPtr
        let cnt = (state &&& SrwSharedMask) >>> SrwSharedShift
        let newCnt = if cnt > 0 then cnt - 1 else 0
        let hadWaiters = (state &&& SrwWaitersBit) <> 0
        let next =
            if newCnt = 0 then 0
            else (state &&& SrwWaitersBit) ||| (newCnt <<< SrwSharedShift)
        ptrWrite32 srwPtr next
        palLockExit ()
        if newCnt = 0 && hadWaiters then
            let _ = palFutexWake srwPtr 0x7FFFFFFF
            ()

// ---- CRITICAL_SECTION (40 bytes Windows x64 layout) -------------------------

[<Literal>]
let private CsOffLockCount = 8L
[<Literal>]
let private CsOffRecursionCount = 12L
[<Literal>]
let private CsOffOwningThread = 16L
[<Literal>]
let private CsOffSpinCount = 32L

let initializeCriticalSectionEx (csPtr: int64) (spinCount: int64) (_flags: int64) : int64 =
    if csPtr = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        zeroRaw csPtr 40L
        ptrWrite32 (csPtr + CsOffLockCount) -1
        ptrWrite32 (csPtr + CsOffRecursionCount) 0
        ptrWrite64 (csPtr + CsOffOwningThread) 0L
        ptrWrite64 (csPtr + CsOffSpinCount) (spinCount &&& 0x00FFFFFFL)
        1L

let initializeCriticalSectionAndSpinCount (csPtr: int64) (spinCount: int64) : int64 =
    initializeCriticalSectionEx csPtr spinCount 0L

let initializeCriticalSection (csPtr: int64) : unit =
    let _ = initializeCriticalSectionEx csPtr 0L 0L
    ()

let tryEnterCriticalSection (csPtr: int64) : int64 =
    if csPtr = 0L then 0L
    else
        let tid = palGetCurrentTid ()
        palLockEnter ()
        let owner = ptrRead64 (csPtr + CsOffOwningThread)
        let ok =
            if owner = 0L then
                ptrWrite64 (csPtr + CsOffOwningThread) tid
                ptrWrite32 (csPtr + CsOffRecursionCount) 1
                ptrWrite32 (csPtr + CsOffLockCount) 0
                true
            elif owner = tid then
                let rc = ptrRead32 (csPtr + CsOffRecursionCount) + 1
                ptrWrite32 (csPtr + CsOffRecursionCount) rc
                true
            else false
        palLockExit ()
        if ok then 1L else 0L

let enterCriticalSection (csPtr: int64) : unit =
    if csPtr <> 0L then
        let tid = palGetCurrentTid ()
        let mutable acquired = false
        while not acquired do
            palLockEnter ()
            let owner = ptrRead64 (csPtr + CsOffOwningThread)
            if owner = 0L then
                ptrWrite64 (csPtr + CsOffOwningThread) tid
                ptrWrite32 (csPtr + CsOffRecursionCount) 1
                ptrWrite32 (csPtr + CsOffLockCount) 0
                acquired <- true
                palLockExit ()
            elif owner = tid then
                let rc = ptrRead32 (csPtr + CsOffRecursionCount) + 1
                ptrWrite32 (csPtr + CsOffRecursionCount) rc
                acquired <- true
                palLockExit ()
            else
                let lc = ptrRead32 (csPtr + CsOffLockCount)
                let nextLc = if lc < 1 then 1 else lc
                ptrWrite32 (csPtr + CsOffLockCount) nextLc
                palLockExit ()
                let _ = palFutexWait (csPtr + CsOffLockCount) nextLc InfiniteTimeout
                ()

let leaveCriticalSection (csPtr: int64) : unit =
    if csPtr <> 0L then
        palLockEnter ()
        let rc = ptrRead32 (csPtr + CsOffRecursionCount)
        let mutable wake = false
        if rc > 1 then
            ptrWrite32 (csPtr + CsOffRecursionCount) (rc - 1)
        elif rc = 1 then
            let lc = ptrRead32 (csPtr + CsOffLockCount)
            wake <- lc > 0
            ptrWrite32 (csPtr + CsOffRecursionCount) 0
            ptrWrite64 (csPtr + CsOffOwningThread) 0L
            ptrWrite32 (csPtr + CsOffLockCount) -1
        palLockExit ()
        if wake then
            let _ = palFutexWake (csPtr + CsOffLockCount) 1
            ()

let deleteCriticalSection (csPtr: int64) : unit =
    if csPtr <> 0L then
        zeroRaw csPtr 40L
        ptrWrite32 (csPtr + CsOffLockCount) -1

// ---- CONDITION_VARIABLE (8 bytes: low 32 = futex seq) -----------------------

let initializeConditionVariable (cvPtr: int64) : unit =
    if cvPtr <> 0L then ptrWrite64 cvPtr 0L

let wakeConditionVariable (cvPtr: int64) : unit =
    if cvPtr <> 0L then
        palLockEnter ()
        let seq = ptrRead32 cvPtr + 1
        ptrWrite32 cvPtr seq
        palLockExit ()
        let _ = palFutexWake cvPtr 1
        ()

let wakeAllConditionVariable (cvPtr: int64) : unit =
    if cvPtr <> 0L then
        palLockEnter ()
        let seq = ptrRead32 cvPtr + 1
        ptrWrite32 cvPtr seq
        palLockExit ()
        let _ = palFutexWake cvPtr 0x7FFFFFFF
        ()

let sleepConditionVariableCS (cvPtr: int64) (csPtr: int64) (dwMilliseconds: int64) : int64 =
    if cvPtr = 0L || csPtr = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let seq = ptrRead32 cvPtr
        let savedRec = ptrRead32 (csPtr + CsOffRecursionCount)
        let savedOwner = ptrRead64 (csPtr + CsOffOwningThread)
        let csLc = ptrRead32 (csPtr + CsOffLockCount)
        let wakeCs = csLc > 0
        // Atomically release CS while holding palLock so wake cannot be lost!
        ptrWrite32 (csPtr + CsOffRecursionCount) 0
        ptrWrite64 (csPtr + CsOffOwningThread) 0L
        ptrWrite32 (csPtr + CsOffLockCount) -1
        palLockExit ()
        if wakeCs then let _ = palFutexWake (csPtr + CsOffLockCount) 1 in ()
        let rc = palFutexWait cvPtr seq dwMilliseconds
        // Reacquire CS and restore recursion count
        enterCriticalSection csPtr
        if savedRec > 1 then
            palLockEnter ()
            ptrWrite32 (csPtr + CsOffRecursionCount) savedRec
            if savedOwner <> 0L then ptrWrite64 (csPtr + CsOffOwningThread) savedOwner
            palLockExit ()
        if rc = -110 then
            setLastError ErrorTimeout
            0L
        else 1L

let sleepConditionVariableSRW (cvPtr: int64) (srwPtr: int64) (dwMilliseconds: int64) (flags: int64) : int64 =
    if cvPtr = 0L || srwPtr = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let isShared = (flags &&& CondVarLockModeShared) <> 0L
        palLockEnter ()
        let seq = ptrRead32 cvPtr
        palLockExit ()
        if isShared then releaseSRWLockShared srwPtr
        else releaseSRWLockExclusive srwPtr
        let rc = palFutexWait cvPtr seq dwMilliseconds
        if isShared then acquireSRWLockShared srwPtr
        else acquireSRWLockExclusive srwPtr
        if rc = -110 then
            setLastError ErrorTimeout
            0L
        else 1L

// ---- InitOnceExecuteOnce ----------------------------------------------------

[<NoEquality; NoComparison>]
type private InitOnceCtxEntry = {
    mutable Addr: int64
    mutable Ctx: int64
}

let mutable private initOnceCtxs : InitOnceCtxEntry[] = Array.init 16 (fun _ -> { Addr = 0L; Ctx = 0L })
let mutable private initOnceCtxCount = 0

let private setInitOnceCtxLocked (addrPtr: int64) (ctx: int64) : unit =
    let mutable i = 0
    let mutable found = -1
    while i < initOnceCtxCount && found < 0 do
        if initOnceCtxs.[i].Addr = addrPtr then found <- i
        i <- i + 1
    if found >= 0 then initOnceCtxs.[found].Ctx <- ctx
    else
        if initOnceCtxCount = initOnceCtxs.Length then
            let next = Array.init (initOnceCtxs.Length * 2) (fun idx ->
                if idx < initOnceCtxCount then initOnceCtxs.[idx] else { Addr = 0L; Ctx = 0L })
            initOnceCtxs <- next
        initOnceCtxs.[initOnceCtxCount].Addr <- addrPtr
        initOnceCtxs.[initOnceCtxCount].Ctx <- ctx
        initOnceCtxCount <- initOnceCtxCount + 1

let private getInitOnceCtxLocked (addrPtr: int64) : int64 =
    let mutable i = 0
    let mutable res = 0L
    while i < initOnceCtxCount do
        if initOnceCtxs.[i].Addr = addrPtr then res <- initOnceCtxs.[i].Ctx
        i <- i + 1
    res

let initOnceInitialize (initOncePtr: int64) : unit =
    if initOncePtr <> 0L then ptrWrite64 initOncePtr 0L

let initOnceBeginInitialize (initOncePtr: int64) (dwFlags: int64) (fPendingOut: int64) (lpContextOut: int64) : int64 =
    if initOncePtr = 0L || fPendingOut = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let checkOnly = (dwFlags &&& InitOnceCheckOnly) <> 0L
        let mutable finished = false
        let mutable ret = 0L
        while not finished do
            palLockEnter ()
            let st = ptrRead32 initOncePtr
            if st = 2 then
                // Completed
                ptrWrite32 fPendingOut 0
                if lpContextOut <> 0L then ptrWrite64 lpContextOut (getInitOnceCtxLocked initOncePtr)
                ret <- 1L
                finished <- true
                palLockExit ()
            elif checkOnly then
                ptrWrite32 fPendingOut 0
                ret <- 0L
                finished <- true
                palLockExit ()
            elif st = 0 then
                // Claim initialization
                ptrWrite32 initOncePtr 1
                ptrWrite32 fPendingOut 1
                ret <- 1L
                finished <- true
                palLockExit ()
            else
                // In-progress on another thread: sleep on futex!
                palLockExit ()
                let _ = palFutexWait initOncePtr 1 InfiniteTimeout
                ()
        if ret = 0L && checkOnly then setLastError ErrorInvalidParameter
        ret

let initOnceComplete (initOncePtr: int64) (dwFlags: int64) (lpContext: int64) : int64 =
    if initOncePtr = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let failed = (dwFlags &&& InitOnceInitFailed) <> 0L
        palLockEnter ()
        if failed then
            ptrWrite32 initOncePtr 0
        else
            setInitOnceCtxLocked initOncePtr lpContext
            ptrWrite32 initOncePtr 2
        palLockExit ()
        let _ = palFutexWake initOncePtr 0x7FFFFFFF
        1L

let initOnceExecuteOnce (initOncePtr: int64) (initFn: int64) (param: int64) (lpContextOut: int64) : int64 =
    if initOncePtr = 0L || initFn = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match allocRaw 16L with
        | None ->
            setLastError ErrorNotEnoughMemory
            0L
        | Some scratch ->
            let pendingPtr = addr scratch
            let ctxPtr = pendingPtr + 8L
            ptrWrite32 pendingPtr 0
            ptrWrite64 ctxPtr 0L
            let ok = initOnceBeginInitialize initOncePtr 0L pendingPtr ctxPtr
            if ok = 0L then
                release scratch
                0L
            else
                let isPending = ptrRead32 pendingPtr <> 0
                if not isPending then
                    if lpContextOut <> 0L then ptrWrite64 lpContextOut (ptrRead64 ctxPtr)
                    release scratch
                    1L
                else
                    let cbRes = callRaw3 initFn initOncePtr param ctxPtr
                    let ctxVal = ptrRead64 ctxPtr
                    if cbRes <> 0L then
                        let _ = initOnceComplete initOncePtr 0L ctxVal
                        if lpContextOut <> 0L then ptrWrite64 lpContextOut ctxVal
                        release scratch
                        1L
                    else
                        let _ = initOnceComplete initOncePtr InitOnceInitFailed 0L
                        release scratch
                        0L

// ============================================================================
// Kernel Dispatcher Objects: Event, Mutex, Semaphore, WaitableTimer
// ============================================================================

[<NoEquality; NoComparison>]
type private EventEntry = {
    mutable Active: bool
    mutable ManualReset: bool
    mutable Signaled: bool
}

[<NoEquality; NoComparison>]
type private MutexEntry = {
    mutable Active: bool
    mutable OwnerTid: int64
    mutable Recursion: int
    mutable Abandoned: bool
}

[<NoEquality; NoComparison>]
type private SemaphoreEntry = {
    mutable Active: bool
    mutable Count: int
    mutable MaxCount: int
}

[<NoEquality; NoComparison>]
type private TimerEntry = {
    mutable Active: bool
    mutable ManualReset: bool
    mutable Signaled: bool
    mutable Armed: bool
    mutable DueTimeMs: int64
    mutable PeriodMs: int64
}

let mutable private events : EventEntry[] = Array.init 64 (fun _ -> { Active = false; ManualReset = false; Signaled = false })
let mutable private eventCount = 0

let mutable private mutexes : MutexEntry[] = Array.init 32 (fun _ -> { Active = false; OwnerTid = 0L; Recursion = 0; Abandoned = false })
let mutable private mutexCount = 0

let mutable private semaphores : SemaphoreEntry[] = Array.init 32 (fun _ -> { Active = false; Count = 0; MaxCount = 0 })
let mutable private semaphoreCount = 0

let mutable private timers : TimerEntry[] = Array.init 32 (fun _ -> { Active = false; ManualReset = false; Signaled = false; Armed = false; DueTimeMs = 0L; PeriodMs = 0L })
let mutable private timerCount = 0

let private allocEventLocked () : int =
    let mutable i = 0
    let mutable freeIdx = -1
    while i < eventCount && freeIdx < 0 do
        if not events.[i].Active then freeIdx <- i
        i <- i + 1
    if freeIdx >= 0 then freeIdx
    else
        if eventCount = events.Length then
            let old = events.Length
            events <- Array.init (old * 2) (fun idx -> if idx < old then events.[idx] else { Active = false; ManualReset = false; Signaled = false })
        let idx = eventCount
        eventCount <- eventCount + 1
        idx

let private allocMutexLocked () : int =
    let mutable i = 0
    let mutable freeIdx = -1
    while i < mutexCount && freeIdx < 0 do
        if not mutexes.[i].Active then freeIdx <- i
        i <- i + 1
    if freeIdx >= 0 then freeIdx
    else
        if mutexCount = mutexes.Length then
            let old = mutexes.Length
            mutexes <- Array.init (old * 2) (fun idx -> if idx < old then mutexes.[idx] else { Active = false; OwnerTid = 0L; Recursion = 0; Abandoned = false })
        let idx = mutexCount
        mutexCount <- mutexCount + 1
        idx

let private allocSemaphoreLocked () : int =
    let mutable i = 0
    let mutable freeIdx = -1
    while i < semaphoreCount && freeIdx < 0 do
        if not semaphores.[i].Active then freeIdx <- i
        i <- i + 1
    if freeIdx >= 0 then freeIdx
    else
        if semaphoreCount = semaphores.Length then
            let old = semaphores.Length
            semaphores <- Array.init (old * 2) (fun idx -> if idx < old then semaphores.[idx] else { Active = false; Count = 0; MaxCount = 0 })
        let idx = semaphoreCount
        semaphoreCount <- semaphoreCount + 1
        idx

let private allocTimerLocked () : int =
    let mutable i = 0
    let mutable freeIdx = -1
    while i < timerCount && freeIdx < 0 do
        if not timers.[i].Active then freeIdx <- i
        i <- i + 1
    if freeIdx >= 0 then freeIdx
    else
        if timerCount = timers.Length then
            let old = timers.Length
            timers <- Array.init (old * 2) (fun idx -> if idx < old then timers.[idx] else { Active = false; ManualReset = false; Signaled = false; Armed = false; DueTimeMs = 0L; PeriodMs = 0L })
        let idx = timerCount
        timerCount <- timerCount + 1
        idx

let private onDispObjZero (obj: NtObject) : unit =
    palLockEnter ()
    match obj with
    | EventObj id when id >= 0 && id < eventCount -> events.[id].Active <- false
    | MutexObj id when id >= 0 && id < mutexCount -> mutexes.[id].Active <- false
    | SemaphoreObj id when id >= 0 && id < semaphoreCount -> semaphores.[id].Active <- false
    | TimerObj id when id >= 0 && id < timerCount -> timers.[id].Active <- false
    | _ -> ()
    palLockExit ()

// ---- Event APIs -------------------------------------------------------------

let createEventW (_sec: int64) (bManualReset: int64) (bInitialState: int64) (_name: int64) : int64 =
    palLockEnter ()
    let id = allocEventLocked ()
    events.[id].Active <- true
    events.[id].ManualReset <- bManualReset <> 0L
    events.[id].Signaled <- bInitialState <> 0L
    palLockExit ()
    createHandle (EventObj id) GenericAll false None (Some onDispObjZero)

let createEventExW (sec: int64) (name: int64) (flags: int64) (_desiredAccess: int64) : int64 =
    let manual = if (flags &&& 1L) <> 0L then 1L else 0L
    let initSig = if (flags &&& 2L) <> 0L then 1L else 0L
    createEventW sec manual initSig name

let setEvent (hEvent: int64) : int64 =
    match tryResolveObject hEvent with
    | Some (EventObj id) ->
        palLockEnter ()
        let ok = id >= 0 && id < eventCount && events.[id].Active
        if ok then
            events.[id].Signaled <- true
            bumpDispatcherEpochLocked ()
        palLockExit ()
        if ok then
            wakeDispatcherWaiters ()
            1L
        else
            setLastError ErrorInvalidHandle
            0L
    | _ ->
        setLastError ErrorInvalidHandle
        0L

let resetEvent (hEvent: int64) : int64 =
    match tryResolveObject hEvent with
    | Some (EventObj id) ->
        palLockEnter ()
        let ok = id >= 0 && id < eventCount && events.[id].Active
        if ok then events.[id].Signaled <- false
        palLockExit ()
        if ok then 1L
        else
            setLastError ErrorInvalidHandle
            0L
    | _ ->
        setLastError ErrorInvalidHandle
        0L

let pulseEvent (hEvent: int64) : int64 =
    let r = setEvent hEvent
    if r <> 0L then
        let _ = palYield ()
        let _ = resetEvent hEvent
        1L
    else 0L

// ---- Mutex APIs -------------------------------------------------------------

let createMutexW (_sec: int64) (bInitialOwner: int64) (_name: int64) : int64 =
    let tid = palGetCurrentTid ()
    palLockEnter ()
    let id = allocMutexLocked ()
    mutexes.[id].Active <- true
    mutexes.[id].Abandoned <- false
    if bInitialOwner <> 0L then
        mutexes.[id].OwnerTid <- tid
        mutexes.[id].Recursion <- 1
    else
        mutexes.[id].OwnerTid <- 0L
        mutexes.[id].Recursion <- 0
    palLockExit ()
    createHandle (MutexObj id) GenericAll false None (Some onDispObjZero)

let createMutexExW (sec: int64) (name: int64) (flags: int64) (_access: int64) : int64 =
    createMutexW sec (if (flags &&& 1L) <> 0L then 1L else 0L) name

let releaseMutex (hMutex: int64) : int64 =
    match tryResolveObject hMutex with
    | Some (MutexObj id) ->
        let tid = palGetCurrentTid ()
        palLockEnter ()
        let mutable ok = false
        let mutable wake = false
        if id >= 0 && id < mutexCount && mutexes.[id].Active then
            let m = mutexes.[id]
            if m.OwnerTid = tid && m.Recursion > 0 then
                ok <- true
                m.Recursion <- m.Recursion - 1
                if m.Recursion = 0 then
                    m.OwnerTid <- 0L
                    m.Abandoned <- false
                    bumpDispatcherEpochLocked ()
                    wake <- true
        palLockExit ()
        if wake then wakeDispatcherWaiters ()
        if ok then 1L
        else
            setLastError ErrorNotOwner
            0L
    | _ ->
        setLastError ErrorInvalidHandle
        0L

// ---- Semaphore APIs ---------------------------------------------------------

let createSemaphoreW (_sec: int64) (lInitialCount: int64) (lMaximumCount: int64) (_name: int64) : int64 =
    if lMaximumCount <= 0L || lInitialCount < 0L || lInitialCount > lMaximumCount then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let id = allocSemaphoreLocked ()
        semaphores.[id].Active <- true
        semaphores.[id].Count <- int lInitialCount
        semaphores.[id].MaxCount <- int lMaximumCount
        palLockExit ()
        createHandle (SemaphoreObj id) GenericAll false None (Some onDispObjZero)

let createSemaphoreExW (sec: int64) (initCnt: int64) (maxCnt: int64) (name: int64) (_flags: int64) (_access: int64) : int64 =
    createSemaphoreW sec initCnt maxCnt name

let releaseSemaphore (hSemaphore: int64) (lReleaseCount: int64) (lpPreviousCountOut: int64) : int64 =
    if lReleaseCount <= 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match tryResolveObject hSemaphore with
        | Some (SemaphoreObj id) ->
            palLockEnter ()
            let mutable ok = false
            let mutable err = ErrorInvalidHandle
            if id >= 0 && id < semaphoreCount && semaphores.[id].Active then
                let s = semaphores.[id]
                let rel = int lReleaseCount
                if s.Count + rel > s.MaxCount then
                    err <- ErrorTooManyPosts
                else
                    if lpPreviousCountOut <> 0L then ptrWrite32 lpPreviousCountOut s.Count
                    s.Count <- s.Count + rel
                    bumpDispatcherEpochLocked ()
                    ok <- true
            palLockExit ()
            if ok then
                wakeDispatcherWaiters ()
                1L
            else
                setLastError err
                0L
        | _ ->
            setLastError ErrorInvalidHandle
            0L

// ---- WaitableTimer APIs -----------------------------------------------------

let createWaitableTimerW (_sec: int64) (bManualReset: int64) (_name: int64) : int64 =
    palLockEnter ()
    let id = allocTimerLocked ()
    timers.[id].Active <- true
    timers.[id].ManualReset <- bManualReset <> 0L
    timers.[id].Signaled <- false
    timers.[id].Armed <- false
    timers.[id].DueTimeMs <- 0L
    timers.[id].PeriodMs <- 0L
    palLockExit ()
    createHandle (TimerObj id) GenericAll false None (Some onDispObjZero)

let createWaitableTimerExW (sec: int64) (name: int64) (flags: int64) (_access: int64) : int64 =
    createWaitableTimerW sec (if (flags &&& 1L) <> 0L then 1L else 0L) name

let setWaitableTimer
    (hTimer: int64)
    (lpDueTimePtr: int64)
    (lPeriodMs: int64)
    (_pfnCompletionRoutine: int64)
    (_lpArg: int64)
    (_fResume: int64) : int64 =
    if lpDueTimePtr = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match tryResolveObject hTimer with
        | Some (TimerObj id) ->
            let dueRaw = ptrRead64 lpDueTimePtr
            let nowMs = palGetTickMs ()
            // Negative dueTime is relative in 100ns units; 0 means immediate; positive treated as relative ms if small or absolute
            let relMs =
                if dueRaw < 0L then (-dueRaw) / 10000L
                elif dueRaw = 0L then 0L
                else dueRaw / 10000L
            palLockEnter ()
            let ok = id >= 0 && id < timerCount && timers.[id].Active
            if ok then
                let tm = timers.[id]
                tm.PeriodMs <- if lPeriodMs > 0L then lPeriodMs else 0L
                if relMs <= 0L then
                    tm.Signaled <- true
                    tm.Armed <- tm.PeriodMs > 0L
                    tm.DueTimeMs <- nowMs + tm.PeriodMs
                    bumpDispatcherEpochLocked ()
                else
                    tm.Signaled <- false
                    tm.Armed <- true
                    tm.DueTimeMs <- nowMs + relMs
            palLockExit ()
            if ok then
                wakeDispatcherWaiters ()
                1L
            else
                setLastError ErrorInvalidHandle
                0L
        | _ ->
            setLastError ErrorInvalidHandle
            0L

let cancelWaitableTimer (hTimer: int64) : int64 =
    match tryResolveObject hTimer with
    | Some (TimerObj id) ->
        palLockEnter ()
        let ok = id >= 0 && id < timerCount && timers.[id].Active
        if ok then timers.[id].Armed <- false
        palLockExit ()
        if ok then 1L
        else
            setLastError ErrorInvalidHandle
            0L
    | _ ->
        setLastError ErrorInvalidHandle
        0L

// ============================================================================
// Dispatcher Engine: WaitAny & Atomic All-or-Nothing WaitAll + APCs + Timeouts
// ============================================================================

let private pollTimersLocked (nowMs: int64) : int64 =
    let mutable soonestDelta = InfiniteTimeout
    let mutable i = 0
    while i < timerCount do
        let tm = timers.[i]
        if tm.Active && tm.Armed then
            if nowMs >= tm.DueTimeMs then
                tm.Signaled <- true
                if tm.PeriodMs > 0L then
                    tm.DueTimeMs <- nowMs + tm.PeriodMs
                    if tm.PeriodMs < soonestDelta then soonestDelta <- tm.PeriodMs
                else
                    tm.Armed <- false
                bumpDispatcherEpochLocked ()
            else
                let rem = tm.DueTimeMs - nowMs
                if rem < soonestDelta then soonestDelta <- rem
        i <- i + 1
    soonestDelta

let private isObjectSatisfiableLocked (obj: NtObject) (curTid: int64) : bool =
    match obj with
    | EventObj id -> id >= 0 && id < eventCount && events.[id].Active && events.[id].Signaled
    | MutexObj id ->
        id >= 0 && id < mutexCount && mutexes.[id].Active &&
        (mutexes.[id].OwnerTid = 0L || mutexes.[id].OwnerTid = curTid)
    | SemaphoreObj id ->
        id >= 0 && id < semaphoreCount && semaphores.[id].Active && semaphores.[id].Count > 0
    | TimerObj id ->
        id >= 0 && id < timerCount && timers.[id].Active && timers.[id].Signaled
    | ThreadObj idx ->
        idx >= 0 && idx < threadCount && threads.[idx].Active && threads.[idx].Terminated
    | _ -> false

/// Atomically consume/acquire a satisfiable object (returns true if mutex was abandoned).
let private consumeObjectLocked (obj: NtObject) (curTid: int64) : bool =
    match obj with
    | EventObj id ->
        let ev = events.[id]
        if not ev.ManualReset then ev.Signaled <- false
        false
    | MutexObj id ->
        let m = mutexes.[id]
        let wasAbandoned = m.Abandoned && m.OwnerTid = 0L
        if m.OwnerTid = curTid then
            m.Recursion <- m.Recursion + 1
        else
            m.OwnerTid <- curTid
            m.Recursion <- 1
            m.Abandoned <- false
        wasAbandoned
    | SemaphoreObj id ->
        semaphores.[id].Count <- semaphores.[id].Count - 1
        false
    | TimerObj id ->
        let tm = timers.[id]
        if not tm.ManualReset then tm.Signaled <- false
        false
    | ThreadObj _ -> false
    | _ -> false

let private drainThreadApcsLocked (tid: int64) : ApcItem[] * int =
    let tIdx = findThreadByTidLocked tid
    if tIdx < 0 || threads.[tIdx].ApcCount = 0 then ([||], 0)
    else
        let te = threads.[tIdx]
        let cnt = te.ApcCount
        let copy = Array.init cnt (fun i -> te.Apcs.[i])
        te.ApcCount <- 0
        (copy, cnt)

let private runApcs (items: ApcItem[]) (cnt: int) : unit =
    let mutable i = 0
    while i < cnt do
        if items.[i].Func <> 0L then
            let _ = callRaw1 items.[i].Func items.[i].Param
            ()
        i <- i + 1

let queueUserAPC (pfnAPC: int64) (hThread: int64) (dwData: int64) : int64 =
    if pfnAPC = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match tryResolveObject hThread with
        | Some (ThreadObj idx) ->
            palLockEnter ()
            let ok = idx >= 0 && idx < threadCount && threads.[idx].Active && not threads.[idx].Terminated
            if ok then
                let te = threads.[idx]
                if te.ApcCount = te.Apcs.Length then
                    let old = te.Apcs.Length
                    te.Apcs <- Array.init (max 8 (old * 2)) (fun i ->
                        if i < old then te.Apcs.[i] else { Func = 0L; Param = 0L })
                te.Apcs.[te.ApcCount] <- { Func = pfnAPC; Param = dwData }
                te.ApcCount <- te.ApcCount + 1
                bumpDispatcherEpochLocked ()
            palLockExit ()
            if ok then
                wakeDispatcherWaiters ()
                1L
            else
                setLastError ErrorInvalidHandle
                0L
        | _ ->
            setLastError ErrorInvalidHandle
            0L

/// Core multi-wait dispatcher: supports BOTH WaitAny (`bWaitAll = 0`) AND
/// atomic deadlock-free WaitAll (`bWaitAll <> 0`), plus alertable APCs & timeouts!
let waitForMultipleObjectsEx
    (nCount: int64)
    (lpHandles: int64)
    (bWaitAll: int64)
    (dwMilliseconds: int64)
    (bAlertable: int64) : int64 =
    let cnt = int nCount
    if cnt <= 0 || cnt > MaximumWaitObjects || lpHandles = 0L then
        setLastError ErrorInvalidParameter
        WaitFailed
    else
        let waitAll = bWaitAll <> 0L
        let alertable = bAlertable <> 0L
        let objs = Array.zeroCreate<NtObject> cnt
        let rawHandles = Array.zeroCreate<int64> cnt
        let mutable valid = true
        let mutable i = 0
        while i < cnt && valid do
            let h = ptrRead64 (lpHandles + int64 (i * 8))
            rawHandles.[i] <- h
            match tryResolveObject h with
            | Some (EventObj _ as o)
            | Some (MutexObj _ as o)
            | Some (SemaphoreObj _ as o)
            | Some (TimerObj _ as o)
            | Some (ThreadObj _ as o) ->
                objs.[i] <- o
            | _ -> valid <- false
            i <- i + 1
        // Win32 WaitAll rejects duplicate handles to prevent self-deadlock
        if valid && waitAll then
            let mutable a = 0
            while a < cnt && valid do
                let mutable b = a + 1
                while b < cnt && valid do
                    if rawHandles.[a] = rawHandles.[b] then valid <- false
                    b <- b + 1
                a <- a + 1
        if not valid then
            setLastError ErrorInvalidHandle
            WaitFailed
        else
            let curTid = palGetCurrentTid ()
            let infinite = (dwMilliseconds &&& 0xFFFFFFFFL) = InfiniteTimeout
            let startMs = palGetTickMs ()
            let deadlineMs = if infinite then 0x7FFFFFFFFFFFFFFFL else startMs + (dwMilliseconds &&& 0xFFFFFFFFL)
            let mutable doneWait = false
            let mutable result = WaitTimeout

            while not doneWait do
                palLockEnter ()
                ensureSyncShared ()
                let _ = ensureThreadForTidLocked curTid
                let nowMs = palGetTickMs ()
                let soonestTimer = pollTimersLocked nowMs

                if alertable then
                    let apcs, apcCnt = drainThreadApcsLocked curTid
                    if apcCnt > 0 then
                        palLockExit ()
                        runApcs apcs apcCnt
                        result <- WaitIoCompletion
                        doneWait <- true
                    else
                        ()

                if not doneWait then
                    if waitAll then
                        // Atomic all-or-nothing WaitAll: verify ALL satisfiable BEFORE acquiring ANY!
                        let mutable allReady = true
                        let mutable k = 0
                        while k < cnt && allReady do
                            if not (isObjectSatisfiableLocked objs.[k] curTid) then
                                allReady <- false
                            k <- k + 1
                        if allReady then
                            let mutable anyAbandoned = false
                            let mutable k2 = 0
                            while k2 < cnt do
                                if consumeObjectLocked objs.[k2] curTid then
                                    anyAbandoned <- true
                                k2 <- k2 + 1
                            palLockExit ()
                            result <- if anyAbandoned then WaitAbandoned0 else WaitObject0
                            doneWait <- true
                        else
                            let epoch = ptrRead32 dispEpochAddr
                            let remMs = if infinite then InfiniteTimeout else max 0L (deadlineMs - nowMs)
                            palLockExit ()
                            if not infinite && remMs <= 0L then
                                result <- WaitTimeout
                                doneWait <- true
                            else
                                let sleepMs =
                                    if infinite && soonestTimer = InfiniteTimeout then InfiniteTimeout
                                    elif infinite then soonestTimer
                                    elif soonestTimer = InfiniteTimeout then remMs
                                    else min remMs soonestTimer
                                let _ = palFutexWait dispEpochAddr epoch sleepMs
                                ()
                    else
                        // WaitAny: check lowest index first
                        let mutable hitIdx = -1
                        let mutable k = 0
                        while k < cnt && hitIdx < 0 do
                            if isObjectSatisfiableLocked objs.[k] curTid then
                                hitIdx <- k
                            k <- k + 1
                        if hitIdx >= 0 then
                            let wasAband = consumeObjectLocked objs.[hitIdx] curTid
                            palLockExit ()
                            result <- (if wasAband then WaitAbandoned0 else WaitObject0) + int64 hitIdx
                            doneWait <- true
                        else
                            let epoch = ptrRead32 dispEpochAddr
                            let remMs = if infinite then InfiniteTimeout else max 0L (deadlineMs - nowMs)
                            palLockExit ()
                            if not infinite && remMs <= 0L then
                                result <- WaitTimeout
                                doneWait <- true
                            else
                                let sleepMs =
                                    if infinite && soonestTimer = InfiniteTimeout then InfiniteTimeout
                                    elif infinite then soonestTimer
                                    elif soonestTimer = InfiniteTimeout then remMs
                                    else min remMs soonestTimer
                                let _ = palFutexWait dispEpochAddr epoch sleepMs
                                ()
            result

let waitForMultipleObjects (nCount: int64) (lpHandles: int64) (bWaitAll: int64) (dwMilliseconds: int64) : int64 =
    waitForMultipleObjectsEx nCount lpHandles bWaitAll dwMilliseconds 0L

let waitForSingleObjectEx (hHandle: int64) (dwMilliseconds: int64) (bAlertable: int64) : int64 =
    match allocRaw 8L with
    | None ->
        setLastError ErrorNotEnoughMemory
        WaitFailed
    | Some scratch ->
        ptrWrite64 (addr scratch) hHandle
        let res = waitForMultipleObjectsEx 1L (addr scratch) 0L dwMilliseconds bAlertable
        release scratch
        res

let waitForSingleObject (hHandle: int64) (dwMilliseconds: int64) : int64 =
    waitForSingleObjectEx hHandle dwMilliseconds 0L

// ============================================================================
// I/O Completion Ports (IOCP) — FIFO Queue + Concurrency Limit + Futex
// ============================================================================

[<NoEquality; NoComparison>]
type private IocpPacket = {
    BytesTransferred: int64
    CompletionKey: int64
    OverlappedPtr: int64
}

[<NoEquality; NoComparison>]
type private IocpEntry = {
    mutable Active: bool
    mutable MaxConcurrent: int
    mutable ActiveWorkers: int
    mutable Queue: IocpPacket[]
    mutable Head: int
    mutable Tail: int
    mutable Count: int
    mutable FutexBuf: BufRef option
}

[<NoEquality; NoComparison>]
type private IocpAssoc = {
    mutable Active: bool
    mutable FileHandle: int64
    mutable IocpId: int
    mutable CompletionKey: int64
}

let private mkEmptyIocp () : IocpEntry =
    { Active = false
      MaxConcurrent = 4
      ActiveWorkers = 0
      Queue = [||]
      Head = 0
      Tail = 0
      Count = 0
      FutexBuf = None }

let mutable private iocps : IocpEntry[] = Array.init 16 (fun _ -> mkEmptyIocp ())
let mutable private iocpCount = 0

let mutable private iocpAssocs : IocpAssoc[] = Array.init 32 (fun _ -> { Active = false; FileHandle = 0L; IocpId = -1; CompletionKey = 0L })
let mutable private iocpAssocCount = 0

let private allocIocpLocked () : int =
    let mutable i = 0
    let mutable freeIdx = -1
    while i < iocpCount && freeIdx < 0 do
        if not iocps.[i].Active then freeIdx <- i
        i <- i + 1
    if freeIdx >= 0 then freeIdx
    else
        if iocpCount = iocps.Length then
            let old = iocps.Length
            iocps <- Array.init (old * 2) (fun idx -> if idx < old then iocps.[idx] else mkEmptyIocp ())
        let idx = iocpCount
        iocpCount <- iocpCount + 1
        idx

let private onIocpZero (obj: NtObject) : unit =
    match obj with
    | IocpObj id ->
        palLockEnter ()
        if id >= 0 && id < iocpCount then
            let p = iocps.[id]
            p.Active <- false
            p.Queue <- [||]
            p.Count <- 0
            match p.FutexBuf with Some b -> release b | None -> ()
            p.FutexBuf <- None
            let mutable i = 0
            while i < iocpAssocCount do
                if iocpAssocs.[i].Active && iocpAssocs.[i].IocpId = id then
                    iocpAssocs.[i].Active <- false
                i <- i + 1
        palLockExit ()
    | _ -> ()

let private enqueueIocpPacketLocked (p: IocpEntry) (pkt: IocpPacket) : unit =
    if p.Count = p.Queue.Length then
        let newCap = max 16 (p.Queue.Length * 2)
        let next = Array.init newCap (fun _ -> { BytesTransferred = 0L; CompletionKey = 0L; OverlappedPtr = 0L })
        let mutable i = 0
        while i < p.Count do
            next.[i] <- p.Queue.[(p.Head + i) % p.Queue.Length]
            i <- i + 1
        p.Queue <- next
        p.Head <- 0
        p.Tail <- p.Count
    p.Queue.[p.Tail] <- pkt
    p.Tail <- (p.Tail + 1) % p.Queue.Length
    p.Count <- p.Count + 1
    match p.FutexBuf with
    | Some fb ->
        let seqAddr = addr fb
        ptrWrite32 seqAddr (ptrRead32 seqAddr + 1)
    | None -> ()

let private dequeueIocpPacketLocked (p: IocpEntry) : IocpPacket =
    let pkt = p.Queue.[p.Head]
    p.Head <- (p.Head + 1) % p.Queue.Length
    p.Count <- p.Count - 1
    pkt

let rec createIoCompletionPort
    (fileHandle: int64)
    (existingCompletionPort: int64)
    (completionKey: int64)
    (numberOfConcurrentThreads: int64) : int64 =
    let isInvalidFile = fileHandle = -1L || fileHandle = 0xFFFFFFFFL
    if existingCompletionPort <> 0L then
        if isInvalidFile then
            setLastError ErrorInvalidParameter
            0L
        else
            match tryResolveObject existingCompletionPort with
            | Some (IocpObj id) ->
                palLockEnter ()
                let ok = id >= 0 && id < iocpCount && iocps.[id].Active
                if ok then
                    let mutable slot = -1
                    let mutable i = 0
                    while i < iocpAssocCount && slot < 0 do
                        if not iocpAssocs.[i].Active || iocpAssocs.[i].FileHandle = fileHandle then slot <- i
                        i <- i + 1
                    if slot < 0 then
                        if iocpAssocCount = iocpAssocs.Length then
                            let old = iocpAssocs.Length
                            iocpAssocs <- Array.init (old * 2) (fun idx ->
                                if idx < old then iocpAssocs.[idx] else { Active = false; FileHandle = 0L; IocpId = -1; CompletionKey = 0L })
                        slot <- iocpAssocCount
                        iocpAssocCount <- iocpAssocCount + 1
                    iocpAssocs.[slot].Active <- true
                    iocpAssocs.[slot].FileHandle <- fileHandle
                    iocpAssocs.[slot].IocpId <- id
                    iocpAssocs.[slot].CompletionKey <- completionKey
                palLockExit ()
                if ok then existingCompletionPort
                else
                    setLastError ErrorInvalidHandle
                    0L
            | _ ->
                setLastError ErrorInvalidHandle
                0L
    else
        match allocRaw 64L with
        | None ->
            setLastError ErrorNotEnoughMemory
            0L
        | Some fb ->
            palLockEnter ()
            let id = allocIocpLocked ()
            let p = iocps.[id]
            p.Active <- true
            p.MaxConcurrent <- if numberOfConcurrentThreads > 0L then int numberOfConcurrentThreads else 4
            p.ActiveWorkers <- 0
            p.Queue <- Array.init 16 (fun _ -> { BytesTransferred = 0L; CompletionKey = 0L; OverlappedPtr = 0L })
            p.Head <- 0
            p.Tail <- 0
            p.Count <- 0
            p.FutexBuf <- Some fb
            palLockExit ()
            let portHandle = createHandle (IocpObj id) GenericAll false None (Some onIocpZero)
            if not isInvalidFile then
                let _ = createIoCompletionPort fileHandle portHandle completionKey numberOfConcurrentThreads
                ()
            portHandle

let postQueuedCompletionStatus
    (completionPort: int64)
    (dwNumberOfBytesTransferred: int64)
    (dwCompletionKey: int64)
    (lpOverlapped: int64) : int64 =
    match tryResolveObject completionPort with
    | Some (IocpObj id) ->
        palLockEnter ()
        let mutable ok = false
        let mutable wakeAddr = 0L
        if id >= 0 && id < iocpCount && iocps.[id].Active then
            let p = iocps.[id]
            enqueueIocpPacketLocked p
                { BytesTransferred = dwNumberOfBytesTransferred
                  CompletionKey = dwCompletionKey
                  OverlappedPtr = lpOverlapped }
            match p.FutexBuf with
            | Some fb -> wakeAddr <- addr fb
            | None -> ()
            ok <- true
        palLockExit ()
        if wakeAddr <> 0L then
            let _ = palFutexWake wakeAddr 1
            ()
        if ok then 1L
        else
            setLastError ErrorInvalidHandle
            0L
    | _ ->
        setLastError ErrorInvalidHandle
        0L

/// Internal bridge used by `NtFileDirect` when an overlapped I/O completes on a file
/// associated with an IOCP handle.
let postFileIoCompletion (fileHandle: int64) (bytesTransferred: int64) (overlappedPtr: int64) : bool =
    palLockEnter ()
    let mutable foundIocp = -1
    let mutable key = 0L
    let mutable i = 0
    while i < iocpAssocCount && foundIocp < 0 do
        if iocpAssocs.[i].Active && iocpAssocs.[i].FileHandle = fileHandle then
            foundIocp <- iocpAssocs.[i].IocpId
            key <- iocpAssocs.[i].CompletionKey
        i <- i + 1
    let mutable wakeAddr = 0L
    let ok =
        if foundIocp >= 0 && foundIocp < iocpCount && iocps.[foundIocp].Active then
            let p = iocps.[foundIocp]
            enqueueIocpPacketLocked p
                { BytesTransferred = bytesTransferred
                  CompletionKey = key
                  OverlappedPtr = overlappedPtr }
            match p.FutexBuf with Some fb -> wakeAddr <- addr fb | None -> ()
            true
        else false
    palLockExit ()
    if wakeAddr <> 0L then let _ = palFutexWake wakeAddr 1 in ()
    ok

let getQueuedCompletionStatus
    (completionPort: int64)
    (lpNumberOfBytesOut: int64)
    (lpCompletionKeyOut: int64)
    (lpOverlappedOut: int64)
    (dwMilliseconds: int64) : int64 =
    if lpNumberOfBytesOut = 0L || lpCompletionKeyOut = 0L || lpOverlappedOut = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match tryResolveObject completionPort with
        | Some (IocpObj id) ->
            let infinite = (dwMilliseconds &&& 0xFFFFFFFFL) = InfiniteTimeout
            let startMs = palGetTickMs ()
            let deadlineMs = if infinite then 0x7FFFFFFFFFFFFFFFL else startMs + (dwMilliseconds &&& 0xFFFFFFFFL)
            let mutable doneWait = false
            let mutable ok = 0L
            while not doneWait do
                palLockEnter ()
                if id < 0 || id >= iocpCount || not iocps.[id].Active then
                    palLockExit ()
                    setLastError ErrorInvalidHandle
                    doneWait <- true
                else
                    let p = iocps.[id]
                    if p.Count > 0 then
                        let pkt = dequeueIocpPacketLocked p
                        palLockExit ()
                        ptrWrite32 lpNumberOfBytesOut (int pkt.BytesTransferred)
                        ptrWrite64 lpCompletionKeyOut pkt.CompletionKey
                        ptrWrite64 lpOverlappedOut pkt.OverlappedPtr
                        ok <- 1L
                        doneWait <- true
                    else
                        let seqAddr = match p.FutexBuf with Some fb -> addr fb | None -> 0L
                        let seq = if seqAddr <> 0L then ptrRead32 seqAddr else 0
                        let nowMs = palGetTickMs ()
                        let remMs = if infinite then InfiniteTimeout else max 0L (deadlineMs - nowMs)
                        palLockExit ()
                        if not infinite && remMs <= 0L then
                            ptrWrite64 lpOverlappedOut 0L
                            setLastError ErrorTimeout
                            doneWait <- true
                        elif seqAddr <> 0L then
                            let _ = palFutexWait seqAddr seq remMs
                            ()
                        else
                            palSleepMs 1L
            ok
        | _ ->
            setLastError ErrorInvalidHandle
            0L

/// `GetQueuedCompletionStatusEx(CompletionPort, lpCompletionPortEntries, ulCount, ulNumEntriesRemoved, dwMilliseconds, fAlertable) -> BOOL`.
/// OVERLAPPED_ENTRY (32 bytes): +0 CompletionKey(8), +8 Overlapped(8), +16 Internal(8), +24 BytesTransferred(4).
let getQueuedCompletionStatusEx
    (completionPort: int64)
    (entriesPtr: int64)
    (ulCount: int64)
    (ulNumRemovedOut: int64)
    (dwMilliseconds: int64)
    (fAlertable: int64) : int64 =
    let maxEntries = int ulCount
    if entriesPtr = 0L || maxEntries <= 0 || ulNumRemovedOut = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match tryResolveObject completionPort with
        | Some (IocpObj id) ->
            let curTid = palGetCurrentTid ()
            let alertable = fAlertable <> 0L
            let infinite = (dwMilliseconds &&& 0xFFFFFFFFL) = InfiniteTimeout
            let startMs = palGetTickMs ()
            let deadlineMs = if infinite then 0x7FFFFFFFFFFFFFFFL else startMs + (dwMilliseconds &&& 0xFFFFFFFFL)
            let mutable doneWait = false
            let mutable ok = 0L
            while not doneWait do
                palLockEnter ()
                if alertable then
                    let apcs, apcCnt = drainThreadApcsLocked curTid
                    if apcCnt > 0 then
                        palLockExit ()
                        runApcs apcs apcCnt
                        ptrWrite32 ulNumRemovedOut 0
                        setLastError (int WaitIoCompletion)
                        ok <- 0L
                        doneWait <- true
                if not doneWait then
                    if id < 0 || id >= iocpCount || not iocps.[id].Active then
                        palLockExit ()
                        setLastError ErrorInvalidHandle
                        doneWait <- true
                    else
                        let p = iocps.[id]
                        if p.Count > 0 then
                            let take = min maxEntries p.Count
                            let mutable k = 0
                            while k < take do
                                let pkt = dequeueIocpPacketLocked p
                                let eAddr = entriesPtr + int64 (k * 32)
                                ptrWrite64 (eAddr + 0L) pkt.CompletionKey
                                ptrWrite64 (eAddr + 8L) pkt.OverlappedPtr
                                ptrWrite64 (eAddr + 16L) 0L
                                ptrWrite32 (eAddr + 24L) (int pkt.BytesTransferred)
                                ptrWrite32 (eAddr + 28L) 0
                                k <- k + 1
                            palLockExit ()
                            ptrWrite32 ulNumRemovedOut take
                            ok <- 1L
                            doneWait <- true
                        else
                            let seqAddr = match p.FutexBuf with Some fb -> addr fb | None -> 0L
                            let seq = if seqAddr <> 0L then ptrRead32 seqAddr else 0
                            let nowMs = palGetTickMs ()
                            let remMs = if infinite then InfiniteTimeout else max 0L (deadlineMs - nowMs)
                            palLockExit ()
                            if not infinite && remMs <= 0L then
                                ptrWrite32 ulNumRemovedOut 0
                                setLastError ErrorTimeout
                                doneWait <- true
                            elif seqAddr <> 0L then
                                let _ = palFutexWait seqAddr seq remMs
                                ()
                            else
                                palSleepMs 1L
            ok
        | _ ->
            setLastError ErrorInvalidHandle
            0L

// ============================================================================
// Thread Lifecycle: CreateThread, ExitThread, GetCurrentThread*, Sleep*, Yield
// ============================================================================

/// Mark a thread terminated, abandon any mutexes it still owns (signaling them with
/// WAIT_ABANDONED semantics!), run FLS exit callbacks, and wake any WaitFor* waiters.
let exitThreadForTid (tid: int64) (dwExitCode: int64) : unit =
    palLockEnter ()
    let idx = ensureThreadForTidLocked tid
    let te = threads.[idx]
    te.Terminated <- true
    te.ExitCode <- dwExitCode

    // Abandon any mutexes currently owned by this exiting thread!
    let mutable m = 0
    while m < mutexCount do
        if mutexes.[m].Active && mutexes.[m].OwnerTid = tid then
            mutexes.[m].OwnerTid <- 0L
            mutexes.[m].Recursion <- 0
            mutexes.[m].Abandoned <- true
        m <- m + 1

    // Collect FLS callbacks to run outside lock
    let flsCbs = Array.zeroCreate<int64> FlsMaxSlots
    let flsVals = Array.zeroCreate<int64> FlsMaxSlots
    let mutable flsN = 0
    let mutable f = 0
    while f < FlsMaxSlots do
        if flsAllocated.[f] && flsCallbacks.[f] <> 0L && te.FlsValues.Length > f && te.FlsValues.[f] <> 0L then
            flsCbs.[flsN] <- flsCallbacks.[f]
            flsVals.[flsN] <- te.FlsValues.[f]
            te.FlsValues.[f] <- 0L
            flsN <- flsN + 1
        f <- f + 1

    bumpDispatcherEpochLocked ()
    palLockExit ()

    let mutable k = 0
    while k < flsN do
        let _ = callRaw1 flsCbs.[k] flsVals.[k]
        k <- k + 1
    wakeDispatcherWaiters ()

let exitThread (dwExitCode: int64) : unit =
    let tid = palGetCurrentTid ()
    exitThreadForTid tid dwExitCode
    if getBackendKind () = PalBackendKind.RbtNativeBackend then
        let _ = rbtSyscall SysThreadCtl ThreadCtlExitThread dwExitCode 0L 0L 0L
        ()

let createThread
    (_lpThreadAttributes: int64)
    (dwStackSize: int64)
    (lpStartAddress: int64)
    (lpParameter: int64)
    (_dwCreationFlags: int64)
    (lpThreadIdOut: int64) : int64 =
    if lpStartAddress = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let osHandle, osTid = palSpawnOsThread lpStartAddress lpParameter dwStackSize
        if osHandle = 0L && osTid = 0L then
            setLastError ErrorNotEnoughMemory
            0L
        else
            palLockEnter ()
            let idx = ensureThreadForTidLocked osTid
            threads.[idx].OsHandle <- osHandle
            palLockExit ()
            if lpThreadIdOut <> 0L then ptrWrite32 lpThreadIdOut (int osTid)
            createHandle (ThreadObj idx) ThreadAllAccess false None None

/// Mark a thread handle as terminated with `exitCode` (helper for Wine/FSI tests where OS
/// thread returns directly to OS trampoline rather than calling our ExitThread).
let notifyThreadExited (hThread: int64) (exitCode: int64) : int64 =
    match tryResolveObject hThread with
    | Some (ThreadObj idx) ->
        palLockEnter ()
        let tid = if idx >= 0 && idx < threadCount && threads.[idx].Active then threads.[idx].Tid else 0L
        palLockExit ()
        if tid <> 0L then
            exitThreadForTid tid exitCode
            1L
        else 0L
    | _ -> 0L

let getCurrentThreadId () : int64 = palGetCurrentTid ()
let getCurrentThread () : int64 = CurrentThreadPseudo

let getExitCodeThread (hThread: int64) (lpExitCodeOut: int64) : int64 =
    if lpExitCodeOut = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match tryResolveObject hThread with
        | Some (ThreadObj idx) ->
            palLockEnter ()
            let ok = idx >= 0 && idx < threadCount && threads.[idx].Active
            if ok then
                let code = if threads.[idx].Terminated then threads.[idx].ExitCode else StillActive
                ptrWrite32 lpExitCodeOut (int code)
            palLockExit ()
            if ok then 1L
            else
                setLastError ErrorInvalidHandle
                0L
        | _ ->
            setLastError ErrorInvalidHandle
            0L

let switchToThread () : int64 =
    if palYield () then 1L else 0L

let sleepEx (dwMilliseconds: int64) (bAlertable: int64) : int64 =
    let curTid = palGetCurrentTid ()
    if bAlertable <> 0L then
        palLockEnter ()
        let apcs, apcCnt = drainThreadApcsLocked curTid
        palLockExit ()
        if apcCnt > 0 then
            runApcs apcs apcCnt
            WaitIoCompletion
        else
            if dwMilliseconds > 0L then palSleepMs dwMilliseconds
            0L
    else
        if dwMilliseconds > 0L then palSleepMs dwMilliseconds
        0L

let sleep (dwMilliseconds: int64) : unit =
    let _ = sleepEx dwMilliseconds 0L
    ()

let getLastErrorWin32 () : int64 = int64 (getLastError ())
let setLastErrorWin32 (err: int64) : unit = setLastError (int err)

let resetForTests () : unit =
    palLockEnter ()
    let mutable t = 0
    while t < threadCount do
        match threads.[t].TebBuf with Some b -> release b | None -> ()
        match threads.[t].TlsExpBuf with Some b -> release b | None -> ()
        threads.[t] <- mkEmptyThread ()
        t <- t + 1
    threadCount <- 0
    let mutable i = 0
    while i < TlsTotalSlots do tlsAllocated.[i] <- false; i <- i + 1
    let mutable f = 0
    while f < FlsMaxSlots do flsAllocated.[f] <- false; flsCallbacks.[f] <- 0L; f <- f + 1
    eventCount <- 0
    mutexCount <- 0
    semaphoreCount <- 0
    timerCount <- 0
    let mutable p = 0
    while p < iocpCount do
        match iocps.[p].FutexBuf with Some b -> release b | None -> ()
        iocps.[p] <- mkEmptyIocp ()
        p <- p + 1
    iocpCount <- 0
    iocpAssocCount <- 0
    initOnceCtxCount <- 0
    match syncSharedBuf with Some b -> release b | None -> ()
    syncSharedBuf <- None
    dispEpochAddr <- 0L
    pebBaseAddr <- 0L
    palLockExit ()
    initSyncSubsystem ()
