/// Unified Win64 PE-boundary ABI exports (`rbt_nt_*`) for Wave 3 Pure-F# NT Core.
///
/// Links cleanly with `EnvBuf.fs`, `NtPal.fs`, `NtHandleTable.fs`, `NtVad.fs`,
/// `NtSync.fs`, `NtSehPe.fs`, and `NtFileDirect.fs` into ONE canonical shared-`.text`
/// Win64 PE DLL (`rbt_nt_wave3.dll`) via pinned `rbtc`.
module NtExports

open System.Runtime.InteropServices
open EnvironmentBuffers
open NtPal
open NtHandleTable
open NtVad
open NtSync
open NtSehPe
open NtFileDirect

// ============================================================================
// Runtime Initialization, PAL Control & Diagnostics
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_init")>]
let expWave3Init () : int64 =
    initSyncSubsystem ()
    initFileSubsystem ()
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_reset")>]
let expWave3Reset () : int64 =
    NtFileDirect.resetForTests ()
    NtSehPe.resetForTests ()
    NtSync.resetForTests ()
    NtVad.resetForTests ()
    NtHandleTable.resetForTests ()
    let _ = collectAndDrain ()
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_bind_rbt_backend")>]
let expBindRbtBackend (syscallFn: int64) (fileWireFn: int64) : int64 =
    bindRbtNativeBackend syscallFn fileWireFn
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_envbuf_stats")>]
let expEnvBufStats (doCollect: int64) (outBuf: int64) : int64 =
    if doCollect <> 0L then let _ = collectAndDrain () in ()
    if outBuf = 0L then -1L
    else
        let st = stats ()
        ptrWrite64 (outBuf + 0L) (int64 st.LiveBuffers)
        ptrWrite64 (outBuf + 8L) st.LiveBytes
        ptrWrite64 (outBuf + 16L) st.PeakBytes
        ptrWrite64 (outBuf + 24L) st.TotalAllocs
        ptrWrite64 (outBuf + 32L) st.TotalFrees
        ptrWrite64 (outBuf + 40L) st.ExplicitReleases
        ptrWrite64 (outBuf + 48L) st.CleanerFires
        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_get_diag_counts")>]
let expGetDiagCounts (outBuf: int64) : int64 =
    if outBuf = 0L then -1L
    else
        ptrWrite64 (outBuf + 0L) (getWxDenialCount ())
        ptrWrite64 (outBuf + 8L) (getGuardFaultCount ())
        ptrWrite64 (outBuf + 16L) (getStackAutoCommitCount ())
        ptrWrite64 (outBuf + 24L) (getCapDenialCount ())
        ptrWrite64 (outBuf + 32L) (getBulkBytesStaged ())
        ptrWrite64 (outBuf + 40L) (getRbtSyscallCount ())
        ptrWrite64 (outBuf + 48L) (int64 (getLiveHandleCount ()))
        ptrWrite64 (outBuf + 56L) (int64 (getLiveObjectCount ()))
        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_set_low_va_mode")>]
let expSetLowVaMode (enabled: int64) : int64 =
    setLowVaAllocatorMode (enabled <> 0L)
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_handle_page_fault")>]
let expHandlePageFault (faultAddr: int64) (isWrite: int64) : int64 =
    handlePageFault faultAddr (isWrite <> 0L)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_alloc_thread_stack")>]
let expAllocThreadStack (reserveBytes: int64) (commitBytes: int64) (outTriple: int64) : int64 =
    match allocateThreadStack reserveBytes commitBytes with
    | None -> 0L
    | Some (sBase, sLimit, regBase) ->
        bindCurrentThreadStack sBase sLimit regBase
        if outTriple <> 0L then
            ptrWrite64 (outTriple + 0L) sBase
            ptrWrite64 (outTriple + 8L) sLimit
            ptrWrite64 (outTriple + 16L) regBase
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_get_teb")>]
let expGetTeb () : int64 = getCurrentTebAddress ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_register_pe_module")>]
let expRegisterPeModule (imageBase: int64) (nameUtf16: int64) (fullPathUtf16: int64) : int64 =
    let n = readUtf16Codes nameUtf16 256
    let p = readUtf16Codes fullPathUtf16 512
    registerExistingPeModule imageBase n p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_load_pe_from_memory")>]
let expLoadPeFromMemory (rawAddr: int64) (rawSize: int64) (nameUtf16: int64) (flags: int64) (statusOut: int64) : int64 =
    let n = readUtf16Codes nameUtf16 256
    let h, st = loadPeImageFromMemory rawAddr rawSize n n flags
    if statusOut <> 0L then ptrWrite64 statusOut st
    h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_grant_vfs_root")>]
let expGrantVfsRoot (rootUtf16: int64) (capId: int64) (rights: int64) : int64 =
    let codes = readUtf16Codes rootUtf16 512
    if codes.Length = 0 then 0L
    elif grantVfsRootCapabilityCodes codes capId rights then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_set_cwd")>]
let expSetCwd (cwdUtf16: int64) : int64 =
    let codes = readUtf16Codes cwdUtf16 512
    if codes.Length = 0 then 0L
    elif setCurrentDirectoryCodes codes then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_seed_vfs_file")>]
let expSeedVfsFile (pathUtf16: int64) (srcAddr: int64) (len: int64) : int64 =
    let codes = readUtf16Codes pathUtf16 512
    if codes.Length = 0 then 0L
    elif seedVfsFileFromRawCodes codes srcAddr len then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_notify_thread_exited")>]
let expNotifyThreadExited (hThread: int64) (exitCode: int64) : int64 =
    notifyThreadExited hThread exitCode

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_get_handle_refcount")>]
let expGetHandleRefCount (h: int64) : int64 = int64 (getObjectRefCount h)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_get_module_sxs_count")>]
let expGetModuleSxsCount (hMod: int64) : int64 = int64 (getModuleSxsDeps hMod).Length

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wave3_get_module_tls_cb_count")>]
let expGetModuleTlsCbCount (hMod: int64) : int64 = int64 (getModuleTlsCallbackCount hMod)

// ============================================================================
// Module 1 Exports: NtHandleTable
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtClose")>]
let expNtClose (h: int64) : int64 = ntClose h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseHandle")>]
let expCloseHandle (h: int64) : int64 = closeHandle h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtDuplicateObject")>]
let expNtDuplicateObject (sp: int64) (sh: int64) (tp: int64) (th: int64) (acc: int64) (attr: int64) (opt: int64) : int64 =
    ntDuplicateObject sp sh tp th acc attr opt

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DuplicateHandle")>]
let expDuplicateHandle (sp: int64) (sh: int64) (tp: int64) (th: int64) (acc: int64) (inh: int64) (opt: int64) : int64 =
    duplicateHandle sp sh tp th acc inh opt

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetHandleInformation")>]
let expGetHandleInfo (h: int64) (flagsOut: int64) : int64 = getHandleInformation h flagsOut

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetHandleInformation")>]
let expSetHandleInfo (h: int64) (mask: int64) (flags: int64) : int64 = setHandleInformation h mask flags

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CompareObjectHandles")>]
let expCompareObjectHandles (h1: int64) (h2: int64) : int64 = compareObjectHandles h1 h2

// ============================================================================
// Module 2 Exports: NtVad
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtAllocateVirtualMemory")>]
let expNtAllocateVirtualMemory (proc: int64) (basePtr: int64) (zeroBits: int64) (sizePtr: int64) (allocType: int64) (prot: int64) : int64 =
    ntAllocateVirtualMemory proc basePtr zeroBits sizePtr allocType prot

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtFreeVirtualMemory")>]
let expNtFreeVirtualMemory (proc: int64) (basePtr: int64) (sizePtr: int64) (freeType: int64) : int64 =
    ntFreeVirtualMemory proc basePtr sizePtr freeType

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtProtectVirtualMemory")>]
let expNtProtectVirtualMemory (proc: int64) (basePtr: int64) (sizePtr: int64) (newProt: int64) (oldProt: int64) : int64 =
    ntProtectVirtualMemory proc basePtr sizePtr newProt oldProt

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtQueryVirtualMemory")>]
let expNtQueryVirtualMemory (proc: int64) (baseAddr: int64) (infoCls: int64) (buf: int64) (len: int64) (retLen: int64) : int64 =
    ntQueryVirtualMemory proc baseAddr infoCls buf len retLen

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VirtualAlloc")>]
let expVirtualAlloc (addr: int64) (size: int64) (allocType: int64) (prot: int64) : int64 =
    virtualAlloc addr size allocType prot

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VirtualAllocEx")>]
let expVirtualAllocEx (proc: int64) (addr: int64) (size: int64) (allocType: int64) (prot: int64) : int64 =
    virtualAllocEx proc addr size allocType prot

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VirtualFree")>]
let expVirtualFree (addr: int64) (size: int64) (freeType: int64) : int64 =
    virtualFree addr size freeType

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VirtualProtect")>]
let expVirtualProtect (addr: int64) (size: int64) (newProt: int64) (oldProt: int64) : int64 =
    virtualProtect addr size newProt oldProt

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VirtualQuery")>]
let expVirtualQuery (addr: int64) (buf: int64) (len: int64) : int64 =
    virtualQuery addr buf len

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtCreateSection")>]
let expNtCreateSection (hOut: int64) (acc: int64) (oa: int64) (maxSz: int64) (prot: int64) (attrs: int64) (fh: int64) : int64 =
    ntCreateSection hOut acc oa maxSz prot attrs fh

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtMapViewOfSection")>]
let expNtMapViewOfSection (sh: int64) (ph: int64) (bPtr: int64) (zb: int64) (cs: int64) (offPtr: int64) (vsPtr: int64) (inh: int64) (at: int64) (prot: int64) : int64 =
    ntMapViewOfSection sh ph bPtr zb cs offPtr vsPtr inh at prot

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtUnmapViewOfSection")>]
let expNtUnmapViewOfSection (ph: int64) (baseAddr: int64) : int64 =
    ntUnmapViewOfSection ph baseAddr

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateFileMappingW")>]
let expCreateFileMappingW (fh: int64) (attr: int64) (prot: int64) (hi: int64) (lo: int64) (name: int64) : int64 =
    createFileMappingW fh attr prot hi lo name

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MapViewOfFile")>]
let expMapViewOfFile (hm: int64) (acc: int64) (hi: int64) (lo: int64) (bytes: int64) : int64 =
    mapViewOfFile hm acc hi lo bytes

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MapViewOfFileEx")>]
let expMapViewOfFileEx (hm: int64) (acc: int64) (hi: int64) (lo: int64) (bytes: int64) (baseAddr: int64) : int64 =
    mapViewOfFileEx hm acc hi lo bytes baseAddr

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_UnmapViewOfFile")>]
let expUnmapViewOfFile (baseAddr: int64) : int64 = unmapViewOfFile baseAddr

// ============================================================================
// Module 3 Exports: NtSync
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetLastError")>]
let expGetLastError () : int64 = getLastErrorWin32 ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetLastError")>]
let expSetLastError (err: int64) : unit = setLastErrorWin32 err

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TlsAlloc")>]
let expTlsAlloc () : int64 = tlsAlloc ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TlsFree")>]
let expTlsFree (idx: int64) : int64 = tlsFree idx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TlsGetValue")>]
let expTlsGetValue (idx: int64) : int64 = tlsGetValue idx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TlsSetValue")>]
let expTlsSetValue (idx: int64) (v: int64) : int64 = tlsSetValue idx v

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FlsAlloc")>]
let expFlsAlloc (cb: int64) : int64 = flsAlloc cb

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FlsFree")>]
let expFlsFree (idx: int64) : int64 = flsFree idx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FlsGetValue")>]
let expFlsGetValue (idx: int64) : int64 = flsGetValue idx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FlsSetValue")>]
let expFlsSetValue (idx: int64) (v: int64) : int64 = flsSetValue idx v

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitializeSRWLock")>]
let expInitSrw (p: int64) : unit = initializeSRWLock p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AcquireSRWLockExclusive")>]
let expAcqSrwExcl (p: int64) : unit = acquireSRWLockExclusive p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TryAcquireSRWLockExclusive")>]
let expTryAcqSrwExcl (p: int64) : int64 = tryAcquireSRWLockExclusive p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReleaseSRWLockExclusive")>]
let expRelSrwExcl (p: int64) : unit = releaseSRWLockExclusive p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AcquireSRWLockShared")>]
let expAcqSrwShr (p: int64) : unit = acquireSRWLockShared p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TryAcquireSRWLockShared")>]
let expTryAcqSrwShr (p: int64) : int64 = tryAcquireSRWLockShared p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReleaseSRWLockShared")>]
let expRelSrwShr (p: int64) : unit = releaseSRWLockShared p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitializeCriticalSection")>]
let expInitCS (p: int64) : unit = initializeCriticalSection p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitializeCriticalSectionAndSpinCount")>]
let expInitCSSpin (p: int64) (spin: int64) : int64 = initializeCriticalSectionAndSpinCount p spin

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitializeCriticalSectionEx")>]
let expInitCSEx (p: int64) (spin: int64) (flags: int64) : int64 = initializeCriticalSectionEx p spin flags

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnterCriticalSection")>]
let expEnterCS (p: int64) : unit = enterCriticalSection p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TryEnterCriticalSection")>]
let expTryEnterCS (p: int64) : int64 = tryEnterCriticalSection p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LeaveCriticalSection")>]
let expLeaveCS (p: int64) : unit = leaveCriticalSection p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeleteCriticalSection")>]
let expDeleteCS (p: int64) : unit = deleteCriticalSection p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitializeConditionVariable")>]
let expInitCV (p: int64) : unit = initializeConditionVariable p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SleepConditionVariableCS")>]
let expSleepCVCS (cv: int64) (cs: int64) (ms: int64) : int64 = sleepConditionVariableCS cv cs ms

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SleepConditionVariableSRW")>]
let expSleepCVSRW (cv: int64) (srw: int64) (ms: int64) (flags: int64) : int64 = sleepConditionVariableSRW cv srw ms flags

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WakeConditionVariable")>]
let expWakeCV (cv: int64) : unit = wakeConditionVariable cv

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WakeAllConditionVariable")>]
let expWakeAllCV (cv: int64) : unit = wakeAllConditionVariable cv

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitOnceInitialize")>]
let expInitOnceInit (p: int64) : unit = initOnceInitialize p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitOnceBeginInitialize")>]
let expInitOnceBegin (p: int64) (flags: int64) (pend: int64) (ctx: int64) : int64 = initOnceBeginInitialize p flags pend ctx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitOnceComplete")>]
let expInitOnceComplete (p: int64) (flags: int64) (ctx: int64) : int64 = initOnceComplete p flags ctx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitOnceExecuteOnce")>]
let expInitOnceExec (p: int64) (fn: int64) (param: int64) (ctx: int64) : int64 = initOnceExecuteOnce p fn param ctx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateEventW")>]
let expCreateEventW (sec: int64) (manual: int64) (init: int64) (name: int64) : int64 = createEventW sec manual init name

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateEventExW")>]
let expCreateEventExW (sec: int64) (name: int64) (flags: int64) (acc: int64) : int64 = createEventExW sec name flags acc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetEvent")>]
let expSetEvent (h: int64) : int64 = setEvent h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ResetEvent")>]
let expResetEvent (h: int64) : int64 = resetEvent h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PulseEvent")>]
let expPulseEvent (h: int64) : int64 = pulseEvent h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateMutexW")>]
let expCreateMutexW (sec: int64) (initOwner: int64) (name: int64) : int64 = createMutexW sec initOwner name

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateMutexExW")>]
let expCreateMutexExW (sec: int64) (name: int64) (flags: int64) (acc: int64) : int64 = createMutexExW sec name flags acc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReleaseMutex")>]
let expReleaseMutex (h: int64) : int64 = releaseMutex h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateSemaphoreW")>]
let expCreateSemaphoreW (sec: int64) (init: int64) (maxC: int64) (name: int64) : int64 = createSemaphoreW sec init maxC name

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateSemaphoreExW")>]
let expCreateSemaphoreExW (sec: int64) (init: int64) (maxC: int64) (name: int64) (flags: int64) (acc: int64) : int64 =
    createSemaphoreExW sec init maxC name flags acc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReleaseSemaphore")>]
let expReleaseSemaphore (h: int64) (rel: int64) (prev: int64) : int64 = releaseSemaphore h rel prev

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateWaitableTimerW")>]
let expCreateWaitableTimerW (sec: int64) (manual: int64) (name: int64) : int64 = createWaitableTimerW sec manual name

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateWaitableTimerExW")>]
let expCreateWaitableTimerExW (sec: int64) (name: int64) (flags: int64) (acc: int64) : int64 = createWaitableTimerExW sec name flags acc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWaitableTimer")>]
let expSetWaitableTimer (h: int64) (due: int64) (per: int64) (comp: int64) (arg: int64) (res: int64) : int64 =
    setWaitableTimer h due per comp arg res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CancelWaitableTimer")>]
let expCancelWaitableTimer (h: int64) : int64 = cancelWaitableTimer h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WaitForSingleObject")>]
let expWaitSingle (h: int64) (ms: int64) : int64 = waitForSingleObject h ms

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WaitForSingleObjectEx")>]
let expWaitSingleEx (h: int64) (ms: int64) (alert: int64) : int64 = waitForSingleObjectEx h ms alert

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WaitForMultipleObjects")>]
let expWaitMulti (n: int64) (hs: int64) (waitAll: int64) (ms: int64) : int64 = waitForMultipleObjects n hs waitAll ms

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WaitForMultipleObjectsEx")>]
let expWaitMultiEx (n: int64) (hs: int64) (waitAll: int64) (ms: int64) (alert: int64) : int64 =
    waitForMultipleObjectsEx n hs waitAll ms alert

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateIoCompletionPort")>]
let expCreateIocp (fh: int64) (existing: int64) (key: int64) (conc: int64) : int64 =
    createIoCompletionPort fh existing key conc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetQueuedCompletionStatus")>]
let expGetQueued (port: int64) (bytes: int64) (key: int64) (ov: int64) (ms: int64) : int64 =
    getQueuedCompletionStatus port bytes key ov ms

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetQueuedCompletionStatusEx")>]
let expGetQueuedEx (port: int64) (entries: int64) (cnt: int64) (rem: int64) (ms: int64) (alert: int64) : int64 =
    getQueuedCompletionStatusEx port entries cnt rem ms alert

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PostQueuedCompletionStatus")>]
let expPostQueued (port: int64) (bytes: int64) (key: int64) (ov: int64) : int64 =
    postQueuedCompletionStatus port bytes key ov

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateThread")>]
let expCreateThread (attr: int64) (stk: int64) (fn: int64) (param: int64) (flags: int64) (tidOut: int64) : int64 =
    createThread attr stk fn param flags tidOut

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExitThread")>]
let expExitThread (code: int64) : unit = exitThread code

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCurrentThreadId")>]
let expGetCurrentTid () : int64 = getCurrentThreadId ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCurrentThread")>]
let expGetCurrentThread () : int64 = getCurrentThread ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetExitCodeThread")>]
let expGetExitCodeThread (h: int64) (outCode: int64) : int64 = getExitCodeThread h outCode

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SwitchToThread")>]
let expSwitchToThread () : int64 = switchToThread ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_Sleep")>]
let expSleep (ms: int64) : unit = sleep ms

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SleepEx")>]
let expSleepEx (ms: int64) (alert: int64) : int64 = sleepEx ms alert

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueueUserAPC")>]
let expQueueUserApc (fn: int64) (hTh: int64) (data: int64) : int64 = queueUserAPC fn hTh data

// ============================================================================
// Module 4 Exports: NtSehPe
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LdrLoadDll")>]
let expLdrLoadDll (path: int64) (flags: int64) (ustr: int64) (outMod: int64) : int64 = ldrLoadDll path flags ustr outMod

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadLibraryExW")>]
let expLoadLibraryExW (name: int64) (hFile: int64) (flags: int64) : int64 = loadLibraryExW name hFile flags

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadLibraryW")>]
let expLoadLibraryW (name: int64) : int64 = loadLibraryW name

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadLibraryA")>]
let expLoadLibraryA (name: int64) : int64 = loadLibraryA name

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetModuleHandleExW")>]
let expGetModuleHandleExW (flags: int64) (name: int64) (outMod: int64) : int64 = getModuleHandleExW flags name outMod

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetModuleHandleW")>]
let expGetModuleHandleW (name: int64) : int64 = getModuleHandleW name

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetProcAddress")>]
let expGetProcAddress (hMod: int64) (name: int64) : int64 = getProcAddress hMod name

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeLibrary")>]
let expFreeLibrary (hMod: int64) : int64 = freeLibrary hMod

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetModuleFileNameW")>]
let expGetModuleFileNameW (hMod: int64) (buf: int64) (sz: int64) : int64 = getModuleFileNameW hMod buf sz

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlAddFunctionTable")>]
let expRtlAddFunctionTable (tbl: int64) (cnt: int64) (baseAddr: int64) : int64 = rtlAddFunctionTable tbl cnt baseAddr

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlDeleteFunctionTable")>]
let expRtlDeleteFunctionTable (tbl: int64) : int64 = rtlDeleteFunctionTable tbl

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlLookupFunctionEntry")>]
let expRtlLookupFunctionEntry (pc: int64) (baseOut: int64) (hist: int64) : int64 = rtlLookupFunctionEntry pc baseOut hist

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlAddVectoredExceptionHandler")>]
let expRtlAddVeh (first: int64) (fn: int64) : int64 = rtlAddVectoredExceptionHandler first fn

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlRemoveVectoredExceptionHandler")>]
let expRtlRemoveVeh (h: int64) : int64 = rtlRemoveVectoredExceptionHandler h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlVirtualUnwind")>]
let expRtlVirtualUnwind (ht: int64) (ib: int64) (pc: int64) (rf: int64) (ctx: int64) (hd: int64) (ef: int64) (cp: int64) : int64 =
    rtlVirtualUnwind ht ib pc rf ctx hd ef cp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlDispatchException")>]
let expRtlDispatchException (er: int64) (ctx: int64) : int64 = rtlDispatchException er ctx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlUnwindEx")>]
let expRtlUnwindEx (tf: int64) (tip: int64) (er: int64) (rv: int64) (ctx: int64) (ht: int64) : int64 =
    rtlUnwindEx tf tip er rv ctx ht

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RaiseException")>]
let expRaiseException (code: int64) (flags: int64) (nArgs: int64) (args: int64) : int64 =
    raiseException code flags nArgs args

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetUnhandledExceptionFilter")>]
let expSetUnhandledExceptionFilter (fn: int64) : int64 = setUnhandledExceptionFilter fn

// ============================================================================
// Module 5 Exports: NtFileDirect
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtCreateFile")>]
let expNtCreateFile (fhOut: int64) (acc: int64) (oa: int64) (iosb: int64) (allocSz: int64) (attrs: int64) (share: int64) (disp: int64) (opts: int64) (ea: int64) (eaLen: int64) : int64 =
    ntCreateFile fhOut acc oa iosb allocSz attrs share disp opts ea eaLen

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtReadFile")>]
let expNtReadFile (fh: int64) (ev: int64) (apc: int64) (apcCtx: int64) (iosb: int64) (buf: int64) (len: int64) (off: int64) (key: int64) : int64 =
    ntReadFile fh ev apc apcCtx iosb buf len off key

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtWriteFile")>]
let expNtWriteFile (fh: int64) (ev: int64) (apc: int64) (apcCtx: int64) (iosb: int64) (buf: int64) (len: int64) (off: int64) (key: int64) : int64 =
    ntWriteFile fh ev apc apcCtx iosb buf len off key

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtQueryInformationFile")>]
let expNtQueryInformationFile (fh: int64) (iosb: int64) (buf: int64) (len: int64) (cls: int64) : int64 =
    ntQueryInformationFile fh iosb buf len cls

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtSetInformationFile")>]
let expNtSetInformationFile (fh: int64) (iosb: int64) (buf: int64) (len: int64) (cls: int64) : int64 =
    ntSetInformationFile fh iosb buf len cls

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtQueryDirectoryFile")>]
let expNtQueryDirectoryFile (fh: int64) (ev: int64) (apc: int64) (apcCtx: int64) (iosb: int64) (buf: int64) (len: int64) (cls: int64) (single: int64) (name: int64) (restart: int64) : int64 =
    ntQueryDirectoryFile fh ev apc apcCtx iosb buf len cls single name restart

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtFlushBuffersFile")>]
let expNtFlushBuffersFile (fh: int64) (iosb: int64) : int64 = ntFlushBuffersFile fh iosb

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateFileW")>]
let expCreateFileW (name: int64) (acc: int64) (share: int64) (sec: int64) (disp: int64) (flags: int64) (tmpl: int64) : int64 =
    createFileW name acc share sec disp flags tmpl

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReadFile")>]
let expReadFile (fh: int64) (buf: int64) (nBytes: int64) (nRead: int64) (ov: int64) : int64 =
    readFile fh buf nBytes nRead ov

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WriteFile")>]
let expWriteFile (fh: int64) (buf: int64) (nBytes: int64) (nWritten: int64) (ov: int64) : int64 =
    writeFile fh buf nBytes nWritten ov

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetFilePointerEx")>]
let expSetFilePointerEx (fh: int64) (dist: int64) (newPtr: int64) (method_: int64) : int64 =
    setFilePointerEx fh dist newPtr method_

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileSizeEx")>]
let expGetFileSizeEx (fh: int64) (szOut: int64) : int64 = getFileSizeEx fh szOut

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileAttributesExW")>]
let expGetFileAttributesExW (name: int64) (lvl: int64) (info: int64) : int64 =
    getFileAttributesExW name lvl info

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FindFirstFileExW")>]
let expFindFirstFileExW (name: int64) (lvl: int64) (data: int64) (op: int64) (flt: int64) (flags: int64) : int64 =
    findFirstFileExW name lvl data op flt flags

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FindNextFileW")>]
let expFindNextFileW (h: int64) (data: int64) : int64 = findNextFileW h data

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FindClose")>]
let expFindClose (h: int64) : int64 = findClose h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDirectoryW")>]
let expCreateDirectoryW (path: int64) (sec: int64) : int64 = createDirectoryW path sec

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeleteFileW")>]
let expDeleteFileW (path: int64) : int64 = deleteFileW path

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MoveFileExW")>]
let expMoveFileExW (existing: int64) (newName: int64) (flags: int64) : int64 = moveFileExW existing newName flags

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetOverlappedResult")>]
let expGetOverlappedResult (fh: int64) (ov: int64) (bytesOut: int64) (bWait: int64) : int64 =
    getOverlappedResult fh ov bytesOut bWait
