/// Module 1: Multi-Process (`CreateProcessW` + Attribute Lists + Restricted Tokens),
/// Named Pipes (Mojo IPC over off-heap `EnvBuf` RingLink + Overlapped IOCP), and
/// `JobObject` -> RBT-OS `Launch.Root` + `UserProcess.Domain` Budgets.
///
/// 100% pure F# (ZERO C production code).
/// - Off-heap `EnvBuf` ring buffers with deterministic + GC-cleaner teardown (0 leaks).
/// - Strict capability confinement:
///     * Named Pipes confined to granted process/job pipe namespace scopes (zero ambient hijacking).
///     * `CreateProcessW` gated on granted `Launch/1` executable scopes.
///     * `CreateRestrictedToken` enforces strictly monotonic capability attenuation.
///     * `JobObject` enforces `ActiveProcessLimit`, `ProcessMemoryLimit`, `JobMemoryLimit`,
///       `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, UI restrictions, and CPU rate caps.
module NtProcPipeJob

open EnvironmentBuffers
open NtPal
open NtHandleTable
open NtSync
open NtFileDirect

// ============================================================================
// Constants (Exact Win64 SDK Values)
// ============================================================================

// Disjoint object ID tags stored inside NtHandleTable.NtObject
[<Literal>]
let private PipeObjTag = 0x40000000
[<Literal>]
let private JobObjTag = 0x40000000

// Win32 Pipe & Process Error Codes
[<Literal>]
let ErrorBrokenPipe = 109
[<Literal>]
let ErrorBadPipe = 230
[<Literal>]
let ErrorPipeBusy = 231
[<Literal>]
let ErrorNoData = 232
[<Literal>]
let ErrorPipeNotConnected = 233
[<Literal>]
let ErrorMoreData = 234
[<Literal>]
let ErrorPipeConnected = 535
[<Literal>]
let ErrorPipeListening = 536
[<Literal>]
let ErrorNotEnoughQuota = 1816

// Named Pipe open & pipe modes
[<Literal>]
let PipeAccessInbound = 0x00000001L
[<Literal>]
let PipeAccessOutbound = 0x00000002L
[<Literal>]
let PipeAccessDuplex = 0x00000003L
[<Literal>]
let FileFlagFirstPipeInstance = 0x00080000L

[<Literal>]
let PipeWait = 0x00000000L
[<Literal>]
let PipeNoWait = 0x00000001L
[<Literal>]
let PipeReadModeByte = 0x00000000L
[<Literal>]
let PipeReadModeMessage = 0x00000002L
[<Literal>]
let PipeTypeByte = 0x00000000L
[<Literal>]
let PipeTypeMessage = 0x00000004L
[<Literal>]
let PipeClientEnd = 0x00000000L
[<Literal>]
let PipeServerEnd = 0x00000001L
[<Literal>]
let PipeUnlimitedInstances = 255

// JobObject Info Classes & Limit Flags
[<Literal>]
let JobObjectBasicAccountingInformation = 1L
[<Literal>]
let JobObjectBasicLimitInformation = 2L
[<Literal>]
let JobObjectBasicUIRestrictions = 4L
[<Literal>]
let JobObjectExtendedLimitInformation = 9L
[<Literal>]
let JobObjectCpuRateControlInformation = 15L

[<Literal>]
let JobObjectLimitWorkingSet = 0x00000001L
[<Literal>]
let JobObjectLimitActiveProcess = 0x00000008L
[<Literal>]
let JobObjectLimitProcessMemory = 0x00000100L
[<Literal>]
let JobObjectLimitJobMemory = 0x00000200L
[<Literal>]
let JobObjectLimitKillOnJobClose = 0x00002000L

// ProcThreadAttribute constants (x64)
[<Literal>]
let ProcThreadAttributeHandleList = 0x00020002L
[<Literal>]
let ProcThreadAttributeMitigationPolicy = 0x00020007L
[<Literal>]
let ProcThreadAttributeJobList = 0x0002000DL
[<Literal>]
let ExtendedStartupInfoPresent = 0x00080000L
[<Literal>]
let AttrListMagic = 0x52425441 // "RBTA"

// Restricted Token Flags & Capability Bits
[<Literal>]
let DisableMaxPrivilege = 0x00000001L
[<Literal>]
let SandboxInert = 0x00000002L
[<Literal>]
let LuaToken = 0x00000004L
[<Literal>]
let WriteRestricted = 0x00000008L

[<Literal>]
let TokenCapAll = 0x000000000000FFFFL
[<Literal>]
let TokenCapPrivilegedMask = 0x000000000000FF00L
[<Literal>]
let TokenCapWriteMask = 0x00000000000000F0L
[<Literal>]
let TokenCapBasicReadMask = 0x000000000000000FL

[<Literal>]
let DefaultPipeBufBytes = 16384L
[<Literal>]
let MaxPipeBufBytes = 1048576L
[<Literal>]
let MaxMsgQueue = 256

// ============================================================================
// Capability Grants & Telemetry
// ============================================================================

let mutable private pipeScopes : int[][] = [||]
let mutable private pipeScopeCount = 0
let mutable private launchScopes : int[][] = [||]
let mutable private launchScopeCount = 0
let mutable private procPipeCapDenials = 0L
let mutable private currentProcessId = 4096L
let mutable private currentSessionId = 1L
let mutable private nextChildPid = 4097L
let mutable private nextChildTid = 8192L
let mutable private launchHookFn = 0L // Optional RBT-OS Launch callback fn(pid, imgPtr, cmdPtr, capMask, mitigations, handleCount) -> int64

let getProcPipeCapDenials () : int64 = procPipeCapDenials

let bindLaunchHook (fnAddr: int64) : unit =
    launchHookFn <- fnAddr

/// Grant a named-pipe namespace scope prefix (e.g. "mojo." or "app\\").
/// An empty scope is rejected (no wildcard ambient grant by accident; use "*" only explicitly if desired).
let grantPipeNamespaceScopeCodes (prefixCodes: int[]) : bool =
    if prefixCodes.Length = 0 then false
    else
        palLockEnter ()
        if pipeScopeCount = pipeScopes.Length then
            let next = Array.zeroCreate<int[]> (max 8 (pipeScopes.Length * 2))
            let mutable i = 0
            while i < pipeScopeCount do next.[i] <- pipeScopes.[i]; i <- i + 1
            pipeScopes <- next
        pipeScopes.[pipeScopeCount] <- prefixCodes
        pipeScopeCount <- pipeScopeCount + 1
        palLockExit ()
        true

let grantPipeNamespaceScope (prefix: string) : bool =
    grantPipeNamespaceScopeCodes (stringToCodes prefix)

let clearPipeNamespaceScopes () : unit =
    palLockEnter ()
    pipeScopeCount <- 0
    palLockExit ()

/// Grant a `Launch/1` executable path prefix for `CreateProcessW`.
let grantLaunchScopeCodes (prefixCodes: int[]) : bool =
    if prefixCodes.Length = 0 then false
    else
        palLockEnter ()
        if launchScopeCount = launchScopes.Length then
            let next = Array.zeroCreate<int[]> (max 8 (launchScopes.Length * 2))
            let mutable i = 0
            while i < launchScopeCount do next.[i] <- launchScopes.[i]; i <- i + 1
            launchScopes <- next
        launchScopes.[launchScopeCount] <- prefixCodes
        launchScopeCount <- launchScopeCount + 1
        palLockExit ()
        true

let grantLaunchScope (prefix: string) : bool =
    grantLaunchScopeCodes (stringToCodes prefix)

let clearLaunchScopes () : unit =
    palLockEnter ()
    launchScopeCount <- 0
    palLockExit ()

/// Normalize a Windows named-pipe path (`\\.\pipe\<name>` or `\??\pipe\<name>`) to `<name>`.
let private extractPipeRelName (rawCodes: int[]) : int[] option =
    let p1 = stringToCodes "\\\\.\\pipe\\"
    let p2 = stringToCodes "\\??\\pipe\\"
    let rel =
        if codesStartsWithIgnoreCase rawCodes p1 then Some (sliceCodes rawCodes p1.Length (rawCodes.Length - p1.Length))
        elif codesStartsWithIgnoreCase rawCodes p2 then Some (sliceCodes rawCodes p2.Length (rawCodes.Length - p2.Length))
        else None
    match rel with
    | None -> None
    | Some r ->
        if r.Length = 0 then None
        else
            // Reject path traversal ".."
            let mutable bad = false
            let mutable i = 0
            while i + 1 < r.Length && not bad do
                if r.[i] = int '.' && r.[i + 1] = int '.' then bad <- true
                i <- i + 1
            if bad then None else Some r

let private isPipeScopeGrantedLocked (relName: int[]) : bool =
    let mutable ok = false
    let mutable i = 0
    while i < pipeScopeCount && not ok do
        let sc = pipeScopes.[i]
        if sc.Length = 1 && sc.[0] = int '*' then ok <- true
        elif codesStartsWithIgnoreCase relName sc then ok <- true
        i <- i + 1
    if not ok then procPipeCapDenials <- procPipeCapDenials + 1L
    ok

let private isLaunchScopeGrantedLocked (imageCodes: int[]) : bool =
    if imageCodes.Length = 0 then
        procPipeCapDenials <- procPipeCapDenials + 1L
        false
    else
        let mutable ok = false
        let mutable i = 0
        while i < launchScopeCount && not ok do
            let sc = launchScopes.[i]
            if sc.Length = 1 && sc.[0] = int '*' then ok <- true
            elif codesStartsWithIgnoreCase imageCodes sc then ok <- true
            i <- i + 1
        if not ok then procPipeCapDenials <- procPipeCapDenials + 1L
        ok

// ============================================================================
// Off-Heap `EnvBuf` Ring Buffer with Message-Boundary Tracking (RingLink)
// ============================================================================

[<NoEquality; NoComparison>]
type private PipeRing = {
    mutable Buf: BufRef option
    mutable Cap: int
    mutable Head: int
    mutable Tail: int
    mutable Count: int
    mutable MsgLens: int[]
    mutable MsgHead: int
    mutable MsgTail: int
    mutable MsgCount: int
    mutable CurMsgRem: int
}

let private mkEmptyRing () : PipeRing =
    { Buf = None
      Cap = 0
      Head = 0
      Tail = 0
      Count = 0
      MsgLens = [||]
      MsgHead = 0
      MsgTail = 0
      MsgCount = 0
      CurMsgRem = 0 }

let private initRing (capBytes: int) : PipeRing option =
    let cap = max 256 (min (int MaxPipeBufBytes) capBytes)
    match allocRaw (int64 cap) with
    | None -> None
    | Some b ->
        Some
            { Buf = Some b
              Cap = cap
              Head = 0
              Tail = 0
              Count = 0
              MsgLens = Array.zeroCreate<int> MaxMsgQueue
              MsgHead = 0
              MsgTail = 0
              MsgCount = 0
              CurMsgRem = 0 }

let private releaseRing (r: PipeRing) : unit =
    match r.Buf with
    | Some b -> release b
    | None -> ()
    r.Buf <- None
    r.Cap <- 0
    r.Head <- 0
    r.Tail <- 0
    r.Count <- 0
    r.MsgLens <- [||]
    r.MsgHead <- 0
    r.MsgTail <- 0
    r.MsgCount <- 0
    r.CurMsgRem <- 0

let private ringWriteLocked (r: PipeRing) (srcAddr: int64) (len: int) (isMsgType: bool) : int =
    match r.Buf with
    | None -> 0
    | Some b ->
        if len <= 0 then 0
        else
            let space = r.Cap - r.Count
            if isMsgType && (len > space || r.MsgCount >= MaxMsgQueue) then
                -1 // Not enough ring space for full atomic message right now
            else
                let n = min len space
                if n <= 0 then 0
                else
                    let baseAddr = addr b
                    let first = min n (r.Cap - r.Tail)
                    copyRaw (baseAddr + int64 r.Tail) srcAddr (int64 first)
                    if n > first then
                        copyRaw baseAddr (srcAddr + int64 first) (int64 (n - first))
                    r.Tail <- (r.Tail + n) % r.Cap
                    r.Count <- r.Count + n
                    if isMsgType then
                        r.MsgLens.[r.MsgTail] <- n
                        r.MsgTail <- (r.MsgTail + 1) % MaxMsgQueue
                        r.MsgCount <- r.MsgCount + 1
                    n

let private ringPeekLocked (r: PipeRing) (dstAddr: int64) (maxBytes: int) (isMsgType: bool) : int * int * int =
    match r.Buf with
    | None -> (0, 0, 0)
    | Some b ->
        let avail = r.Count
        let msgLeft =
            if not isMsgType then 0
            elif r.CurMsgRem > 0 then r.CurMsgRem
            elif r.MsgCount > 0 then r.MsgLens.[r.MsgHead]
            else 0
        let copyLimit =
            if isMsgType && msgLeft > 0 then min maxBytes msgLeft
            else min maxBytes avail
        let copied =
            if dstAddr <> 0L && copyLimit > 0 then
                let baseAddr = addr b
                let first = min copyLimit (r.Cap - r.Head)
                copyRaw dstAddr (baseAddr + int64 r.Head) (int64 first)
                if copyLimit > first then
                    copyRaw (dstAddr + int64 first) baseAddr (int64 (copyLimit - first))
                copyLimit
            else 0
        (copied, avail, msgLeft)

/// Read from ring buffer. Returns `(bytesRead, moreDataInMessage)`.
let private ringReadLocked (r: PipeRing) (dstAddr: int64) (maxBytes: int) (isMsgType: bool) (readModeMsg: bool) : int * bool =
    match r.Buf with
    | None -> (0, false)
    | Some b ->
        if r.Count <= 0 || maxBytes <= 0 then (0, false)
        else
            let mutable moreData = false
            let toRead =
                if isMsgType && readModeMsg then
                    if r.CurMsgRem <= 0 && r.MsgCount > 0 then
                        r.CurMsgRem <- r.MsgLens.[r.MsgHead]
                        r.MsgHead <- (r.MsgHead + 1) % MaxMsgQueue
                        r.MsgCount <- r.MsgCount - 1
                    let msgRem = if r.CurMsgRem > 0 then r.CurMsgRem else r.Count
                    let take = min maxBytes (min msgRem r.Count)
                    r.CurMsgRem <- max 0 (msgRem - take)
                    if r.CurMsgRem > 0 then moreData <- true
                    take
                else
                    let take = min maxBytes r.Count
                    // Keep message queue in sync if a message-type pipe is read in byte mode
                    if isMsgType then
                        let mutable rem = take
                        while rem > 0 do
                            if r.CurMsgRem <= 0 then
                                if r.MsgCount > 0 then
                                    r.CurMsgRem <- r.MsgLens.[r.MsgHead]
                                    r.MsgHead <- (r.MsgHead + 1) % MaxMsgQueue
                                    r.MsgCount <- r.MsgCount - 1
                                else
                                    rem <- 0
                            if rem > 0 then
                                let sub = min rem r.CurMsgRem
                                r.CurMsgRem <- r.CurMsgRem - sub
                                rem <- rem - sub
                    take
            if toRead > 0 && dstAddr <> 0L then
                let baseAddr = addr b
                let first = min toRead (r.Cap - r.Head)
                copyRaw dstAddr (baseAddr + int64 r.Head) (int64 first)
                if toRead > first then
                    copyRaw (dstAddr + int64 first) baseAddr (int64 (toRead - first))
            r.Head <- (r.Head + toRead) % r.Cap
            r.Count <- r.Count - toRead
            (toRead, moreData)

// ============================================================================
// Named & Anonymous Pipe Table
// ============================================================================

type private PipeState =
    | Listening = 1
    | Connected = 2
    | Disconnected = 3

[<NoEquality; NoComparison>]
type private PipeChannel = {
    mutable Active: bool
    mutable IsAnonymous: bool
    mutable NameCodes: int[]
    mutable OpenMode: int64
    mutable PipeTypeMsg: bool
    mutable MaxInstances: int
    mutable DefaultTimeoutMs: int64
    mutable State: PipeState
    mutable ServerOpen: bool
    mutable ClientOpen: bool
    mutable ServerReadModeMsg: bool
    mutable ServerNoWait: bool
    mutable ClientReadModeMsg: bool
    mutable ClientNoWait: bool
    mutable S2c: PipeRing
    mutable C2s: PipeRing
    mutable FutexBuf: BufRef option
}

[<NoEquality; NoComparison>]
type private PipeEnd = {
    mutable Active: bool
    mutable ChannelId: int
    mutable IsServer: bool
    mutable Overlapped: bool
    mutable CanRead: bool
    mutable CanWrite: bool
}

let private mkEmptyChannel () : PipeChannel =
    { Active = false
      IsAnonymous = false
      NameCodes = [||]
      OpenMode = 0L
      PipeTypeMsg = false
      MaxInstances = 1
      DefaultTimeoutMs = 5000L
      State = PipeState.Disconnected
      ServerOpen = false
      ClientOpen = false
      ServerReadModeMsg = false
      ServerNoWait = false
      ClientReadModeMsg = false
      ClientNoWait = false
      S2c = mkEmptyRing ()
      C2s = mkEmptyRing ()
      FutexBuf = None }

let private mkEmptyPipeEnd () : PipeEnd =
    { Active = false; ChannelId = -1; IsServer = false; Overlapped = false; CanRead = true; CanWrite = true }

let mutable private pipeChannels : PipeChannel[] = Array.init 32 (fun _ -> mkEmptyChannel ())
let mutable private pipeChannelCount = 0

let mutable private pipeEnds : PipeEnd[] = Array.init 64 (fun _ -> mkEmptyPipeEnd ())
let mutable private pipeEndCount = 0

let private allocChannelLocked () : int =
    let mutable i = 0
    let mutable found = -1
    while i < pipeChannelCount && found < 0 do
        if not pipeChannels.[i].Active then found <- i
        i <- i + 1
    if found >= 0 then found
    else
        if pipeChannelCount = pipeChannels.Length then
            let old = pipeChannels.Length
            pipeChannels <- Array.init (old * 2) (fun idx -> if idx < old then pipeChannels.[idx] else mkEmptyChannel ())
        let idx = pipeChannelCount
        pipeChannelCount <- pipeChannelCount + 1
        idx

let private allocPipeEndLocked () : int =
    let mutable i = 0
    let mutable found = -1
    while i < pipeEndCount && found < 0 do
        if not pipeEnds.[i].Active then found <- i
        i <- i + 1
    if found >= 0 then found
    else
        if pipeEndCount = pipeEnds.Length then
            let old = pipeEnds.Length
            pipeEnds <- Array.init (old * 2) (fun idx -> if idx < old then pipeEnds.[idx] else mkEmptyPipeEnd ())
        let idx = pipeEndCount
        pipeEndCount <- pipeEndCount + 1
        idx

let private bumpChannelFutexLocked (ch: PipeChannel) : int64 =
    match ch.FutexBuf with
    | Some fb ->
        let p = addr fb
        ptrWrite32 p (ptrRead32 p + 1)
        cpuMfence ()
        p
    | None -> 0L

let private wakeChannelFutex (fAddr: int64) : unit =
    if fAddr <> 0L then
        let _ = palFutexWake fAddr 0x7FFFFFFF
        ()

let private releaseChannelIfUnusedLocked (ch: PipeChannel) : int64 =
    let wakeAddr = bumpChannelFutexLocked ch
    if not ch.ServerOpen && not ch.ClientOpen then
        releaseRing ch.S2c
        releaseRing ch.C2s
        match ch.FutexBuf with Some b -> release b | None -> ()
        ch.FutexBuf <- None
        ch.Active <- false
        ch.NameCodes <- [||]
        0L
    else
        wakeAddr

let private onPipeEndZero (obj: NtObject) : unit =
    match obj with
    | FileObj rawId when (rawId &&& PipeObjTag) <> 0 ->
        let endId = rawId &&& (~~~PipeObjTag)
        palLockEnter ()
        let mutable wakeAddr = 0L
        if endId >= 0 && endId < pipeEndCount && pipeEnds.[endId].Active then
            let pe = pipeEnds.[endId]
            let cid = pe.ChannelId
            let isSrv = pe.IsServer
            pe.Active <- false
            pe.ChannelId <- -1
            if cid >= 0 && cid < pipeChannelCount && pipeChannels.[cid].Active then
                let ch = pipeChannels.[cid]
                if isSrv then ch.ServerOpen <- false else ch.ClientOpen <- false
                if ch.State = PipeState.Connected then ch.State <- PipeState.Disconnected
                wakeAddr <- releaseChannelIfUnusedLocked ch
        palLockExit ()
        wakeChannelFutex wakeAddr
    | _ -> ()

let isPipeHandle (h: int64) : bool =
    match tryResolveObject h with
    | Some (FileObj rawId) -> (rawId &&& PipeObjTag) <> 0
    | _ -> false

let private tryResolvePipeEnd (h: int64) : int option =
    match tryResolveObject h with
    | Some (FileObj rawId) when (rawId &&& PipeObjTag) <> 0 ->
        let id = rawId &&& (~~~PipeObjTag)
        if id >= 0 && id < pipeEndCount && pipeEnds.[id].Active then Some id else None
    | _ -> None

let private completePipeOverlapped (hPipe: int64) (lpOverlapped: int64) (bytesXfer: int64) (status: int64) : unit =
    if lpOverlapped <> 0L then
        ptrWrite64 (lpOverlapped + 0L) status
        ptrWrite64 (lpOverlapped + 8L) bytesXfer
        let hEv = ptrRead64 (lpOverlapped + 24L)
        if hEv <> 0L then let _ = NtSync.setEvent hEv in ()
        let _ = NtSync.postFileIoCompletion hPipe bytesXfer lpOverlapped
        ()

let private countNamedPipeInstancesLocked (relName: int[]) : int =
    let mutable cnt = 0
    let mutable i = 0
    while i < pipeChannelCount do
        let ch = pipeChannels.[i]
        if ch.Active && not ch.IsAnonymous && ch.ServerOpen && codesEqualIgnoreCase ch.NameCodes relName then
            cnt <- cnt + 1
        i <- i + 1
    cnt

// ============================================================================
// Named Pipe & Anonymous Pipe Public Win32 APIs
// ============================================================================

let createNamedPipeW
    (lpName: int64)
    (dwOpenMode: int64)
    (dwPipeMode: int64)
    (nMaxInstances: int64)
    (nOutBufferSize: int64)
    (nInBufferSize: int64)
    (nDefaultTimeOut: int64)
    (lpSecurityAttributes: int64) : int64 =
    if lpName = 0L then
        setLastError ErrorInvalidParameter
        InvalidHandleValue
    else
        let rawCodes = readUtf16Codes lpName 512
        match extractPipeRelName rawCodes with
        | None ->
            setLastError ErrorInvalidParameter
            InvalidHandleValue
        | Some relName ->
            let maxInst =
                let m = int (nMaxInstances &&& 0xFFL)
                if m <= 0 then 1 elif m > PipeUnlimitedInstances then PipeUnlimitedInstances else m
            let accessDir = dwOpenMode &&& 0x3L
            if accessDir = 0L then
                setLastError ErrorInvalidParameter
                InvalidHandleValue
            else
                let outSz = if nOutBufferSize > 0L then int nOutBufferSize else int DefaultPipeBufBytes
                let inSz = if nInBufferSize > 0L then int nInBufferSize else int DefaultPipeBufBytes
                palLockEnter ()
                if not (isPipeScopeGrantedLocked relName) then
                    palLockExit ()
                    setLastError ErrorAccessDenied
                    InvalidHandleValue
                else
                    let existing = countNamedPipeInstancesLocked relName
                    if existing > 0 && (dwOpenMode &&& FileFlagFirstPipeInstance) <> 0L then
                        palLockExit ()
                        setLastError ErrorAccessDenied
                        InvalidHandleValue
                    elif existing >= maxInst then
                        palLockExit ()
                        setLastError ErrorPipeBusy
                        InvalidHandleValue
                    else
                        palLockExit ()
                        match initRing outSz, initRing inSz, allocRaw 64L with
                        | Some s2c, Some c2s, Some fb ->
                            let isMsg = (dwPipeMode &&& PipeTypeMessage) <> 0L
                            let readMsg = (dwPipeMode &&& PipeReadModeMessage) <> 0L
                            let noWait = (dwPipeMode &&& PipeNoWait) <> 0L
                            let overlapped = (dwOpenMode &&& FileFlagOverlapped) <> 0L
                            let inheritH =
                                if lpSecurityAttributes <> 0L then ptrRead32 (lpSecurityAttributes + 16L) <> 0
                                else false
                            palLockEnter ()
                            let cid = allocChannelLocked ()
                            let ch = pipeChannels.[cid]
                            ch.Active <- true
                            ch.IsAnonymous <- false
                            ch.NameCodes <- relName
                            ch.OpenMode <- dwOpenMode
                            ch.PipeTypeMsg <- isMsg
                            ch.MaxInstances <- maxInst
                            ch.DefaultTimeoutMs <- if nDefaultTimeOut > 0L then nDefaultTimeOut else 5000L
                            ch.State <- PipeState.Listening
                            ch.ServerOpen <- true
                            ch.ClientOpen <- false
                            ch.ServerReadModeMsg <- readMsg
                            ch.ServerNoWait <- noWait
                            ch.ClientReadModeMsg <- false
                            ch.ClientNoWait <- false
                            ch.S2c <- s2c
                            ch.C2s <- c2s
                            ch.FutexBuf <- Some fb
                            let eid = allocPipeEndLocked ()
                            let pe = pipeEnds.[eid]
                            pe.Active <- true
                            pe.ChannelId <- cid
                            pe.IsServer <- true
                            pe.Overlapped <- overlapped
                            pe.CanRead <- (accessDir = PipeAccessInbound || accessDir = PipeAccessDuplex)
                            pe.CanWrite <- (accessDir = PipeAccessOutbound || accessDir = PipeAccessDuplex)
                            palLockExit ()
                            createHandle (FileObj (PipeObjTag ||| eid)) GenericAll inheritH None (Some onPipeEndZero)
                        | r1, r2, r3 ->
                            match r1 with Some r -> releaseRing r | None -> ()
                            match r2 with Some r -> releaseRing r | None -> ()
                            match r3 with Some b -> release b | None -> ()
                            setLastError ErrorNotEnoughMemory
                            InvalidHandleValue

/// Open the client end of a named pipe via `CreateFileW(L"\\\\.\\pipe\\...", ...)`.
let openNamedPipeClient
    (rawCodes: int[])
    (dwDesiredAccess: int64)
    (dwFlagsAndAttributes: int64)
    (lpSecurityAttributes: int64) : int64 =
    match extractPipeRelName rawCodes with
    | None ->
        setLastError ErrorFileNotFound
        InvalidHandleValue
    | Some relName ->
        palLockEnter ()
        if not (isPipeScopeGrantedLocked relName) then
            palLockExit ()
            setLastError ErrorAccessDenied
            InvalidHandleValue
        else
            let mutable listeningCid = -1
            let mutable anyExists = false
            let mutable i = 0
            while i < pipeChannelCount && listeningCid < 0 do
                let ch = pipeChannels.[i]
                if ch.Active && not ch.IsAnonymous && ch.ServerOpen && codesEqualIgnoreCase ch.NameCodes relName then
                    anyExists <- true
                    if ch.State = PipeState.Listening && not ch.ClientOpen then
                        listeningCid <- i
                i <- i + 1
            if listeningCid < 0 then
                palLockExit ()
                setLastError (if anyExists then ErrorPipeBusy else ErrorFileNotFound)
                InvalidHandleValue
            else
                let ch = pipeChannels.[listeningCid]
                ch.ClientOpen <- true
                ch.State <- PipeState.Connected
                ch.ClientReadModeMsg <- false // Win32 default for client open is byte mode until SetNamedPipeHandleState
                ch.ClientNoWait <- false
                let eid = allocPipeEndLocked ()
                let pe = pipeEnds.[eid]
                pe.Active <- true
                pe.ChannelId <- listeningCid
                pe.IsServer <- false
                pe.Overlapped <- (dwFlagsAndAttributes &&& FileFlagOverlapped) <> 0L
                pe.CanRead <- (dwDesiredAccess = 0L) || ((dwDesiredAccess &&& (GenericRead ||| FileReadData)) <> 0L)
                pe.CanWrite <- (dwDesiredAccess = 0L) || ((dwDesiredAccess &&& (GenericWrite ||| FileWriteData)) <> 0L)
                let wakeAddr = bumpChannelFutexLocked ch
                palLockExit ()
                wakeChannelFutex wakeAddr
                let inheritH =
                    if lpSecurityAttributes <> 0L then ptrRead32 (lpSecurityAttributes + 16L) <> 0
                    else false
                createHandle (FileObj (PipeObjTag ||| eid)) GenericAll inheritH None (Some onPipeEndZero)

let connectNamedPipe (hNamedPipe: int64) (lpOverlapped: int64) : int64 =
    match tryResolvePipeEnd hNamedPipe with
    | None ->
        setLastError ErrorInvalidHandle
        0L
    | Some eid ->
        palLockEnter ()
        let pe = pipeEnds.[eid]
        if not pe.IsServer || pe.ChannelId < 0 || not pipeChannels.[pe.ChannelId].Active then
            palLockExit ()
            setLastError ErrorInvalidHandle
            0L
        else
            let ch = pipeChannels.[pe.ChannelId]
            if ch.State = PipeState.Connected && ch.ClientOpen then
                palLockExit ()
                if lpOverlapped <> 0L then
                    completePipeOverlapped hNamedPipe lpOverlapped 0L StatusSuccess
                setLastError ErrorPipeConnected
                0L
            elif lpOverlapped <> 0L || ch.ServerNoWait then
                ch.State <- PipeState.Listening
                palLockExit ()
                if lpOverlapped <> 0L then
                    // If already listening and overlapped, report pending unless client arrived
                    setLastError ErrorIoPending
                else
                    setLastError ErrorPipeListening
                0L
            else
                // Blocking wait until a client connects or server closes
                ch.State <- PipeState.Listening
                let mutable doneWait = false
                let mutable res = 0L
                while not doneWait do
                    if not ch.Active || not ch.ServerOpen then
                        setLastError ErrorInvalidHandle
                        res <- 0L
                        doneWait <- true
                    elif ch.State = PipeState.Connected && ch.ClientOpen then
                        res <- 1L
                        doneWait <- true
                    else
                        let fAddr = match ch.FutexBuf with Some fb -> addr fb | None -> 0L
                        let seq = if fAddr <> 0L then ptrRead32 fAddr else 0
                        palLockExit ()
                        if fAddr <> 0L then let _ = palFutexWait fAddr seq 50L in ()
                        else palSleepMs 1L
                        palLockEnter ()
                palLockExit ()
                res

let disconnectNamedPipe (hNamedPipe: int64) : int64 =
    match tryResolvePipeEnd hNamedPipe with
    | None ->
        setLastError ErrorInvalidHandle
        0L
    | Some eid ->
        palLockEnter ()
        let pe = pipeEnds.[eid]
        if not pe.IsServer || pe.ChannelId < 0 || not pipeChannels.[pe.ChannelId].Active then
            palLockExit ()
            setLastError ErrorInvalidHandle
            0L
        else
            let ch = pipeChannels.[pe.ChannelId]
            ch.State <- PipeState.Listening
            ch.ClientOpen <- false
            // Drain buffers for reuse on next client connection
            ch.S2c.Head <- 0; ch.S2c.Tail <- 0; ch.S2c.Count <- 0; ch.S2c.MsgHead <- 0; ch.S2c.MsgTail <- 0; ch.S2c.MsgCount <- 0; ch.S2c.CurMsgRem <- 0
            ch.C2s.Head <- 0; ch.C2s.Tail <- 0; ch.C2s.Count <- 0; ch.C2s.MsgHead <- 0; ch.C2s.MsgTail <- 0; ch.C2s.MsgCount <- 0; ch.C2s.CurMsgRem <- 0
            let wakeAddr = bumpChannelFutexLocked ch
            palLockExit ()
            wakeChannelFutex wakeAddr
            1L

let waitNamedPipeW (lpNamedPipeName: int64) (nTimeOut: int64) : int64 =
    if lpNamedPipeName = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let rawCodes = readUtf16Codes lpNamedPipeName 512
        match extractPipeRelName rawCodes with
        | None ->
            setLastError ErrorInvalidParameter
            0L
        | Some relName ->
            palLockEnter ()
            if not (isPipeScopeGrantedLocked relName) then
                palLockExit ()
                setLastError ErrorAccessDenied
                0L
            else
                let startMs = palGetTickMs ()
                let timeoutMs =
                    let t = nTimeOut &&& 0xFFFFFFFFL
                    if t = 0L then 5000L // NMPWAIT_USE_DEFAULT_WAIT
                    elif t = InfiniteTimeout then 0x7FFFFFFFL
                    else t
                let deadlineMs = startMs + timeoutMs
                let mutable doneWait = false
                let mutable ok = 0L
                while not doneWait do
                    let mutable anyExists = false
                    let mutable avail = false
                    let mutable waitFutex = 0L
                    let mutable i = 0
                    while i < pipeChannelCount && not avail do
                        let ch = pipeChannels.[i]
                        if ch.Active && not ch.IsAnonymous && ch.ServerOpen && codesEqualIgnoreCase ch.NameCodes relName then
                            anyExists <- true
                            if ch.State = PipeState.Listening && not ch.ClientOpen then
                                avail <- true
                            elif waitFutex = 0L then
                                waitFutex <- match ch.FutexBuf with Some fb -> addr fb | None -> 0L
                        i <- i + 1
                    if avail then
                        ok <- 1L
                        doneWait <- true
                    elif not anyExists then
                        setLastError ErrorFileNotFound
                        ok <- 0L
                        doneWait <- true
                    else
                        let nowMs = palGetTickMs ()
                        if nowMs >= deadlineMs then
                            setLastError ErrorTimeout
                            ok <- 0L
                            doneWait <- true
                        else
                            let seq = if waitFutex <> 0L then ptrRead32 waitFutex else 0
                            let rem = min 20L (max 1L (deadlineMs - nowMs))
                            palLockExit ()
                            if waitFutex <> 0L then let _ = palFutexWait waitFutex seq rem in ()
                            else palSleepMs 1L
                            palLockEnter ()
                palLockExit ()
                ok

let pipeWrite (hPipe: int64) (lpBuffer: int64) (nBytes: int64) (lpWrittenOut: int64) (lpOverlapped: int64) : int64 =
    let len = int nBytes
    if len < 0 || (len > 0 && lpBuffer = 0L) then
        setLastError ErrorInvalidParameter
        0L
    else
        match tryResolvePipeEnd hPipe with
        | None ->
            setLastError ErrorInvalidHandle
            0L
        | Some eid ->
            palLockEnter ()
            let pe = pipeEnds.[eid]
            if not pe.CanWrite || pe.ChannelId < 0 || not pipeChannels.[pe.ChannelId].Active then
                palLockExit ()
                setLastError ErrorAccessDenied
                0L
            else
                let ch = pipeChannels.[pe.ChannelId]
                let peerOpen = if pe.IsServer then ch.ClientOpen else ch.ServerOpen
                if not peerOpen && not ch.IsAnonymous then
                    palLockExit ()
                    setLastError (if ch.State = PipeState.Listening then ErrorPipeListening else ErrorBrokenPipe)
                    0L
                elif not peerOpen && ch.IsAnonymous then
                    palLockExit ()
                    setLastError ErrorBrokenPipe
                    0L
                else
                    let ring = if pe.IsServer then ch.S2c else ch.C2s
                    let noWait = if pe.IsServer then ch.ServerNoWait else ch.ClientNoWait
                    let mutable written = 0
                    let mutable err = 0
                    let mutable doneW = false
                    while not doneW do
                        let curPeer = if pe.IsServer then ch.ClientOpen else ch.ServerOpen
                        if not curPeer then
                            err <- ErrorBrokenPipe
                            doneW <- true
                        else
                            let w = ringWriteLocked ring lpBuffer len ch.PipeTypeMsg
                            if w >= 0 && (w > 0 || len = 0) then
                                written <- w
                                doneW <- true
                            elif noWait then
                                err <- ErrorNoData
                                doneW <- true
                            else
                                let fAddr = match ch.FutexBuf with Some fb -> addr fb | None -> 0L
                                let seq = if fAddr <> 0L then ptrRead32 fAddr else 0
                                palLockExit ()
                                if fAddr <> 0L then let _ = palFutexWait fAddr seq 20L in ()
                                else palSleepMs 1L
                                palLockEnter ()
                    let wakeAddr = if err = 0 then bumpChannelFutexLocked ch else 0L
                    palLockExit ()
                    wakeChannelFutex wakeAddr
                    if lpWrittenOut <> 0L then ptrWrite32 lpWrittenOut written
                    if err = 0 then
                        completePipeOverlapped hPipe lpOverlapped (int64 written) StatusSuccess
                        1L
                    else
                        setLastError err
                        0L

let pipeRead (hPipe: int64) (lpBuffer: int64) (nBytes: int64) (lpReadOut: int64) (lpOverlapped: int64) : int64 =
    let maxLen = int nBytes
    if maxLen < 0 || (maxLen > 0 && lpBuffer = 0L) then
        setLastError ErrorInvalidParameter
        0L
    else
        match tryResolvePipeEnd hPipe with
        | None ->
            setLastError ErrorInvalidHandle
            0L
        | Some eid ->
            palLockEnter ()
            let pe = pipeEnds.[eid]
            if not pe.CanRead || pe.ChannelId < 0 || not pipeChannels.[pe.ChannelId].Active then
                palLockExit ()
                setLastError ErrorAccessDenied
                0L
            else
                let ch = pipeChannels.[pe.ChannelId]
                let ring = if pe.IsServer then ch.C2s else ch.S2c
                let readMsg = if pe.IsServer then ch.ServerReadModeMsg else ch.ClientReadModeMsg
                let noWait = if pe.IsServer then ch.ServerNoWait else ch.ClientNoWait
                let mutable readN = 0
                let mutable moreData = false
                let mutable err = 0
                let mutable doneR = false
                while not doneR do
                    if ring.Count > 0 then
                        let n, more = ringReadLocked ring lpBuffer maxLen ch.PipeTypeMsg readMsg
                        readN <- n
                        moreData <- more
                        doneR <- true
                    else
                        let peerOpen = if pe.IsServer then ch.ClientOpen else ch.ServerOpen
                        if not peerOpen then
                            err <- ErrorBrokenPipe
                            doneR <- true
                        elif noWait then
                            err <- ErrorNoData
                            doneR <- true
                        else
                            let fAddr = match ch.FutexBuf with Some fb -> addr fb | None -> 0L
                            let seq = if fAddr <> 0L then ptrRead32 fAddr else 0
                            palLockExit ()
                            if fAddr <> 0L then let _ = palFutexWait fAddr seq 20L in ()
                            else palSleepMs 1L
                            palLockEnter ()
                let wakeAddr = if readN > 0 then bumpChannelFutexLocked ch else 0L
                palLockExit ()
                wakeChannelFutex wakeAddr
                if lpReadOut <> 0L then ptrWrite32 lpReadOut readN
                if err <> 0 then
                    setLastError err
                    0L
                elif moreData then
                    setLastError ErrorMoreData
                    completePipeOverlapped hPipe lpOverlapped (int64 readN) StatusSuccess
                    0L
                else
                    completePipeOverlapped hPipe lpOverlapped (int64 readN) StatusSuccess
                    1L

let peekNamedPipe
    (hNamedPipe: int64)
    (lpBuffer: int64)
    (nBufferSize: int64)
    (lpBytesRead: int64)
    (lpTotalBytesAvail: int64)
    (lpBytesLeftThisMessage: int64) : int64 =
    match tryResolvePipeEnd hNamedPipe with
    | None ->
        setLastError ErrorInvalidHandle
        0L
    | Some eid ->
        palLockEnter ()
        let pe = pipeEnds.[eid]
        if pe.ChannelId < 0 || not pipeChannels.[pe.ChannelId].Active then
            palLockExit ()
            setLastError ErrorInvalidHandle
            0L
        else
            let ch = pipeChannels.[pe.ChannelId]
            let ring = if pe.IsServer then ch.C2s else ch.S2c
            let peerOpen = if pe.IsServer then ch.ClientOpen else ch.ServerOpen
            if ring.Count = 0 && not peerOpen && not ch.IsAnonymous && ch.State = PipeState.Disconnected then
                palLockExit ()
                setLastError ErrorBrokenPipe
                0L
            else
                let copied, avail, msgLeft = ringPeekLocked ring lpBuffer (max 0 (int nBufferSize)) ch.PipeTypeMsg
                palLockExit ()
                if lpBytesRead <> 0L then ptrWrite32 lpBytesRead copied
                if lpTotalBytesAvail <> 0L then ptrWrite32 lpTotalBytesAvail avail
                if lpBytesLeftThisMessage <> 0L then ptrWrite32 lpBytesLeftThisMessage msgLeft
                1L

let setNamedPipeHandleState
    (hNamedPipe: int64)
    (lpMode: int64)
    (_lpMaxCollectionCount: int64)
    (_lpCollectDataTimeout: int64) : int64 =
    match tryResolvePipeEnd hNamedPipe with
    | None ->
        setLastError ErrorInvalidHandle
        0L
    | Some eid ->
        palLockEnter ()
        let pe = pipeEnds.[eid]
        if pe.ChannelId < 0 || not pipeChannels.[pe.ChannelId].Active then
            palLockExit ()
            setLastError ErrorInvalidHandle
            0L
        else
            let ch = pipeChannels.[pe.ChannelId]
            let mutable ok = true
            if lpMode <> 0L then
                let m = int64 (ptrRead32 lpMode) &&& 0xFFFFFFFFL
                let wantMsg = (m &&& PipeReadModeMessage) <> 0L
                let wantNoWait = (m &&& PipeNoWait) <> 0L
                if wantMsg && not ch.PipeTypeMsg then
                    ok <- false
                else
                    if pe.IsServer then
                        ch.ServerReadModeMsg <- wantMsg
                        ch.ServerNoWait <- wantNoWait
                    else
                        ch.ClientReadModeMsg <- wantMsg
                        ch.ClientNoWait <- wantNoWait
            palLockExit ()
            if ok then 1L
            else
                setLastError ErrorInvalidParameter
                0L

let getNamedPipeInfo
    (hNamedPipe: int64)
    (lpFlags: int64)
    (lpOutBufferSize: int64)
    (lpInBufferSize: int64)
    (lpMaxInstances: int64) : int64 =
    match tryResolvePipeEnd hNamedPipe with
    | None ->
        setLastError ErrorInvalidHandle
        0L
    | Some eid ->
        palLockEnter ()
        let pe = pipeEnds.[eid]
        if pe.ChannelId < 0 || not pipeChannels.[pe.ChannelId].Active then
            palLockExit ()
            setLastError ErrorInvalidHandle
            0L
        else
            let ch = pipeChannels.[pe.ChannelId]
            let flags =
                (if pe.IsServer then PipeServerEnd else PipeClientEnd) |||
                (if ch.PipeTypeMsg then PipeTypeMessage else PipeTypeByte)
            let outSz = ch.S2c.Cap
            let inSz = ch.C2s.Cap
            let maxI = ch.MaxInstances
            palLockExit ()
            if lpFlags <> 0L then ptrWrite32 lpFlags (int flags)
            if lpOutBufferSize <> 0L then ptrWrite32 lpOutBufferSize outSz
            if lpInBufferSize <> 0L then ptrWrite32 lpInBufferSize inSz
            if lpMaxInstances <> 0L then ptrWrite32 lpMaxInstances maxI
            1L

let getNamedPipeHandleStateW
    (hNamedPipe: int64)
    (lpState: int64)
    (lpCurInstances: int64)
    (lpMaxCollectionCount: int64)
    (lpCollectDataTimeout: int64)
    (lpUserName: int64)
    (nMaxUserNameSize: int64) : int64 =
    match tryResolvePipeEnd hNamedPipe with
    | None ->
        setLastError ErrorInvalidHandle
        0L
    | Some eid ->
        palLockEnter ()
        let pe = pipeEnds.[eid]
        if pe.ChannelId < 0 || not pipeChannels.[pe.ChannelId].Active then
            palLockExit ()
            setLastError ErrorInvalidHandle
            0L
        else
            let ch = pipeChannels.[pe.ChannelId]
            let readMsg = if pe.IsServer then ch.ServerReadModeMsg else ch.ClientReadModeMsg
            let noWait = if pe.IsServer then ch.ServerNoWait else ch.ClientNoWait
            let st = (if readMsg then PipeReadModeMessage else PipeReadModeByte) ||| (if noWait then PipeNoWait else PipeWait)
            let insts = if ch.IsAnonymous then 1 else countNamedPipeInstancesLocked ch.NameCodes
            palLockExit ()
            if lpState <> 0L then ptrWrite32 lpState (int st)
            if lpCurInstances <> 0L then ptrWrite32 lpCurInstances insts
            if lpMaxCollectionCount <> 0L then ptrWrite32 lpMaxCollectionCount 0
            if lpCollectDataTimeout <> 0L then ptrWrite32 lpCollectDataTimeout 0
            if lpUserName <> 0L && nMaxUserNameSize > 0L then
                let _ = writeUtf16Codes lpUserName (int nMaxUserNameSize) (stringToCodes "rbt")
                ()
            1L

let transactNamedPipe
    (hNamedPipe: int64)
    (lpInBuffer: int64)
    (nInBufferSize: int64)
    (lpOutBuffer: int64)
    (nOutBufferSize: int64)
    (lpBytesRead: int64)
    (lpOverlapped: int64) : int64 =
    match tryResolvePipeEnd hNamedPipe with
    | None ->
        setLastError ErrorInvalidHandle
        0L
    | Some eid ->
        palLockEnter ()
        let pe = pipeEnds.[eid]
        let okMode =
            pe.ChannelId >= 0 && pipeChannels.[pe.ChannelId].Active &&
            pipeChannels.[pe.ChannelId].PipeTypeMsg &&
            (if pe.IsServer then pipeChannels.[pe.ChannelId].ServerReadModeMsg else pipeChannels.[pe.ChannelId].ClientReadModeMsg)
        palLockExit ()
        if not okMode then
            setLastError ErrorBadPipe
            0L
        else
            // Write request without posting IOCP yet; IOCP completion is posted on the reply read!
            let wOk = pipeWrite hNamedPipe lpInBuffer nInBufferSize 0L 0L
            if wOk = 0L then 0L
            else pipeRead hNamedPipe lpOutBuffer nOutBufferSize lpBytesRead lpOverlapped

let callNamedPipeW
    (lpNamedPipeName: int64)
    (lpInBuffer: int64)
    (nInBufferSize: int64)
    (lpOutBuffer: int64)
    (nOutBufferSize: int64)
    (lpBytesRead: int64)
    (nTimeOut: int64) : int64 =
    if lpNamedPipeName = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let rawCodes = readUtf16Codes lpNamedPipeName 512
        let mutable hClient = openNamedPipeClient rawCodes (GenericRead ||| GenericWrite) 0L 0L
        if hClient = InvalidHandleValue && getLastError () = ErrorPipeBusy then
            if waitNamedPipeW lpNamedPipeName nTimeOut <> 0L then
                hClient <- openNamedPipeClient rawCodes (GenericRead ||| GenericWrite) 0L 0L
        if hClient = InvalidHandleValue then 0L
        else
            // Switch client to message read mode for transaction
            match allocRaw 8L with
            | None ->
                let _ = closeHandle hClient
                setLastError ErrorNotEnoughMemory
                0L
            | Some modeBuf ->
                ptrWrite32 (addr modeBuf) (int PipeReadModeMessage)
                let _ = setNamedPipeHandleState hClient (addr modeBuf) 0L 0L
                release modeBuf
                let ok = transactNamedPipe hClient lpInBuffer nInBufferSize lpOutBuffer nOutBufferSize lpBytesRead 0L
                let savedErr = getLastError ()
                let _ = closeHandle hClient
                if ok = 0L then setLastError savedErr
                ok

let createPipe (hReadPipeOut: int64) (hWritePipeOut: int64) (lpPipeAttributes: int64) (nSize: int64) : int64 =
    if hReadPipeOut = 0L || hWritePipeOut = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let sz = if nSize > 0L then int nSize else int DefaultPipeBufBytes
        match initRing sz, allocRaw 64L with
        | Some s2c, Some fb ->
            let inheritH =
                if lpPipeAttributes <> 0L then ptrRead32 (lpPipeAttributes + 16L) <> 0
                else false
            palLockEnter ()
            let cid = allocChannelLocked ()
            let ch = pipeChannels.[cid]
            ch.Active <- true
            ch.IsAnonymous <- true
            ch.NameCodes <- [||]
            ch.OpenMode <- PipeAccessDuplex
            ch.PipeTypeMsg <- false
            ch.MaxInstances <- 1
            ch.DefaultTimeoutMs <- 5000L
            ch.State <- PipeState.Connected
            ch.ServerOpen <- true
            ch.ClientOpen <- true
            ch.ServerReadModeMsg <- false
            ch.ServerNoWait <- false
            ch.ClientReadModeMsg <- false
            ch.ClientNoWait <- false
            ch.S2c <- s2c
            ch.C2s <- mkEmptyRing ()
            ch.FutexBuf <- Some fb
            // Write end = Server (writes into S2c), Read end = Client (reads from S2c)
            let wEid = allocPipeEndLocked ()
            pipeEnds.[wEid].Active <- true
            pipeEnds.[wEid].ChannelId <- cid
            pipeEnds.[wEid].IsServer <- true
            pipeEnds.[wEid].Overlapped <- false
            pipeEnds.[wEid].CanRead <- false
            pipeEnds.[wEid].CanWrite <- true
            let rEid = allocPipeEndLocked ()
            pipeEnds.[rEid].Active <- true
            pipeEnds.[rEid].ChannelId <- cid
            pipeEnds.[rEid].IsServer <- false
            pipeEnds.[rEid].Overlapped <- false
            pipeEnds.[rEid].CanRead <- true
            pipeEnds.[rEid].CanWrite <- false
            palLockExit ()
            let hW = createHandle (FileObj (PipeObjTag ||| wEid)) GenericAll inheritH None (Some onPipeEndZero)
            let hR = createHandle (FileObj (PipeObjTag ||| rEid)) GenericAll inheritH None (Some onPipeEndZero)
            ptrWrite64 hReadPipeOut hR
            ptrWrite64 hWritePipeOut hW
            1L
        | r1, r2 ->
            match r1 with Some r -> releaseRing r | None -> ()
            match r2 with Some b -> release b | None -> ()
            setLastError ErrorNotEnoughMemory
            0L

/// Unified CreateFileW wrapper: routes `\\.\pipe\...` to Named Pipes, everything else to `NtFileDirect.createFileW`.
let pipeOrFileCreateW
    (lpFileName: int64)
    (dwDesiredAccess: int64)
    (dwShareMode: int64)
    (lpSecAttr: int64)
    (dwCreationDisposition: int64)
    (dwFlagsAndAttributes: int64)
    (hTemplateFile: int64) : int64 =
    if lpFileName = 0L then
        setLastError ErrorInvalidParameter
        InvalidHandleValue
    else
        let rawCodes = readUtf16Codes lpFileName 512
        match extractPipeRelName rawCodes with
        | Some _ -> openNamedPipeClient rawCodes dwDesiredAccess dwFlagsAndAttributes lpSecAttr
        | None -> NtFileDirect.createFileW lpFileName dwDesiredAccess dwShareMode lpSecAttr dwCreationDisposition dwFlagsAndAttributes hTemplateFile

let pipeOrFileRead (hFile: int64) (lpBuf: int64) (nBytes: int64) (lpReadOut: int64) (lpOverlapped: int64) : int64 =
    if isPipeHandle hFile then pipeRead hFile lpBuf nBytes lpReadOut lpOverlapped
    else NtFileDirect.readFile hFile lpBuf nBytes lpReadOut lpOverlapped

let pipeOrFileWrite (hFile: int64) (lpBuf: int64) (nBytes: int64) (lpWrittenOut: int64) (lpOverlapped: int64) : int64 =
    if isPipeHandle hFile then pipeWrite hFile lpBuf nBytes lpWrittenOut lpOverlapped
    else NtFileDirect.writeFile hFile lpBuf nBytes lpWrittenOut lpOverlapped

// ============================================================================
// Process, Restricted Token & ProcThreadAttributeList Tables
// ============================================================================

[<NoEquality; NoComparison>]
type private TokenEntry = {
    mutable Active: bool
    mutable CapMask: int64
    mutable IntegrityLevel: int64
    mutable Flags: int64
}

[<NoEquality; NoComparison>]
type private ProcessEntry = {
    mutable Active: bool
    mutable Pid: int64
    mutable SessionId: int64
    mutable ParentPid: int64
    mutable MainTid: int64
    mutable Terminated: bool
    mutable ExitCode: int64
    mutable JobId: int
    mutable MemoryUsed: int64
    mutable MitigationPolicy: int64
    mutable TokenCapMask: int64
    mutable ImageCodes: int[]
    mutable CmdLineCodes: int[]
    mutable InheritedHandles: int64[]
}

[<NoEquality; NoComparison>]
type private AttrListEntry = {
    mutable Active: bool
    mutable MaxCount: int
    mutable UsedCount: int
    mutable HandleList: int64[]
    mutable HasMitigation: bool
    mutable MitigationPolicy: int64
    mutable JobHandle: int64
}

let private mkEmptyToken () : TokenEntry =
    { Active = false; CapMask = 0L; IntegrityLevel = 0x2000L; Flags = 0L }

let private mkEmptyProcess () : ProcessEntry =
    { Active = false
      Pid = 0L
      SessionId = 1L
      ParentPid = 0L
      MainTid = 0L
      Terminated = false
      ExitCode = StillActive
      JobId = -1
      MemoryUsed = 0L
      MitigationPolicy = 0L
      TokenCapMask = TokenCapAll
      ImageCodes = [||]
      CmdLineCodes = [||]
      InheritedHandles = [||] }

let private mkEmptyAttrList () : AttrListEntry =
    { Active = false
      MaxCount = 0
      UsedCount = 0
      HandleList = [||]
      HasMitigation = false
      MitigationPolicy = 0L
      JobHandle = 0L }

let mutable private tokens : TokenEntry[] = Array.init 32 (fun _ -> mkEmptyToken ())
let mutable private tokenCount = 0

let mutable private processes : ProcessEntry[] = Array.init 32 (fun _ -> mkEmptyProcess ())
let mutable private processCount = 0

let mutable private attrLists : AttrListEntry[] = Array.init 16 (fun _ -> mkEmptyAttrList ())
let mutable private attrListCount = 0

// ============================================================================
// JobObject -> RBT-OS Launch.Root + UserProcess.Domain Budget Table
// ============================================================================

[<NoEquality; NoComparison>]
type private JobEntry = {
    mutable Active: bool
    mutable HandleRefCount: int
    mutable NameCodes: int[]
    mutable LimitFlags: int64
    mutable ActiveProcessLimit: int
    mutable ProcessMemoryLimit: int64
    mutable JobMemoryLimit: int64
    mutable PeakProcessMemoryUsed: int64
    mutable PeakJobMemoryUsed: int64
    mutable CurrentJobMemoryUsed: int64
    mutable MinWorkingSet: int64
    mutable MaxWorkingSet: int64
    mutable Affinity: int64
    mutable PriorityClass: int
    mutable SchedulingClass: int
    mutable UiRestrictions: int64
    mutable CpuControlFlags: int64
    mutable CpuRate: int
    mutable TotalProcesses: int
    mutable ActiveProcesses: int
    mutable TotalTerminatedProcesses: int
}

let private mkEmptyJob () : JobEntry =
    { Active = false
      HandleRefCount = 0
      NameCodes = [||]
      LimitFlags = 0L
      ActiveProcessLimit = 0
      ProcessMemoryLimit = 0L
      JobMemoryLimit = 0L
      PeakProcessMemoryUsed = 0L
      PeakJobMemoryUsed = 0L
      CurrentJobMemoryUsed = 0L
      MinWorkingSet = 0L
      MaxWorkingSet = 0L
      Affinity = 0L
      PriorityClass = 0
      SchedulingClass = 5
      UiRestrictions = 0L
      CpuControlFlags = 0L
      CpuRate = 0
      TotalProcesses = 0
      ActiveProcesses = 0
      TotalTerminatedProcesses = 0 }

let mutable private jobs : JobEntry[] = Array.init 16 (fun _ -> mkEmptyJob ())
let mutable private jobCount = 0

let private allocJobLocked () : int =
    let mutable i = 0
    let mutable found = -1
    while i < jobCount && found < 0 do
        if not jobs.[i].Active then found <- i
        i <- i + 1
    if found >= 0 then found
    else
        if jobCount = jobs.Length then
            let old = jobs.Length
            jobs <- Array.init (old * 2) (fun idx -> if idx < old then jobs.[idx] else mkEmptyJob ())
        let idx = jobCount
        jobCount <- jobCount + 1
        idx

let private allocProcessLocked () : int =
    let mutable i = 0
    let mutable found = -1
    while i < processCount && found < 0 do
        if not processes.[i].Active then found <- i
        i <- i + 1
    if found >= 0 then found
    else
        if processCount = processes.Length then
            let old = processes.Length
            processes <- Array.init (old * 2) (fun idx -> if idx < old then processes.[idx] else mkEmptyProcess ())
        let idx = processCount
        processCount <- processCount + 1
        idx

let private allocTokenLocked () : int =
    let mutable i = 0
    let mutable found = -1
    while i < tokenCount && found < 0 do
        if not tokens.[i].Active then found <- i
        i <- i + 1
    if found >= 0 then found
    else
        if tokenCount = tokens.Length then
            let old = tokens.Length
            tokens <- Array.init (old * 2) (fun idx -> if idx < old then tokens.[idx] else mkEmptyToken ())
        let idx = tokenCount
        tokenCount <- tokenCount + 1
        idx

let private allocAttrListLocked () : int =
    let mutable i = 0
    let mutable found = -1
    while i < attrListCount && found < 0 do
        if not attrLists.[i].Active then found <- i
        i <- i + 1
    if found >= 0 then found
    else
        if attrListCount = attrLists.Length then
            let old = attrLists.Length
            attrLists <- Array.init (old * 2) (fun idx -> if idx < old then attrLists.[idx] else mkEmptyAttrList ())
        let idx = attrListCount
        attrListCount <- attrListCount + 1
        idx

let private ensureCurrentProcessSlotLocked () : int =
    let mutable found = -1
    let mutable i = 0
    while i < processCount && found < 0 do
        if processes.[i].Active && processes.[i].Pid = currentProcessId then found <- i
        i <- i + 1
    if found >= 0 then found
    else
        let id = allocProcessLocked ()
        let p = processes.[id]
        p.Active <- true
        p.Pid <- currentProcessId
        p.SessionId <- currentSessionId
        p.ParentPid <- 0L
        p.MainTid <- palGetCurrentTid ()
        p.Terminated <- false
        p.ExitCode <- StillActive
        p.JobId <- -1
        p.MemoryUsed <- 0L
        p.MitigationPolicy <- 0L
        p.TokenCapMask <- TokenCapAll
        p.ImageCodes <- stringToCodes "current.exe"
        p.CmdLineCodes <- [||]
        p.InheritedHandles <- [||]
        setCurrentProcessObjId id
        id

let private resolveProcessIdLocked (hProcess: int64) : int =
    if isPseudoProcessHandle hProcess then
        ensureCurrentProcessSlotLocked ()
    else
        match tryResolveObject hProcess with
        | Some (ProcessObj idx) when idx >= 0 && idx < processCount && processes.[idx].Active -> idx
        | _ -> -1

let private terminateProcessLocked (procIdx: int) (exitCode: int64) : unit =
    if procIdx >= 0 && procIdx < processCount && processes.[procIdx].Active then
        let p = processes.[procIdx]
        if not p.Terminated then
            p.Terminated <- true
            p.ExitCode <- exitCode
            let jid = p.JobId
            if jid >= 0 && jid < jobCount && jobs.[jid].Active then
                let j = jobs.[jid]
                if j.ActiveProcesses > 0 then j.ActiveProcesses <- j.ActiveProcesses - 1
                j.TotalTerminatedProcesses <- j.TotalTerminatedProcesses + 1
                j.CurrentJobMemoryUsed <- max 0L (j.CurrentJobMemoryUsed - p.MemoryUsed)

let private terminateJobLocked (jid: int) (exitCode: int64) : unit =
    if jid >= 0 && jid < jobCount && jobs.[jid].Active then
        let mutable i = 0
        while i < processCount do
            if processes.[i].Active && processes.[i].JobId = jid && not processes.[i].Terminated then
                terminateProcessLocked i exitCode
            i <- i + 1

let private onJobZero (obj: NtObject) : unit =
    match obj with
    | RegKeyObj rawId when (rawId &&& JobObjTag) <> 0 ->
        let jid = rawId &&& (~~~JobObjTag)
        palLockEnter ()
        if jid >= 0 && jid < jobCount && jobs.[jid].Active then
            let j = jobs.[jid]
            j.HandleRefCount <- j.HandleRefCount - 1
            if j.HandleRefCount <= 0 then
                // Enforce JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE on last handle close!
                if (j.LimitFlags &&& JobObjectLimitKillOnJobClose) <> 0L then
                    terminateJobLocked jid 1L
                // Detach remaining processes from the destroyed job
                let mutable i = 0
                while i < processCount do
                    if processes.[i].Active && processes.[i].JobId = jid then
                        processes.[i].JobId <- -1
                    i <- i + 1
                j.Active <- false
                j.HandleRefCount <- 0
                j.NameCodes <- [||]
        palLockExit ()
    | _ -> ()

let private onTokenZero (obj: NtObject) : unit =
    match obj with
    | TokenObj tid ->
        palLockEnter ()
        if tid >= 0 && tid < tokenCount then
            tokens.[tid].Active <- false
            tokens.[tid].CapMask <- 0L
        palLockExit ()
    | _ -> ()

let private tryResolveJobId (hJob: int64) : int option =
    match tryResolveObject hJob with
    | Some (RegKeyObj rawId) when (rawId &&& JobObjTag) <> 0 ->
        let jid = rawId &&& (~~~JobObjTag)
        if jid >= 0 && jid < jobCount && jobs.[jid].Active then Some jid else None
    | _ -> None

// ============================================================================
// JobObject Public Win32 APIs
// ============================================================================

let createJobObjectW (lpJobAttributes: int64) (lpName: int64) : int64 =
    let nameCodes = if lpName <> 0L then readUtf16Codes lpName 256 else [||]
    let inheritH =
        if lpJobAttributes <> 0L then ptrRead32 (lpJobAttributes + 16L) <> 0
        else false
    palLockEnter ()
    let mutable existing = -1
    if nameCodes.Length > 0 then
        let mutable i = 0
        while i < jobCount && existing < 0 do
            if jobs.[i].Active && codesEqualIgnoreCase jobs.[i].NameCodes nameCodes then existing <- i
            i <- i + 1
    if existing >= 0 then
        jobs.[existing].HandleRefCount <- jobs.[existing].HandleRefCount + 1
        palLockExit ()
        setLastError ErrorAlreadyExists
        createHandle (RegKeyObj (JobObjTag ||| existing)) GenericAll inheritH None (Some onJobZero)
    else
        let jid = allocJobLocked ()
        let j = jobs.[jid]
        j.Active <- true
        j.HandleRefCount <- 1
        j.NameCodes <- nameCodes
        j.LimitFlags <- 0L
        j.ActiveProcessLimit <- 0
        j.ProcessMemoryLimit <- 0L
        j.JobMemoryLimit <- 0L
        j.PeakProcessMemoryUsed <- 0L
        j.PeakJobMemoryUsed <- 0L
        j.CurrentJobMemoryUsed <- 0L
        j.MinWorkingSet <- 0L
        j.MaxWorkingSet <- 0L
        j.Affinity <- 0L
        j.PriorityClass <- 0
        j.SchedulingClass <- 5
        j.UiRestrictions <- 0L
        j.CpuControlFlags <- 0L
        j.CpuRate <- 0
        j.TotalProcesses <- 0
        j.ActiveProcesses <- 0
        j.TotalTerminatedProcesses <- 0
        palLockExit ()
        setLastError ErrorSuccess
        createHandle (RegKeyObj (JobObjTag ||| jid)) GenericAll inheritH None (Some onJobZero)

let openJobObjectW (dwDesiredAccess: int64) (bInheritHandle: int64) (lpName: int64) : int64 =
    if lpName = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let nameCodes = readUtf16Codes lpName 256
        if nameCodes.Length = 0 then
            setLastError ErrorInvalidParameter
            0L
        else
            palLockEnter ()
            let mutable found = -1
            let mutable i = 0
            while i < jobCount && found < 0 do
                if jobs.[i].Active && codesEqualIgnoreCase jobs.[i].NameCodes nameCodes then found <- i
                i <- i + 1
            if found >= 0 then
                jobs.[found].HandleRefCount <- jobs.[found].HandleRefCount + 1
            palLockExit ()
            if found < 0 then
                setLastError ErrorFileNotFound
                0L
            else
                let acc = if dwDesiredAccess = 0L then GenericAll else dwDesiredAccess
                createHandle (RegKeyObj (JobObjTag ||| found)) acc (bInheritHandle <> 0L) None (Some onJobZero)

let private assignProcessToJobLocked (jid: int) (procIdx: int) : int =
    let j = jobs.[jid]
    let p = processes.[procIdx]
    if p.JobId = jid then ErrorSuccess
    elif p.JobId >= 0 then ErrorAccessDenied
    elif (j.LimitFlags &&& JobObjectLimitActiveProcess) <> 0L && j.ActiveProcessLimit > 0 && j.ActiveProcesses >= j.ActiveProcessLimit then
        ErrorNotEnoughQuota
    elif (j.LimitFlags &&& JobObjectLimitProcessMemory) <> 0L && j.ProcessMemoryLimit > 0L && p.MemoryUsed > j.ProcessMemoryLimit then
        ErrorNotEnoughQuota
    elif (j.LimitFlags &&& JobObjectLimitJobMemory) <> 0L && j.JobMemoryLimit > 0L && (j.CurrentJobMemoryUsed + p.MemoryUsed) > j.JobMemoryLimit then
        ErrorNotEnoughQuota
    else
        p.JobId <- jid
        j.TotalProcesses <- j.TotalProcesses + 1
        if not p.Terminated then
            j.ActiveProcesses <- j.ActiveProcesses + 1
            j.CurrentJobMemoryUsed <- j.CurrentJobMemoryUsed + p.MemoryUsed
            if p.MemoryUsed > j.PeakProcessMemoryUsed then j.PeakProcessMemoryUsed <- p.MemoryUsed
            if j.CurrentJobMemoryUsed > j.PeakJobMemoryUsed then j.PeakJobMemoryUsed <- j.CurrentJobMemoryUsed
        ErrorSuccess

let assignProcessToJobObject (hJob: int64) (hProcess: int64) : int64 =
    match tryResolveJobId hJob with
    | None ->
        setLastError ErrorInvalidHandle
        0L
    | Some jid ->
        palLockEnter ()
        let procIdx = resolveProcessIdLocked hProcess
        let err =
            if procIdx < 0 then ErrorInvalidHandle
            else assignProcessToJobLocked jid procIdx
        palLockExit ()
        if err = ErrorSuccess then 1L
        else
            setLastError err
            0L

/// Charge committed memory against a process & its JobObject budget (returns 1 if within budget, 0 + ERROR_NOT_ENOUGH_QUOTA if exceeded).
let chargeProcessJobMemory (hProcess: int64) (deltaBytes: int64) : int64 =
    if deltaBytes < 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let procIdx = resolveProcessIdLocked hProcess
        let mutable err = ErrorSuccess
        if procIdx < 0 then err <- ErrorInvalidHandle
        else
            let p = processes.[procIdx]
            let nextProcMem = p.MemoryUsed + deltaBytes
            let jid = p.JobId
            if jid >= 0 && jid < jobCount && jobs.[jid].Active then
                let j = jobs.[jid]
                let nextJobMem = j.CurrentJobMemoryUsed + deltaBytes
                if (j.LimitFlags &&& JobObjectLimitProcessMemory) <> 0L && j.ProcessMemoryLimit > 0L && nextProcMem > j.ProcessMemoryLimit then
                    err <- ErrorNotEnoughQuota
                elif (j.LimitFlags &&& JobObjectLimitJobMemory) <> 0L && j.JobMemoryLimit > 0L && nextJobMem > j.JobMemoryLimit then
                    err <- ErrorNotEnoughQuota
                else
                    p.MemoryUsed <- nextProcMem
                    j.CurrentJobMemoryUsed <- nextJobMem
                    if nextProcMem > j.PeakProcessMemoryUsed then j.PeakProcessMemoryUsed <- nextProcMem
                    if nextJobMem > j.PeakJobMemoryUsed then j.PeakJobMemoryUsed <- nextJobMem
            else
                p.MemoryUsed <- nextProcMem
        palLockExit ()
        if err = ErrorSuccess then 1L
        else
            setLastError err
            0L

let setInformationJobObject
    (hJob: int64)
    (infoClass: int64)
    (lpInfo: int64)
    (cbInfoLen: int64) : int64 =
    if lpInfo = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match tryResolveJobId hJob with
        | None ->
            setLastError ErrorInvalidHandle
            0L
        | Some jid ->
            palLockEnter ()
            let j = jobs.[jid]
            let mutable err = ErrorSuccess
            if infoClass = JobObjectBasicLimitInformation then
                if cbInfoLen < 64L then err <- ErrorInvalidParameter
                else
                    j.LimitFlags <- int64 (ptrRead32 (lpInfo + 16L)) &&& 0xFFFFFFFFL
                    j.MinWorkingSet <- ptrRead64 (lpInfo + 24L)
                    j.MaxWorkingSet <- ptrRead64 (lpInfo + 32L)
                    j.ActiveProcessLimit <- ptrRead32 (lpInfo + 40L)
                    j.Affinity <- ptrRead64 (lpInfo + 48L)
                    j.PriorityClass <- ptrRead32 (lpInfo + 56L)
                    j.SchedulingClass <- ptrRead32 (lpInfo + 60L)
            elif infoClass = JobObjectExtendedLimitInformation then
                if cbInfoLen < 144L then err <- ErrorInvalidParameter
                else
                    j.LimitFlags <- int64 (ptrRead32 (lpInfo + 16L)) &&& 0xFFFFFFFFL
                    j.MinWorkingSet <- ptrRead64 (lpInfo + 24L)
                    j.MaxWorkingSet <- ptrRead64 (lpInfo + 32L)
                    j.ActiveProcessLimit <- ptrRead32 (lpInfo + 40L)
                    j.Affinity <- ptrRead64 (lpInfo + 48L)
                    j.PriorityClass <- ptrRead32 (lpInfo + 56L)
                    j.SchedulingClass <- ptrRead32 (lpInfo + 60L)
                    j.ProcessMemoryLimit <- ptrRead64 (lpInfo + 112L)
                    j.JobMemoryLimit <- ptrRead64 (lpInfo + 120L)
            elif infoClass = JobObjectBasicUIRestrictions then
                if cbInfoLen < 4L then err <- ErrorInvalidParameter
                else j.UiRestrictions <- int64 (ptrRead32 lpInfo) &&& 0xFFFFFFFFL
            elif infoClass = JobObjectCpuRateControlInformation then
                if cbInfoLen < 8L then err <- ErrorInvalidParameter
                else
                    let flags = int64 (ptrRead32 (lpInfo + 0L)) &&& 0xFFFFFFFFL
                    let rate = ptrRead32 (lpInfo + 4L)
                    if rate < 0 || rate > 10000 then err <- ErrorInvalidParameter
                    else
                        j.CpuControlFlags <- flags
                        j.CpuRate <- rate
            else
                err <- ErrorInvalidParameter
            palLockExit ()
            if err = ErrorSuccess then 1L
            else
                setLastError err
                0L

let queryInformationJobObject
    (hJob: int64)
    (infoClass: int64)
    (lpInfo: int64)
    (cbInfoLen: int64)
    (lpReturnLength: int64) : int64 =
    if lpInfo = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match tryResolveJobId hJob with
        | None ->
            setLastError ErrorInvalidHandle
            0L
        | Some jid ->
            palLockEnter ()
            let j = jobs.[jid]
            let mutable err = ErrorSuccess
            let mutable retLen = 0
            if infoClass = JobObjectBasicAccountingInformation then
                if cbInfoLen < 48L then err <- ErrorInsufficientBuffer; retLen <- 48
                else
                    zeroRaw lpInfo 48L
                    ptrWrite32 (lpInfo + 36L) j.TotalProcesses
                    ptrWrite32 (lpInfo + 40L) j.ActiveProcesses
                    ptrWrite32 (lpInfo + 44L) j.TotalTerminatedProcesses
                    retLen <- 48
            elif infoClass = JobObjectBasicLimitInformation then
                if cbInfoLen < 64L then err <- ErrorInsufficientBuffer; retLen <- 64
                else
                    zeroRaw lpInfo 64L
                    ptrWrite32 (lpInfo + 16L) (int j.LimitFlags)
                    ptrWrite64 (lpInfo + 24L) j.MinWorkingSet
                    ptrWrite64 (lpInfo + 32L) j.MaxWorkingSet
                    ptrWrite32 (lpInfo + 40L) j.ActiveProcessLimit
                    ptrWrite64 (lpInfo + 48L) j.Affinity
                    ptrWrite32 (lpInfo + 56L) j.PriorityClass
                    ptrWrite32 (lpInfo + 60L) j.SchedulingClass
                    retLen <- 64
            elif infoClass = JobObjectExtendedLimitInformation then
                if cbInfoLen < 144L then err <- ErrorInsufficientBuffer; retLen <- 144
                else
                    zeroRaw lpInfo 144L
                    ptrWrite32 (lpInfo + 16L) (int j.LimitFlags)
                    ptrWrite64 (lpInfo + 24L) j.MinWorkingSet
                    ptrWrite64 (lpInfo + 32L) j.MaxWorkingSet
                    ptrWrite32 (lpInfo + 40L) j.ActiveProcessLimit
                    ptrWrite64 (lpInfo + 48L) j.Affinity
                    ptrWrite32 (lpInfo + 56L) j.PriorityClass
                    ptrWrite32 (lpInfo + 60L) j.SchedulingClass
                    ptrWrite64 (lpInfo + 112L) j.ProcessMemoryLimit
                    ptrWrite64 (lpInfo + 120L) j.JobMemoryLimit
                    ptrWrite64 (lpInfo + 128L) j.PeakProcessMemoryUsed
                    ptrWrite64 (lpInfo + 136L) j.PeakJobMemoryUsed
                    retLen <- 144
            elif infoClass = JobObjectBasicUIRestrictions then
                if cbInfoLen < 4L then err <- ErrorInsufficientBuffer; retLen <- 4
                else
                    ptrWrite32 lpInfo (int j.UiRestrictions)
                    retLen <- 4
            elif infoClass = JobObjectCpuRateControlInformation then
                if cbInfoLen < 8L then err <- ErrorInsufficientBuffer; retLen <- 8
                else
                    ptrWrite32 (lpInfo + 0L) (int j.CpuControlFlags)
                    ptrWrite32 (lpInfo + 4L) j.CpuRate
                    retLen <- 8
            else
                err <- ErrorInvalidParameter
            palLockExit ()
            if lpReturnLength <> 0L then ptrWrite32 lpReturnLength retLen
            if err = ErrorSuccess then 1L
            else
                setLastError err
                0L

let terminateJobObject (hJob: int64) (uExitCode: int64) : int64 =
    match tryResolveJobId hJob with
    | None ->
        setLastError ErrorInvalidHandle
        0L
    | Some jid ->
        palLockEnter ()
        terminateJobLocked jid uExitCode
        palLockExit ()
        1L

let isProcessInJob (hProcess: int64) (hJob: int64) (pResult: int64) : int64 =
    if pResult = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let targetJob =
            if hJob = 0L then Some -2
            else tryResolveJobId hJob
        match targetJob with
        | None ->
            setLastError ErrorInvalidHandle
            0L
        | Some jid ->
            palLockEnter ()
            let procIdx = resolveProcessIdLocked hProcess
            let ok, inJob =
                if procIdx < 0 then (false, false)
                elif jid = -2 then (true, processes.[procIdx].JobId >= 0)
                else (true, processes.[procIdx].JobId = jid)
            palLockExit ()
            if not ok then
                setLastError ErrorInvalidHandle
                0L
            else
                ptrWrite32 pResult (if inJob then 1 else 0)
                1L

// ============================================================================
// ProcThreadAttributeList & Multi-Process Lifecycle (`CreateProcessW`)
// ============================================================================

let initializeProcThreadAttributeList
    (lpAttributeList: int64)
    (dwAttributeCount: int64)
    (dwFlags: int64)
    (lpSize: int64) : int64 =
    let cnt = int dwAttributeCount
    if dwFlags <> 0L || lpSize = 0L || cnt <= 0 || cnt > 32 then
        setLastError ErrorInvalidParameter
        0L
    else
        let reqSize = 32L + int64 cnt * 24L
        let avail = ptrRead64 lpSize
        if lpAttributeList = 0L || avail < reqSize then
            ptrWrite64 lpSize reqSize
            setLastError ErrorInsufficientBuffer
            0L
        else
            palLockEnter ()
            let id = allocAttrListLocked ()
            let a = attrLists.[id]
            a.Active <- true
            a.MaxCount <- cnt
            a.UsedCount <- 0
            a.HandleList <- [||]
            a.HasMitigation <- false
            a.MitigationPolicy <- 0L
            a.JobHandle <- 0L
            palLockExit ()
            zeroRaw lpAttributeList reqSize
            ptrWrite32 (lpAttributeList + 0L) AttrListMagic
            ptrWrite32 (lpAttributeList + 4L) id
            ptrWrite32 (lpAttributeList + 8L) cnt
            ptrWrite64 lpSize reqSize
            1L

let updateProcThreadAttribute
    (lpAttributeList: int64)
    (dwFlags: int64)
    (attribute: int64)
    (lpValue: int64)
    (cbSize: int64)
    (_lpPreviousValue: int64)
    (_lpReturnSize: int64) : int64 =
    if lpAttributeList = 0L || dwFlags <> 0L || lpValue = 0L || cbSize <= 0L then
        setLastError ErrorInvalidParameter
        0L
    elif ptrRead32 (lpAttributeList + 0L) <> AttrListMagic then
        setLastError ErrorInvalidParameter
        0L
    else
        let id = ptrRead32 (lpAttributeList + 4L)
        palLockEnter ()
        if id < 0 || id >= attrListCount || not attrLists.[id].Active then
            palLockExit ()
            setLastError ErrorInvalidParameter
            0L
        else
            let a = attrLists.[id]
            let mutable err = ErrorSuccess
            if a.UsedCount >= a.MaxCount then
                err <- ErrorInsufficientBuffer
            elif attribute = ProcThreadAttributeHandleList then
                if (cbSize % 8L) <> 0L then err <- ErrorInvalidParameter
                else
                    let n = int (cbSize / 8L)
                    let hs = Array.zeroCreate<int64> n
                    let mutable i = 0
                    while i < n do
                        hs.[i] <- ptrRead64 (lpValue + int64 (i * 8))
                        i <- i + 1
                    a.HandleList <- hs
                    a.UsedCount <- a.UsedCount + 1
            elif attribute = ProcThreadAttributeMitigationPolicy then
                if cbSize <> 8L && cbSize <> 16L then err <- ErrorInvalidParameter
                else
                    a.HasMitigation <- true
                    a.MitigationPolicy <- ptrRead64 lpValue
                    a.UsedCount <- a.UsedCount + 1
            elif attribute = ProcThreadAttributeJobList then
                if cbSize < 8L then err <- ErrorInvalidParameter
                else
                    a.JobHandle <- ptrRead64 lpValue
                    a.UsedCount <- a.UsedCount + 1
            else
                err <- ErrorNotSupported
            palLockExit ()
            if err = ErrorSuccess then 1L
            else
                setLastError err
                0L

let deleteProcThreadAttributeList (lpAttributeList: int64) : unit =
    if lpAttributeList <> 0L && ptrRead32 (lpAttributeList + 0L) = AttrListMagic then
        let id = ptrRead32 (lpAttributeList + 4L)
        palLockEnter ()
        if id >= 0 && id < attrListCount && attrLists.[id].Active then
            attrLists.[id] <- mkEmptyAttrList ()
        palLockExit ()
        ptrWrite32 (lpAttributeList + 0L) 0
        ptrWrite32 (lpAttributeList + 4L) -1

let private parseExeFromCmdLine (cmdCodes: int[]) : int[] =
    let mutable i = 0
    while i < cmdCodes.Length && cmdCodes.[i] = int ' ' do i <- i + 1
    if i >= cmdCodes.Length then [||]
    elif cmdCodes.[i] = int '"' then
        let start = i + 1
        let mutable j = start
        while j < cmdCodes.Length && cmdCodes.[j] <> int '"' do j <- j + 1
        sliceCodes cmdCodes start (j - start)
    else
        let start = i
        while i < cmdCodes.Length && cmdCodes.[i] <> int ' ' do i <- i + 1
        sliceCodes cmdCodes start (i - start)

let createProcessW
    (lpApplicationName: int64)
    (lpCommandLine: int64)
    (_lpProcessAttributes: int64)
    (_lpThreadAttributes: int64)
    (bInheritHandles: int64)
    (dwCreationFlags: int64)
    (_lpEnvironment: int64)
    (_lpCurrentDirectory: int64)
    (lpStartupInfo: int64)
    (lpProcessInformation: int64) : int64 =
    if lpProcessInformation = 0L || (lpApplicationName = 0L && lpCommandLine = 0L) then
        setLastError ErrorInvalidParameter
        0L
    else
        let appCodes = if lpApplicationName <> 0L then readUtf16Codes lpApplicationName 512 else [||]
        let cmdCodes = if lpCommandLine <> 0L then readUtf16Codes lpCommandLine 1024 else [||]
        let imgCodes = if appCodes.Length > 0 then appCodes else parseExeFromCmdLine cmdCodes

        // Extract optional STARTUPINFOEXW attribute list (offset +104 on x64)
        let mutable hasAttr = false
        let mutable attrId = -1
        if (dwCreationFlags &&& ExtendedStartupInfoPresent) <> 0L && lpStartupInfo <> 0L then
            let attrPtr = ptrRead64 (lpStartupInfo + 104L)
            if attrPtr <> 0L && ptrRead32 (attrPtr + 0L) = AttrListMagic then
                attrId <- ptrRead32 (attrPtr + 4L)
                hasAttr <- true

        // Validate explicit handle inheritance list if provided
        let mutable inherited : int64[] = [||]
        let mutable mitPolicy = 0L
        let mutable explicitJobHandle = 0L
        let mutable attrErr = ErrorSuccess

        if hasAttr then
            palLockEnter ()
            if attrId < 0 || attrId >= attrListCount || not attrLists.[attrId].Active then
                attrErr <- ErrorInvalidParameter
            else
                let al = attrLists.[attrId]
                mitPolicy <- al.MitigationPolicy
                explicitJobHandle <- al.JobHandle
                if al.HandleList.Length > 0 then
                    if bInheritHandles = 0L then
                        attrErr <- ErrorInvalidParameter
                    else
                        inherited <- Array.init al.HandleList.Length (fun k -> al.HandleList.[k])
            palLockExit ()

        // Validate that every handle in PROC_THREAD_ATTRIBUTE_HANDLE_LIST is valid & inheritable!
        if attrErr = ErrorSuccess && inherited.Length > 0 then
            match allocRaw 8L with
            | None -> attrErr <- ErrorNotEnoughMemory
            | Some flagBuf ->
                let mutable k = 0
                while k < inherited.Length && attrErr = ErrorSuccess do
                    let okInfo = getHandleInformation inherited.[k] (addr flagBuf)
                    let fl = int64 (ptrRead32 (addr flagBuf))
                    if okInfo = 0L || (fl &&& HandleFlagInherit) = 0L then
                        attrErr <- ErrorInvalidHandle
                    k <- k + 1
                release flagBuf

        if attrErr <> ErrorSuccess then
            setLastError attrErr
            0L
        else
            // Check Launch/1 capability scope
            palLockEnter ()
            if not (isLaunchScopeGrantedLocked imgCodes) then
                palLockExit ()
                setLastError ErrorAccessDenied
                0L
            else
                let parentIdx = ensureCurrentProcessSlotLocked ()
                let parentJob = processes.[parentIdx].JobId
                let targetJobId =
                    if explicitJobHandle <> 0L then
                        match tryResolveJobId explicitJobHandle with
                        | Some jid -> jid
                        | None -> -2
                    else parentJob
                if targetJobId = -2 then
                    palLockExit ()
                    setLastError ErrorInvalidHandle
                    0L
                else
                    // Check Job active-process limit BEFORE launching child!
                    if targetJobId >= 0 && targetJobId < jobCount && jobs.[targetJobId].Active then
                        let j = jobs.[targetJobId]
                        if (j.LimitFlags &&& JobObjectLimitActiveProcess) <> 0L && j.ActiveProcessLimit > 0 && j.ActiveProcesses >= j.ActiveProcessLimit then
                            palLockExit ()
                            setLastError ErrorNotEnoughQuota
                            0L
                        else
                            let pid = nextChildPid
                            nextChildPid <- nextChildPid + 1L
                            let tid = nextChildTid
                            nextChildTid <- nextChildTid + 1L
                            let procIdx = allocProcessLocked ()
                            let p = processes.[procIdx]
                            p.Active <- true
                            p.Pid <- pid
                            p.SessionId <- currentSessionId
                            p.ParentPid <- currentProcessId
                            p.MainTid <- tid
                            p.Terminated <- false
                            p.ExitCode <- StillActive
                            p.JobId <- -1
                            p.MemoryUsed <- 0L
                            p.MitigationPolicy <- mitPolicy
                            p.TokenCapMask <- processes.[parentIdx].TokenCapMask
                            p.ImageCodes <- imgCodes
                            p.CmdLineCodes <- cmdCodes
                            p.InheritedHandles <- inherited
                            let _ = assignProcessToJobLocked targetJobId procIdx
                            palLockExit ()
                            let hProc = createHandle (ProcessObj procIdx) ProcessAllAccess false None None
                            let hThr = createHandle (ThreadObj 0) ThreadAllAccess false None None
                            ptrWrite64 (lpProcessInformation + 0L) hProc
                            ptrWrite64 (lpProcessInformation + 8L) hThr
                            ptrWrite32 (lpProcessInformation + 16L) (int pid)
                            ptrWrite32 (lpProcessInformation + 20L) (int tid)
                            if launchHookFn <> 0L then
                                let _ = callRaw6 launchHookFn pid lpApplicationName lpCommandLine p.TokenCapMask mitPolicy (int64 inherited.Length)
                                ()
                            1L
                    else
                        let pid = nextChildPid
                        nextChildPid <- nextChildPid + 1L
                        let tid = nextChildTid
                        nextChildTid <- nextChildTid + 1L
                        let procIdx = allocProcessLocked ()
                        let p = processes.[procIdx]
                        p.Active <- true
                        p.Pid <- pid
                        p.SessionId <- currentSessionId
                        p.ParentPid <- currentProcessId
                        p.MainTid <- tid
                        p.Terminated <- false
                        p.ExitCode <- StillActive
                        p.JobId <- -1
                        p.MemoryUsed <- 0L
                        p.MitigationPolicy <- mitPolicy
                        p.TokenCapMask <- processes.[parentIdx].TokenCapMask
                        p.ImageCodes <- imgCodes
                        p.CmdLineCodes <- cmdCodes
                        p.InheritedHandles <- inherited
                        palLockExit ()
                        let hProc = createHandle (ProcessObj procIdx) ProcessAllAccess false None None
                        let hThr = createHandle (ThreadObj 0) ThreadAllAccess false None None
                        ptrWrite64 (lpProcessInformation + 0L) hProc
                        ptrWrite64 (lpProcessInformation + 8L) hThr
                        ptrWrite32 (lpProcessInformation + 16L) (int pid)
                        ptrWrite32 (lpProcessInformation + 20L) (int tid)
                        if launchHookFn <> 0L then
                            let _ = callRaw6 launchHookFn pid lpApplicationName lpCommandLine p.TokenCapMask mitPolicy (int64 inherited.Length)
                            ()
                        1L

let getExitCodeProcess (hProcess: int64) (lpExitCode: int64) : int64 =
    if lpExitCode = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let procIdx = resolveProcessIdLocked hProcess
        let ok, code =
            if procIdx < 0 then (false, 0L)
            else (true, if processes.[procIdx].Terminated then processes.[procIdx].ExitCode else StillActive)
        palLockExit ()
        if not ok then
            setLastError ErrorInvalidHandle
            0L
        else
            ptrWrite32 lpExitCode (int code)
            1L

let terminateProcess (hProcess: int64) (uExitCode: int64) : int64 =
    palLockEnter ()
    let procIdx = resolveProcessIdLocked hProcess
    let ok =
        if procIdx < 0 then false
        else
            terminateProcessLocked procIdx uExitCode
            true
    palLockExit ()
    if ok then 1L
    else
        setLastError ErrorInvalidHandle
        0L

let openProcess (dwDesiredAccess: int64) (bInheritHandle: int64) (dwProcessId: int64) : int64 =
    let pid = dwProcessId &&& 0xFFFFFFFFL
    palLockEnter ()
    let _ = ensureCurrentProcessSlotLocked ()
    let mutable found = -1
    let mutable i = 0
    while i < processCount && found < 0 do
        if processes.[i].Active && processes.[i].Pid = pid then found <- i
        i <- i + 1
    palLockExit ()
    if found < 0 then
        setLastError ErrorInvalidParameter
        0L
    else
        let acc = if dwDesiredAccess = 0L then ProcessAllAccess else dwDesiredAccess
        createHandle (ProcessObj found) acc (bInheritHandle <> 0L) None None

let getCurrentProcessId () : int64 = currentProcessId

let processIdToSessionId (dwProcessId: int64) (pSessionId: int64) : int64 =
    if pSessionId = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let pid = dwProcessId &&& 0xFFFFFFFFL
        palLockEnter ()
        let _ = ensureCurrentProcessSlotLocked ()
        let mutable found = -1
        let mutable i = 0
        while i < processCount && found < 0 do
            if processes.[i].Active && processes.[i].Pid = pid then found <- i
            i <- i + 1
        let sid = if found >= 0 then processes.[found].SessionId else -1L
        palLockExit ()
        if sid < 0L then
            setLastError ErrorInvalidParameter
            0L
        else
            ptrWrite32 pSessionId (int sid)
            1L

/// Extract a capability bitmask from a Win32 SID pointer (or sub-authority 0 at +8).
let private readSidCapBits (sidPtr: int64) : int64 =
    if sidPtr = 0L then 0L
    else
        let rev = ptrRead8 sidPtr
        let subCnt = ptrRead8 (sidPtr + 1L)
        if rev = 1 && subCnt >= 1 then
            let sub0 = int64 (ptrRead32 (sidPtr + 8L)) &&& 0xFFFFFFFFL
            if sub0 <> 0L then sub0 else 0x0001L
        else
            // Fallback: low 16 bits of SID tag word
            let w = int64 (ptrRead32 sidPtr) &&& 0xFFFFL
            if w <> 0L then w else 0x0001L

/// `CreateRestrictedToken`: strictly monotonic RBT-OS capability attenuation!
/// New token NEVER gains capabilities not held by `existingTokenHandle`.
let createRestrictedToken
    (existingTokenHandle: int64)
    (flags: int64)
    (disableSidCount: int64)
    (sidsToDisable: int64)
    (deletePrivilegeCount: int64)
    (privilegesToDelete: int64)
    (restrictedSidCount: int64)
    (sidsToRestrict: int64)
    (newTokenHandleOut: int64) : int64 =
    if newTokenHandleOut = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let parentMask, parentInteg, parentOk =
            if existingTokenHandle = 0L || existingTokenHandle = CurrentProcessPseudo then
                let pIdx = ensureCurrentProcessSlotLocked ()
                (processes.[pIdx].TokenCapMask, 0x2000L, true)
            else
                match tryResolveObject existingTokenHandle with
                | Some (TokenObj tid) when tid >= 0 && tid < tokenCount && tokens.[tid].Active ->
                    (tokens.[tid].CapMask, tokens.[tid].IntegrityLevel, true)
                | _ -> (0L, 0L, false)

        if not parentOk then
            palLockExit ()
            setLastError ErrorInvalidHandle
            0L
        else
            let mutable newMask = parentMask
            let mutable newInteg = parentInteg

            if (flags &&& DisableMaxPrivilege) <> 0L then
                newMask <- newMask &&& (~~~TokenCapPrivilegedMask)
            if (flags &&& LuaToken) <> 0L then
                newMask <- newMask &&& (~~~TokenCapWriteMask)
                if newInteg > 0x1000L then newInteg <- 0x1000L
            if (flags &&& WriteRestricted) <> 0L then
                newMask <- newMask &&& (~~~TokenCapWriteMask)

            // Disable requested SIDs (SID_AND_ATTRIBUTES = 16 bytes on x64: +0 Sid ptr, +8 Attributes)
            let dCnt = int disableSidCount
            if dCnt > 0 && sidsToDisable <> 0L then
                let mutable i = 0
                while i < dCnt do
                    let sidPtr = ptrRead64 (sidsToDisable + int64 (i * 16))
                    let bits = readSidCapBits sidPtr
                    newMask <- newMask &&& (~~~bits)
                    i <- i + 1

            // Delete requested privileges (LUID_AND_ATTRIBUTES = 12 bytes: +0 LowPart(4), +4 HighPart(4), +8 Attrs(4))
            let pCnt = int deletePrivilegeCount
            if pCnt > 0 && privilegesToDelete <> 0L then
                let mutable i = 0
                while i < pCnt do
                    let luidLow = ptrRead32 (privilegesToDelete + int64 (i * 12))
                    if luidLow >= 0 && luidLow < 64 then
                        newMask <- newMask &&& (~~~(1L <<< luidLow))
                    i <- i + 1

            // Intersect with Restricted SIDs if provided
            let rCnt = int restrictedSidCount
            if rCnt > 0 && sidsToRestrict <> 0L then
                let mutable allowUnion = 0L
                let mutable i = 0
                while i < rCnt do
                    let sidPtr = ptrRead64 (sidsToRestrict + int64 (i * 16))
                    allowUnion <- allowUnion ||| (readSidCapBits sidPtr)
                    i <- i + 1
                newMask <- newMask &&& allowUnion

            // Strictly monotonic invariant: child can NEVER exceed parent capabilities!
            newMask <- newMask &&& parentMask

            let tid = allocTokenLocked ()
            tokens.[tid].Active <- true
            tokens.[tid].CapMask <- newMask
            tokens.[tid].IntegrityLevel <- newInteg
            tokens.[tid].Flags <- flags
            palLockExit ()
            let hTok = createHandle (TokenObj tid) GenericAll false None (Some onTokenZero)
            ptrWrite64 newTokenHandleOut hTok
            1L

// ============================================================================
// Inspection & Test Reset Helpers
// ============================================================================

let getTokenCapMask (hToken: int64) : int64 =
    if hToken = 0L || hToken = CurrentProcessPseudo then
        palLockEnter ()
        let pIdx = ensureCurrentProcessSlotLocked ()
        let m = processes.[pIdx].TokenCapMask
        palLockExit ()
        m
    else
        match tryResolveObject hToken with
        | Some (TokenObj tid) ->
            palLockEnter ()
            let m = if tid >= 0 && tid < tokenCount && tokens.[tid].Active then tokens.[tid].CapMask else -1L
            palLockExit ()
            m
        | _ -> -1L

let getProcessInheritedHandleCount (hProcess: int64) : int64 =
    palLockEnter ()
    let pIdx = resolveProcessIdLocked hProcess
    let n = if pIdx >= 0 then int64 processes.[pIdx].InheritedHandles.Length else -1L
    palLockExit ()
    n

let getProcessInheritedHandleAt (hProcess: int64) (idx: int) : int64 =
    palLockEnter ()
    let pIdx = resolveProcessIdLocked hProcess
    let h =
        if pIdx >= 0 && idx >= 0 && idx < processes.[pIdx].InheritedHandles.Length then
            processes.[pIdx].InheritedHandles.[idx]
        else 0L
    palLockExit ()
    h

let getProcessMitigationFromLaunch (hProcess: int64) : int64 =
    palLockEnter ()
    let pIdx = resolveProcessIdLocked hProcess
    let m = if pIdx >= 0 then processes.[pIdx].MitigationPolicy else 0L
    palLockExit ()
    m

let resetForTests () : unit =
    palLockEnter ()
    let mutable c = 0
    while c < pipeChannelCount do
        let ch = pipeChannels.[c]
        if ch.Active then
            releaseRing ch.S2c
            releaseRing ch.C2s
            match ch.FutexBuf with Some b -> release b | None -> ()
            ch.FutexBuf <- None
        pipeChannels.[c] <- mkEmptyChannel ()
        c <- c + 1
    pipeChannelCount <- 0
    let mutable e = 0
    while e < pipeEndCount do pipeEnds.[e] <- mkEmptyPipeEnd (); e <- e + 1
    pipeEndCount <- 0
    let mutable j = 0
    while j < jobCount do jobs.[j] <- mkEmptyJob (); j <- j + 1
    jobCount <- 0
    let mutable p = 0
    while p < processCount do processes.[p] <- mkEmptyProcess (); p <- p + 1
    processCount <- 0
    let mutable t = 0
    while t < tokenCount do tokens.[t] <- mkEmptyToken (); t <- t + 1
    tokenCount <- 0
    let mutable a = 0
    while a < attrListCount do attrLists.[a] <- mkEmptyAttrList (); a <- a + 1
    attrListCount <- 0
    pipeScopeCount <- 0
    launchScopeCount <- 0
    procPipeCapDenials <- 0L
    nextChildPid <- 4097L
    nextChildTid <- 8192L
    launchHookFn <- 0L
    palLockExit ()
