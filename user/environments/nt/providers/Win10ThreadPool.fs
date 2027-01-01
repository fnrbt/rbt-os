/// Module 3: `WaitOnAddress` (Futex) + Windows Thread Pool + Modern Win10/11 Core APIs.
///
/// 100% pure F# (ZERO C production code):
///   - `WaitOnAddress` / `WakeByAddressSingle` / `WakeByAddressAll`: 1/2/4/8-byte atomic
///     address waits built directly on RBT-OS `0x64` futex (`NtPal.palFutexWait`/`Wake`)
///     using per-waiter off-heap `EnvBuf` futex slots — ZERO busy spinning!
///   - Windows Thread Pool API (`CreateThreadpool*`, `SubmitThreadpoolWork`,
///     `TrySubmitThreadpoolCallback`, `SetThreadpoolTimer`, `SetThreadpoolWait`,
///     Cleanup Groups): backed by real `NtSync` OS worker threads + futex-signaled queue!
///   - Modern Win10/11 Core APIs: `GetSystemTimePreciseAsFileTime`, `SetThreadDescription`,
///     `GetThreadDescription`, `GetLogicalProcessorInformationEx`,
///     `GetFileInformationByHandleEx`, `SetFileInformationByHandle`, `CopyFile2`,
///     `GetProcessMitigationPolicy`, `SetProcessMitigationPolicy` (strict W^X/DEP/ACG/CFG!).
module Win10ThreadPool

open EnvironmentBuffers
open NtPal
open NtHandleTable
open NtSync
open NtFileDirect
open Win10NetCrypto

// ============================================================================
// Native Callable & Function Pointer Intrinsics (RBT_NT) vs Host FSI
// ============================================================================

#if RBT_NT

type private CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

type private NativeCallableAttribute() =
    inherit System.Attribute()

[<CompilerIntrinsic("nativeFunctionPointer")>]
let private nativeFnPtr (fn: 'a) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:GetSystemTimeAsFileTime")>]
let private winGetSystemTimeAsFileTime (lpFileTime: int64) : unit = failwith "intrinsic"

#else
open System
#endif

// ============================================================================
// Constants (Exact Win64 SDK Values)
// ============================================================================

[<Literal>]
let SOk = 0L
[<Literal>]
let EInvalidArg = -2147024809L       // 0x80070057
[<Literal>]
let EHandle = -2147024890L           // 0x80070006
[<Literal>]
let EOutOfMemory = -2147024882L      // 0x8007000E
[<Literal>]
let EAccessDenied = -2147024891L     // 0x80070005

[<Literal>]
let DefaultFileTimeEpoch = 133801632000000000L

// Process Mitigation Policy enum values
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

// Logical Processor Relation enum values
[<Literal>]
let RelationProcessorCore = 0
[<Literal>]
let RelationNumaNode = 1
[<Literal>]
let RelationCache = 2
[<Literal>]
let RelationProcessorPackage = 3
[<Literal>]
let RelationGroup = 4
[<Literal>]
let RelationAll = 0xFFFF

// FILE_INFO_BY_HANDLE_CLASS values
[<Literal>]
let FileBasicInfoWin = 0
[<Literal>]
let FileStandardInfoWin = 1
[<Literal>]
let FileDispositionInfoWin = 4
[<Literal>]
let FileAllocationInfoWin = 5
[<Literal>]
let FileEndOfFileInfoWin = 6
[<Literal>]
let FileAttributeTagInfoWin = 9
[<Literal>]
let FileIdInfoWin = 18
[<Literal>]
let FileDispositionInfoExWin = 21

[<Literal>]
let CopyFileFailIfExists = 0x00000001L

[<Literal>]
let private MaxAddrWaiters = 128

// ============================================================================
// PART 1: `WaitOnAddress` / `WakeByAddressSingle` / `WakeByAddressAll` (Futex)
// ============================================================================

[<NoEquality; NoComparison>]
type private AddrWaiter = {
    mutable InUse: bool
    mutable TargetAddr: int64
    mutable Notified: bool
}

let private addrWaiters : AddrWaiter[] =
    Array.init MaxAddrWaiters (fun _ -> { InUse = false; TargetAddr = 0L; Notified = false })

let mutable private addrWaiterFutexBuf : BufRef option = None
let mutable private addrWaiterFutexBase = 0L

let private ensureAddrWaiterBufLocked () : unit =
    if addrWaiterFutexBase = 0L then
        match allocRaw (int64 (MaxAddrWaiters * 4)) with
        | Some b ->
            addrWaiterFutexBuf <- Some b
            addrWaiterFutexBase <- addr b
        | None -> ()

let private addrValuesEqual (address: int64) (compareAddr: int64) (size: int) : bool =
    match size with
    | 1 -> (ptrRead8 address &&& 0xFF) = (ptrRead8 compareAddr &&& 0xFF)
    | 2 -> (ptrRead16 address &&& 0xFFFF) = (ptrRead16 compareAddr &&& 0xFFFF)
    | 4 -> ptrRead32 address = ptrRead32 compareAddr
    | 8 -> ptrRead64 address = ptrRead64 compareAddr
    | _ -> false

/// `WaitOnAddress(Address, CompareAddress, AddressSize, dwMilliseconds) -> BOOL`.
/// Zero-spin per-waiter futex implementation (1, 2, 4, or 8 bytes).
let waitOnAddress (address: int64) (compareAddress: int64) (addressSize: int64) (dwMilliseconds: int64) : int64 =
    let sz = int addressSize
    if address = 0L || compareAddress = 0L || (sz <> 1 && sz <> 2 && sz <> 4 && sz <> 8) then
        setLastError ErrorInvalidParameter
        0L
    else
        let infinite = (dwMilliseconds &&& 0xFFFFFFFFL) = InfiniteTimeout
        let startMs = palGetTickMs ()
        let deadlineMs = if infinite then 0x7FFFFFFFFFFFFFFFL else startMs + (dwMilliseconds &&& 0xFFFFFFFFL)
        let mutable doneWait = false
        let mutable result = 0L

        while not doneWait do
            palLockEnter ()
            ensureAddrWaiterBufLocked ()
            if not (addrValuesEqual address compareAddress sz) then
                palLockExit ()
                result <- 1L
                doneWait <- true
            else
                let nowMs = palGetTickMs ()
                let remMs = if infinite then InfiniteTimeout else max 0L (deadlineMs - nowMs)
                if not infinite && remMs <= 0L then
                    palLockExit ()
                    setLastError ErrorTimeout
                    result <- 0L
                    doneWait <- true
                else
                    // Claim a dedicated per-waiter futex slot (zero thundering herd, zero missed wakes)
                    let mutable slot = -1
                    let mutable i = 0
                    while i < MaxAddrWaiters && slot < 0 do
                        if not addrWaiters.[i].InUse then slot <- i
                        i <- i + 1
                    if slot < 0 || addrWaiterFutexBase = 0L then
                        palLockExit ()
                        palSleepMs 1L
                    else
                        let w = addrWaiters.[slot]
                        w.InUse <- true
                        w.TargetAddr <- address
                        w.Notified <- false
                        let fWordAddr = addrWaiterFutexBase + int64 (slot * 4)
                        ptrWrite32 fWordAddr 0
                        cpuMfence ()
                        palLockExit ()

                        let _ = palFutexWait fWordAddr 0 remMs

                        palLockEnter ()
                        let wasNotified = w.Notified
                        w.InUse <- false
                        w.TargetAddr <- 0L
                        w.Notified <- false
                        let changed = not (addrValuesEqual address compareAddress sz)
                        palLockExit ()
                        if changed || wasNotified then
                            result <- 1L
                            doneWait <- true
        result

let wakeByAddressSingle (address: int64) : unit =
    if address <> 0L then
        palLockEnter ()
        let mutable wakeAddr = 0L
        let mutable i = 0
        while i < MaxAddrWaiters && wakeAddr = 0L do
            let w = addrWaiters.[i]
            if w.InUse && w.TargetAddr = address && not w.Notified && addrWaiterFutexBase <> 0L then
                w.Notified <- true
                wakeAddr <- addrWaiterFutexBase + int64 (i * 4)
                ptrWrite32 wakeAddr 1
                cpuMfence ()
            i <- i + 1
        palLockExit ()
        if wakeAddr <> 0L then
            let _ = palFutexWake wakeAddr 1
            ()

let wakeByAddressAll (address: int64) : unit =
    if address <> 0L then
        let toWake = Array.zeroCreate<int64> MaxAddrWaiters
        let mutable nWake = 0
        palLockEnter ()
        let mutable i = 0
        while i < MaxAddrWaiters do
            let w = addrWaiters.[i]
            if w.InUse && w.TargetAddr = address && not w.Notified && addrWaiterFutexBase <> 0L then
                w.Notified <- true
                let fAddr = addrWaiterFutexBase + int64 (i * 4)
                ptrWrite32 fAddr 1
                toWake.[nWake] <- fAddr
                nWake <- nWake + 1
            i <- i + 1
        if nWake > 0 then cpuMfence ()
        palLockExit ()
        let mutable k = 0
        while k < nWake do
            let _ = palFutexWake toWake.[k] 1
            k <- k + 1

// ============================================================================
// PART 2: Windows Thread Pool API (Worker Threads + Futex Work Queue)
// ============================================================================

[<Literal>]
let private TpPoolTag    = 0x5450504C00000000L
[<Literal>]
let private TpCgTag      = 0x5450434700000000L
[<Literal>]
let private TpWorkTag    = 0x5450574B00000000L
[<Literal>]
let private TpTimerTag   = 0x5450544D00000000L
[<Literal>]
let private TpWaitTag    = 0x5450575400000000L

let private encodeTp (tag: int64) (id: int) : int64 = tag ||| int64 (id + 1)
let private decodeTp (tag: int64) (h: int64) (limit: int) : int =
    if (h &&& 0xFFFFFFFF00000000L) <> tag then -1
    else
        let id = int (h &&& 0xFFFFFFFFL) - 1
        if id >= 0 && id < limit then id else -1

[<NoEquality; NoComparison>]
type private TpQueueItem = {
    IsSimple: bool
    WorkId: int
    Callback: int64
    Context: int64
}

[<NoEquality; NoComparison>]
type private TpPoolEntry = {
    mutable Active: bool
    mutable Closing: bool
    mutable MinThreads: int
    mutable MaxThreads: int
    mutable LiveWorkers: int
    mutable Queue: TpQueueItem[]
    mutable QHead: int
    mutable QTail: int
    mutable QCount: int
    mutable FutexBuf: BufRef option // +0 work/wake seq, +4 completion/shutdown seq
}

[<NoEquality; NoComparison>]
type private TpCleanupGroupEntry = {
    mutable Active: bool
}

[<NoEquality; NoComparison>]
type private TpWorkEntry = {
    mutable Active: bool
    mutable PoolId: int
    mutable CleanupGroupId: int
    mutable Callback: int64
    mutable Context: int64
    mutable PendingCount: int
    mutable ActiveCallbacks: int
}

[<NoEquality; NoComparison>]
type private TpTimerEntry = {
    mutable Active: bool
    mutable PoolId: int
    mutable CleanupGroupId: int
    mutable Callback: int64
    mutable Context: int64
    mutable Armed: bool
    mutable DueTimeMs: int64
    mutable PeriodMs: int64
    mutable ActiveCallbacks: int
}

[<NoEquality; NoComparison>]
type private TpWaitEntry = {
    mutable Active: bool
    mutable PoolId: int
    mutable CleanupGroupId: int
    mutable Callback: int64
    mutable Context: int64
    mutable Armed: bool
    mutable WaitHandle: int64
    mutable HasTimeout: bool
    mutable DeadlineMs: int64
    mutable ActiveCallbacks: int
}

let private mkEmptyPool () : TpPoolEntry =
    { Active = false; Closing = false; MinThreads = 1; MaxThreads = 4; LiveWorkers = 0
      Queue = [||]; QHead = 0; QTail = 0; QCount = 0; FutexBuf = None }

let private mkEmptyWork () : TpWorkEntry =
    { Active = false; PoolId = -1; CleanupGroupId = -1; Callback = 0L; Context = 0L; PendingCount = 0; ActiveCallbacks = 0 }

let private mkEmptyTimer () : TpTimerEntry =
    { Active = false; PoolId = -1; CleanupGroupId = -1; Callback = 0L; Context = 0L; Armed = false; DueTimeMs = 0L; PeriodMs = 0L; ActiveCallbacks = 0 }

let private mkEmptyWait () : TpWaitEntry =
    { Active = false; PoolId = -1; CleanupGroupId = -1; Callback = 0L; Context = 0L; Armed = false; WaitHandle = 0L; HasTimeout = false; DeadlineMs = 0L; ActiveCallbacks = 0 }

let mutable private tpPools : TpPoolEntry[] = Array.init 8 (fun _ -> mkEmptyPool ())
let mutable private tpPoolCount = 0
let mutable private defaultPoolId = -1

let mutable private tpCleanupGroups : TpCleanupGroupEntry[] = Array.init 8 (fun _ -> { Active = false })
let mutable private tpCgCount = 0

let mutable private tpWorks : TpWorkEntry[] = Array.init 32 (fun _ -> mkEmptyWork ())
let mutable private tpWorkCount = 0

let mutable private tpTimers : TpTimerEntry[] = Array.init 32 (fun _ -> mkEmptyTimer ())
let mutable private tpTimerCount = 0

let mutable private tpWaits : TpWaitEntry[] = Array.init 32 (fun _ -> mkEmptyWait ())
let mutable private tpWaitCount = 0

let private poolWakeAddrLocked (p: TpPoolEntry) : int64 =
    match p.FutexBuf with Some b -> addr b | None -> 0L

let private poolDoneAddrLocked (p: TpPoolEntry) : int64 =
    match p.FutexBuf with Some b -> addr b + 4L | None -> 0L

let private bumpPoolWakeLocked (p: TpPoolEntry) : int64 =
    let a = poolWakeAddrLocked p
    if a <> 0L then
        ptrWrite32 a (ptrRead32 a + 1)
        cpuMfence ()
    a

let private bumpPoolDoneLocked (p: TpPoolEntry) : int64 =
    let a = poolDoneAddrLocked p
    if a <> 0L then
        ptrWrite32 a (ptrRead32 a + 1)
        cpuMfence ()
    a

let private wakeFutexAll (a: int64) : unit =
    if a <> 0L then let _ = palFutexWake a 0x7FFFFFFF in ()

let private enqueuePoolItemLocked (p: TpPoolEntry) (item: TpQueueItem) : unit =
    if p.QCount = p.Queue.Length then
        let newCap = max 16 (p.Queue.Length * 2)
        let next = Array.init newCap (fun _ -> { IsSimple = false; WorkId = -1; Callback = 0L; Context = 0L })
        let mutable i = 0
        while i < p.QCount do
            next.[i] <- p.Queue.[(p.QHead + i) % p.Queue.Length]
            i <- i + 1
        p.Queue <- next
        p.QHead <- 0
        p.QTail <- p.QCount
    p.Queue.[p.QTail] <- item
    p.QTail <- (p.QTail + 1) % p.Queue.Length
    p.QCount <- p.QCount + 1

let private dequeuePoolItemLocked (p: TpPoolEntry) : TpQueueItem =
    let it = p.Queue.[p.QHead]
    p.QHead <- (p.QHead + 1) % p.Queue.Length
    p.QCount <- p.QCount - 1
    it

/// Real OS worker thread loop servicing Work items, Timers, and Wait objects for `poolId`!
#if RBT_NT
[<NativeCallable>]
#endif
let private tpWorkerProc (poolIdParam: int64) : int64 =
    let pid = int poolIdParam
    let mutable running = true
    while running do
        let mutable didWork = false

        // 1. Try dequeueing a Work / Simple callback
        let mutable workItem : TpQueueItem option = None
        palLockEnter ()
        if pid < 0 || pid >= tpPoolCount || not tpPools.[pid].Active then
            running <- false
            palLockExit ()
        else
            let p = tpPools.[pid]
            if p.QCount > 0 then
                let it = dequeuePoolItemLocked p
                if not it.IsSimple && it.WorkId >= 0 && it.WorkId < tpWorkCount && tpWorks.[it.WorkId].Active then
                    tpWorks.[it.WorkId].ActiveCallbacks <- tpWorks.[it.WorkId].ActiveCallbacks + 1
                workItem <- Some it
                palLockExit ()
            else
                palLockExit ()

        match workItem with
        | Some it ->
            didWork <- true
            if it.Callback <> 0L then
                if it.IsSimple then
                    let _ = callRaw2 it.Callback 0L it.Context
                    ()
                else
                    let workHandle = encodeTp TpWorkTag it.WorkId
                    let _ = callRaw3 it.Callback 0L it.Context workHandle
                    ()
            palLockEnter ()
            let mutable doneWake = 0L
            if not it.IsSimple && it.WorkId >= 0 && it.WorkId < tpWorkCount && tpWorks.[it.WorkId].Active then
                let w = tpWorks.[it.WorkId]
                if w.ActiveCallbacks > 0 then w.ActiveCallbacks <- w.ActiveCallbacks - 1
                if w.PendingCount > 0 then w.PendingCount <- w.PendingCount - 1
            if pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active then
                doneWake <- bumpPoolDoneLocked tpPools.[pid]
            palLockExit ()
            wakeFutexAll doneWake
        | None -> ()

        // 2. Check due TP_TIMERs on this pool
        if running then
            let mutable firedTimerId = -1
            let mutable tCb = 0L
            let mutable tCtx = 0L
            palLockEnter ()
            let nowMs = palGetTickMs ()
            let mutable i = 0
            while i < tpTimerCount && firedTimerId < 0 do
                let tm = tpTimers.[i]
                if tm.Active && tm.PoolId = pid && tm.Armed && nowMs >= tm.DueTimeMs then
                    firedTimerId <- i
                    tCb <- tm.Callback
                    tCtx <- tm.Context
                    tm.ActiveCallbacks <- tm.ActiveCallbacks + 1
                    if tm.PeriodMs > 0L then
                        tm.DueTimeMs <- nowMs + tm.PeriodMs
                    else
                        tm.Armed <- false
                i <- i + 1
            palLockExit ()
            if firedTimerId >= 0 then
                didWork <- true
                if tCb <> 0L then
                    let _ = callRaw3 tCb 0L tCtx (encodeTp TpTimerTag firedTimerId)
                    ()
                palLockEnter ()
                if firedTimerId < tpTimerCount && tpTimers.[firedTimerId].Active then
                    let tm = tpTimers.[firedTimerId]
                    if tm.ActiveCallbacks > 0 then tm.ActiveCallbacks <- tm.ActiveCallbacks - 1
                let doneWake =
                    if pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active then bumpPoolDoneLocked tpPools.[pid]
                    else 0L
                palLockExit ()
                wakeFutexAll doneWake

        // 3. Check armed TP_WAITs on this pool (zero-alloc poll via pool FutexBuf +16L)
        if running then
            let mutable candWaitId = -1
            let mutable waitResult = -1L
            let mutable wCb = 0L
            let mutable wCtx = 0L
            palLockEnter ()
            let nowMs = palGetTickMs ()
            let scratchAddr =
                if pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active then
                    let b = poolWakeAddrLocked tpPools.[pid]
                    if b <> 0L then b + 16L else 0L
                else 0L
            let mutable i = 0
            while i < tpWaitCount && candWaitId < 0 do
                let wt = tpWaits.[i]
                if wt.Active && wt.PoolId = pid && wt.Armed then
                    if wt.HasTimeout && nowMs >= wt.DeadlineMs then
                        candWaitId <- i
                        waitResult <- WaitTimeout
                    elif wt.WaitHandle <> 0L && scratchAddr <> 0L then
                        ptrWrite64 scratchAddr wt.WaitHandle
                        let wr = NtSync.waitForMultipleObjectsEx 1L scratchAddr 0L 0L 0L
                        if wr = WaitObject0 || wr = WaitAbandoned0 then
                            candWaitId <- i
                            waitResult <- wr
                i <- i + 1
            if candWaitId >= 0 && waitResult >= 0L then
                let wt = tpWaits.[candWaitId]
                wt.Armed <- false
                wt.ActiveCallbacks <- wt.ActiveCallbacks + 1
                wCb <- wt.Callback
                wCtx <- wt.Context
            palLockExit ()

            if candWaitId >= 0 && waitResult >= 0L then
                didWork <- true
                if wCb <> 0L then
                    let _ = callRaw4 wCb 0L wCtx (encodeTp TpWaitTag candWaitId) waitResult
                    ()
                palLockEnter ()
                if candWaitId < tpWaitCount && tpWaits.[candWaitId].Active then
                    let wt = tpWaits.[candWaitId]
                    if wt.ActiveCallbacks > 0 then wt.ActiveCallbacks <- wt.ActiveCallbacks - 1
                let doneWake =
                    if pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active then bumpPoolDoneLocked tpPools.[pid]
                    else 0L
                palLockExit ()
                wakeFutexAll doneWake

        // 4. If idle, check shutdown or sleep on pool futex (ZERO spinning!)
        if running && not didWork then
            palLockEnter ()
            if pid < 0 || pid >= tpPoolCount || not tpPools.[pid].Active then
                running <- false
                palLockExit ()
            else
                let p = tpPools.[pid]
                if p.Closing && p.QCount = 0 then
                    if p.LiveWorkers > 0 then p.LiveWorkers <- p.LiveWorkers - 1
                    let doneWake = bumpPoolDoneLocked p
                    running <- false
                    palLockExit ()
                    wakeFutexAll doneWake
                elif p.QCount = 0 then
                    // Check if any timers or waits are armed on this pool
                    let mutable sleepMs = 50L
                    let nowMs = palGetTickMs ()
                    let mutable ti = 0
                    while ti < tpTimerCount do
                        let tm = tpTimers.[ti]
                        if tm.Active && tm.PoolId = pid && tm.Armed then
                            let rem = max 1L (tm.DueTimeMs - nowMs)
                            if rem < sleepMs then sleepMs <- rem
                        ti <- ti + 1
                    let mutable wi = 0
                    while wi < tpWaitCount do
                        let wt = tpWaits.[wi]
                        if wt.Active && wt.PoolId = pid && wt.Armed then
                            if 5L < sleepMs then sleepMs <- 5L
                        wi <- wi + 1
                    let wAddr = poolWakeAddrLocked p
                    let seq = if wAddr <> 0L then ptrRead32 wAddr else 0
                    palLockExit ()
                    if wAddr <> 0L then let _ = palFutexWait wAddr seq sleepMs in ()
                    else palSleepMs sleepMs
                else
                    palLockExit ()
    0L

#if !RBT_NT
let mutable private hostTpWorkerFnAddr = 0L
let private getTpWorkerStartAddr () : int64 =
    if hostTpWorkerFnAddr = 0L then
        hostTpWorkerFnAddr <- registerHostCallback (fun args -> tpWorkerProc (if args.Length > 0 then args.[0] else 0L))
    hostTpWorkerFnAddr
#else
let private getTpWorkerStartAddr () : int64 =
    nativeFnPtr tpWorkerProc
#endif

let private ensurePoolWorkers (pid: int) : unit =
    let mutable spawnCount = 0
    palLockEnter ()
    if pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active && not tpPools.[pid].Closing then
        let p = tpPools.[pid]
        let target =
            let want = max p.MinThreads (min p.MaxThreads (max 1 p.QCount))
            min p.MaxThreads (max 1 want)
        if p.LiveWorkers < target then
            spawnCount <- target - p.LiveWorkers
            p.LiveWorkers <- p.LiveWorkers + spawnCount
    palLockExit ()
    if spawnCount > 0 then
        let startAddr = getTpWorkerStartAddr ()
        let mutable i = 0
        while i < spawnCount do
            let h, tid = palSpawnOsThread startAddr (int64 pid) 0L
            if h = 0L && tid = 0L then
                palLockEnter ()
                if pid >= 0 && pid < tpPoolCount && tpPools.[pid].LiveWorkers > 0 then
                    tpPools.[pid].LiveWorkers <- tpPools.[pid].LiveWorkers - 1
                palLockExit ()
            i <- i + 1

let private createPoolInternal (minT: int) (maxT: int) : int =
    match allocRaw 64L with
    | None -> -1
    | Some fb ->
        palLockEnter ()
        let mutable slot = -1
        let mutable i = 0
        while i < tpPoolCount && slot < 0 do
            if not tpPools.[i].Active then slot <- i
            i <- i + 1
        if slot < 0 then
            if tpPoolCount = tpPools.Length then
                let old = tpPools.Length
                tpPools <- Array.init (old * 2) (fun idx -> if idx < old then tpPools.[idx] else mkEmptyPool ())
            slot <- tpPoolCount
            tpPoolCount <- tpPoolCount + 1
        let p = tpPools.[slot]
        p.Active <- true
        p.Closing <- false
        p.MinThreads <- max 1 minT
        p.MaxThreads <- max (max 1 minT) maxT
        p.LiveWorkers <- 0
        p.Queue <- Array.init 16 (fun _ -> { IsSimple = false; WorkId = -1; Callback = 0L; Context = 0L })
        p.QHead <- 0
        p.QTail <- 0
        p.QCount <- 0
        p.FutexBuf <- Some fb
        palLockExit ()
        slot

let private ensureDefaultPool () : int =
    if defaultPoolId >= 0 && defaultPoolId < tpPoolCount && tpPools.[defaultPoolId].Active then
        defaultPoolId
    else
        let id = createPoolInternal 2 8
        defaultPoolId <- id
        id

let private resolveEnviron (pcbe: int64) : int * int =
    let mutable pid = -1
    let mutable cgid = -1
    if pcbe <> 0L then
        let poolH = ptrRead64 (pcbe + 8L)
        let cgH = ptrRead64 (pcbe + 16L)
        if poolH <> 0L then pid <- decodeTp TpPoolTag poolH tpPoolCount
        if cgH <> 0L then cgid <- decodeTp TpCgTag cgH tpCgCount
    if pid < 0 then pid <- ensureDefaultPool ()
    (pid, cgid)

let private shutdownPoolById (pid: int) : unit =
    if pid >= 0 && pid < tpPoolCount then
        palLockEnter ()
        if not tpPools.[pid].Active then
            palLockExit ()
        else
            let p = tpPools.[pid]
            p.Closing <- true
            let wakeA = bumpPoolWakeLocked p
            palLockExit ()
            wakeFutexAll wakeA

            // Wait for all live worker threads to exit cleanly before releasing FutexBuf!
            let startMs = palGetTickMs ()
            let mutable doneShut = false
            while not doneShut do
                palLockEnter ()
                if p.LiveWorkers <= 0 || (palGetTickMs () - startMs) > 2000L then
                    match p.FutexBuf with Some b -> release b | None -> ()
                    tpPools.[pid] <- mkEmptyPool ()
                    if defaultPoolId = pid then defaultPoolId <- -1
                    doneShut <- true
                    palLockExit ()
                else
                    let dAddr = poolDoneAddrLocked p
                    let seq = if dAddr <> 0L then ptrRead32 dAddr else 0
                    let wA = bumpPoolWakeLocked p
                    palLockExit ()
                    wakeFutexAll wA
                    if dAddr <> 0L then let _ = palFutexWait dAddr seq 10L in ()
                    else palSleepMs 2L

// ---- Public Thread Pool APIs -----------------------------------------------

let createThreadpool (_reserved: int64) : int64 =
    let id = createPoolInternal 1 4
    if id < 0 then
        setLastError ErrorNotEnoughMemory
        0L
    else
        encodeTp TpPoolTag id

let closeThreadpool (ptpp: int64) : unit =
    let pid = decodeTp TpPoolTag ptpp tpPoolCount
    if pid >= 0 then shutdownPoolById pid

let setThreadpoolThreadMaximum (ptpp: int64) (cthrdMost: int64) : unit =
    let pid = decodeTp TpPoolTag ptpp tpPoolCount
    if pid >= 0 then
        palLockEnter ()
        if tpPools.[pid].Active then
            tpPools.[pid].MaxThreads <- max 1 (int cthrdMost)
            if tpPools.[pid].MinThreads > tpPools.[pid].MaxThreads then
                tpPools.[pid].MinThreads <- tpPools.[pid].MaxThreads
        palLockExit ()

let setThreadpoolThreadMinimum (ptpp: int64) (cthrdMic: int64) : int64 =
    let pid = decodeTp TpPoolTag ptpp tpPoolCount
    if pid < 0 then
        setLastError ErrorInvalidHandle
        0L
    else
        palLockEnter ()
        let ok = tpPools.[pid].Active
        if ok then
            let m = max 1 (int cthrdMic)
            tpPools.[pid].MinThreads <- m
            if tpPools.[pid].MaxThreads < m then tpPools.[pid].MaxThreads <- m
        palLockExit ()
        if ok then
            ensurePoolWorkers pid
            1L
        else
            setLastError ErrorInvalidHandle
            0L

let createThreadpoolCleanupGroup () : int64 =
    palLockEnter ()
    let mutable slot = -1
    let mutable i = 0
    while i < tpCgCount && slot < 0 do
        if not tpCleanupGroups.[i].Active then slot <- i
        i <- i + 1
    if slot < 0 then
        if tpCgCount = tpCleanupGroups.Length then
            let old = tpCgCount
            tpCleanupGroups <- Array.init (old * 2) (fun idx ->
                if idx < old then tpCleanupGroups.[idx] else { Active = false })
        slot <- tpCgCount
        tpCgCount <- tpCgCount + 1
    tpCleanupGroups.[slot].Active <- true
    palLockExit ()
    encodeTp TpCgTag slot

let createThreadpoolWork (pfnwk: int64) (pv: int64) (pcbe: int64) : int64 =
    if pfnwk = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let pid, cgid = resolveEnviron pcbe
        if pid < 0 then
            setLastError ErrorNotEnoughMemory
            0L
        else
            palLockEnter ()
            let mutable slot = -1
            let mutable i = 0
            while i < tpWorkCount && slot < 0 do
                if not tpWorks.[i].Active then slot <- i
                i <- i + 1
            if slot < 0 then
                if tpWorkCount = tpWorks.Length then
                    let old = tpWorkCount
                    tpWorks <- Array.init (old * 2) (fun idx -> if idx < old then tpWorks.[idx] else mkEmptyWork ())
                slot <- tpWorkCount
                tpWorkCount <- tpWorkCount + 1
            let w = tpWorks.[slot]
            w.Active <- true
            w.PoolId <- pid
            w.CleanupGroupId <- cgid
            w.Callback <- pfnwk
            w.Context <- pv
            w.PendingCount <- 0
            w.ActiveCallbacks <- 0
            palLockExit ()
            encodeTp TpWorkTag slot

let submitThreadpoolWork (pwk: int64) : unit =
    let wid = decodeTp TpWorkTag pwk tpWorkCount
    if wid >= 0 then
        let mutable pid = -1
        let mutable wakeA = 0L
        palLockEnter ()
        if tpWorks.[wid].Active then
            let w = tpWorks.[wid]
            pid <- w.PoolId
            if pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active && not tpPools.[pid].Closing then
                w.PendingCount <- w.PendingCount + 1
                enqueuePoolItemLocked tpPools.[pid] { IsSimple = false; WorkId = wid; Callback = w.Callback; Context = w.Context }
                wakeA <- bumpPoolWakeLocked tpPools.[pid]
        palLockExit ()
        if pid >= 0 then ensurePoolWorkers pid
        wakeFutexAll wakeA

let waitForThreadpoolWorkCallbacks (pwk: int64) (fCancelPendingCallbacks: int64) : unit =
    let wid = decodeTp TpWorkTag pwk tpWorkCount
    if wid >= 0 then
        let mutable doneW = false
        while not doneW do
            palLockEnter ()
            if not tpWorks.[wid].Active then
                doneW <- true
                palLockExit ()
            else
                let w = tpWorks.[wid]
                let pid = w.PoolId
                if fCancelPendingCallbacks <> 0L && pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active then
                    // Remove queued (not yet running) entries for this work item
                    let p = tpPools.[pid]
                    let kept = Array.init (max 16 p.Queue.Length) (fun _ -> { IsSimple = false; WorkId = -1; Callback = 0L; Context = 0L })
                    let mutable kn = 0
                    let mutable removed = 0
                    let mutable i = 0
                    while i < p.QCount do
                        let it = p.Queue.[(p.QHead + i) % p.Queue.Length]
                        if not it.IsSimple && it.WorkId = wid then removed <- removed + 1
                        else
                            kept.[kn] <- it
                            kn <- kn + 1
                        i <- i + 1
                    p.Queue <- kept
                    p.QHead <- 0
                    p.QTail <- kn
                    p.QCount <- kn
                    w.PendingCount <- max w.ActiveCallbacks (w.PendingCount - removed)

                if w.PendingCount <= 0 && w.ActiveCallbacks <= 0 then
                    doneW <- true
                    palLockExit ()
                elif pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active then
                    let dAddr = poolDoneAddrLocked tpPools.[pid]
                    let seq = if dAddr <> 0L then ptrRead32 dAddr else 0
                    palLockExit ()
                    if dAddr <> 0L then let _ = palFutexWait dAddr seq 20L in ()
                    else palSleepMs 1L
                else
                    doneW <- true
                    palLockExit ()

let closeThreadpoolWork (pwk: int64) : unit =
    let wid = decodeTp TpWorkTag pwk tpWorkCount
    if wid >= 0 then
        waitForThreadpoolWorkCallbacks pwk 0L
        palLockEnter ()
        tpWorks.[wid] <- mkEmptyWork ()
        palLockExit ()

let trySubmitThreadpoolCallback (pfns: int64) (pv: int64) (pcbe: int64) : int64 =
    if pfns = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let pid, _ = resolveEnviron pcbe
        if pid < 0 then
            setLastError ErrorNotEnoughMemory
            0L
        else
            let mutable wakeA = 0L
            let mutable ok = false
            palLockEnter ()
            if pid < tpPoolCount && tpPools.[pid].Active && not tpPools.[pid].Closing then
                enqueuePoolItemLocked tpPools.[pid] { IsSimple = true; WorkId = -1; Callback = pfns; Context = pv }
                wakeA <- bumpPoolWakeLocked tpPools.[pid]
                ok <- true
            palLockExit ()
            if ok then
                ensurePoolWorkers pid
                wakeFutexAll wakeA
                1L
            else 0L

let createThreadpoolTimer (pfnti: int64) (pv: int64) (pcbe: int64) : int64 =
    if pfnti = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let pid, cgid = resolveEnviron pcbe
        if pid < 0 then
            setLastError ErrorNotEnoughMemory
            0L
        else
            palLockEnter ()
            let mutable slot = -1
            let mutable i = 0
            while i < tpTimerCount && slot < 0 do
                if not tpTimers.[i].Active then slot <- i
                i <- i + 1
            if slot < 0 then
                if tpTimerCount = tpTimers.Length then
                    let old = tpTimerCount
                    tpTimers <- Array.init (old * 2) (fun idx -> if idx < old then tpTimers.[idx] else mkEmptyTimer ())
                slot <- tpTimerCount
                tpTimerCount <- tpTimerCount + 1
            let tm = tpTimers.[slot]
            tm.Active <- true
            tm.PoolId <- pid
            tm.CleanupGroupId <- cgid
            tm.Callback <- pfnti
            tm.Context <- pv
            tm.Armed <- false
            tm.DueTimeMs <- 0L
            tm.PeriodMs <- 0L
            tm.ActiveCallbacks <- 0
            palLockExit ()
            encodeTp TpTimerTag slot

let setThreadpoolTimer (pti: int64) (pftDueTime: int64) (msPeriod: int64) (_msWindowLength: int64) : unit =
    let tid = decodeTp TpTimerTag pti tpTimerCount
    if tid >= 0 then
        let mutable pid = -1
        let mutable wakeA = 0L
        palLockEnter ()
        if tpTimers.[tid].Active then
            let tm = tpTimers.[tid]
            pid <- tm.PoolId
            if pftDueTime = 0L then
                tm.Armed <- false
                tm.PeriodMs <- 0L
            else
                let rawFt = ptrRead64 pftDueTime
                let nowMs = palGetTickMs ()
                let delayMs =
                    if rawFt < 0L then (-rawFt) / 10000L
                    elif rawFt = 0L then 0L
                    else 0L
                tm.DueTimeMs <- nowMs + delayMs
                tm.PeriodMs <- max 0L (msPeriod &&& 0xFFFFFFFFL)
                tm.Armed <- true
                if pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active then
                    wakeA <- bumpPoolWakeLocked tpPools.[pid]
        palLockExit ()
        if pid >= 0 && pftDueTime <> 0L then ensurePoolWorkers pid
        wakeFutexAll wakeA

let isThreadpoolTimerSet (pti: int64) : int64 =
    let tid = decodeTp TpTimerTag pti tpTimerCount
    if tid < 0 then 0L
    else
        palLockEnter ()
        let armed = tpTimers.[tid].Active && tpTimers.[tid].Armed
        palLockExit ()
        if armed then 1L else 0L

let waitForThreadpoolTimerCallbacks (pti: int64) (fCancelPendingCallbacks: int64) : unit =
    let tid = decodeTp TpTimerTag pti tpTimerCount
    if tid >= 0 then
        let mutable doneW = false
        while not doneW do
            palLockEnter ()
            if not tpTimers.[tid].Active then
                doneW <- true
                palLockExit ()
            else
                let tm = tpTimers.[tid]
                if fCancelPendingCallbacks <> 0L then tm.Armed <- false
                let pid = tm.PoolId
                if tm.ActiveCallbacks <= 0 && (fCancelPendingCallbacks <> 0L || not tm.Armed) then
                    doneW <- true
                    palLockExit ()
                elif pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active then
                    let dAddr = poolDoneAddrLocked tpPools.[pid]
                    let seq = if dAddr <> 0L then ptrRead32 dAddr else 0
                    palLockExit ()
                    if dAddr <> 0L then let _ = palFutexWait dAddr seq 10L in ()
                    else palSleepMs 1L
                else
                    doneW <- true
                    palLockExit ()

let closeThreadpoolTimer (pti: int64) : unit =
    let tid = decodeTp TpTimerTag pti tpTimerCount
    if tid >= 0 then
        waitForThreadpoolTimerCallbacks pti 1L
        palLockEnter ()
        tpTimers.[tid] <- mkEmptyTimer ()
        palLockExit ()

let createThreadpoolWait (pfnwa: int64) (pv: int64) (pcbe: int64) : int64 =
    if pfnwa = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let pid, cgid = resolveEnviron pcbe
        if pid < 0 then
            setLastError ErrorNotEnoughMemory
            0L
        else
            palLockEnter ()
            let mutable slot = -1
            let mutable i = 0
            while i < tpWaitCount && slot < 0 do
                if not tpWaits.[i].Active then slot <- i
                i <- i + 1
            if slot < 0 then
                if tpWaitCount = tpWaits.Length then
                    let old = tpWaitCount
                    tpWaits <- Array.init (old * 2) (fun idx -> if idx < old then tpWaits.[idx] else mkEmptyWait ())
                slot <- tpWaitCount
                tpWaitCount <- tpWaitCount + 1
            let wt = tpWaits.[slot]
            wt.Active <- true
            wt.PoolId <- pid
            wt.CleanupGroupId <- cgid
            wt.Callback <- pfnwa
            wt.Context <- pv
            wt.Armed <- false
            wt.WaitHandle <- 0L
            wt.HasTimeout <- false
            wt.DeadlineMs <- 0L
            wt.ActiveCallbacks <- 0
            palLockExit ()
            encodeTp TpWaitTag slot

let setThreadpoolWait (pwa: int64) (h: int64) (pftTimeout: int64) : unit =
    let wid = decodeTp TpWaitTag pwa tpWaitCount
    if wid >= 0 then
        let mutable pid = -1
        let mutable wakeA = 0L
        palLockEnter ()
        if tpWaits.[wid].Active then
            let wt = tpWaits.[wid]
            pid <- wt.PoolId
            if h = 0L then
                wt.Armed <- false
                wt.WaitHandle <- 0L
            else
                wt.WaitHandle <- h
                wt.Armed <- true
                if pftTimeout <> 0L then
                    let rawFt = ptrRead64 pftTimeout
                    let delayMs = if rawFt < 0L then (-rawFt) / 10000L else 0L
                    wt.HasTimeout <- true
                    wt.DeadlineMs <- palGetTickMs () + delayMs
                else
                    wt.HasTimeout <- false
                    wt.DeadlineMs <- 0x7FFFFFFFFFFFFFFFL
                if pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active then
                    wakeA <- bumpPoolWakeLocked tpPools.[pid]
        palLockExit ()
        if pid >= 0 && h <> 0L then ensurePoolWorkers pid
        wakeFutexAll wakeA

let waitForThreadpoolWaitCallbacks (pwa: int64) (fCancelPendingCallbacks: int64) : unit =
    let wid = decodeTp TpWaitTag pwa tpWaitCount
    if wid >= 0 then
        let mutable doneW = false
        while not doneW do
            palLockEnter ()
            if not tpWaits.[wid].Active then
                doneW <- true
                palLockExit ()
            else
                let wt = tpWaits.[wid]
                if fCancelPendingCallbacks <> 0L then wt.Armed <- false
                let pid = wt.PoolId
                if wt.ActiveCallbacks <= 0 && (fCancelPendingCallbacks <> 0L || not wt.Armed) then
                    doneW <- true
                    palLockExit ()
                elif pid >= 0 && pid < tpPoolCount && tpPools.[pid].Active then
                    let dAddr = poolDoneAddrLocked tpPools.[pid]
                    let seq = if dAddr <> 0L then ptrRead32 dAddr else 0
                    palLockExit ()
                    if dAddr <> 0L then let _ = palFutexWait dAddr seq 10L in ()
                    else palSleepMs 1L
                else
                    doneW <- true
                    palLockExit ()

let closeThreadpoolWait (pwa: int64) : unit =
    let wid = decodeTp TpWaitTag pwa tpWaitCount
    if wid >= 0 then
        waitForThreadpoolWaitCallbacks pwa 1L
        palLockEnter ()
        tpWaits.[wid] <- mkEmptyWait ()
        palLockExit ()

let closeThreadpoolCleanupGroupMembers (ptpcg: int64) (fCancelPendingCallbacks: int64) (_pvCleanupContext: int64) : unit =
    let cgid = decodeTp TpCgTag ptpcg tpCgCount
    if cgid >= 0 then
        let mutable i = 0
        while i < tpWorkCount do
            if tpWorks.[i].Active && tpWorks.[i].CleanupGroupId = cgid then
                waitForThreadpoolWorkCallbacks (encodeTp TpWorkTag i) fCancelPendingCallbacks
                palLockEnter ()
                tpWorks.[i] <- mkEmptyWork ()
                palLockExit ()
            i <- i + 1
        let mutable t = 0
        while t < tpTimerCount do
            if tpTimers.[t].Active && tpTimers.[t].CleanupGroupId = cgid then
                waitForThreadpoolTimerCallbacks (encodeTp TpTimerTag t) fCancelPendingCallbacks
                palLockEnter ()
                tpTimers.[t] <- mkEmptyTimer ()
                palLockExit ()
            t <- t + 1
        let mutable w = 0
        while w < tpWaitCount do
            if tpWaits.[w].Active && tpWaits.[w].CleanupGroupId = cgid then
                waitForThreadpoolWaitCallbacks (encodeTp TpWaitTag w) fCancelPendingCallbacks
                palLockEnter ()
                tpWaits.[w] <- mkEmptyWait ()
                palLockExit ()
            w <- w + 1

let closeThreadpoolCleanupGroup (ptpcg: int64) : unit =
    let cgid = decodeTp TpCgTag ptpcg tpCgCount
    if cgid >= 0 then
        palLockEnter ()
        tpCleanupGroups.[cgid].Active <- false
        palLockExit ()

// ============================================================================
// PART 3: Modern Win10/11 Core APIs
// ============================================================================

// ---- 3a. GetSystemTimePreciseAsFileTime (strictly monotonic 100ns FILETIME) ----

let mutable private lastPreciseFt = DefaultFileTimeEpoch

let getSystemTimePreciseAsFileTime (lpFileTime: int64) : unit =
    if lpFileTime <> 0L then
        let raw =
#if RBT_NT
            match allocRaw 16L with
            | Some b ->
                winGetSystemTimeAsFileTime (addr b)
                let ft = ptrRead64 (addr b)
                release b
                if ft > DefaultFileTimeEpoch then ft else DefaultFileTimeEpoch + (palGetTickMs () * 10000L)
            | None -> DefaultFileTimeEpoch + (palGetTickMs () * 10000L)
#else
            DateTime.UtcNow.ToFileTimeUtc()
#endif
        palLockEnter ()
        let ft = if raw > lastPreciseFt then raw else lastPreciseFt + 1L
        lastPreciseFt <- ft
        palLockExit ()
        ptrWrite32 (lpFileTime + 0L) (int (ft &&& 0xFFFFFFFFL))
        ptrWrite32 (lpFileTime + 4L) (int ((ft >>> 32) &&& 0xFFFFFFFFL))

// ---- 3b. SetThreadDescription / GetThreadDescription ----

[<NoEquality; NoComparison>]
type private ThreadDescEntry = {
    mutable Active: bool
    mutable Tid: int64
    mutable Codes: int[]
}

let mutable private threadDescs : ThreadDescEntry[] = Array.init 16 (fun _ -> { Active = false; Tid = 0L; Codes = [||] })
let mutable private threadDescCount = 0

let private resolveThreadKey (hThread: int64) : int64 =
    if hThread = CurrentThreadPseudo then palGetCurrentTid ()
    else
        match tryResolveObject hThread with
        | Some (ThreadObj idx) -> 0x10000000L + int64 idx
        | _ -> if hThread > 0L then hThread else -1L

let setThreadDescription (hThread: int64) (lpThreadDescription: int64) : int64 =
    let key = resolveThreadKey hThread
    if key < 0L then EHandle
    elif lpThreadDescription = 0L then EInvalidArg
    else
        let codes = readUtf16Codes lpThreadDescription 1024
        palLockEnter ()
        let mutable slot = -1
        let mutable i = 0
        while i < threadDescCount && slot < 0 do
            if threadDescs.[i].Active && threadDescs.[i].Tid = key then slot <- i
            i <- i + 1
        if slot < 0 then
            let mutable j = 0
            while j < threadDescCount && slot < 0 do
                if not threadDescs.[j].Active then slot <- j
                j <- j + 1
        if slot < 0 then
            if threadDescCount = threadDescs.Length then
                let old = threadDescs.Length
                threadDescs <- Array.init (old * 2) (fun idx ->
                    if idx < old then threadDescs.[idx] else { Active = false; Tid = 0L; Codes = [||] })
            slot <- threadDescCount
            threadDescCount <- threadDescCount + 1
        threadDescs.[slot].Active <- true
        threadDescs.[slot].Tid <- key
        threadDescs.[slot].Codes <- codes
        palLockExit ()
        SOk

let getThreadDescription (hThread: int64) (ppszThreadDescription: int64) : int64 =
    if ppszThreadDescription = 0L then EInvalidArg
    else
        let key = resolveThreadKey hThread
        if key < 0L then EHandle
        else
            palLockEnter ()
            let mutable found = [||]
            let mutable i = 0
            while i < threadDescCount do
                if threadDescs.[i].Active && threadDescs.[i].Tid = key then
                    found <- threadDescs.[i].Codes
                i <- i + 1
            palLockExit ()
            let bytes = int64 ((found.Length + 1) * 2)
            let p = allocLocalOffHeap bytes
            if p = 0L then EOutOfMemory
            else
                let _ = writeUtf16Codes p (found.Length + 1) found
                ptrWrite64 ppszThreadDescription p
                SOk

// ---- 3c. GetLogicalProcessorInformationEx ----

/// Returns standard Win64 SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX topology records
/// (2 physical cores / 4 logical CPUs / L1+L2+L3 caches / 1 NUMA node / 1 processor group).
let getLogicalProcessorInformationEx (relationshipType: int64) (buffer: int64) (returnedLength: int64) : int64 =
    if returnedLength = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let rel = int (relationshipType &&& 0xFFFFL)
        // Each SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX record:
        //   +0 Relationship(4), +4 Size(4), +8 union payload (48 bytes for core/numa/cache/pkg, 72 bytes for group)
        let writeRec (dst: int64) (rType: int) (size: int) (mask: int64) (extra1: int) (extra2: int) =
            zeroRaw dst (int64 size)
            ptrWrite32 (dst + 0L) rType
            ptrWrite32 (dst + 4L) size
            if rType = RelationProcessorCore || rType = RelationProcessorPackage then
                // PROCESSOR_RELATIONSHIP: +8 Flags(1), +9 EfficiencyClass(1), +30 GroupCount(2)=1, +32 GroupMask[0].Mask(8), +40 Group(2)=0
                ptrWrite8 (dst + 8L) extra1
                ptrWrite16 (dst + 30L) 1
                ptrWrite64 (dst + 32L) mask
                ptrWrite16 (dst + 40L) 0
            elif rType = RelationNumaNode then
                // NUMA_NODE_RELATIONSHIP: +8 NodeNumber(4)=0, +32 GroupMask.Mask(8)
                ptrWrite32 (dst + 8L) 0
                ptrWrite64 (dst + 32L) mask
            elif rType = RelationCache then
                // CACHE_RELATIONSHIP: +8 Level(1), +9 Associativity(1), +10 LineSize(2)=64, +12 CacheSize(4), +16 Type(4), +40 GroupMask.Mask(8)
                ptrWrite8 (dst + 8L) extra1
                ptrWrite8 (dst + 9L) 8
                ptrWrite16 (dst + 10L) 64
                ptrWrite32 (dst + 12L) extra2
                ptrWrite32 (dst + 16L) 0
                ptrWrite64 (dst + 40L) mask
            elif rType = RelationGroup then
                // GROUP_RELATIONSHIP: +8 MaximumGroupCount(2)=1, +10 ActiveGroupCount(2)=1, +32 GroupInfo[0]: MaxProc(1)=4, ActiveProc(1)=4, +40 ActiveProcessorMask(8)
                ptrWrite16 (dst + 8L) 1
                ptrWrite16 (dst + 10L) 1
                ptrWrite8 (dst + 32L) 4
                ptrWrite8 (dst + 33L) 4
                ptrWrite64 (dst + 40L) mask

        let coreSz = 56
        let numaSz = 56
        let cacheSz = 64
        let groupSz = 80

        let needed =
            if rel = RelationProcessorCore then 2 * coreSz
            elif rel = RelationNumaNode then numaSz
            elif rel = RelationCache then 2 * cacheSz
            elif rel = RelationProcessorPackage then coreSz
            elif rel = RelationGroup then groupSz
            elif rel = RelationAll then 2 * coreSz + numaSz + 2 * cacheSz + coreSz + groupSz
            else -1

        if needed < 0 then
            setLastError ErrorInvalidParameter
            0L
        else
            let avail = ptrRead32 returnedLength
            if buffer = 0L || avail < needed then
                ptrWrite32 returnedLength needed
                setLastError ErrorInsufficientBuffer
                0L
            else
                let mutable off = 0L
                if rel = RelationProcessorCore || rel = RelationAll then
                    writeRec (buffer + off) RelationProcessorCore coreSz 0x03L 1 0; off <- off + int64 coreSz
                    writeRec (buffer + off) RelationProcessorCore coreSz 0x0CL 1 0; off <- off + int64 coreSz
                if rel = RelationNumaNode || rel = RelationAll then
                    writeRec (buffer + off) RelationNumaNode numaSz 0x0FL 0 0; off <- off + int64 numaSz
                if rel = RelationCache || rel = RelationAll then
                    writeRec (buffer + off) RelationCache cacheSz 0x03L 1 32768; off <- off + int64 cacheSz
                    writeRec (buffer + off) RelationCache cacheSz 0x0FL 3 4194304; off <- off + int64 cacheSz
                if rel = RelationProcessorPackage || rel = RelationAll then
                    writeRec (buffer + off) RelationProcessorPackage coreSz 0x0FL 0 0; off <- off + int64 coreSz
                if rel = RelationGroup || rel = RelationAll then
                    writeRec (buffer + off) RelationGroup groupSz 0x0FL 0 0; off <- off + int64 groupSz
                ptrWrite32 returnedLength (int off)
                1L

// ---- 3d. GetFileInformationByHandleEx / SetFileInformationByHandle / CopyFile2 ----

let getFileInformationByHandleEx (hFile: int64) (fileInfoClass: int64) (lpFileInfo: int64) (dwBufferSize: int64) : int64 =
    if lpFileInfo = 0L || dwBufferSize <= 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let cls = int fileInfoClass
        match allocRaw 64L with
        | None ->
            setLastError ErrorNotEnoughMemory
            0L
        | Some scratch ->
            let iosb = addr scratch
            let tmp = iosb + 16L
            let ok =
                if cls = FileBasicInfoWin then
                    let st = ntQueryInformationFile hFile iosb lpFileInfo dwBufferSize FileBasicInformation
                    if st = StatusSuccess then 1L else setLastError (ntStatusToWin32Error st); 0L
                elif cls = FileStandardInfoWin then
                    let st = ntQueryInformationFile hFile iosb lpFileInfo dwBufferSize FileStandardInformation
                    if st = StatusSuccess then 1L else setLastError (ntStatusToWin32Error st); 0L
                elif cls = FileAttributeTagInfoWin then
                    if dwBufferSize < 8L then setLastError ErrorInsufficientBuffer; 0L
                    else
                        let st = ntQueryInformationFile hFile iosb tmp 40L FileBasicInformation
                        if st = StatusSuccess then
                            ptrWrite32 (lpFileInfo + 0L) (ptrRead32 (tmp + 32L))
                            ptrWrite32 (lpFileInfo + 4L) 0
                            1L
                        else setLastError (ntStatusToWin32Error st); 0L
                elif cls = FileIdInfoWin then
                    if dwBufferSize < 24L then setLastError ErrorInsufficientBuffer; 0L
                    else
                        let st = ntQueryInformationFile hFile iosb tmp 24L FileStandardInformation
                        if st = StatusSuccess then
                            zeroRaw lpFileInfo 24L
                            ptrWrite64 (lpFileInfo + 0L) 0x52425456L // Volume serial
                            ptrWrite64 (lpFileInfo + 8L) hFile
                            1L
                        else setLastError (ntStatusToWin32Error st); 0L
                else
                    setLastError ErrorNotSupported
                    0L
            release scratch
            ok

let setFileInformationByHandle (hFile: int64) (fileInfoClass: int64) (lpFileInfo: int64) (dwBufferSize: int64) : int64 =
    if lpFileInfo = 0L || dwBufferSize <= 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let cls = int fileInfoClass
        match allocRaw 32L with
        | None ->
            setLastError ErrorNotEnoughMemory
            0L
        | Some scratch ->
            let iosb = addr scratch
            let tmp = iosb + 16L
            let st =
                if cls = FileBasicInfoWin then ntSetInformationFile hFile iosb lpFileInfo dwBufferSize FileBasicInformation
                elif cls = FileDispositionInfoWin then ntSetInformationFile hFile iosb lpFileInfo dwBufferSize FileDispositionInformation
                elif cls = FileDispositionInfoExWin then
                    let fl = ptrRead32 lpFileInfo
                    ptrWrite8 tmp (if (fl &&& 1) <> 0 then 1 else 0)
                    ntSetInformationFile hFile iosb tmp 1L FileDispositionInformation
                elif cls = FileEndOfFileInfoWin || cls = FileAllocationInfoWin then
                    ntSetInformationFile hFile iosb lpFileInfo dwBufferSize FileEndOfFileInformation
                else StatusNotSupported
            release scratch
            if st = StatusSuccess then 1L
            else
                setLastError (ntStatusToWin32Error st)
                0L

let private hresultFromWin32 (err: int) : int64 =
    if err = 0 then SOk
    else int64 (int (0x80070000u ||| (uint32 err &&& 0xFFFFu)))

/// `CopyFile2`: Capability-enforced file copy through `NtFileDirect` using an off-heap `EnvBuf` chunk!
let copyFile2 (pwszExistingFileName: int64) (pwszNewFileName: int64) (pExtendedParameters: int64) : int64 =
    if pwszExistingFileName = 0L || pwszNewFileName = 0L then EInvalidArg
    else
        let copyFlags =
            if pExtendedParameters <> 0L then int64 (ptrRead32 (pExtendedParameters + 4L)) &&& 0xFFFFFFFFL
            else 0L
        let hSrc = NtFileDirect.createFileW pwszExistingFileName GenericRead 1L 0L OpenExisting FileAttributeNormal 0L
        if hSrc = InvalidHandleValue then
            hresultFromWin32 (getLastError ())
        else
            let disp = if (copyFlags &&& CopyFileFailIfExists) <> 0L then CreateNew else CreateAlways
            let hDst = NtFileDirect.createFileW pwszNewFileName GenericWrite 0L 0L disp FileAttributeNormal 0L
            if hDst = InvalidHandleValue then
                let err = getLastError ()
                let _ = closeHandle hSrc
                hresultFromWin32 err
            else
                match allocRaw 16384L, allocRaw 16L with
                | Some chunk, Some cntBuf ->
                    let mutable hr = SOk
                    let mutable doneCopy = false
                    while not doneCopy do
                        ptrWrite32 (addr cntBuf) 0
                        let rOk = NtFileDirect.readFile hSrc (addr chunk) 16384L (addr cntBuf) 0L
                        let got = ptrRead32 (addr cntBuf)
                        if rOk = 0L then
                            hr <- hresultFromWin32 (getLastError ())
                            doneCopy <- true
                        elif got <= 0 then
                            doneCopy <- true
                        else
                            let wOk = NtFileDirect.writeFile hDst (addr chunk) (int64 got) (addr cntBuf + 8L) 0L
                            if wOk = 0L then
                                hr <- hresultFromWin32 (getLastError ())
                                doneCopy <- true
                    release chunk
                    release cntBuf
                    let _ = closeHandle hDst
                    let _ = closeHandle hSrc
                    hr
                | c1, c2 ->
                    match c1 with Some b -> release b | None -> ()
                    match c2 with Some b -> release b | None -> ()
                    let _ = closeHandle hDst
                    let _ = closeHandle hSrc
                    EOutOfMemory

// ---- 3e. GetProcessMitigationPolicy / SetProcessMitigationPolicy (Strict W^X / DEP / ACG / CFG!) ----

let mutable private mitigationFlags : int[] = [||]
let mutable private mitigationInit = false

let private ensureMitigationsLocked () : unit =
    if not mitigationInit then
        let arr = Array.zeroCreate<int> MaxMitigationPolicies
        // Strict RBT-OS W^X / DEP / ASLR / ACG / CFG / StrictHandle defaults ALWAYS active!
        arr.[ProcessDEPPolicy] <- 0x01 ||| 0x02                 // Enable | DisableAtlThunkEmulation (+ Permanent=1)
        arr.[ProcessASLRPolicy] <- 0x01 ||| 0x02 ||| 0x04       // BottomUp | ForceRelocate | HighEntropy
        arr.[ProcessDynamicCodePolicy] <- 0x01                  // ProhibitDynamicCode (Strict W^X / ACG!)
        arr.[ProcessStrictHandleCheckPolicy] <- 0x01 ||| 0x02   // RaiseException | Permanent
        arr.[ProcessControlFlowGuardPolicy] <- 0x01             // EnableControlFlowGuard (CFG!)
        mitigationFlags <- arr
        mitigationInit <- true

let getProcessMitigationPolicy (hProcess: int64) (mitigationPolicy: int64) (lpBuffer: int64) (dwLength: int64) : int64 =
    let pol = int mitigationPolicy
    if lpBuffer = 0L || pol < 0 || pol >= MaxMitigationPolicies then
        setLastError ErrorInvalidParameter
        0L
    elif not (isPseudoProcessHandle hProcess) && (tryResolveObject hProcess).IsNone then
        setLastError ErrorInvalidHandle
        0L
    else
        palLockEnter ()
        ensureMitigationsLocked ()
        let v = mitigationFlags.[pol]
        palLockExit ()
        if pol = ProcessDEPPolicy then
            // PROCESS_MITIGATION_DEP_POLICY (8 bytes): +0 Flags(4), +4 Permanent(1)
            if dwLength < 8L then setLastError ErrorInvalidParameter; 0L
            else
                ptrWrite32 (lpBuffer + 0L) v
                ptrWrite32 (lpBuffer + 4L) 1 // Permanent = TRUE
                1L
        else
            if dwLength < 4L then setLastError ErrorInvalidParameter; 0L
            else
                ptrWrite32 lpBuffer v
                1L

let setProcessMitigationPolicy (mitigationPolicy: int64) (lpBuffer: int64) (dwLength: int64) : int64 =
    let pol = int mitigationPolicy
    if lpBuffer = 0L || pol < 0 || pol >= MaxMitigationPolicies || dwLength < 4L then
        setLastError ErrorInvalidParameter
        0L
    else
        let req = ptrRead32 lpBuffer
        palLockEnter ()
        ensureMitigationsLocked ()
        // Strict W^X / DEP / ACG cannot be weakened!
        let denied =
            (pol = ProcessDEPPolicy && (req &&& 1) = 0) ||
            (pol = ProcessDynamicCodePolicy && (req &&& 1) = 0)
        if not denied then
            mitigationFlags.[pol] <- mitigationFlags.[pol] ||| req
        palLockExit ()
        if denied then
            setLastError ErrorAccessDenied
            0L
        else 1L

// ============================================================================
// Reset & Clean Teardown (0 Worker Leaks, 0 EnvBuf Leaks)
// ============================================================================

let resetForTests () : unit =
    // Shut down all active thread pools cleanly so worker threads exit and FutexBufs release
    let mutable p = 0
    while p < tpPoolCount do
        if tpPools.[p].Active then shutdownPoolById p
        p <- p + 1
    palLockEnter ()
    tpPoolCount <- 0
    defaultPoolId <- -1
    let mutable c = 0
    while c < tpCgCount do tpCleanupGroups.[c].Active <- false; c <- c + 1
    tpCgCount <- 0
    let mutable w = 0
    while w < tpWorkCount do tpWorks.[w] <- mkEmptyWork (); w <- w + 1
    tpWorkCount <- 0
    let mutable t = 0
    while t < tpTimerCount do tpTimers.[t] <- mkEmptyTimer (); t <- t + 1
    tpTimerCount <- 0
    let mutable wt = 0
    while wt < tpWaitCount do tpWaits.[wt] <- mkEmptyWait (); wt <- wt + 1
    tpWaitCount <- 0
    let mutable aw = 0
    while aw < MaxAddrWaiters do
        addrWaiters.[aw].InUse <- false
        addrWaiters.[aw].TargetAddr <- 0L
        addrWaiters.[aw].Notified <- false
        aw <- aw + 1
    match addrWaiterFutexBuf with Some b -> release b | None -> ()
    addrWaiterFutexBuf <- None
    addrWaiterFutexBase <- 0L
    threadDescCount <- 0
    mitigationInit <- false
    lastPreciseFt <- DefaultFileTimeEpoch
    palLockExit ()
